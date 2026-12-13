using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using SuperLightLogger;
using RealTimeTranslator.Core.Interfaces;
using RealTimeTranslator.Core.Models;
using RealTimeTranslator.Core.Services.Audio;

namespace RealTimeTranslator.Core.Services;

public sealed class TranslationPipelineService : ITranslationPipelineService, IAsyncDisposable
{
    private static readonly ILog Logger = LogManager.GetLogger<TranslationPipelineService>();
    // partial 表示の更新頻度。 短いほど字幕が機敏になるが UI スレッド負荷が増える。
    // ゆろさんの「翻訳が遅れているときに加速」要望で 100ms → 50ms → 30ms → 20ms と段階的に短縮 (v1.0.33)。
    // OpenAI Realtime API のサーバー側 VAD 律速 (silence_duration_ms はクライアント設定不可) は
    // 越えられないので、ここで詰められるのは partial 描画間隔だけ。
    // 20ms = 50Hz は人間の知覚閾値 (CFF ~60Hz) に近く、 これ以上の高速化は体感差ゼロでコストだけ増える境界値。
    private static readonly TimeSpan DeltaThrottle = TimeSpan.FromMilliseconds(20);

    private readonly IAudioCaptureService _audioCaptureService;
    // 現セッションのアクティブな字幕クライアント。 StartCoreAsync (_startStopLock 内) で確定し、 実行中は差し替えない。
    // 開始前は OpenAI クライアント。 非アクティブな client のイベントは購読ラムダで破棄する。
    private volatile IRealtimeTranscriber _client;
    private readonly IRealtimeTranscriber _openAiClient;
    private readonly IGeminiLiveTranscriber? _geminiClient;
    private readonly ClientSubscription _openAiSubscription;
    private readonly ClientSubscription? _geminiSubscription;
    // 分割閾値・無音 padding・コスト計算用モデル名は Start 時に固定し、走行中の設定変更を反映しない。
    private int _activeMaxPartialChars;
    private int _activeSilencePaddingMs;
    // delta 途絶で未確定 partial を確定するまでの待ち時間 (ms)。 0 以下で無効。
    private int _activeDeltaIdleFinalizeMs;
    private string _activeModelForCost = "gpt-realtime-translate";
    private Channel<float[]>? _audioInputChannel;
    private Task? _audioProcessingTask;
    private CancellationTokenSource? _audioProcessingCts;

    private string _currentSegmentId = Guid.NewGuid().ToString();
    private readonly StringBuilder _accumulatedText = new();
    private readonly System.Threading.Lock _textLock = new();
    // 状態更新と同じロックで生成順を確定し、購読者への通知だけをロック外で直列化する。
    private readonly Queue<SubtitleItem> _pendingSubtitleNotifications = new();
    private SubtitleNotification? _currentSubtitleNotification;
    private object? _subtitlePublisher;
    private int _activeSubtitleCallbacks;
    private TaskCompletionSource? _subtitleNotificationsIdle;
    private bool _acceptingSubtitles = true;
    [ThreadStatic]
    private static SubtitleNotificationScope? s_subtitleNotificationScope;

    private sealed class SubtitleNotification(SubtitleItem subtitle, Delegate[] handlers)
    {
        public SubtitleItem Subtitle { get; } = subtitle;
        public Delegate[] Handlers { get; } = handlers;
        public int NextHandlerIndex { get; set; }
    }

    private sealed class SubtitleNotificationScope(TranslationPipelineService owner, SubtitleNotificationScope? previous)
    {
        private int _active = 1;
        public TranslationPipelineService Owner { get; } = owner;
        public SubtitleNotificationScope? Previous { get; } = previous;
        public bool IsActive => Volatile.Read(ref _active) != 0;
        public void Complete() => Volatile.Write(ref _active, 0);
    }
    private DateTime _lastEmitTime = DateTime.MinValue;
    private bool _hasPendingDelta;
    private readonly Timer _throttleTimer;
    // ⭐ delta アイドル確定タイマー (v1.0.49、 2026-07-29 実機ログ起点)。
    // 「句点が来ない + MaxPartialChars 未満 + transcript.done も来ない」の三重取りこぼしで
    // 別々の発話 (実測で 9〜48 秒の間隔) が 1 セグメントに連結する現象への対策。
    // delta のたびにワンショットで貼り直すため、 server が生成中は決して発火しない
    // (= v1.0.24 の「セグメント最大寿命タイマー」による長文分断とは別物)。
    private readonly Timer _idleFinalizeTimer;
    private readonly Stopwatch _latencyStopwatch = new();
    private volatile bool _isRunning;
    // rere B1-006: Dispose / DisposeAsync の二重実行を防ぐ Interlocked 占有マーク。
    // 旧 volatile bool は check + set が非原子で、 並行 Dispose 時に両方が `if (_disposed) return;` を抜け
    // ObjectDisposedException を投げる経路があった。 OpenAIRealtimeClient も同型対策済み。
    // 0=alive, 1=破棄要求済み。callback からの遅延破棄も共通の完了 Task で追跡する。
    private int _disposed;
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _lastAudioErrorLogTime = DateTime.MinValue;

    // OpenAI Realtime Translation API は transcript.done を「セッション累積の全文」で
    // 返してくる挙動が観測されている (2026-05-16)。 そのまま finalText として overlay に出すと
    // 「まあ → まあ、 → まあ、ノ → ...」と1つの subtitle が際限なく成長する UX 不具合になる。
    // _lastFinalizedTranscript で「既に確定字幕として出した累積テキスト」を保持し、
    // done のたびに差分だけを抽出 → 句点で分割 → 文ごとに新 SegmentId で emit することで
    // 「会話が途切れず長文化する」問題を回避する。
    //
    // ⚠️ rere C1-P0-001 / A2-001: `+= sentence` の immutable string 再アロケート (O(n²)) を
    // 回避するため StringBuilder で保持。 累積長は数 KB〜数十 KB に達するため、 + 連結ごとに
    // 全文を allocate する旧設計だと 30 分以上の連続セッションで GC pressure が顕著になる。
    // 比較・末尾取得は ToString() でなく専用ヘルパー (StringBuilderStartsWith / 末尾切出し)
    // で済ませて ToString 経由のコピーを避ける。
    private readonly StringBuilder _lastFinalizedTranscript = new();

    // 句点として扱う文字。 ASCII 終端も入れて英語訳出力にも対応する。
    // 「、」(読点) は文の区切りではないので含めない (一文の中で複数現れるため)。
    // 注意: 半角ピリオド '.' は IsSentenceBoundaryAt で小数点保護 (例: 「6.3インチ」「3.14」)
    //       を行うため、 直接 IndexOf するのではなく必ず IsSentenceBoundaryAt 経由で判定する。
    // /opop M-003: char[] + Array.IndexOf を SearchValues<char> + Contains に置換 (v1.0.33)。
    // 内部 bit-table で O(1) lookup、 ホットパス (IsSentenceBoundaryAt の per-char 呼び出し) で効く。
    private static readonly System.Buffers.SearchValues<char> SentenceTerminators =
        System.Buffers.SearchValues.Create(['。', '！', '？', '!', '?', '.']);

    // 観測用カウンタ: partial / 完結文 emit の累計回数を頻度抑制ログで間引きながら吐く。
    // 「字幕が来ない」「文が切れない」「字幕が成長し続ける」系の調査で経路を可視化する。
    private long _partialEmitCount;
    private long _completedEmitCount;
    // v1.0.25 デバッグ用: 直前 partial emit 時の累積長を覚えておき、 「累積長が伸びた時のみ Info ログ」に
    // 切替えるための補助。 同内容の再 emit は出さない (= 1.3 件/秒の delta 流入で爆発させない)。
    // ShouldLogAtCount の間引きより情報量が多く、 全件出力より節度がある中間ログ密度を実現。
    private int _lastLoggedPartialLength = -1;
    // /rere 第2R #C1-R2-002 (v1.0.29 候補): 同長 & 同 SegmentId の partial 再 emit を抑止するためのキャッシュ。
    // 内容が変わってない再 emit (throttle 再発火等) で ToString + SubtitleGenerated + UI binding equality を skip。
    // 60 分セッション 60k emit のうち重複分を概ね 1/3 削減見込み (GC pressure 低減)。
    // SegmentId 切替 (新セグメント) では length=0 から始まるので自動的に invalid 化される。
    private int _lastEmittedPartialLength = -1;
    private string _lastEmittedPartialSegmentId = string.Empty;

    // 直前の ConnectionState を保持。 Reconnecting → Connected 遷移を検出して
    // 字幕状態 (_lastFinalizedTranscript / _currentSegmentId) をリセットするため (rere P0 #1)。
    private ConnectionState _lastConnectionState = ConnectionState.Disconnected;

    // ───────── 類似重複抑制 ─────────
    // Translation API (intent=translation) は transcript.done を送らず delta のみで動作する
    // ケースがある (2026-05-22 観測)。 サーバー VAD が重複する音声セグメントを別レスポンスとして
    // 再翻訳し、 微妙に異なるテキストを生成するため、 近似重複が連続 emit される UX バグになる。
    // 例: "手すりって、実は取り付けるものなんだな。" → 3秒後 "手すりって、取り付けるものなんだな。"
    // Bigram Jaccard 類似度 > DuplicateSuppressionThreshold なら後発を抑制する。
    // (text, bigrams) で保持し、 IsSimilarToRecentEmission での recent 側 bigram 再計算を排除する。
    private readonly Queue<(string text, HashSet<long> bigrams)> _recentEmittedSentences = new();
    private const int MaxRecentEmissions = 8;
    // 0.7: 実運用の近似重複 (例: 「手すりって、実は取り付けるものなんだな。」↔「手すりって、取り付けるものなんだな。」= 0.8)
    // を確実に抑制しつつ、 短い文のインデックス違い (0.55〜0.67) を誤検出しない閾値。
    internal const double DuplicateSuppressionThreshold = 0.7;

    // ───────── VAD ゲート (Silence/InSpeech/Hangover 状態機) ─────────
    // BGM や効果音だけが鳴っているシーンで OpenAI 送信を抑制し token 浪費を防ぐ。
    // EnableVad=false の場合は素通し (旧挙動)。
    private enum VadState { Silence, InSpeech, Hangover }
    private readonly IVoiceActivityDetector _vad;
    // VAD 有効/無効の切替検知用。hot-reload の境界で検出器・ゲート・蓄積実音を初期化する。
    // 初期値は default (EnableVad=true) と一致させて、 起動直後の不要 Reset を避ける。
    private bool _lastEnableVad = true;

    // ⭐ 並列 2 系統ストリーミングリサンプラ (v1.0.36 設計):
    //   _vadResampler  (48k→16k): VAD 判定用 (FireRed の 32ms アダプター 16kHz/512sample 固定仕様)
    //   _sendResampler (48k→送信レート): 送信用 (OpenAI 24kHz / Gemini 16kHz、 mono PCM16。 OpenAI は Nyquist 12kHz 確保)
    //
    // 経緯:
    //   v1.0.23-26 は並列 2 系統 → v1.0.27〜v1.0.35 は 1 系統二段 (`48k→16k→24k`) に統合
    //   (ゆろさん提案: 「常時/準常時送信なら 2 系統分岐は無駄、 1 系統二段で簡素化」)
    //   → v1.0.36 で並列 2 系統に revert。
    //
    // ⚠️ revert 根拠と未検証部分 (rere D-I2 で議題化):
    //   - 数学的事実: 1 系統二段は中継 16k で Nyquist 8kHz の高域カットを物理的に発生させる
    //   - 仮説 (未検証): 削れた 8-12kHz 帯域が OpenAI transcribe 精度に有意な影響を持つ
    //   - 実機 A/B 比較 (同一音源・同一発話・同一 OpenAI セッションでの完結文 emit 件数比較) は未実施
    //   - 「情報損失は確実に減るので safety side として並列 2 系統を選ぶ」という消極的根拠で採用
    //   - OpenAI Realtime Translate API server 側のモデル仕様 (16kHz Whisper-like 可能性) は非公開のため
    //     利得が server 側 resampler 品質で吸収される経路もある。 実機 A/B で検証推奨。
    //
    // 両リサンプラは LatencyMargin を時間ベース (4ms) に揃えてあり、 16k 512sample = 24k 768sample
    // = 同じ 32ms フレームとして時間同期できる (= フレームペア化可能)。
    // 送信形式 (OpenAI へ送る mono PCM16 のサンプルレート) と、 VAD と送信を時間同期させる 1 フレームの長さ。
    // IRealtimeTranscriber.InputSampleRate の契約、 送信用リサンプラ、 デバッグ録音の WAV ヘッダーが
    // この値を共有する (コストは client が 24 kHz 換算したサンプル数で集計する)。
    // 送信レートは接続先で決まる (OpenAI 24 kHz / Gemini 16 kHz)。StartCoreAsync が確定したクライアントの
    // InputSampleRate をセッション値として保持し、実行中は差し替えない。開始前 (テスト直呼び出し) は OpenAI 既定値。
    private const int DefaultSendSampleRate = 24000;
    // 32 ms フレーム = 16 kHz で 512 サンプル (VAD) = 24 kHz で 768 サンプル / 16 kHz で 512 サンプル (送信)。
    private const int VadFrameMs = 32;
    // 統計・コストは送信レートによらず 24 kHz 換算のサンプル数 (IRealtimeTranscriber.TotalAudioInputSamples24kHz) で受け取る。
    private const int StatsSampleRate = 24000;
    private int _activeSendSampleRate = DefaultSendSampleRate;
    private int _activeSendFrameSamples = DefaultSendSampleRate * VadFrameMs / 1000;
    private TranslationProvider _activeProvider = TranslationProvider.OpenAI;

    private readonly StreamingResampler _vadResampler = new(48000, 16000);
    private StreamingResampler _sendResampler = new(48000, DefaultSendSampleRate);

    // ───────── 入力ゲイン (v1.0.30 新規。 v1.0.32 / v1.0.36 / v1.0.40 で他の段を削り、 現在は InputGain の 1 段だけ) ─────────
    // WASAPI 48kHz mono float32 を受け取った直後・リサンプル前に掛けるゲイン。
    // InputGainDb=0 がデフォルトで、 そのときは完全 bypass 動作 (v1.0.29 以前と同一)。
    // 信号フロー: WASAPI → [InputGain] → _vadResampler / _sendResampler →...
    // (AntiClipLimiter は v1.0.40 で削除済み。 クリップを防ぐ自動保護は無い)
    // 状態を持たないのでセッション開始時のリセットは不要。 詳細は InputGainStage の XML doc を参照。
    private readonly InputGainStage _inputGain = new(0f);
    // レベルメーター用: ゲイン適用後のピーク振幅を ~50ms スロットルで UI へ通知する状態。
    private DateTime _lastLevelEmitUtc = DateTime.MinValue;
    private float _levelPeakAccum;
    private static readonly TimeSpan LevelEmitInterval = TimeSpan.FromMilliseconds(50);
    // 16kHz / 32ms = 512 samples ごとに切り出すための VAD用 accumulator。
    // 送信レート (24kHz なら 768 / 16kHz なら 512 samples = 32ms) ごとに切り出すための送信用 accumulator (同じ時間区間に対応)。
    private float[]? _frameAccumulator;
    private int _frameAccumulatorLen;
    private float[]? _frameAccumulator24k;
    private int _frameAccumulator24kLen;
    // 発話冒頭の取りこぼし防止用に直近フレームを保持するリングバッファ。 中身は送信用 24k フレーム
    // (旧 16k から変更)。 VAD 判定は 16k で行うが PreRoll に積むのは送信フレームなので 24k で持つ。
    private readonly Queue<(float[] Frame, bool SentSilencePadding)> _preRollBuffer = new();
    private VadState _vadState = VadState.Silence;
    private int _hangoverFramesRemaining;
    // v1.0.27 改修: VAD Silence 状態に遷移した時刻。 「VAD Silence 中、 SilencePaddingMs 以内は
    // 無音 PCM (ゼロ埋め PCM16) を継続送信して server に入力継続をアピール」するロジックの起点。
    // 旧 v1.0.26 戦略 (commit 送信 + 強制確定) は分断問題で削除。
    // Silence → InSpeech 遷移でリセット (DateTime.MinValue)。
    // ARC Raiders 等で OpenAI server が delta を保留する問題への client 側対策 (2026-05-24)。
    private DateTime _silenceStartUtc = DateTime.MinValue;
    // 無音 PCM 送信に使い回すフレームバッファ (送信レートの mono PCM16 32ms 分。 24kHz なら 768 sample = 1536 bytes)。
    // 毎フレーム new するのを避けるため _silencePaddingPcm16 でキャッシュ。 中身はずっとゼロ。
    private byte[]? _silencePaddingPcm16;
    // 自動 Pause 判定用 (最後に speech と判定された時刻)。
    private DateTime _lastSpeechUtc = DateTime.UtcNow;
    private DateTime _sessionStartUtc = DateTime.UtcNow;
    private double _skippedSecondsByVad;
    private Task? _autoPauseTask;
    private CancellationTokenSource? _autoPauseCts;
    // リアルタイム stats tick: silence で API response が来ない間も UI の経過時間 / VAD 節約秒数を 1 秒毎に更新する。
    // 旧実装は response.done + AutoPause + Stop でしか StatsUpdated が走らず、 「Start 直後の数十秒間 stats が止まる」体感バグだった。
    private Task? _statsTickTask;
    private CancellationTokenSource? _statsTickCts;
    // StartAsync / StopAsync を直列化する semaphore (rere B1-004 対応)。
    // 旧実装は _isRunning フラグだけで状態管理しており、 「Start 中 (ConnectAsync 待機中) に
    // OnSettingsSaved 経由で Stop が呼ばれる」シナリオで pipeline 側 `if (!_isRunning) return;` が
    // 空振りして Channel / Task が orphan として残る経路があった。 全状態遷移をこの semaphore で
    // 直列化することで、 Start と Stop が交差する経路を構造的に消す。
    private readonly SemaphoreSlim _startStopLock = new(1, 1);

    public event EventHandler<SubtitleItem>? SubtitleGenerated;
    public event EventHandler<PipelineStatsEventArgs>? StatsUpdated;
    public event EventHandler<AutoPausedEventArgs>? AutoPaused;
    public event EventHandler<Exception>? ErrorOccurred;
    public event EventHandler<AudioLevelEventArgs>? AudioLevelUpdated;

    private readonly IOptionsMonitor<AppSettings> _settingsMonitor;
    // rere B1-003: SettingsService.DecryptApiKeyInPlace の static 直叩き (Service Locator) を
    // ISettingsService 注入経由に置換。 テスト時のモック差し替え可能性が回復。
    private readonly ISettingsService _settingsService;

    // デバッグ録音 (OpenAI 送信前 PCM16 を WAV に書き出す)。 ctor で DI 注入。 null OK (テスト互換)。
    // ライフサイクル: 開始/停止判定は SyncDebugRecording に一元化し、 StartCoreAsync / StopCoreAsync /
    // 設定変更 (IOptionsMonitor.OnChange) の 3 経路から呼ぶ。 これにより「翻訳開始後に WAV 保存を ON/OFF
    // しても即反映」される (旧実装は StartCoreAsync 時に 1 回しか判定せず、 走行中の切替が無視されていた)。
    // OpenAIRealtimeClient.SendAudio 側でも recorder.WritePcm16 を呼ぶが、 録音セッション未開始なら内部で no-op。
    private readonly IDebugAudioRecorder? _debugAudioRecorder;
    // SyncDebugRecording を 3 経路から呼んでも安全なよう直列化するロック。
    private readonly System.Threading.Lock _debugRecordingLock = new();
    // pipeline が録音セッションを開いて WriteFailed を購読中か (= 自分が start させた状態か)。
    private bool _debugRecordingActive;
    // 走行中のデバッグ録音 ON/OFF 切替を即反映するための設定変更購読。 Dispose で解除する。
    private IDisposable? _settingsChangeSubscription;

    public TranslationPipelineService(
        IAudioCaptureService audioCaptureService,
        IRealtimeTranscriber transcriber,
        IOptionsMonitor<AppSettings> settingsMonitor,
        ISettingsService settingsService,
        IVoiceActivityDetector vad,
        IDebugAudioRecorder? debugAudioRecorder = null,
        IGeminiLiveTranscriber? geminiTranscriber = null)
    {
        _audioCaptureService = audioCaptureService;
        _openAiClient = transcriber;
        _geminiClient = geminiTranscriber;
        _client = transcriber;
        _settingsMonitor = settingsMonitor;
        _settingsService = settingsService;
        _vad = vad;
        _debugAudioRecorder = debugAudioRecorder;
        var initialOpenAi = settingsMonitor.CurrentValue.OpenAIRealtime;
        _activeMaxPartialChars = initialOpenAi.MaxPartialChars;
        _activeSilencePaddingMs = initialOpenAi.SilencePaddingMs;
        _activeDeltaIdleFinalizeMs = ResolveIdleFinalizeMs(initialOpenAi.DeltaIdleFinalizeMs, initialOpenAi.SilencePaddingMs);
        _activeModelForCost = initialOpenAi.Model;
        _throttleTimer = new Timer(OnThrottleTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
        _idleFinalizeTimer = new Timer(OnIdleFinalizeTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);

        // client ごとのラムダで購読し、 アクティブな client のイベントだけを処理する。
        _openAiSubscription = new ClientSubscription(this, _openAiClient);
        if (_geminiClient is not null)
            _geminiSubscription = new ClientSubscription(this, _geminiClient);

        // 翻訳開始後にデバッグ録音 (WAV 保存) を ON/OFF しても即反映されるよう設定変更を購読する。
        // 走行中なら SyncDebugRecording が録音セッションを開始/停止する (非走行中は no-op)。
        _settingsChangeSubscription = _settingsMonitor.OnChange((_, _) => SyncDebugRecording());
    }


    /// <summary>
    /// client のイベントを購読し、 アクティブな client (<see cref="_client"/>) と同一の場合だけ pipeline へ渡す。
    /// 非アクティブな provider の遅延イベント・再接続通知が字幕状態へ混入しないようにする。
    /// </summary>
    private sealed class ClientSubscription : IDisposable
    {
        private readonly IRealtimeTranscriber _source;
        private readonly Action<string> _delta;
        private readonly Action<string> _completed;
        private readonly Action<Exception> _error;
        private readonly Action<ConnectionState> _state;

        public ClientSubscription(TranslationPipelineService owner, IRealtimeTranscriber source)
        {
            _source = source;
            _delta = text => { if (ReferenceEquals(owner._client, source)) owner.OnTranscriptDelta(text); };
            _completed = text => { if (ReferenceEquals(owner._client, source)) owner.OnTranscriptCompleted(text); };
            _error = ex => { if (ReferenceEquals(owner._client, source)) owner.OnClientError(ex); };
            _state = state => { if (ReferenceEquals(owner._client, source)) owner.OnConnectionStateChanged(state); };
            source.TranscriptDeltaReceived += _delta;
            source.TranscriptCompleted += _completed;
            source.ErrorReceived += _error;
            source.StateChanged += _state;
        }

        public void Dispose()
        {
            _source.TranscriptDeltaReceived -= _delta;
            _source.TranscriptCompleted -= _completed;
            _source.ErrorReceived -= _error;
            _source.StateChanged -= _state;
        }
    }

    public async Task StartAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var notificationScope = GetCurrentSubtitleNotificationScope();
        // rere B1-004: Start ↔ Stop の TOCTOU を消すため semaphore で全初期化を直列化。
        // Stop が並行に走った場合は Stop が完了するまでブロック → Start は全部完了済み状態から走り直す。
        await _startStopLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_isRunning) return;
            await WaitForSubtitleNotificationsAsync(notificationScope).ConfigureAwait(false);
            try
            {
                await StartCoreAsync(token).ConfigureAwait(false);
            }
            catch
            {
                // Connect 成功後、VAD／処理タスク初期化中に失敗した場合も半開きセッションを残さない。
                // 初回 Connect 自体の失敗は各 client が cleanup 済みなので、資源が残る場合だけ停止する。
                if (_client.State != ConnectionState.Disconnected
                    || _audioProcessingTask is not null
                    || _autoPauseTask is not null
                    || _statsTickTask is not null)
                {
                    try
                    {
                        await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception cleanupEx)
                    {
                        Logger.Warn("パイプライン開始失敗後の後始末で例外", cleanupEx);
                    }
                }
                throw;
            }
        }
        finally
        {
            _startStopLock.Release();
        }
    }

    private async Task StartCoreAsync(CancellationToken token)
    {
        // settings.json で変更したばかりの出力言語などが反映されるよう、
        // 起動直前に IOptionsMonitor から最新値を取り直す。 DPAPI 暗号化された API キーも復号して使う。
        _settingsService.DecryptApiKey(_settingsMonitor.CurrentValue);
        var appSettings = _settingsMonitor.CurrentValue;
        var freshSettings = appSettings.OpenAIRealtime;
        _activeMaxPartialChars = freshSettings.MaxPartialChars;
        _activeSilencePaddingMs = freshSettings.SilencePaddingMs;
        // 無音 padding の外側にクランプ (ロケット鉛筆方式の押し出し待ちを潰さない)。
        _activeDeltaIdleFinalizeMs = ResolveIdleFinalizeMs(freshSettings.DeltaIdleFinalizeMs, freshSettings.SilencePaddingMs);
        _activeModelForCost = freshSettings.Model;

        // プロバイダーは開始時に確定し、 実行中の設定変更では差し替えない。
        var provider = appSettings.SubtitleProvider;
        if (provider == TranslationProvider.Gemini && _geminiClient is null)
        {
            var ex = new InvalidOperationException("Gemini Live クライアントが利用できません。OpenAI を選択するか、アプリを再インストールしてください。");
            ErrorOccurred?.Invoke(this, ex);
            throw ex;
        }

        var geminiSettings = appSettings.Gemini;
        var apiKeyMissing = provider == TranslationProvider.Gemini
            ? string.IsNullOrWhiteSpace(geminiSettings.ApiKey)
            : string.IsNullOrWhiteSpace(freshSettings.ApiKey);
        if (apiKeyMissing)
        {
            var ex = new InvalidOperationException(provider == TranslationProvider.Gemini
                ? "Gemini APIキーが設定されていません。設定画面でキーを入力してください。"
                : "OpenAI APIキーが設定されていません。設定画面でキーを入力してください。");
            ErrorOccurred?.Invoke(this, ex);
            throw ex;
        }

        // アクティブ client と送信レートをセッション値として確定する (VAD / 無音 padding / デバッグ録音 / コストが共有)。
        IRealtimeTranscriber activeClient = provider == TranslationProvider.Gemini ? _geminiClient! : _openAiClient;
        int sendRate = activeClient.InputSampleRate > 0 ? activeClient.InputSampleRate : DefaultSendSampleRate;
        _activeProvider = provider;
        _activeSendSampleRate = sendRate;
        _activeSendFrameSamples = sendRate * VadFrameMs / 1000;
        _sendResampler = new StreamingResampler(48000, sendRate);
        _client = activeClient;

        Logger.Info($"翻訳パイプライン開始 (Provider={provider}, OutputLanguage='{freshSettings.OutputLanguage}', Model='{(provider == TranslationProvider.Gemini ? "gemini-live" : _activeModelForCost)}', SendRate={sendRate}Hz)");

        // 前セッションの累積 transcript / SegmentId をリセットしないと、 再 Start 時に
        // 「前回 done で確定したテキストを prefix として保持」した状態から始まり、
        // 新セッションの最初の done で全文が emit されない (or 重複検知される) 不具合になる。
        lock (_textLock)
        {
            _acceptingSubtitles = true;
            ResetSubtitleStateLocked();
        }

        // クライアントも接続時の設定をコピーし、再接続へ走行中の変更を混ぜない。
        if (provider == TranslationProvider.Gemini)
        {
            // 言語・再接続は字幕パイプライン共通値 (OpenAIRealtime) を使い、 エコー指定だけ Gemini 設定を使う。
            var options = new GeminiLiveConnectionOptions(
                geminiSettings.ApiKey,
                freshSettings.OutputLanguage,
                geminiSettings.EchoTargetLanguage,
                freshSettings.ReconnectDelayMs,
                freshSettings.MaxReconnectAttempts);
            await _geminiClient!.ConnectAsync(options, token).ConfigureAwait(false);
        }
        else
        {
            await _openAiClient.ConnectAsync(freshSettings, token).ConfigureAwait(false);
        }

        // WASAPI コールバックスレッドで重い変換を行うと audio glitch の原因になるため、
        // Channel に raw float[] を投入だけして変換は専用タスクで行う。
        // 容量 15: 入力 1 chunk = 100ms (AudioCaptureService.AudioChunkDurationMs) で約 1.5 秒分のバッファ。
        // 送信チャンネル (OpenAIRealtimeClient の SendChannelCapacity = 30 件。 VAD 経路は 32ms フレーム、
        // VAD 無効時は 100ms chunk 単位) と合わせて、 最大パイプライン遅延を数秒以内に抑える。
        // VAD 処理 (~1ms/frame) や GC pause (~10ms) に対して十分な余裕がある。
        _audioInputChannel = Channel.CreateBounded<float[]>(new BoundedChannelOptions(15)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        _audioProcessingCts = new CancellationTokenSource();
        _audioProcessingTask = Task.Run(() => ProcessAudioLoopAsync(_audioProcessingCts.Token));

        // VAD ゲート初期化 (新セッション開始時に状態を完全リセット)。
        // 旧セッションの hidden state / preroll が残っていると、 開始直後の判定が
        // ブレるので必ずここで初期化する。
        ResetVadGateState();
        // 2 系統リサンプラのフィルタ状態 + 未消費入力を完全クリア (前セッションの残響を持ち越さない)。
        _vadResampler.Reset();
        _sendResampler.Reset();
        // VAD 切替検知の基準値を初期化 (B1-001 / D-I3 対応)。 起動直後の不要 Reset を避ける。
        _lastEnableVad = _settingsMonitor.CurrentValue.AudioCapture.EnableVad;
        // フレーム蓄積配列は次の処理で作り直す (VAD 切替ではサイズ不変なので配列は再利用する)。
        _frameAccumulator = null;
        _frameAccumulator24k = null;
        // 次セッションの無音 padding バッファは最初のフレームで作り直す。
        _silencePaddingPcm16 = null;
        _skippedSecondsByVad = 0;
        _sessionStartUtc = DateTime.UtcNow;
        _lastSpeechUtc = DateTime.UtcNow;

        // 自動 Pause 監視ループ起動 (5 秒間隔ポーリング、 設定で AutoPauseOnSilenceSec=0 なら no-op)。
        _autoPauseCts = new CancellationTokenSource();
        _autoPauseTask = Task.Run(() => AutoPauseLoopAsync(_autoPauseCts.Token));

        // リアルタイム stats tick 起動 (1 秒周期で UI に経過時間 / トークン / VAD 節約秒数を反映)。
        _statsTickCts = new CancellationTokenSource();
        _statsTickTask = Task.Run(() => StatsTickLoopAsync(_statsTickCts.Token));

        _audioCaptureService.AudioDataAvailable += OnAudioDataAvailable;
        _isRunning = true;
        _latencyStopwatch.Start();

        // デバッグ録音 (WAV 保存): ON なら録音セッションを開く。 走行中の ON/OFF 切替にも追従できるよう、
        // 開始/停止判定は SyncDebugRecording に一元化している (設定変更の OnChange からも呼ばれる)。
        SyncDebugRecording();

        StatsUpdated?.Invoke(this, new PipelineStatsEventArgs
        {
            StatusText = "API接続完了",
            SessionDuration = TimeSpan.Zero,
            InputAudioTokensEstimate = 0,
            EstimatedCostUsd = 0m,
            SkippedSecondsByVad = 0,
        });
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
        => StopFromNotificationAsync(cancellationToken, GetCurrentSubtitleNotificationScope());

    private async Task StopFromNotificationAsync(CancellationToken cancellationToken, SubtitleNotificationScope? notificationScope)
    {
        // 破棄要求後の停止は DisposeCoreAsync が所有する。遅い再入で破棄済み semaphore に触れない。
        // 通常の呼出元は破棄完了も待つが、callback 自身はその待機対象なので即帰還する。
        if (Volatile.Read(ref _disposed) != 0)
        {
            if (notificationScope is null) await _disposeCompletion.Task.ConfigureAwait(false);
            return;
        }
        if (notificationScope is not null)
        {
            // 別の開始停止処理がこの購読者の終了を待っている場合、自分から semaphore を待てない。
            // 停止要求自体は通常経路へ引き継ぎ、進行中の処理が終了してから必ず評価する。
            if (!_startStopLock.Wait(0, cancellationToken))
            {
                _ = ObserveDeferredStopAsync(StopWithLockAsync(cancellationToken, null));
                return;
            }
            await StopWithLockAsync(cancellationToken, notificationScope, lockAcquired: true).ConfigureAwait(false);
            return;
        }
        await StopWithLockAsync(cancellationToken, null).ConfigureAwait(false);
    }

    private static async Task ObserveDeferredStopAsync(Task stopTask)
    {
        try { await stopTask.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.Error("字幕通知から引き継いだ停止処理で例外", ex); }
    }

    private async Task StopWithLockAsync(CancellationToken cancellationToken, SubtitleNotificationScope? notificationScope, bool lockAcquired = false)
    {
        // rere B1-004: Start 中の Stop 呼び出し (OnSettingsSaved 経由等) も含めて直列化。
        // Start が走っている最中は完了を待ってから Stop を実行する。
        if (!lockAcquired)
            await _startStopLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning)
                await StopCoreAsync(cancellationToken, notificationScope: notificationScope).ConfigureAwait(false);
            else
            {
                FinalizePendingPartial("停止", stopAcceptingSubtitles: true);
                await WaitForSubtitleNotificationsAsync(notificationScope).ConfigureAwait(false);
            }
        }
        finally
        {
            _startStopLock.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken, bool skipAutoPauseTaskAwait = false, SubtitleNotificationScope? notificationScope = null)
    {
        Logger.Info("翻訳パイプライン停止");
        // 未確定のまま残っている trailing を確定字幕として emit + ログ記録してから停止する
        // (停止時に「未確定の文字が確定されず消える」データロスを防ぐ)。
        FinalizePendingPartial("停止");
        _audioCaptureService.AudioDataAvailable -= OnAudioDataAvailable;
        _isRunning = false;
        _latencyStopwatch.Stop();
        _throttleTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _idleFinalizeTimer.Change(Timeout.Infinite, Timeout.Infinite);

        // ⭐ WASAPI ネイティブ解放を UI スレッドから外す。
        // AudioCaptureService.StopCapture() は内部で NAudio の WasapiRecorder.StopRecording +
        // Dispose を同期実行する。 これらは native callback スレッド完了待ち (WaitForSingleObject 系)
        // を含むため、 UI スレッドから直接呼ぶと「停止ボタン押下でアプリ全体フリーズ」になる
        // (2026-05-17 ゆろさん環境で観測)。 Task.Run + WaitAsync(3s) で別スレッドに逃がし、
        // タイムアウト時もログを残してフリーズを防ぐ。
        try
        {
            await Task.Run(() => _audioCaptureService.StopCapture())
                      .WaitAsync(TimeSpan.FromSeconds(3))
                      .ConfigureAwait(false);
            Logger.Info("audio キャプチャ停止 完了");
        }
        catch (TimeoutException)
        {
            Logger.Warn("audio キャプチャ停止が 3 秒を超過 (バックグラウンドで継続)");
        }
        catch (Exception ex)
        {
            Logger.Warn("audio キャプチャ停止中の例外", ex);
        }

        // audio 処理タスクの停止: writer 完了 → cts キャンセル → タスク完了待ち
        _audioInputChannel?.Writer.TryComplete();
        _audioProcessingCts?.Cancel();
        if (_audioProcessingTask is { } task)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { Logger.Warn("audio 処理ループ停止がタイムアウト"); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Warn("audio 処理ループ停止中の例外", ex); }
        }
        _audioProcessingTask = null;
        _audioProcessingCts?.Dispose();
        _audioProcessingCts = null;
        _audioInputChannel = null;

        // 自動 Pause 監視ループの停止 (audio 処理停止と独立にキャンセル → 完了待ち)。
        _autoPauseCts?.Cancel();
        if (!skipAutoPauseTaskAwait && _autoPauseTask is { } apTask)
        {
            try { await apTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { Logger.Warn("自動 Pause タスク停止がタイムアウト"); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Warn("自動 Pause タスク停止中の例外", ex); }
        }
        _autoPauseTask = null;
        _autoPauseCts?.Dispose();
        _autoPauseCts = null;

        // リアルタイム stats tick の停止 (Stop ボタン押下後は更新不要)。
        _statsTickCts?.Cancel();
        if (_statsTickTask is { } stTask)
        {
            try { await stTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { Logger.Warn("stats tick タスク停止がタイムアウト"); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Warn("stats tick タスク停止中の例外", ex); }
        }
        _statsTickTask = null;
        _statsTickCts?.Dispose();
        _statsTickCts = null;

        // WebSocket 切断も外部待機を入れて UI スレッドに戻る前に確実に完了させる
        try
        {
            await _client.DisconnectAsync()
                  .WaitAsync(TimeSpan.FromSeconds(3))
                  .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.Warn("WebSocket 切断が 3 秒を超過 (バックグラウンドで継続)");
        }
        catch (Exception ex)
        {
            Logger.Warn("WebSocket 切断中の例外", ex);
        }

        // graceful disconnect 中に届いた末尾も確定してから受付を閉じる。
        // 既に配信中の購読者とキューを待ち、停止後の Clear / 次セッションへ旧字幕を残さない。
        FinalizePendingPartial("切断後の停止", stopAcceptingSubtitles: true);
        await WaitForSubtitleNotificationsAsync(notificationScope).ConfigureAwait(false);

        // ⭐ rere P2 F-7: セッション統計を確実にログに残し、 NW 詰まり指標を可視化。
        // DroppedAudioChunkCount はキャプチャ → API 送信の Channel<byte[]>(30) で
        // BoundedChannelFullMode.DropOldest によって捨てられた音声チャンク累計。
        // 「字幕が抜ける」報告時に「ローカル NW 詰まりか OpenAI 側遅延か」を切り分ける。
        Logger.Info($"セッション統計: DroppedAudioChunks={_client.DroppedAudioChunkCount} 完結文emit={Interlocked.Read(ref _completedEmitCount)} partial emit={Interlocked.Read(ref _partialEmitCount)}");

        // デバッグ録音セッションを必ず閉じる: ここでは _isRunning は既に false なので SyncDebugRecording が
        // StopSession (WAV ヘッダのサイズ確定書き換え) + WriteFailed 購読解除を行う (idempotent、 未開始なら no-op)。
        SyncDebugRecording();

        Logger.Info("翻訳パイプライン停止 完了");

        StatsUpdated?.Invoke(this, BuildCurrentStats("停止"));
    }

    private void OnAudioDataAvailable(object? sender, AudioDataEventArgs e)
    {
        if (!_isRunning) return;

        // WASAPI コールバックスレッド（MMCSS）で重い処理を行うと音声バッファが overflow して
        // audio glitch / Silent パケット化を起こすため、Channel に投入するだけで即座に戻る。
        // BoundedChannel(15, DropOldest) で詰まり時は古いものを捨てる（再接続復帰後は新しい音声を優先）。
        _audioInputChannel?.Writer.TryWrite(e.AudioData);
    }

    /// <summary>
    /// WASAPI とは別のスレッドで audio chunks を消費し、resample + PCM16 変換 + 送信を行う。
    /// </summary>
    private async Task ProcessAudioLoopAsync(CancellationToken ct)
    {
        var reader = _audioInputChannel?.Reader;
        if (reader is null) return;

        try
        {
            await foreach (var audioData in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    var audioCaptureSettings = _settingsMonitor.CurrentValue.AudioCapture;

                    // VAD 切替を発話境界として扱い、切替前の実音・検出履歴を次の発話へ持ち越さない。
                    // 送信用リサンプラは素通し中も進むので、filter state の連続性を保つ。
                    if (audioCaptureSettings.EnableVad != _lastEnableVad)
                    {
                        // VAD 無効パスで進まない判定用リサンプラの古い履歴をリセットする。
                        _vadResampler.Reset();
                        ResetVadGateState();
                        _lastEnableVad = audioCaptureSettings.EnableVad;
                    }

                    // ─── 入力プリプロセス DSP (現在は InputGain の 1 段だけ) ───
                    // 設定 InputGainDb を毎 chunk 同期 (hot-reload 対応)。
                    var preproc = audioCaptureSettings.Preprocessing;
                    _inputGain.GainDb = preproc.InputGainDb;
                    var preprocSpan = audioData.AsSpan();
                    _inputGain.Process(preprocSpan);

                    // ゲイン適用後のピークレベルを UI のレベルメーターへ通知 (約 50ms スロットル)。
                    ReportAudioLevel(preprocSpan);

                    if (!audioCaptureSettings.EnableVad)
                    {
                        // VAD 無効時も 48k → 24k で直接リサンプルして送信する。
                        var resampledSend = _sendResampler.Resample(audioData);
                        if (resampledSend.Length > 0)
                        {
                            var pcm16 = AudioFormatConverter.Float32ToPcm16(resampledSend);
                            _client.SendAudio(pcm16);
                        }
                    }
                    else
                    {
                        // VAD 有効: 48kHz raw audio を 16k (VAD判定用) + 24k (送信用) に同時リサンプル
                        // → 32ms 単位でフレームペア化 → VAD speech 判定区間のみ 24k フレーム送信。
                        // PreRoll + Hangover で発話冒頭/末尾の取りこぼし防止。
                        ProcessAudioWithVadGate(audioData, audioCaptureSettings);
                    }
                }
                catch (Exception ex)
                {
                    // エラーログを1秒に1回に制限（高頻度の音声イベントでログが溢れることを防止）
                    var now = DateTime.UtcNow;
                    if ((now - _lastAudioErrorLogTime).TotalSeconds >= 1.0)
                    {
                        _lastAudioErrorLogTime = now;
                        Logger.Error("音声データ変換エラー", ex);
                    }
                }
            }
        }
        catch (OperationCanceledException) { /* StopAsync 経由の停止 */ }
        catch (Exception ex)
        {
            Logger.Error("audio 処理ループ予期しないエラー", ex);
            ErrorOccurred?.Invoke(this, ex);
        }
    }

    private void OnTranscriptDelta(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;

        // 完結文をロック外で emit するため、 ロック内ではプランだけ作って退出する。
        // 完結文が出るのは句点到達時だけ (大多数の delta は空のまま)。 lazy 確保で
        // 毎 delta の空 List alloc を排除する。
        List<(string segmentId, string sentence)>? completedSentences = null;
        bool emitPartial = false;

        lock (_textLock)
        {
            if (!_acceptingSubtitles) return;
            // O(n²) → O(n) 最適化: 新規追加部分のみを走査する。
            // appendStart = 追加前の累積長。 scanFrom = 走査開始位置 (直前文字がピリオド小数点保護に必要なため -1)。
            int appendStart = _accumulatedText.Length;
            _accumulatedText.Append(delta);
            int totalLen = _accumulatedText.Length;

            // v1.0.27: 新セグメントの最初の delta を受信した瞬間を明示ログ (デバッグ用)。
            // 旧 v1.0.24-26 の partial 連結方式 (_segmentStartUtc + 最大寿命タイマー) は server gap 対応の
            // 副作用 (分断) があり削除。 v1.0.27 では「無音 PCM 送信で server を起こす」根本対策に置換。
            if (appendStart == 0 && totalLen > 0)
            {
                _lastLoggedPartialLength = -1; // 新セグメントで partial ログをリセット
                Logger.Info($"新セグメント開始: SegmentId={ShortSegmentId(_currentSegmentId)}");
            }

            if (!_latencyStopwatch.IsRunning)
                _latencyStopwatch.Restart();

            // ⭐ OpenAI Realtime Translation API は transcript.done を送ってこない
            // ケースがある (2026-05-17 観測: delta のみで会話が進み done が来ない)。
            // done を待つ設計だと SegmentId が永久に固定され「字幕が無限成長する」UX バグ
            // になるため、 delta 受信時にも _accumulatedText 内の句点を検出して
            // 完結文ごとに emit + SegmentId 切り替えを行う。
            //
            // 走査範囲: appendStart - 1 から totalLen まで (直前文字のピリオド小数点保護のため -1)。
            // StringBuilder.indexer は O(1) なので ToString() 不要。
            int start = 0;
            int scanFrom = Math.Max(0, appendStart - 1);
            for (int i = scanFrom; i < totalLen; i++)
            {
                if (IsSentenceBoundaryAt(_accumulatedText, i, totalLen, isFinalContext: false))
                {
                    // StringBuilder から部分文字列を切り出す (完結文 1 件分のみなので小さい)
                    var sentence = _accumulatedText.ToString(start, i + 1 - start);
                    if (!string.IsNullOrWhiteSpace(sentence))
                    {
                        // 類似重複抑制: Translation API が重複音声セグメントを再翻訳した際の
                        // 近似テキスト (例: "実は" が有無だけ異なる文) を抑制する。
                        if (TryFinalizeSentenceLocked(sentence, out var sentenceSegmentId))
                        {
                            (completedSentences ??= new()).Add((sentenceSegmentId, sentence));
                        }
                        else
                        {
                            Logger.Info($"OnTranscriptDelta: 類似重複抑制 SegmentId={ShortSegmentId(sentenceSegmentId)} 内容='{TruncateForLog(sentence)}'");
                        }
                    }
                    start = i + 1;
                }
            }

            // v1.0.31 fix: 文境界が見つかった (start > 0) なら、 emit / 抑制問わず必ず
            // _accumulatedText から「処理済み区間」を削除する。
            //
            // 旧実装は `if (completedSentences is { Count: > 0 })` の中でだけ Remove していたため、
            // **類似重複抑制 only** で完結文が 1 件も emit されないケースで _accumulatedText に
            // 「抑制された文」が残り、 次回 delta で「抑制文 + 続きの partial」が新 SegmentId の
            // partial として漏れる UX バグになっていた (2026-05-26 23:53 実機観測、
            // 音量正規化 ON で server VAD が短い発話を複数イベントで返す頻度上昇により顕在化:
            // 「ベン・ウォルターズでさえ、...限度がある。」を 3 連続抑制してから「言い...」と続き、
            // 字幕として「同じ翻訳が複数 SegmentId で重複表示」される状態だった)。
            //
            // D-7 fallback 経路 (下の while ループ) は抑制の有無にかかわらず常に Remove しているため
            // 同型バグなし。 本ブロックを D-7 と同じ流儀に揃える。
            if (start > 0)
            {
                _accumulatedText.Remove(0, start);
                _lastEmitTime = DateTime.UtcNow;
                CancelPendingPartialEmitLocked();
                emitPartial = _accumulatedText.Length > 0;
            }
            else
            {
                // 文境界が一つも見つからなかった → 従来の throttled partial emit 経路
                var now = DateTime.UtcNow;
                if (now - _lastEmitTime >= DeltaThrottle)
                {
                    emitPartial = true;
                }
                else if (!_hasPendingDelta)
                {
                    _hasPendingDelta = true;
                    _throttleTimer.Change(DeltaThrottle, Timeout.InfiniteTimeSpan);
                }
            }

            // === D-7 fallback (v1.0.28 復活、 /rere #D-005 対策) ===
            // 句点を一切入れない server 出力 (ARC Raiders のセリフ等で 2026-05-24 実機観測) で
            // partial が永遠に伸び続けて「育ちすぎて途切れない」UX 破綻を防ぐ最終安全弁。
            // 完結文 emit の後に判定するため、 既に句点で切れている trailing 部分のみが対象。
            // _activeMaxPartialChars (設定 MaxPartialChars、 default 50) 文字に達したら強制分割。
            //
            // while ループ化の理由: 1 delta で巨大な (例: 100,000 文字) テキストが流れ込んだ場合、
            // 1 回切るだけだと残り 99,920 文字が partial として残り「育ちすぎる」問題が残存する。
            // ループで _accumulatedText.Length が maxChars 未満になるまで切り続ける。
            // 区切り不在を確認した後は、この delta 内で先頭を削るだけの残りを再走査しない。
            int maxChars = _activeMaxPartialChars;
            bool useMaxCharsFallback = false;
            while (maxChars > 0 && _accumulatedText.Length >= maxChars)
            {
                int splitIdx = useMaxCharsFallback
                    ? maxChars
                    : FindForcedSplitIndex(_accumulatedText, maxChars, out useMaxCharsFallback);
                if (splitIdx <= 0 || splitIdx > _accumulatedText.Length)
                {
                    // 防御: FindForcedSplitIndex は本来 1〜sb.Length を返すが、
                    // 万一 0 や範囲外を返したら無限ループを防ぐため break。
                    break;
                }

                var forcedSentence = _accumulatedText.ToString(0, splitIdx);
                if (string.IsNullOrWhiteSpace(forcedSentence))
                {
                    // 空白のみの fragment は emit せず捨てる。
                    // /rere 第2R #B1-R2-003 (v1.0.29 候補): _lastFinalizedTranscript.Append を必ず実行する。
                    // 旧実装は emit skip と同時に Append も skip していたが、 server transcript には空白も含まれて
                    // 累積されているため、 client 側で append しないと OnTranscriptCompleted の prefix 比較で
                    // StringBuilderIsPrefixOf が false → done 経路全 skip → 字幕完全停止リスク。
                    // emit はしないが累積整合性のため Append は必須。
                    _lastFinalizedTranscript.Append(forcedSentence);
                    _accumulatedText.Remove(0, splitIdx);
                    continue;
                }

                if (TryFinalizeSentenceLocked(forcedSentence, out var forcedSegmentId))
                {
                    (completedSentences ??= new()).Add((forcedSegmentId, forcedSentence));
                    Logger.Info($"D-7 fallback: 句点なし {forcedSentence.Length} 文字超過 (>= {maxChars}) のため強制分割。 SegmentId={ShortSegmentId(forcedSegmentId)} 末尾='{TruncateForLog(forcedSentence)}'");
                }
                else
                {
                    Logger.Info($"D-7 fallback (類似重複抑制): SegmentId={ShortSegmentId(forcedSegmentId)} 内容='{TruncateForLog(forcedSentence)}'");
                }
                _accumulatedText.Remove(0, splitIdx);
                _lastEmitTime = DateTime.UtcNow;
                CancelPendingPartialEmitLocked();
                emitPartial = _accumulatedText.Length > 0;
            }

            // 未確定文字が残っていれば「この delta を最後の音沙汰」としてアイドル確定を再武装する。
            // 続きの delta が来れば再び貼り直されるので、 生成が続く限り発火しない。
            ScheduleIdleFinalize();
            if (completedSentences is not null)
            {
                foreach (var (segmentId, sentence) in completedSentences)
                    _pendingSubtitleNotifications.Enqueue(new SubtitleItem
                    {
                        SegmentId = segmentId,
                        OriginalText = string.Empty,
                        TranslatedText = sentence,
                        IsFinal = true,
                    });
            }
        }

        // 完結文の診断ログをロック外で記録する。
        if (completedSentences is not null)
        {
            foreach (var (segmentId, sentence) in completedSentences)
            {
                var n = Interlocked.Increment(ref _completedEmitCount);
                Logger.Info($"完結文 emit (delta経路) #{n}: SegmentId={ShortSegmentId(segmentId)} 長さ={sentence.Length} 内容='{TruncateForLog(sentence)}'");
            }
        }

        if (emitPartial)
        {
            lock (_textLock)
            {
                if (CreatePartialSubtitle() is { } partial)
                    _pendingSubtitleNotifications.Enqueue(partial);
            }
        }
        PublishPendingSubtitles();
    }

    private void OnThrottleTimerElapsed(object? state)
    {
        lock (_textLock)
        {
            if (_acceptingSubtitles && _hasPendingDelta && CreatePartialSubtitle() is { } partial)
                _pendingSubtitleNotifications.Enqueue(partial);
        }
        PublishPendingSubtitles();
    }

    private SubtitleNotificationScope? GetCurrentSubtitleNotificationScope()
    {
        for (var scope = s_subtitleNotificationScope; scope is not null; scope = scope.Previous)
        {
            if (ReferenceEquals(scope.Owner, this) && scope.IsActive) return scope;
        }
        return null;
    }

    private void CompleteSubtitleNotificationsIfIdle()
    {
        // 呼び出し元が _textLock を保持する。例外で配信が中断した場合も待機者を起こし、
        // 残ったキューを次の producer / 停止処理が引き継げるようにする。
        if (_subtitlePublisher is not null || _activeSubtitleCallbacks != 0) return;
        _subtitleNotificationsIdle?.TrySetResult();
        _subtitleNotificationsIdle = null;
    }

    private void PublishPendingSubtitles(SubtitleNotificationScope? reentrantScope = null)
    {
        object publisher = new();
        lock (_textLock)
        {
            if ((_subtitlePublisher is not null || _activeSubtitleCallbacks != 0)
                && reentrantScope?.IsActive != true) return;
            _subtitlePublisher = publisher;
            _subtitleNotificationsIdle ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        bool succeeded = false;
        try
        {
            while (true)
            {
                SubtitleNotification notification;
                EventHandler<SubtitleItem> handler;
                lock (_textLock)
                {
                    // 同期 callback からの停止が配信を引き継いだ場合、古い drainer は再開しない。
                    if (!ReferenceEquals(_subtitlePublisher, publisher))
                    {
                        succeeded = true;
                        return;
                    }
                    if (_currentSubtitleNotification is null
                        || _currentSubtitleNotification.NextHandlerIndex == _currentSubtitleNotification.Handlers.Length)
                    {
                        _currentSubtitleNotification = null;
                        if (_pendingSubtitleNotifications.Count == 0)
                        {
                            succeeded = true;
                            return;
                        }
                        // 一括 Invoke と同じ購読者 snapshot を保持する。再入時もこの通知の残りを先に渡す。
                        _currentSubtitleNotification = new(_pendingSubtitleNotifications.Dequeue(),
                            SubtitleGenerated?.GetInvocationList() ?? []);
                    }
                    notification = _currentSubtitleNotification;
                    if (notification.Handlers.Length == 0) continue;
                    handler = (EventHandler<SubtitleItem>)notification.Handlers[notification.NextHandlerIndex++];
                    _activeSubtitleCallbacks++;
                }
                var previous = s_subtitleNotificationScope;
                var scope = new SubtitleNotificationScope(this, previous);
                s_subtitleNotificationScope = scope;
                try
                {
                    handler(this, notification.Subtitle);
                }
                catch
                {
                    // multicast と同じく、例外が出た通知の残りの購読者は呼ばず、呼出元へ伝播する。
                    lock (_textLock)
                    {
                        if (ReferenceEquals(_currentSubtitleNotification, notification))
                            _currentSubtitleNotification = null;
                    }
                    throw;
                }
                finally
                {
                    scope.Complete();
                    s_subtitleNotificationScope = previous;
                    lock (_textLock)
                    {
                        _activeSubtitleCallbacks--;
                        CompleteSubtitleNotificationsIfIdle();
                    }
                }
            }
        }
        finally
        {
            bool resume;
            lock (_textLock)
            {
                if (ReferenceEquals(_subtitlePublisher, publisher)) _subtitlePublisher = null;
                CompleteSubtitleNotificationsIfIdle();
                resume = succeeded && _subtitlePublisher is null && _activeSubtitleCallbacks == 0
                    && HasPendingSubtitleNotifications();
            }
            if (resume) PublishPendingSubtitles();
        }
    }

    private async Task WaitForSubtitleNotificationsAsync(SubtitleNotificationScope? notificationScope)
    {
        List<Exception>? errors = null;
        while (true)
        {
            try { PublishPendingSubtitles(notificationScope); }
            catch (Exception ex) { (errors ??= []).Add(ex); }

            Task? pending;
            lock (_textLock)
            {
                if (!HasPendingSubtitleNotifications()
                    && ((_subtitlePublisher is null && _activeSubtitleCallbacks == 0)
                        || notificationScope?.IsActive == true)) break;
                pending = notificationScope?.IsActive == true ? null : _subtitleNotificationsIdle?.Task;
            }
            if (pending is not null) await pending.ConfigureAwait(false);
        }
        if (errors is not null) throw new AggregateException("字幕通知中に例外が発生しました。", errors);
    }

    private bool HasPendingSubtitleNotifications()
        => _pendingSubtitleNotifications.Count != 0
            || (_currentSubtitleNotification is { } notification
                && notification.NextHandlerIndex < notification.Handlers.Length);

    /// <summary>
    /// アイドル確定閾値が <see cref="AudioCaptureSettings"/> の無音 padding より必ず長くなるよう積む余裕 (ms)。
    /// </summary>
    internal const int IdleFinalizeSafetyMarginMs = 1000;

    /// <summary>
    /// アイドル確定の実効閾値を解決する。 設定値が無音 padding より短くても、
    /// <c>SilencePaddingMs + <see cref="IdleFinalizeSafetyMarginMs"/></c> まで引き上げる。
    /// </summary>
    /// <remarks>
    /// ⭐ 不変条件「アイドル確定は無音 padding の外側で起きる」を守るためのクランプ。
    /// OpenAI Realtime は発音後に無音を付けないと後続音声に押し出されるまで出力が止まる
    /// (ロケット鉛筆方式)。 <c>SilencePaddingMs</c> はその押し出しを client から起こす無音 PCM の
    /// 送信時間なので、 padding 中は「これから出てくる残りがある時間帯」。 そこで確定すると残りが
    /// 別 SegmentId に飛び、 v1.0.26 で観測された「戦略 A: 分断」を再発させる。
    /// padding を使い切ってなお delta が来ないときだけ「本当の発話境界」と見なす。
    /// </remarks>
    /// <param name="configured">設定値 (0 以下は「明示的に無効」としてそのまま尊重する)。</param>
    /// <param name="silencePaddingMs">同セッションの無音 padding 送信時間 (0 以下ならクランプ不要)。</param>
    internal static int ResolveIdleFinalizeMs(int configured, int silencePaddingMs)
    {
        // 0 以下 = ユーザーが明示的に無効化した意思表示。 クランプで復活させない。
        if (configured <= 0) return 0;
        if (silencePaddingMs <= 0) return configured;
        return Math.Max(configured, silencePaddingMs + IdleFinalizeSafetyMarginMs);
    }

    /// <summary>
    /// delta アイドル確定タイマーを現在の <see cref="_accumulatedText"/> の状態に合わせて貼り直す。
    /// 未確定文字が残っていればワンショットで再武装、 空 (= 確定済み) なら解除する。
    /// <para>⚠️ <see cref="_textLock"/> を保持した状態で呼ぶこと。</para>
    /// </summary>
    private void ScheduleIdleFinalize()
    {
        int idleMs = _activeDeltaIdleFinalizeMs;
        if (idleMs > 0 && _accumulatedText.Length > 0)
            _idleFinalizeTimer.Change(idleMs, Timeout.Infinite);
        else
            _idleFinalizeTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// 文を確定として扱う共通処理。 類似重複抑制の判定、 emit 対象なら直近履歴への記録、
    /// 抑制・emit どちらでも SegmentId の回転と確定累積 (<see cref="_lastFinalizedTranscript"/>) への追記を行う。
    /// 抑制時も累積へ追記するのは、 サーバー transcript が抑制文も含めて累積され、
    /// 後続 done の prefix 比較が崩れないようにするため。
    /// 通知の組み立て・ログ文言・累積テキストの削除は呼び出し側の責務。
    /// <para>⚠️ <see cref="_textLock"/> を保持した状態で呼ぶこと。</para>
    /// </summary>
    /// <param name="sentence">確定する文 (空白のみでないこと)。</param>
    /// <param name="segmentId">この文に割り当てる SegmentId (回転前の値)。</param>
    /// <returns>emit すべきなら true、 類似重複として抑制するなら false。</returns>
    private bool TryFinalizeSentenceLocked(string sentence, out string segmentId)
    {
        Debug.Assert(_textLock.IsHeldByCurrentThread);
        segmentId = _currentSegmentId;
        bool shouldEmit = !IsSimilarToRecentEmission(sentence, out var bigrams);
        if (shouldEmit) RecordEmission(sentence, bigrams);
        _currentSegmentId = Guid.NewGuid().ToString();
        _lastFinalizedTranscript.Append(sentence);
        return shouldEmit;
    }

    /// <summary>
    /// 保留中の partial 再 emit (スロットルタイマー) を取り消す。
    /// <para>⚠️ <see cref="_textLock"/> を保持した状態で呼ぶこと。</para>
    /// </summary>
    private void CancelPendingPartialEmitLocked()
    {
        Debug.Assert(_textLock.IsHeldByCurrentThread);
        _hasPendingDelta = false;
        _throttleTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// 未確定テキストを破棄し、 partial の再 emit 状態 (最終 emit 時刻・保留 delta・スロットル) を初期化する。
    /// アイドル確定タイマー・SegmentId・確定累積には触れない (必要な呼び出し側が別途行う)。
    /// <para>⚠️ <see cref="_textLock"/> を保持した状態で呼ぶこと。</para>
    /// </summary>
    private void ResetUnconfirmedTextLocked()
    {
        Debug.Assert(_textLock.IsHeldByCurrentThread);
        _accumulatedText.Clear();
        _lastEmitTime = DateTime.MinValue;
        CancelPendingPartialEmitLocked();
    }

    /// <summary>
    /// 字幕状態を新セッション相当へ戻す (開始時と Connected 遷移時)。 確定累積・直近履歴・未確定テキストを破棄し、
    /// SegmentId を新規にしてアイドル確定タイマーを貼り直す (未確定が空なので解除される)。
    /// <c>_acceptingSubtitles</c> は触らない。
    /// <para>⚠️ <see cref="_textLock"/> を保持した状態で呼ぶこと。</para>
    /// </summary>
    private void ResetSubtitleStateLocked()
    {
        Debug.Assert(_textLock.IsHeldByCurrentThread);
        _lastFinalizedTranscript.Clear();
        _recentEmittedSentences.Clear();
        _currentSegmentId = Guid.NewGuid().ToString();
        ResetUnconfirmedTextLocked();
        ScheduleIdleFinalize();
    }

    /// <summary>
    /// delta が途絶えたまま閾値時間を超えたときの確定処理。 発話と発話の切れ目で SegmentId を進め、
    /// 「句点なし・文字数閾値未満・done なし」で複数発話が 1 字幕に連結するのを防ぐ。
    /// </summary>
    private void OnIdleFinalizeTimerElapsed(object? state)
    {
        // Dispose 後の遅延発火だけを弾く (Dispose 済みタイマーへの Change を避ける)。
        // _isRunning では見ない: 停止直後に in-flight で発火した場合も未確定文は確定させたいし、
        // StopCoreAsync の FinalizePendingPartial("停止") と競合しても後発は空振り early return になる。
        if (Volatile.Read(ref _disposed) != 0) return;

        // FinalizePendingPartial は内部で _textLock を取り、 emit は lock 外で行う。
        // 未確定文字が無ければ早期 return するので空振り発火も安全。
        FinalizePendingPartial($"delta 途絶 {_activeDeltaIdleFinalizeMs}ms");
    }

    // 呼び出し元は _textLock 内でスナップショットを作り、通知はロック外で行う。
    private SubtitleItem? CreatePartialSubtitle()
    {
        if (!_acceptingSubtitles) return null;
        _lastEmitTime = DateTime.UtcNow;
        _hasPendingDelta = false;

        var segmentId = _currentSegmentId;

        // /rere 第2R #C1-R2-002 (v1.0.29 候補): 同長 & 同 SegmentId の partial 再 emit を skip する。
        // 30ms throttle + OnThrottleTimerElapsed の組み合わせで「内容が変わってないのに再 emit」が発火する
        // ケース (D-7 fallback で partial 経路増加した v1.0.28 以降特に顕著) で、 ToString() の O(L) コピー +
        // SubtitleGenerated 発火 + 下流 UI binding equality 比較 (フル走査) を全部 skip して GC pressure を削減。
        // 比較は StringBuilder の Length で先に行い、 skip する場合は ToString() を呼ばない。
        // 60 分セッション 60k emit のうち重複分を概ね 1/3 削減見込み。
        var partialLength = _accumulatedText.Length;
        if (partialLength == _lastEmittedPartialLength && segmentId == _lastEmittedPartialSegmentId)
        {
            return null;
        }
        var partialText = _accumulatedText.ToString();
        _lastEmittedPartialLength = partialLength;
        _lastEmittedPartialSegmentId = segmentId;

        var subtitle = new SubtitleItem
        {
            SegmentId = segmentId,
            OriginalText = partialText,
            TranslatedText = "",
            IsFinal = false
        };

        // v1.0.25 デバッグ用ログ密度: 「累積長が伸びた時のみ Info」+「ShouldLogAtCount に該当する節目」も合わせて出力。
        // partial 連結方式の挙動 (「そ → そし → そして → ...」の成長過程) を画面 ↔ ログで突き合わせ可能にする。
        // 同内容の再 emit (throttle で再発火など) はログから除外して爆発を防止。
        var count = Interlocked.Increment(ref _partialEmitCount);
        bool grew = partialText.Length != _lastLoggedPartialLength;
        if (grew || ShouldLogAtCount(count))
        {
            Logger.Info($"partial emit #{count}: SegmentId={ShortSegmentId(segmentId)} 累積長={partialText.Length} 内容='{TruncateForLog(partialText)}'");
            _lastLoggedPartialLength = partialText.Length;
        }
        return subtitle;
    }

    /// <summary>
    /// 未確定の trailing (_accumulatedText) を確定字幕 (IsFinal=true) として emit + ログ記録し、 状態を進める。
    /// 停止 (StopAsync / StopCoreAsync)、 delta 途絶によるアイドル確定、 再接続 (Connected 遷移) 前の確定から呼ばれる。
    /// 空 / 空白のみのときは何もしない。 SegmentId は partial 表示時と同一にして overlay 側の partial を確定表示に置換させる。
    /// </summary>
    private void FinalizePendingPartial(string reason, bool stopAcceptingSubtitles = false)
    {
        string sentence;
        string segmentId;
        bool shouldEmit;
        lock (_textLock)
        {
            if (!_acceptingSubtitles) return;
            if (stopAcceptingSubtitles) _acceptingSubtitles = false;
            sentence = _accumulatedText.ToString();
            if (string.IsNullOrWhiteSpace(sentence)) return;

            // 類似重複抑制 + 確定累積への反映 + SegmentId 回転 (後続 done の prefix 一致を維持するため、
            // delta 経路の確定と同じ扱い)。 segmentId は回転前の partial 表示時の ID。
            shouldEmit = TryFinalizeSentenceLocked(sentence, out segmentId);
            _accumulatedText.Clear();
            CancelPendingPartialEmitLocked();
            // 確定済み (= _accumulatedText 空) なのでアイドル確定タイマーを解除する。
            ScheduleIdleFinalize();
            if (shouldEmit)
                _pendingSubtitleNotifications.Enqueue(new SubtitleItem
                {
                    SegmentId = segmentId,
                    OriginalText = string.Empty,
                    TranslatedText = sentence,
                    IsFinal = true,
                });
        }

        if (!shouldEmit)
        {
            Logger.Info($"未確定文の類似重複抑制 ({reason}): SegmentId={ShortSegmentId(segmentId)} 長さ={sentence.Length} 内容='{TruncateForLog(sentence)}'");
            return;
        }

        Logger.Info($"未確定文を確定 emit ({reason}): SegmentId={ShortSegmentId(segmentId)} 長さ={sentence.Length} 内容='{TruncateForLog(sentence)}'");

        PublishPendingSubtitles();
    }

    private void OnTranscriptCompleted(string transcript)
    {
        // 確定字幕として出すべき「新規ぶん」と、 各文の SegmentId を計算して
        // ロックの外で emit するため、 lock 内ではプランだけ作って終わる。
        List<(string segmentId, string text, bool isSentenceEnd)> emissions;
        double latencyMs;
        int newPortionLength;

        lock (_textLock)
        {
            if (!_acceptingSubtitles) return;
            latencyMs = _latencyStopwatch.Elapsed.TotalMilliseconds;

            // API から transcript が空で done が来た場合 (response.done fallback 経路など) は
            // 直前まで delta で蓄積してきた _accumulatedText を確定字幕として使う。
            // transcript が空でなければ「セッション累積の全文」が来ている前提で扱う。
            // transcript が空 = response.done fallback が発話/応答の確定を通知する hard finalize 境界。
            // 句読点なしの trailing も確定させる必要があるかの判定に使う (下記 trailing 処理参照)。
            bool hardFinalize = string.IsNullOrEmpty(transcript);

            string newPortion;
            if (hardFinalize)
            {
                // 空 done は今回の delta だけを確定する。既確定全文のコピー・prefix 再比較は不要。
                newPortion = _accumulatedText.ToString();
            }
            else
            {
                // ⚠️ rere レビュー P0 #1 修正: prefix 不一致時の「transcript 全体を newPortion 扱い」
                // を廃止し、 skip + Warn ログに倒す。
                //
                // 旧設計では `transcript.StartsWith(_lastFinalizedTranscript) ? slice : transcript` で
                // 不一致時に transcript 全体を newPortion として再 emit していたが、 これは
                // 「_lastFinalizedTranscript と transcript に重複する部分」を含めて再 emit し、
                // 新 SegmentId で overlay に追加されるため重複字幕を作る経路があった。
                // 「重複表示よりも欠落のほうがマシ」方針で skip に倒す。
                // 再接続経由の不一致は OnConnectionStateChanged のリセットで吸収するので、
                // ここに来るのは「API 側で transcript 正規化が入った」「順序入れ替わり」等の
                // 稀ケースのみで実質ゼロ件のはず。
                if (!StringBuilderIsPrefixOf(_lastFinalizedTranscript, transcript))
                {
                    Logger.Warn($"OnTranscriptCompleted: prefix 不整合検出 — done 経路スキップ (finalized 長={_lastFinalizedTranscript.Length} transcript 長={transcript.Length} finalized 末尾='{TruncateForLog(TailOf(_lastFinalizedTranscript, 20), 20)}' transcript 先頭='{TruncateForLog(transcript, 30)}')");
                    ResetUnconfirmedTextLocked();
                    _latencyStopwatch.Reset();
                    return;
                }


                newPortion = transcript[_lastFinalizedTranscript.Length..];
            }
            newPortionLength = newPortion.Length;

            if (string.IsNullOrEmpty(newPortion))
            {
                // 累積 done が来たが新規ぶんが無い (同 transcript を 2 回受信した等)
                // → emit すべきものがない。 状態だけリセットして抜ける。
                ResetUnconfirmedTextLocked();
                _latencyStopwatch.Reset();
                Logger.Debug("OnTranscriptCompleted: 新規ぶんなし。emit スキップ");
                return;
            }

            // newPortion を句点で分割して、 完結した文ごとに emit する。
            emissions = new List<(string, string, bool)>();
            string pendingTrailing = string.Empty;
            int start = 0;
            for (int i = 0; i < newPortion.Length; i++)
            {
                // done は確定文脈なので isFinalContext=true: 末尾ピリオド + 直前数字でも遠慮なく区切る
                // (次に来る delta はないため保留する意味がない)。 ただし「6.3インチ」のような
                // 中間の数字小数点は引き続き保護される。
                if (IsSentenceBoundaryAt(newPortion, i, isFinalContext: true))
                {
                    // start..i が 1 文 (句点含む) として完結
                    var sentence = newPortion[start..(i + 1)];
                    if (!string.IsNullOrWhiteSpace(sentence))
                    {
                        // 確定累積を完結文ぶんだけ進める (trailing は次回更新時に再登場させる)
                        if (TryFinalizeSentenceLocked(sentence, out var sentenceSegmentId))
                        {
                            emissions.Add((sentenceSegmentId, sentence, true));
                        }
                        else
                        {
                            Logger.Info($"OnTranscriptCompleted: 類似重複抑制 内容='{TruncateForLog(sentence)}'");
                        }
                    }
                    start = i + 1;
                }
            }
            // 残りの未完結部分 (trailing) の扱い。
            if (start < newPortion.Length)
            {
                var trailing = newPortion[start..];
                if (!string.IsNullOrWhiteSpace(trailing))
                {
                    if (hardFinalize)
                    {
                        // hard finalize (空 done) の trailing は句読点が無くても「確定済みセグメント」。
                        // 確定文として emit し SegmentId を回転 + finalized 累積へ追加する。 これをしないと、
                        // 連続する短い確定セグメント ("Yes"→"No" 等) が同一 SegmentId を再利用し、
                        // OverlayViewModel.AddOrUpdateSubtitle が前の字幕を上書きしてしまう (Codex 指摘)。
                        if (TryFinalizeSentenceLocked(trailing, out var trailingSegmentId))
                        {
                            emissions.Add((trailingSegmentId, trailing, true));
                        }
                        else
                        {
                            Logger.Info($"OnTranscriptCompleted: trailing 類似重複抑制 内容='{TruncateForLog(trailing)}'");
                        }
                    }
                    else
                    {
                        // 累積 done (OpenAI 等、 transcript 非空) の trailing は本当に未完結なので partial のまま。
                        // 次回の累積 done で続きが届くため SegmentId は据え置き。
                        emissions.Add((_currentSegmentId, trailing, false));
                        pendingTrailing = trailing;
                    }
                }
            }

            // 累積全文から取り直した未完末尾を保持し、次の delta / idle / 停止で確定できるようにする。
            ResetUnconfirmedTextLocked();
            _accumulatedText.Append(pendingTrailing);
            ScheduleIdleFinalize();
            _latencyStopwatch.Reset();
            foreach (var (segmentId, text, isSentenceEnd) in emissions)
                _pendingSubtitleNotifications.Enqueue(new SubtitleItem
                {
                    SegmentId = segmentId,
                    OriginalText = isSentenceEnd ? string.Empty : text,
                    TranslatedText = isSentenceEnd ? text : string.Empty,
                    IsFinal = isSentenceEnd,
                });
        }

        // 概況ログ: done 経路で何が起きたかをまとめて 1 行で出す。
        int completedCount = emissions.Count(e => e.isSentenceEnd);
        int trailingCount = emissions.Count(e => !e.isSentenceEnd);
        Logger.Info($"OnTranscriptCompleted: newPortion長={newPortionLength} 完結文={completedCount}件 trailing={trailingCount}件 latency={latencyMs:F0}ms");

        // 完結文の診断ログをロック外で記録する。
        foreach (var (segmentId, text, isSentenceEnd) in emissions)
        {
            if (isSentenceEnd)
            {
                var n = Interlocked.Increment(ref _completedEmitCount);
                Logger.Info($"完結文 emit (done経路) #{n}: SegmentId={ShortSegmentId(segmentId)} 長さ={text.Length} 内容='{TruncateForLog(text)}'");
            }
        }
        PublishPendingSubtitles();

        // 累積フィールド (Tokens/Cost/SessionDuration/SkippedSecondsByVad) を 0 上書きしないよう BuildCurrentStats で埋める。
        var doneStats = BuildCurrentStats($"翻訳完了 ({latencyMs:F0}ms)");
        doneStats.ProcessingLatency = latencyMs;
        doneStats.TranslationLatency = latencyMs;
        StatsUpdated?.Invoke(this, doneStats);
    }

    private void OnClientError(Exception ex)
    {
        Logger.Error(_activeProvider == TranslationProvider.Gemini ? "Gemini Live クライアントエラー" : "OpenAI Realtime クライアントエラー", ex);
        ErrorOccurred?.Invoke(this, ex);

        // 2026-05-17 ゆろさんログ起点の修正:
        // OpenAI API の致命的エラー (Quota / InvalidApiKey / Forbidden) は再接続しても回復しないため、
        // パイプラインを止めて音声キャプチャも即停止する。 OS から音声を取りっぱなしになる経路や、
        // 無駄な Channel 蓄積を避ける。 UI 側は ErrorOccurred イベント経由で警告バナーを出す。
        if (ex is OpenAIApiException { IsFatal: true } apiEx)
        {
            try
            {
                Logger.Info($"OnClientError: 致命的 API エラー ({apiEx.Kind}) を検知、 AudioCapture を即停止");
                _audioCaptureService.StopCapture();
            }
            catch (Exception stopEx)
            {
                Logger.Warn($"OnClientError: AudioCapture 停止に失敗 — {stopEx.Message}");
            }

            // UI のステータス文字列も警告に切替え (StatsUpdated 経由)。
            // 累積統計は BuildCurrentStats で必ず埋める (Fatal エラー時も「これまで何 token 使ったか」を維持)。
            StatsUpdated?.Invoke(this, BuildCurrentStats(apiEx.FriendlyMessage));
        }
    }

    /// <summary>
    /// デバッグ録音 (WAV 保存) の「あるべき状態」を現在の設定 + 走行状態 (<c>_isRunning &amp;&amp;
    /// DebugRecordSentAudio</c>) から再計算し、 録音セッションを開始/停止する。 StartCoreAsync /
    /// StopCoreAsync / 設定変更 (<c>IOptionsMonitor.OnChange</c>) の 3 経路から呼ばれ、
    /// <see cref="_debugRecordingLock"/> で直列化する。 これで「翻訳開始後に WAV 保存を ON/OFF しても即反映」される。
    /// 二重 StartSession / WriteFailed 二重購読は <see cref="_debugRecordingActive"/> と -= → += で防ぐ。
    /// ErrorOccurred はハンドラ再入によるデッドロックを避けるためロック解放後に発火する。
    /// </summary>
    private void SyncDebugRecording()
    {
        if (_debugAudioRecorder is null) return;

        Exception? startError = null;
        lock (_debugRecordingLock)
        {
            bool want = _isRunning && _settingsMonitor.CurrentValue.AudioCapture.DebugRecordSentAudio;
            if (want && !_debugRecordingActive)
            {
                // 書き込み失敗 (ディスク full / 権限不足 / AV ブロック) を UI バナーに伝播するため購読。
                // 二重購読を避けるため一旦 -= してから += する (-= は未購読でも無害)。
                _debugAudioRecorder.WriteFailed -= OnDebugRecorderWriteFailed;
                _debugAudioRecorder.WriteFailed += OnDebugRecorderWriteFailed;
                try
                {
                    // StartSession は silent-fail 設計だが、 将来別実装が例外を投げても翻訳本体を止めないようガード。
                    // WAV ヘッダはセッション開始時に確定した送信レート (OpenAI 24kHz / Gemini 16kHz) に合わせる。
                    _debugAudioRecorder.StartSession(
                        Guid.NewGuid().ToString("N")[..8],
                        _activeSendSampleRate);
                    _debugRecordingActive = true;
                }
                catch (Exception ex)
                {
                    _debugAudioRecorder.WriteFailed -= OnDebugRecorderWriteFailed;
                    Logger.Warn("DebugAudioRecorder 開始中の例外 (翻訳は継続)", ex);
                    startError = ex;
                }
            }
            else if (!want && _debugRecordingActive)
            {
                // WAV ヘッダのサイズフィールドを実値に書き直してから FileStream を Dispose。 購読も解除して leak 防止。
                _debugAudioRecorder.WriteFailed -= OnDebugRecorderWriteFailed;
                try { _debugAudioRecorder.StopSession(); }
                catch (Exception ex) { Logger.Warn("DebugAudioRecorder 停止中の例外", ex); }
                _debugRecordingActive = false;
            }
        }

        if (startError is not null) ErrorOccurred?.Invoke(this, startError);
    }

    /// <summary>
    /// ゲイン適用後のピーク振幅を算出し、 ~50ms スロットルで <see cref="AudioLevelUpdated"/> を発火する。
    /// スロットル窓内はピークホールド (窓内最大) して瞬間ピークの取りこぼしを防ぐ。 UI の入力レベルメーター用。
    /// </summary>
    private void ReportAudioLevel(ReadOnlySpan<float> samples)
    {
        float peak = _levelPeakAccum;
        for (int i = 0; i < samples.Length; i++)
        {
            float a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        _levelPeakAccum = peak;

        var now = DateTime.UtcNow;
        if (now - _lastLevelEmitUtc < LevelEmitInterval) return;
        _lastLevelEmitUtc = now;
        float db = DspMath.AmplitudeToDb(_levelPeakAccum);
        _levelPeakAccum = 0f; // スロットル窓をリセット
        AudioLevelUpdated?.Invoke(this, new AudioLevelEventArgs { PeakDb = db });
    }

    /// <summary>
    /// DebugAudioRecorder の WriteFailed イベント (ディスク full / 権限不足 / AV ブロック等で書き込み失敗) を
    /// ErrorOccurred 経由で UI バナーに伝播する (rere F-005 対応)。
    /// </summary>
    private void OnDebugRecorderWriteFailed(Exception ex)
    {
        Logger.Warn($"DebugAudioRecorder 書き込み失敗 → UI 通知: {ex.Message}");
        ErrorOccurred?.Invoke(this, new InvalidOperationException(
            $"デバッグ録音の書き込みに失敗しました ({ex.GetType().Name}: {ex.Message})。 ディスク容量・書き込み権限・アンチウイルスのブロックを確認してください。 録音は自動停止しました。",
            ex));
    }

    private void OnConnectionStateChanged(ConnectionState state)
    {
        var previousState = _lastConnectionState;
        _lastConnectionState = state;

        // /rere 第2R #D-R2-012 (v1.0.29 候補、 シナリオ X1 対策): Reconnecting 遷移時に _silenceStartUtc をリセットする。
        // 背景: VAD Silence 中の無音 PCM (SilencePaddingMs 内) は OpenAIRealtimeClient.SendAudio の
        // `State != Connected` 経路で silently drop されるため、 wall-clock ベースの padding 経過判定が偽陽性になる。
        // 例: Wi-Fi 3 秒切断 → 再接続復帰 → 直後の Silence 判定で `silenceMs > paddingMs` → 無音 PCM 送信即停止
        //     → #D-001 戦略 (server gap 対策) が無効化される。
        // 修正: Reconnecting 遷移時に _silenceStartUtc をリセットして、 復帰後の次の Silence 突入で padding をやり直し。
        if (state == ConnectionState.Reconnecting && previousState != ConnectionState.Reconnecting)
        {
            _silenceStartUtc = DateTime.MinValue;
            Logger.Info($"OnConnectionStateChanged: Reconnecting 遷移 ({previousState} → Reconnecting) — _silenceStartUtc リセット (#D-R2-012 padding 偽陽性予防)");
        }

        // /rere #D-002 (v1.0.28 拡張): Connected 遷移時に字幕状態をリセットする。
        //
        // 旧 v1.0.27 実装は `Reconnecting → Connected` 経路でのみリセットしていたが、
        // NW スタック種別 (Wi-Fi/有線/VPN) によっては `Disconnected → Connected` /
        // `Failed → Connected` / `Connecting → Connected` のように Reconnecting を経由しない
        // 直接遷移パターンが存在する。 これらの経路ではリセットされず、 旧セッションの
        // `_lastFinalizedTranscript` が残ったままで新セッションの累積 0 始まりと
        // prefix mismatch → OnTranscriptCompleted で skip 連発 → **字幕完全停止 + 再起動以外復旧不能**
        // という最悪シナリオを起こしうる。
        //
        // 修正: `state == Connected` で `previousState != Connected` なら **常時 Clear**。
        // 接続瞬間は必ずリセットして「server transcript の累積 0 始まり」と整合させる。
        // 初回接続 (Disconnected → Connecting → Connected) でも走るが、 _lastFinalizedTranscript は
        // 既に空のため Clear() は no-op で問題なし。
        if (state == ConnectionState.Connected && previousState != ConnectionState.Connected)
        {
            // /rere 第2R #B1-R2-006 (v1.0.29 候補): Clear 前に partial 表示中の文を確定 emit して UX 損失を防ぐ。
            // 55 分プロアクティブ再接続 (_sessionRefreshTimer) 中の発話中央で「partial 字幕が消える」UX 違和感を回避。
            // FinalizePendingPartial は内部で _textLock を取って lock 外 emit するので、 ここから lock 外呼び出しで安全。
            // 確定 emit 後の _lastFinalizedTranscript.Append は直後の Clear() で消えるが副作用なし。
            // 「空 partial」(IsNullOrWhiteSpace) のときは早期 return するので通常時は no-op。
            FinalizePendingPartial("再接続前確定");

            lock (_textLock)
            {
                Logger.Info($"OnConnectionStateChanged: Connected 遷移 ({previousState} → Connected) — 字幕状態をリセット (旧 finalized 長={_lastFinalizedTranscript.Length})");
                ResetSubtitleStateLocked();
            }
        }

        var statusText = state switch
        {
            ConnectionState.Connecting => "接続中...",
            ConnectionState.Connected => "API接続完了",
            ConnectionState.Reconnecting => "再接続中...",
            ConnectionState.Failed => "接続失敗 — APIキーとネットワークを確認してください",
            ConnectionState.Disconnected => "切断",
            _ => ""
        };

        // 接続状態変化時も累積統計を維持 (再接続中も「これまで何 token 使ったか」を消さない)。
        StatsUpdated?.Invoke(this, BuildCurrentStats(statusText));
    }

    public ValueTask DisposeAsync()
    {
        // rere B1-006: Interlocked で並行 Dispose を排他制御。
        bool fromNotification = GetCurrentSubtitleNotificationScope() is not null;
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0)
        {
            _ = CompleteDisposalAsync();
            if (fromNotification) _ = ObserveDeferredDisposeAsync(_disposeCompletion.Task);
        }
        // callback 内だけは自身の終了を待てないため、停止と破棄の全体を後続へ引き継ぐ。
        // callback 外では二重呼び出しも同じ完了を待ち、通知終了と物理的な破棄を保証する。
        return fromNotification ? ValueTask.CompletedTask : new ValueTask(_disposeCompletion.Task);
    }

    private async Task CompleteDisposalAsync()
    {
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            _disposeCompletion.TrySetResult();
        }
        catch (Exception ex)
        {
            _disposeCompletion.TrySetException(ex);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            // rere B1-011: Core layer の await は ConfigureAwait(false) で統一。
            // 進行中の通常 Stop が semaphore を解放してから停止を引き継ぐ。
            // 公開 Stop の callback 再入用の即帰還経路は使わず、破棄が先行するのを防ぐ。
            await StopWithLockAsync(CancellationToken.None, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error("TranslationPipelineService.DisposeAsync: 停止エラー", ex);
        }

        _throttleTimer.Dispose();
        _idleFinalizeTimer.Dispose();
        _openAiSubscription.Dispose();
        _geminiSubscription?.Dispose();
        _audioCaptureService.AudioDataAvailable -= OnAudioDataAvailable;
        _settingsChangeSubscription?.Dispose();
        _startStopLock.Dispose();
    }

    public void Dispose()
    {
        // rere B1-006: Interlocked で並行 Dispose を排他制御。
        bool fromNotification = GetCurrentSubtitleNotificationScope() is not null;
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0)
        {
            // 同期版も停止と破棄を一組で委譲する。callback 自身だけは後続処理を待たずに戻す。
            _ = Task.Run(CompleteDisposalAsync);
            if (fromNotification) _ = ObserveDeferredDisposeAsync(_disposeCompletion.Task);
        }
        if (fromNotification) return;
        try { _disposeCompletion.Task.GetAwaiter().GetResult(); }
        catch { /* DisposeAsync を推奨 */ }
    }

    private static async Task ObserveDeferredDisposeAsync(Task disposeTask)
    {
        try { await disposeTask.ConfigureAwait(false); }
        catch (Exception ex) { Logger.Error("字幕通知から引き継いだ破棄処理で例外", ex); }
    }

    // TruncateForLog / ShouldLogAtCount は Core/Services/LogFormatting.cs に集約 (rere D1 修正)。
    // 呼び出し名はそのまま維持し、 中身を委譲する形で 1 箇所管理に統一。
    private static string TruncateForLog(string? text, int maxLength = LogFormatting.DefaultTruncateLength)
        => LogFormatting.TruncateForLog(text, maxLength);

    private static bool ShouldLogAtCount(long count)
        => LogFormatting.ShouldLogAtCount(count);

    // SegmentId 専用の短縮ヘルパー (GUID 先頭 8 文字)。 LogFormatting に置く程の汎用性なし。
    private static string ShortSegmentId(string? segmentId, int prefixLength = 8)
    {
        if (string.IsNullOrEmpty(segmentId)) return string.Empty;
        return segmentId.Length <= prefixLength ? segmentId : segmentId[..prefixLength];
    }

    // StringBuilder が string の prefix と一致するかを ToString() 経由せず char ごとに比較する。
    // rere C1-P0-001 / A2-001: _lastFinalizedTranscript の StartsWith 比較を ToString() 抜きで実現。
    // O(min(sb.Length, text.Length)) で、 不一致が早期発見できれば更に短縮される。
    private static bool StringBuilderIsPrefixOf(StringBuilder sb, string text)
    {
        if (sb.Length > text.Length) return false;
        for (int i = 0; i < sb.Length; i++)
        {
            if (sb[i] != text[i]) return false;
        }
        return true;
    }

    // StringBuilder の末尾 maxLength 文字を string として取り出す (ログ用)。
    // sb.Length <= maxLength なら全部、 それ以上なら末尾 maxLength のみ。
    private static string TailOf(StringBuilder sb, int maxLength)
    {
        if (sb.Length == 0) return string.Empty;
        if (sb.Length <= maxLength) return sb.ToString();
        return sb.ToString(sb.Length - maxLength, maxLength);
    }

    /// <summary>
    /// 指定位置の文字が「文の区切り (= 句点)」か判定する。
    /// ピリオド '.' は数字に挟まれている場合 (例: 「6.3インチ」「3.14」) は小数点として保護し、
    /// 区切らない。 また、 delta 受信中 (<paramref name="isFinalContext"/>=false) かつ末尾ピリオド
    /// 直前が数字の場合は「次の delta で続きの数字が来るかも」と判断して保留する
    /// (false を返す)。 done 受信時 (isFinalContext=true) は遠慮なく区切る。
    /// </summary>
    /// <remarks>
    /// テスト容易化のため internal (InternalsVisibleTo=RealTimeTranslator.Tests)。
    /// </remarks>
    internal static bool IsSentenceBoundaryAt(string text, int i, bool isFinalContext)
    {
        if (i < 0 || i >= text.Length) return false;
        char c = text[i];
        if (!SentenceTerminators.Contains(c)) return false;

        // ピリオド以外 (。 ！ ？ ! ?) は問答無用で区切り
        if (c != '.') return true;

        bool prevIsDigit = i > 0 && text[i - 1] >= '0' && text[i - 1] <= '9';
        bool nextIsDigit = i + 1 < text.Length && text[i + 1] >= '0' && text[i + 1] <= '9';

        return IsPeriodBoundary(prevIsDigit, nextIsDigit, i == text.Length - 1, isFinalContext);
    }

    /// <summary>
    /// StringBuilder 版オーバーロード。 OnTranscriptDelta の O(n²) → O(n) 最適化で
    /// ToString() を回避して StringBuilder.indexer (O(1)) で直接判定するために追加。
    /// ロジックは string 版と完全に同一。
    /// </summary>
    internal static bool IsSentenceBoundaryAt(StringBuilder sb, int i, int length, bool isFinalContext)
    {
        if (i < 0 || i >= length) return false;
        char c = sb[i];
        if (!SentenceTerminators.Contains(c)) return false;

        if (c != '.') return true;

        bool prevIsDigit = i > 0 && sb[i - 1] >= '0' && sb[i - 1] <= '9';
        bool nextIsDigit = i + 1 < length && sb[i + 1] >= '0' && sb[i + 1] <= '9';

        return IsPeriodBoundary(prevIsDigit, nextIsDigit, i == length - 1, isFinalContext);
    }

    // 小数点と、次のdeltaで数字が続く可能性のある末尾ピリオドを両経路で保護する。
    private static bool IsPeriodBoundary(bool prevIsDigit, bool nextIsDigit, bool isLast, bool isFinalContext)
        => !prevIsDigit || (!nextIsDigit && (isFinalContext || !isLast));


    /// <summary>
    /// D-7 fallback (v1.0.28): 句点なしで partial が <paramref name="maxChars"/> 文字以上に成長したときの
    /// 強制分割位置を決定する。 OnTranscriptDelta の lock 内から呼ばれる前提で、 外部副作用なしの純粋関数。
    /// </summary>
    /// <remarks>
    /// 優先順位:
    ///   1. 末尾 30 文字以内の「、」「,」の直後で切る (自然な節目優先)
    ///   2. なければ末尾 30 文字以内の半角/全角空白の直後で切る
    ///   3. それでもなければ maxChars 位置で強制切断 (最終手段)
    /// 戻り値は分割位置 (0 = 分割不要、 sb.Length 以下)。 呼び出し側で sb.ToString(0, idx) で切り出せる。
    /// </remarks>
    internal static int FindForcedSplitIndex(StringBuilder sb, int maxChars)
        => FindForcedSplitIndex(sb, maxChars, out _);

    private static int FindForcedSplitIndex(StringBuilder sb, int maxChars, out bool usedMaxCharsFallback)
    {
        usedMaxCharsFallback = false;
        if (sb is null) throw new ArgumentNullException(nameof(sb));
        if (maxChars <= 0 || sb.Length < maxChars) return 0;

        const int LookbackWindow = 30;
        int scanStart = Math.Max(0, maxChars - LookbackWindow);
        int scanEnd = sb.Length;

        // 1. 末尾「、」「,」を探す (新しいものから)
        for (int i = scanEnd - 1; i >= scanStart; i--)
        {
            char c = sb[i];
            if (c == '、' || c == ',')
            {
                return i + 1;
            }
        }

        // 2. 末尾「 」「　」を探す
        for (int i = scanEnd - 1; i >= scanStart; i--)
        {
            char c = sb[i];
            if (c == ' ' || c == '　')
            {
                return i + 1;
            }
        }

        // 3. 最終手段: maxChars 位置で強制切断
        usedMaxCharsFallback = true;
        return maxChars;
    }

    // ═══════════════════════════════════════════════════════════════
    // 類似重複抑制 — Bigram Jaccard 類似度
    // ═══════════════════════════════════════════════════════════════

    // bigram 集合を構築する。 Bigram = 隣接2文字のペア。 容量を (長さ-1) で先行確保して rehash を抑える。
    private static HashSet<long> BuildBigrams(string s)
    {
        var set = new HashSet<long>(s.Length - 1);
        for (int i = 0; i < s.Length - 1; i++)
            set.Add(((long)s[i] << 16) | s[i + 1]);
        return set;
    }

    // 2 つの bigram 集合の Jaccard 係数 (|A∩B| / |A∪B|、 0.0〜1.0)。 集合構築と分離して再利用可能にする。
    private static double JaccardOf(HashSet<long> a, HashSet<long> b)
    {
        if (a.Count > b.Count) (a, b) = (b, a);

        int intersection = 0;
        foreach (var bg in a)
            if (b.Contains(bg)) intersection++;

        int union = a.Count + b.Count - intersection;
        return union == 0 ? 0.0 : (double)intersection / union;
    }

    /// <summary>
    /// 直近の完結文と類似度が高い場合 true を返す。 _textLock 内から呼ぶこと。
    /// </summary>
    private bool IsSimilarToRecentEmission(string sentence, out HashSet<long>? sentenceBigrams)
    {
        sentenceBigrams = null;
        if (_recentEmittedSentences.Count == 0) return false;

        // 非類似時はこの集合を履歴にも記録し、同じ文を再走査しない。
        sentenceBigrams = sentence.Length >= 2 ? BuildBigrams(sentence) : null;
        // 2 文字未満は bigram が作れないので文字列等価で判定する。
        foreach (var (text, bigrams) in _recentEmittedSentences)
        {
            double sim = (sentenceBigrams is null || text.Length < 2)
                ? (sentence == text ? 1.0 : 0.0)
                : JaccardOf(sentenceBigrams, bigrams);
            if (sim > DuplicateSuppressionThreshold)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 完結文を直近バッファに記録する。 _textLock 内から呼ぶこと。
    /// </summary>
    private void RecordEmission(string sentence, HashSet<long>? bigrams)
    {
        bigrams ??= sentence.Length >= 2 ? BuildBigrams(sentence) : [];
        _recentEmittedSentences.Enqueue((sentence, bigrams));
        while (_recentEmittedSentences.Count > MaxRecentEmissions)
            _recentEmittedSentences.Dequeue();
    }

    // ═══════════════════════════════════════════════════════════════
    // VAD ゲート + 自動 Pause + 統計計算 (案 D + 案 G 実装)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// VAD ゲートの状態 (検出器の履歴・pre-roll・状態機・フレーム蓄積長) を初期状態へ戻す。
    /// 開始時と VAD 有効/無効の切替時に共通で行う。 リサンプラのリセットと、 開始時だけの
    /// 配列・padding バッファの破棄は呼び出し側で行う。
    /// </summary>
    private void ResetVadGateState()
    {
        _vad.Reset();
        _preRollBuffer.Clear();
        _vadState = VadState.Silence;
        _hangoverFramesRemaining = 0;
        _silenceStartUtc = DateTime.MinValue;
        _frameAccumulatorLen = 0;
        _frameAccumulator24kLen = 0;
    }

    /// <summary>
    /// VAD 有効時の音声処理: 48kHz 入力を VAD 用 16kHz と送信レート (OpenAI 24kHz / Gemini 16kHz) へ並列にリサンプルし、
    /// VAD フレームサイズ単位 (16kHz 512 サンプル / 送信レートの 32ms 分 = 24kHz なら 768 / 16kHz なら 512 サンプル) に切り出して順次 <see cref="ProcessVadFrame"/> へ流す。 audio chunk 境界とフレーム境界が
    /// ズレるため、 _frameAccumulator に残り部分を保持して次 chunk と結合する。
    /// テスト目的で internal (InternalsVisibleTo=RealTimeTranslator.Tests)。
    /// </summary>
    internal void ProcessAudioWithVadGate(float[] audio48kHz, AudioCaptureSettings settings)
    {
        var resampled16k = _vadResampler.Resample(audio48kHz);

        int frameSize16k = _vad.RequiredFrameSize; // FireRed アダプター仕様: 512 sample @ 16kHz (32ms)
        _frameAccumulator ??= new float[frameSize16k];

        // 48k → 送信レート直リサンプル (16k 中継を挟まない。 OpenAI は 24k で Nyquist 12kHz 確保)。
        // 両リサンプラは LatencyMargin を時間ベース (4ms) に揃えてあるので出力は時間同期し、
        // 16k 512sample (32ms) と送信レートの 32ms 分を「同じ時間区間のフレームペア」として取り出せる。
        var resampled24k = _sendResampler.Resample(audio48kHz);
        int frameSize24k = _activeSendFrameSamples; // 同じ 32ms を送信レートのサンプルで表す (24kHz なら 768 / 16kHz なら 512)
        _frameAccumulator24k ??= new float[frameSize24k];

        int off16 = 0, off24 = 0;
        while (true)
        {
            // 16k 側を accumulator に積む
            int copy16 = Math.Min(frameSize16k - _frameAccumulatorLen, resampled16k.Length - off16);
            if (copy16 > 0)
            {
                Array.Copy(resampled16k, off16, _frameAccumulator, _frameAccumulatorLen, copy16);
                _frameAccumulatorLen += copy16;
                off16 += copy16;
            }
            // 24k 側も同様
            int copy24 = Math.Min(frameSize24k - _frameAccumulator24kLen, resampled24k.Length - off24);
            if (copy24 > 0)
            {
                Array.Copy(resampled24k, off24, _frameAccumulator24k, _frameAccumulator24kLen, copy24);
                _frameAccumulator24kLen += copy24;
                off24 += copy24;
            }

            // 両方のフレームが揃ったらペアで処理
            if (_frameAccumulatorLen == frameSize16k && _frameAccumulator24kLen == frameSize24k)
            {
                ProcessVadFrame(_frameAccumulator, _frameAccumulator24k, settings);
                _frameAccumulatorLen = 0;
                _frameAccumulator24kLen = 0;
                continue; // 次のフレームペアを処理
            }
            // 進捗無し (src 消費しきり、 両アキュも未満) → 次の chunk まで待つ
            if (copy16 == 0 && copy24 == 0) break;
        }
    }

    /// <summary>
    /// 1 フレーム (512 サンプル / 32ms) を VAD で判定し、 Silence/InSpeech/Hangover 状態機を回す。
    /// テスト目的で internal (InternalsVisibleTo=RealTimeTranslator.Tests)。
    /// </summary>
    internal void ProcessVadFrame(float[] frame16kHz, float[] frameForSend, AudioCaptureSettings settings)
    {
        float prob;
        try
        {
            prob = _vad.DetectSpeechProb(frame16kHz);
        }
        catch (Exception ex)
        {
            // VAD 推論失敗時は安全側 (= 送信) に倒し、 誤って発話を捨てない。
            Logger.Warn($"VAD 推論失敗 (発話と見なして素通し): {ex.Message}");
            SendFrameToClient(frameForSend);
            _lastSpeechUtc = DateTime.UtcNow;
            return;
        }

        bool isSpeech = prob >= settings.VadThreshold;
        double frameSeconds = (double)frame16kHz.Length / _vad.SampleRate;
        // ms 値をフレーム数換算 (最低 1 / 0 を保証)。 frameMs は VAD の RequiredFrameSize と
        // SampleRate から動的計算するため、 別 VAD (例: v4 / 8kHz モード) に差し替えても破綻しない。
        double frameMs = frameSeconds * 1000.0;
        // 指定した冒頭保持時間を下回らないよう切り上げる (50ms は32msフレームを2つ保持)。
        int preRollCapacity = Math.Max(1, (int)Math.Ceiling(settings.VadPreRollMs / frameMs));
        int hangoverFrames = Math.Max(0, (int)(settings.VadHangoverMs / frameMs));


        switch (_vadState)
        {
            case VadState.Silence:
                if (isSpeech)
                {
                    // PreRoll と現在フレームを一括送信し、クライアントの bounded queue を
                    // 同期的な連続 enqueue で溢れさせて発話冒頭を捨てないようにする。
                    if (_preRollBuffer.Count == 0)
                    {
                        SendFrameToClient(frameForSend);
                    }
                    else
                    {
                        var speechStart = new float[_preRollBuffer.Sum(frame => frame.Frame.Length) + frameForSend.Length];
                        int offset = 0;
                        while (_preRollBuffer.Count > 0)
                        {
                            var preRollFrame = _preRollBuffer.Dequeue().Frame;
                            Array.Copy(preRollFrame, 0, speechStart, offset, preRollFrame.Length);
                            offset += preRollFrame.Length;
                        }
                        Array.Copy(frameForSend, 0, speechStart, offset, frameForSend.Length);
                        SendFrameToClient(speechStart);
                    }
                    _vadState = VadState.InSpeech;
                    _lastSpeechUtc = DateTime.UtcNow;
                    // v1.0.27: Silence → InSpeech 遷移 = 発話再開。 Silence カウントをリセット。
                    _silenceStartUtc = DateTime.MinValue;
                }
                else
                {
                    // v1.0.27 ★ 無音 PCM 継続送信 (server gap 対策):
                    //
                    // OpenAI Realtime Translate API は continuous streaming model 前提で、 入力音声が
                    // 来ない区間は server が delta 出力を保留する (2026-05-24 ログから事実確証)。
                    // ゆろさん観察 (実機): VAD OFF で BGM が押し出してるから途切れない。
                    // → VAD Silence 中も「無音 PCM (ゼロ埋め)」を送って入力継続をアピール → server が
                    //   保留してた delta を吐き出す動きを期待。 これで「繰...」「り返す、10分」のような
                    //   分断 (v1.0.26 で観測) も発生しない (同 SegmentId のまま partial が伸びる)。
                    //
                    // 送信時間上限: SilencePaddingMs (default 5000ms)。 超えたら送信停止して token 節約。
                    // FireRed VAD が次の発話を検知した瞬間に Silence → InSpeech 再遷移して通常送信に戻る。
                    var paddingMs = _activeSilencePaddingMs;
                    bool sentSilencePadding = false;
                    if (paddingMs > 0 && _silenceStartUtc != DateTime.MinValue)
                    {
                        var silenceMs = (DateTime.UtcNow - _silenceStartUtc).TotalMilliseconds;
                        if (silenceMs <= paddingMs)
                        {
                            // 無音 PCM を送信 (ゼロ埋め PCM16、 送信レートの 32ms 分。 24kHz なら 768 sample = 1536 bytes)。
                            // バイト配列を 1 度だけ確保して使い回す (中身ゼロのまま不変)。
                            _silencePaddingPcm16 ??= new byte[frameForSend.Length * 2];
                            _client.SendAudio(_silencePaddingPcm16);
                            // 旧 _skippedSecondsByVad は加算しない (実際には送信してるため UI 表示も「送信中」のまま)
                            sentSilencePadding = true;
                        }
                    }

                    // padding 中も実音を PreRoll に保持し、次の発話の低確率な冒頭を補う。
                    // 送信する padding はゼロ PCM のまま、保持した実音は発話検知時だけ送る。
                    while (_preRollBuffer.Count >= preRollCapacity)
                    {
                        var discardedFrame = _preRollBuffer.Dequeue();
                        // 破棄するフレーム自身が padding 送信済みなら節約時間に含めない。
                        if (!discardedFrame.SentSilencePadding)
                            _skippedSecondsByVad += frameSeconds;
                    }
                    var copy = new float[frameForSend.Length];
                    Array.Copy(frameForSend, copy, frameForSend.Length);
                    _preRollBuffer.Enqueue((copy, sentSilencePadding));
                }
                break;

            case VadState.InSpeech:
                SendFrameToClient(frameForSend);
                if (isSpeech)
                {
                    _lastSpeechUtc = DateTime.UtcNow;
                }
                else
                {
                    _vadState = VadState.Hangover;
                    _hangoverFramesRemaining = hangoverFrames;
                }
                break;

            case VadState.Hangover:
                SendFrameToClient(frameForSend);
                if (isSpeech)
                {
                    _vadState = VadState.InSpeech;
                    _lastSpeechUtc = DateTime.UtcNow;
                    _hangoverFramesRemaining = 0;
                }
                else
                {
                    _hangoverFramesRemaining--;
                    if (_hangoverFramesRemaining <= 0)
                    {
                        _vadState = VadState.Silence;
                        _preRollBuffer.Clear();
                        // v1.0.27: Hangover → Silence 遷移 = 発話終了候補。 Silence 開始時刻を記録して
                        // 「SilencePaddingMs 以内は無音 PCM 継続送信」のカウント開始。
                        _silenceStartUtc = DateTime.UtcNow;
                        // 推論 cache は連続性が高い方が誤検出が減るためここでは Reset しない
                        // (Start 時にだけ Reset を呼ぶ)。
                    }
                }
                break;
        }
    }

    /// <summary>VAD ゲート通過分の送信レートのフレームを PCM16 に変換して送信。</summary>
    private void SendFrameToClient(float[] frameForSend)
    {
        // フレームは既に送信レートにリサンプル済みなので、ここでは float→PCM16 変換だけ行う。
        var pcm16 = AudioFormatConverter.Float32ToPcm16(frameForSend);
        _client.SendAudio(pcm16);
    }

    /// <summary>
    /// 5 秒間隔で「最後に speech 検出してから AutoPauseOnSilenceSec 経過したか」を監視し、
    /// 超過していたらキャプチャを自動停止して UI に通知する。
    /// 設定で AutoPauseOnSilenceSec=0 (default) なら何もしない。
    /// 1 回発火したら自身を終了 (ユーザーが Start 押し直したら新タスクが起動される)。
    /// </summary>
    private async Task AutoPauseLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (!_isRunning) continue;

                var settings = _settingsMonitor.CurrentValue.AudioCapture;
                if (!settings.EnableVad || settings.AutoPauseOnSilenceSec <= 0) continue;

                var elapsed = (DateTime.UtcNow - _lastSpeechUtc).TotalSeconds;
                if (elapsed < settings.AutoPauseOnSilenceSec) continue;

                Logger.Info($"自動 Pause 発火: {elapsed:F0}秒間 speech 未検出のためパイプラインを停止します");
                await StopForAutoPauseAsync(elapsed).ConfigureAwait(false);

                // 1 回発火で抜ける (UI が停止状態へ同期し、ユーザーが Start を押し直せる)。
                break;
            }
        }
        catch (OperationCanceledException) { /* StopAsync 経由の停止 */ }
        catch (Exception ex)
        {
            Logger.Warn($"自動 Pause ループで予期しないエラー: {ex.Message}", ex);
        }
    }

    private async Task StopForAutoPauseAsync(double elapsedSeconds)
    {
        // AutoPauseLoopAsync 自身から通常の StopAsync を呼ぶと StopCoreAsync が _autoPauseTask
        // (= 現在のタスク) を待ってしまう。開始停止ロックは共有しつつ、現在タスクの待機だけ省く。
        await _startStopLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!_isRunning) return;
            await StopCoreAsync(CancellationToken.None, skipAutoPauseTaskAwait: true).ConfigureAwait(false);
        }
        finally
        {
            _startStopLock.Release();
        }

        var duration = TimeSpan.FromSeconds(elapsedSeconds);
        StatsUpdated?.Invoke(this, BuildCurrentStats(
            $"⏸️ 約{(int)duration.TotalSeconds}秒間 speech 未検出のため自動停止しました"));
        AutoPaused?.Invoke(this, new AutoPausedEventArgs(duration));
    }

    /// <summary>
    /// 1 秒周期で StatsUpdated を発火する tick ループ。
    /// API response が来ない silence 区間でも UI の経過時間 / 累計トークン / VAD 節約秒数を
    /// リアルタイム表示するために存在する。 StatusText は空文字を渡し (MainViewModel 側で空なら
    /// 既存値を維持する設計) Status ラベルを上書きしない。
    /// </summary>
    private async Task StatsTickLoopAsync(CancellationToken ct)
    {
        // rere F-005: ループ全体を 1 度の try/catch で包むと、 ハンドラ側の例外で stats tick 全体が止まり
        // UI が「時計止まった = アプリ死んだ」と誤解される。 try/catch を内側に入れて 1 周スキップで継続させる。
        // ErrorOccurred を発火して UI 側にバナー通知する経路も追加。 ただし 1 秒周期で連発を避けるため、
        // 前回エラーから 60 秒以上経過時のみ ErrorOccurred を発火する rate-limit を入れる。
        DateTime lastErrorReportUtc = DateTime.MinValue;
        int tickCount = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                if (!_isRunning) continue;
                StatsUpdated?.Invoke(this, BuildCurrentStats(string.Empty));

                // /rere F-001 対応: 1 分周期で並列 2 系統リサンプラの同期状態を健康診断ログに残す。
                // `_frameAccumulatorLen` (16k VAD 側) と `_frameAccumulator24kLen` (24k 送信側) が
                // 期待値 0 (= ペア処理直後) で停滞すべきところ、 一方だけ恒常的に > 0 で蓄積していたら
                // LatencyMargin の時間ベース揃え (4ms) が破綻しているサイン。 「字幕が遅れて出る」 報告時の
                // 原因切り分けで使う。 lock 取らず int 読み取りは atomic (race read は health 用途で許容)。
                tickCount++;
                if (tickCount % 60 == 0)
                {
                    Logger.Info($"リサンプラ同期状態: VADacc={_frameAccumulatorLen}/{_vad.RequiredFrameSize}, 送信24kacc={_frameAccumulator24kLen} (値が << フレームサイズなら正常)");
                }
            }
            catch (OperationCanceledException)
            {
                // StopAsync 経由の正常終了
                return;
            }
            catch (Exception ex)
            {
                Logger.Error($"stats tick ループで予期しないエラー (1 周スキップ): {ex.Message}", ex);
                if ((DateTime.UtcNow - lastErrorReportUtc).TotalSeconds >= 60)
                {
                    lastErrorReportUtc = DateTime.UtcNow;
                    ErrorOccurred?.Invoke(this, ex);
                }
            }
        }
    }

    /// <summary>
    /// 現セッションの完全な統計スナップショットを構築する。 StatusText のみイベント特有値、
    /// 他フィールド (SessionDuration / Tokens / Cost / SkippedSecondsByVad) は累積値で必ず埋める。
    /// rere C2-001 / B2-005 対応: 個別 invoke で累積フィールドを忘れて UI を 0 に巻き戻す経路を構造的に消す。
    /// ProcessingLatency / TranslationLatency が必要な箇所は呼び出し側で result.X = ... と追加 set する。
    /// </summary>
    private PipelineStatsEventArgs BuildCurrentStats(string statusText = "")
    {
        return new PipelineStatsEventArgs
        {
            StatusText = statusText,
            SessionDuration = DateTime.UtcNow - _sessionStartUtc,
            InputAudioTokensEstimate = ComputeCurrentTokens(),
            EstimatedCostUsd = ComputeCurrentCostUsd(),
            SkippedSecondsByVad = _skippedSecondsByVad,
        };
    }

    /// <summary>
    /// 現時点の audio input tokens 累計を返す (サーバー報告値優先、 取れない場合は送信秒数推定)。
    /// </summary>
    private long ComputeCurrentTokens()
    {
        var client = _client;
        if (_activeProvider == TranslationProvider.Gemini && client is IGeminiLiveTranscriber gemini)
        {
            // Gemini は入力 + 出力の音声秒数 × 25 tokens (有料枠での目安)。 OpenAI のサーバー報告値は使わない。
            return CostEstimator.EstimateGeminiLiveTokens(
                (double)client.TotalAudioInputSamples24kHz / StatsSampleRate,
                gemini.ModelOutputAudioSeconds);
        }
        var serverTokens = client.ServerReportedAudioInputTokens;
        if (serverTokens > 0) return serverTokens;
        return CostEstimator.EstimateTokensFromSamples(
            client.TotalAudioInputSamples24kHz, StatsSampleRate);
    }

    /// <summary>現時点の推定コスト (USD)。 プロバイダー・モデル名は Start 時のスナップショット。</summary>
    private decimal ComputeCurrentCostUsd()
    {
        var client = _client;
        if (_activeProvider == TranslationProvider.Gemini && client is IGeminiLiveTranscriber gemini)
        {
            // OpenAI の単価解決 (ResolveRatePerMillion) は "gemini" を "mini" と誤判定するため通さない。
            return CostEstimator.EstimateGeminiLiveTranslateUsd(
                (double)client.TotalAudioInputSamples24kHz / StatsSampleRate,
                gemini.ModelOutputAudioSeconds);
        }
        // 走行中のモデル設定変更をコスト計算へ混ぜない。
        return CostEstimator.EstimateUsd(_activeModelForCost, ComputeCurrentTokens());
    }
}
