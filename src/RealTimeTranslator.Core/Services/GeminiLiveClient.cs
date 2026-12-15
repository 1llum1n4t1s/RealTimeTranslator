using System.Buffers;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SuperLightLogger;
using RealTimeTranslator.Core.Models;

namespace RealTimeTranslator.Core.Services;

/// <summary>
/// Google Gemini Live Translate (<c>models/gemini-4-live-translate</c>) の字幕クライアント。
/// 接続・送受信・再接続・55 分の予定更新の構造は <see cref="OpenAIRealtimeClient"/> に合わせ、
/// プロトコルだけを Gemini の BidiGenerateContent へ置き換えている。
///
/// OpenAI との主な差分:
///  - 認証は URL の <c>?key=</c>。URI は資格情報を含むため、ログ・例外・通知へ出さない (<see cref="RedactApiKey"/>)。
///  - 入力は 16 kHz / PCM16 / mono (<see cref="InputSampleRate"/>)。
///  - 接続後に <c>setup</c> を送り、<c>setupComplete</c> を受けてから Connected にする。
///  - 無通信 120 秒でサーバーが切断するため、約 60 秒の無送信で 100 ms の無音 PCM を送る。
///  - <c>goAway</c> (切断の約 50 秒前) を受けたら、再接続が有効なときだけ即座に予定更新する。
///  - 字幕は <c>serverContent.outputTranscription.text</c> を delta、<c>turnComplete</c> を空の completed として流す。
///    出力音声は捨て、コスト見積もり用に長さだけを <see cref="ModelOutputAudioSeconds"/> へ集計する。
///
/// 接続設定は不変の <see cref="GeminiLiveConnectionOptions"/> スナップショットで受け取り、
/// 実行中のセッション (自動再接続・予定更新を含む) へ途中の設定変更を混ぜない。
/// </summary>
public sealed class GeminiLiveClient : Interfaces.IGeminiLiveTranscriber
{
    private static readonly ILog Logger = LogManager.GetLogger<GeminiLiveClient>();

    // endpoint とモデルはコード定数。利用者が URL を指定できる経路を持たない。
    internal const string ModelName = "models/gemini-4-live-translate";
    internal const string EndpointBase =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
    private const string AllowedHost = "generativelanguage.googleapis.com";
    private const string AudioMimeType = "audio/pcm;rate=16000";

    // サーバーは無通信 120 秒で 1008 切断する。最後の送信から約 60 秒で無音 PCM (100 ms) を送る。
    internal const long KeepaliveIntervalMs = 60_000;
    internal const int KeepaliveSilenceBytes = 16000 * 2 / 10; // 16 kHz × 2 byte × 0.1 s = 3,200
    private const int KeepaliveCheckMs = 5_000;

    // 出力音声は 24 kHz / PCM16 (2 byte/sample)。
    private const double OutputBytesPerSecond = 24000 * 2;

    private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SessionRefreshInterval = TimeSpan.FromMinutes(55);

    private const string RedactedValue = "***";

    // エラーメッセージの原文ラベル。OpenAI 側は既定の「OpenAI 原文」のまま。
    internal const string GeminiOriginalLabel = "Gemini 原文";

    /// <summary>endpoint の scheme・userinfo・host を、資格情報を送る前に検証する。</summary>
    internal static void ValidateEndpoint(Uri uri)
    {
        if (uri.Scheme != "wss")
            throw new InvalidOperationException(
                $"セキュアでない WebSocket スキーム '{uri.Scheme}' は許可されていません。Endpoint には wss:// を使用してください。");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException(
                "Endpoint に user-info (user:pass@) を含めることはできません。");
        if (!string.Equals(uri.IdnHost, AllowedHost, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Endpoint のホスト '{uri.IdnHost}' は許可リスト外です（{AllowedHost} のみ）。");
    }

    /// <summary>
    /// 接続 URI を組み立て、検証する。<paramref name="endpoint"/> は検証テスト専用の差し替え口で、
    /// 製品の経路は常に <see cref="EndpointBase"/> を使う。
    /// </summary>
    internal static Uri BuildValidatedUri(string apiKey, string endpoint = EndpointBase)
    {
        var uri = new Uri($"{endpoint}?key={Uri.EscapeDataString(apiKey)}");
        ValidateEndpoint(uri);
        return uri;
    }

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _sendTask;
    private Task? _keepaliveTask;
    private const int SendChannelCapacity = 30;
    private Channel<byte[]>? _sendChannel;

    private static Channel<byte[]> CreateSendChannel()
        => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(SendChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    private volatile GeminiLiveConnectionOptions _options = new(string.Empty, "ja", true, 1000, 0);
    private int _reconnectAttempts;
    private int _disposed;
    private int _reconnectInFlight;
    private int _sessionRefreshRequestCount;
    private long _totalDroppedAudioChunks;
    private volatile bool _shouldReconnect;
    private volatile ConnectionState _state = ConnectionState.Disconnected;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _wsSendLock = new(1, 1);
    private readonly Timer _sessionRefreshTimer;

    // setupComplete 待ち。接続ごとに作り直し、ProcessMessage が setupComplete / error で完了させる。
    // 完了するまで Connected にしないため、SendAudio は setup 前の音声を流さない。
    private volatile TaskCompletionSource? _setupCompleteTcs;

    private readonly HashSet<string> _seenEventTypes = new(StringComparer.Ordinal);
    private readonly Lock _seenEventTypesLock = new();
    private const int MaxSeenEventTypes = 256;

    private long _totalDeltaCount;

    // 内部は 16 kHz のサンプル数で貯め、公開値だけ 24 kHz 換算 (×3/2) にする。
    private long _totalAudioInputSamples16kHz;
    // 出力音声 (24 kHz PCM16) の集計。usageMetadata が累積か増分か公式に明記されていないため、
    // 接続 (WebSocket セッション) ごとに最大値を持ち、新しい接続を張るたびに直前の接続の分を確定済み合計へ足す。
    // これにより再接続 (自動再接続・55 分予定更新・goAway) をまたいでも過少にならない。
    private readonly Lock _outputUsageLock = new();
    private double _confirmedOutputAudioSeconds;
    private long _currentConnectionOutputAudioBytes;
    private long _currentConnectionServerReportedTokens;
    // 最後に音声を送信した時刻 (Environment.TickCount64)。keepalive 判定に使う。
    private long _lastSendTickMs;

    public ConnectionState State => _state;

    /// <inheritdoc />
    public int InputSampleRate => 16000;

    /// <inheritdoc />
    public long DroppedAudioChunkCount => Interlocked.Read(ref _totalDroppedAudioChunks);

    /// <inheritdoc />
    /// <remarks>送信した 16 kHz のサンプル数を 24 kHz 換算 (×3/2) した値。keepalive の無音は含めない。</remarks>
    public long TotalAudioInputSamples24kHz => ToSamples24kHz(Interlocked.Read(ref _totalAudioInputSamples16kHz));

    /// <summary>16 kHz のサンプル数を 24 kHz 換算 (×3/2) にする。</summary>
    internal static long ToSamples24kHz(long samples16kHz) => samples16kHz * 3 / 2;

    /// <inheritdoc />
    /// <remarks>Gemini は入力側トークンを報告しないため常に 0。送信秒数からの推定に倒れる。</remarks>
    public long ServerReportedAudioInputTokens => 0;

    /// <summary>
    /// 現セッション (Start ごとにリセット、自動再接続・予定更新では累積) でモデルが出力した音声の秒数。
    /// 接続ごとに、<c>usageMetadata</c> が出力音声トークンを報告していればそれを優先し、なければ
    /// <c>inlineData</c> の長さから算出して、確定済みの直前までの接続の合計へ足す。
    /// コスト見積もり用で、出力音声そのものは字幕では使わない。
    /// </summary>
    public double ModelOutputAudioSeconds
    {
        get
        {
            lock (_outputUsageLock)
                return _confirmedOutputAudioSeconds + CurrentConnectionOutputSecondsLocked();
        }
    }

    // 現在の接続の出力秒数。server 報告のトークンがあればそれを優先し、無い間は inlineData の byte 数から出す。
    private double CurrentConnectionOutputSecondsLocked()
        => _currentConnectionServerReportedTokens > 0
            ? _currentConnectionServerReportedTokens / CostEstimator.GeminiAudioTokensPerSecond
            : _currentConnectionOutputAudioBytes / OutputBytesPerSecond;

    /// <summary>
    /// 新しい接続を張る前に、直前の接続の出力秒数を確定済み合計へ足して現接続の集計を 0 に戻す。
    /// 初回接続 (Start) では 0 を足すだけ。
    /// </summary>
    internal void RollOutputUsageToNextConnection()
    {
        lock (_outputUsageLock)
        {
            _confirmedOutputAudioSeconds += CurrentConnectionOutputSecondsLocked();
            _currentConnectionOutputAudioBytes = 0;
            _currentConnectionServerReportedTokens = 0;
        }
    }

    private void ResetOutputUsage()
    {
        lock (_outputUsageLock)
        {
            _confirmedOutputAudioSeconds = 0;
            _currentConnectionOutputAudioBytes = 0;
            _currentConnectionServerReportedTokens = 0;
        }
    }

    /// <summary>テスト用: 送信側の統計を加算する (実接続なしで Start 時のリセットを検証するため)。</summary>
    internal void AddSendStatsForTest(long samples16kHz, long droppedChunks)
    {
        Interlocked.Add(ref _totalAudioInputSamples16kHz, samples16kHz);
        Interlocked.Add(ref _totalDroppedAudioChunks, droppedChunks);
    }

    /// <summary>テスト用: 予定更新 (55 分タイマー・goAway) を開始した回数。</summary>
    internal int SessionRefreshRequestCount => Volatile.Read(ref _sessionRefreshRequestCount);

    /// <summary>テスト用: 自動再接続が許可された状態か。</summary>
    internal bool ReconnectArmed => _shouldReconnect;

    /// <summary>テスト用: 再接続ループの起動を差し替える。null なら本物の <c>TryReconnectAsync</c> を使う。</summary>
    internal Func<bool, Task>? ReconnectRunner { get; set; }

    private readonly Interfaces.IDebugAudioRecorder? _debugAudioRecorder;

    public GeminiLiveClient(Interfaces.IDebugAudioRecorder? debugAudioRecorder = null)
    {
        _debugAudioRecorder = debugAudioRecorder;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _sessionRefreshTimer = new Timer(OnSessionRefreshTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>ネットワーク復帰で再接続ループを再開してよいか。再接続を許可しない設定では常に false。</summary>
    internal bool ShouldReconnectOnNetworkRestored()
        => _shouldReconnect && _options.MaxReconnectAttempts > 0 && _state != ConnectionState.Connected;

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0) return;
        if (!e.IsAvailable) return;
        // MaxReconnectAttempts <= 0 (再接続禁止) では復帰検知でも再接続しない。
        if (!ShouldReconnectOnNetworkRestored()) return;

        Logger.Info("ネットワーク復帰検知: 再接続カウンタをリセットして再接続を試みます (Gemini)");
        Interlocked.Exchange(ref _reconnectAttempts, 0);
        if (_state == ConnectionState.Failed)
        {
            SetState(ConnectionState.Reconnecting);
        }
        _ = Task.Run(() => TryReconnectAsync(), CancellationToken.None);
    }

    public event Action<string>? TranscriptDeltaReceived;
    public event Action<string>? TranscriptCompleted;
    public event Action<Exception>? ErrorReceived;
    public event Action<ConnectionState>? StateChanged;

    /// <summary>
    /// OpenAI 向けの接続は Gemini では使えない。Gemini 専用の
    /// <see cref="ConnectAsync(GeminiLiveConnectionOptions, CancellationToken)"/> を使う。
    /// </summary>
    Task Interfaces.IRealtimeTranscriber.ConnectAsync(OpenAIRealtimeSettings settings, CancellationToken ct)
        => Task.FromException(new NotSupportedException(
            "GeminiLiveClient は OpenAIRealtimeSettings で接続できません。GeminiLiveConnectionOptions を使ってください。"));

    public async Task ConnectAsync(GeminiLiveConnectionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State == ConnectionState.Connected)
            {
                Logger.Warn("既に接続済み。先に切断します。(Gemini)");
                await CleanupAsync().ConfigureAwait(false);
            }

            // record は不変なので、そのまま握れば設定画面での走行中の変更が再接続へ混ざらない。
            _options = options;
            _shouldReconnect = true;

            // 新しい Start ごとに統計をリセットする。自動再接続は ConnectWebSocketAsync を直接呼ぶため累積を維持する。
            Interlocked.Exchange(ref _totalAudioInputSamples16kHz, 0);
            Interlocked.Exchange(ref _totalDroppedAudioChunks, 0);
            Interlocked.Exchange(ref _totalDeltaCount, 0);
            ResetOutputUsage();

            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _sendChannel = CreateSendChannel();

            try
            {
                await ConnectWebSocketAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // 初回接続の失敗は Start の失敗。背後に再接続・ループ・socket を残さない。
                _shouldReconnect = false;
                await CleanupAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public void SendAudio(byte[] pcm16Audio)
    {
        if (pcm16Audio is null || pcm16Audio.Length == 0) return;
        // 再接続中・setup 完了前は音声を捨てる (新セッションに文脈の連続性がないため)。
        if (State != ConnectionState.Connected) return;

        // keepalive の無音はここを通らないため、デバッグ録音には書かれない。
        _debugAudioRecorder?.WritePcm16(pcm16Audio);

        var channel = _sendChannel;
        if (channel is null) return;
        var reader = channel.Reader;
        var writer = channel.Writer;

        // DropOldest では TryWrite が Complete 後以外は常に true になるため、書き込み直前の満杯で drop を数える。
        bool wasFull = reader.Count >= SendChannelCapacity;
        if (!writer.TryWrite(pcm16Audio))
        {
            Interlocked.Increment(ref _totalDroppedAudioChunks);
        }
        else if (wasFull)
        {
            Interlocked.Increment(ref _totalDroppedAudioChunks);
        }
    }

    public async Task DisconnectAsync()
    {
        _shouldReconnect = false;

        // 接続試行中でも即座に中断させ、停止操作で _connectLock が永久ブロックしないようにする。
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { /* race: 既に Dispose 済み */ }

        if (!await _connectLock.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false))
        {
            Logger.Warn("DisconnectAsync: _connectLock 取得が 3 秒でタイムアウト、強制クリーンアップに進む (Gemini)");
            try { await CleanupAsync().ConfigureAwait(false); }
            catch (Exception ex) { Logger.Warn("DisconnectAsync(timeout): CleanupAsync で例外 (Gemini)", ex); }
            return;
        }
        try
        {
            await CleanupAsync().ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        DisconnectAsync().GetAwaiter().GetResult();
        _cts?.Dispose();
        _sessionRefreshTimer.Dispose();
        _connectLock.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        await DisconnectAsync().ConfigureAwait(false);
        _cts?.Dispose();
        _sessionRefreshTimer.Dispose();
        _connectLock.Dispose();
    }

    /// <summary>
    /// API キーの有効性を確認する接続テスト。setup を送って setupComplete が返れば有効。
    /// 返す文言は <see cref="RedactApiKey"/> を通し、キーを含めない。
    /// </summary>
    public static async Task<(bool Success, string Message)> TestConnectionAsync(
        GeminiLiveConnectionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var apiKey = options.ApiKey;

        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "Gemini APIキーが設定されていません。");

        Uri uri;
        try
        {
            uri = BuildValidatedUri(apiKey);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            return (false, RedactApiKey(ex.Message, apiKey));
        }

        using var ws = new ClientWebSocket();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            await ws.ConnectAsync(uri, timeoutCts.Token).ConfigureAwait(false);
            await ws.SendAsync(BuildSetupMessage(options), WebSocketMessageType.Text, true, timeoutCts.Token)
                .ConfigureAwait(false);

            // setupComplete を受けるまで (10 秒以内) 受信を続ける。setup 以外のメッセージは読み飛ばし、
            // setupComplete が届かなければ成功にしない。
            using var message = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                message.SetLength(0);
                while (true)
                {
                    var result = await ws.ReceiveAsync(buffer.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return (false, RedactApiKey(
                            $"接続テスト中にサーバーが接続を閉じました（{ws.CloseStatus}: {LogFormatting.TruncateForLog(ws.CloseStatusDescription)}）。",
                            apiKey));
                    }
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > MaxMessageBytes)
                        return (false, "接続テストの応答が大きすぎるため中止しました。");
                    if (result.EndOfMessage) break;
                }

                var (kind, errorMessage) = InspectSetupResponse(message.GetBuffer().AsMemory(0, (int)message.Length));
                if (kind == SetupResponseKind.Error)
                    return (false, RedactApiKey($"APIエラー: {errorMessage}", apiKey));
                if (kind == SetupResponseKind.SetupComplete) break;
            }

            const string successMessage = "接続成功！Gemini APIキーは有効です。";

            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, closeCts.Token).ConfigureAwait(false);
            }
            catch { /* best effort close */ }

            return (true, successMessage);
        }
        catch (OperationCanceledException)
        {
            return (false, ct.IsCancellationRequested
                ? "接続テストをキャンセルしました。"
                : "通信タイムアウト: サーバーから10秒以内に setupComplete を受信できませんでした。接続先やプロキシ、回線の状態を確認してください。");
        }
        catch (Exception ex)
        {
            return (false, DescribeConnectionFailure(ex, apiKey));
        }
    }

    /// <summary>接続テストが setup への応答を読んだ結果の種別。</summary>
    internal enum SetupResponseKind
    {
        /// <summary>setup と無関係、または解釈できないメッセージ (読み飛ばす)。</summary>
        Other,
        SetupComplete,
        Error,
    }

    /// <summary>接続テストの受信 JSON が setupComplete か error かを判定する。解釈できないメッセージは <see cref="SetupResponseKind.Other"/>。</summary>
    internal static (SetupResponseKind Kind, string? ErrorMessage) InspectSetupResponse(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, s_jsonDocumentOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (SetupResponseKind.Other, null);

            if (root.TryGetProperty("setupComplete", out _))
                return (SetupResponseKind.SetupComplete, null);

            if (root.TryGetProperty("error", out var err))
            {
                var errorMessage = "不明なエラー";
                if (err.ValueKind == JsonValueKind.Object
                    && err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    errorMessage = m.GetString() ?? errorMessage;
                else if (err.ValueKind == JsonValueKind.String)
                    errorMessage = err.GetString() ?? errorMessage;
                return (SetupResponseKind.Error, errorMessage);
            }
        }
        catch (JsonException)
        {
            // 解釈できないメッセージは読み飛ばす。
        }
        return (SetupResponseKind.Other, null);
    }

    private async Task CleanupAsync()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        _sendChannel?.Writer.TryComplete();
        _sessionRefreshTimer.Change(Timeout.Infinite, Timeout.Infinite);

        var tasks = new List<Task>(3);
        if (_receiveTask != null) tasks.Add(_receiveTask);
        if (_sendTask != null) tasks.Add(_sendTask);
        if (_keepaliveTask != null) tasks.Add(_keepaliveTask);

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Logger.Warn("送受信ループ停止がタイムアウト (Gemini)");
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                Logger.Debug($"送受信ループ停止中の想定内例外 (Gemini): {ex.GetType().Name}");
            }
            catch (Exception ex)
            {
                LogException($"送受信ループ停止中の想定外例外 (Gemini): {ex.GetType().Name}", ex, isError: false);
            }
        }

        _receiveTask = null;
        _sendTask = null;
        _keepaliveTask = null;

        if (_ws is { State: WebSocketState.Open or WebSocketState.CloseReceived })
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, closeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                Logger.Debug($"WebSocket.CloseAsync 想定内例外 (Gemini): {ex.GetType().Name}");
            }
            catch (Exception ex)
            {
                LogException($"WebSocket.CloseAsync 想定外例外 (Gemini): {ex.GetType().Name}", ex, isError: false);
            }
        }

        _ws?.Dispose();
        _ws = null;
        cts?.Dispose();
        SetState(ConnectionState.Disconnected);
    }

    /// <summary>setupComplete 待ちを新しく用意する。接続ごとに 1 回、Connected 確定前に呼ぶ。</summary>
    internal TaskCompletionSource PrepareSetupHandshake()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _setupCompleteTcs = tcs;
        return tcs;
    }

    private void FaultSetupHandshake(Exception ex)
    {
        var tcs = _setupCompleteTcs;
        // 待つ側が既に抜けていても未観測の例外にしない。
        if (tcs is not null && tcs.TrySetException(ex)) _ = tcs.Task.Exception;
    }

    private async Task ConnectWebSocketAsync(CancellationToken ct)
    {
        // 新しい接続ごとに、直前の接続の出力音声の集計を確定させる (再接続をまたいだコストの過少計上を防ぐ)。
        RollOutputUsageToNextConnection();
        SetState(ConnectionState.Connecting);
        _ws?.Dispose();
        var ws = new ClientWebSocket();
        _ws = ws;
        // 半切断の検知。サーバー側の無通信切断 (120 秒) は別途 keepalive 音声で避ける。
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        var options = _options;

        try
        {
            if (string.IsNullOrWhiteSpace(options.ApiKey))
                throw new InvalidOperationException("Gemini APIキーが設定されていません。");

            // 資格情報を送る前に scheme・userinfo・host を検証する。URI は一切ログへ出さない。
            var uri = BuildValidatedUri(options.ApiKey);
            await ws.ConnectAsync(uri, ct).ConfigureAwait(false);
            Logger.Info("Gemini Live WebSocket 接続成功");

            var setupTcs = PrepareSetupHandshake();

            // 受信ループを先に起動して setupComplete を拾う。送信ループは Connected 確定後に起動する。
            _receiveTask = Task.Run(() => ReceiveLoopAsync(ws, ct), ct);

            await SendSetupAsync(ws, options, ct).ConfigureAwait(false);
            await WaitForSetupCompleteAsync(setupTcs.Task, ct).ConfigureAwait(false);

            // setup 待ちの間にサーバーが無言で閉じた場合に、死んだ socket を Connected にしない。
            if (ws.State != WebSocketState.Open)
                throw new InvalidOperationException("Gemini setup 中にサーバーが接続を閉じました (setupComplete 未受信)。");

            Interlocked.Exchange(ref _lastSendTickMs, Environment.TickCount64);
            SetState(ConnectionState.Connected);
            Logger.Info("Gemini Live setup 完了 (セッション確立)");

            // setup 完了から Connected 確定までの間に切断された場合、受信ループは Connecting 扱いで再接続を起動せず
            // 終了している。ここで拾わないと Connected のまま止まる。
            if (_state == ConnectionState.Connected && IsSessionDead(ws, _receiveTask))
            {
                if (options.MaxReconnectAttempts <= 0 || !_shouldReconnect)
                    throw new InvalidOperationException("Gemini セッション確立直後にサーバーが接続を閉じました。");

                Logger.Warn("Gemini setup 完了直後に切断を検知、再接続します");
                SetState(ConnectionState.Reconnecting);
                _ = Task.Run(() => TryReconnectAsync(), CancellationToken.None);
                return;
            }

            _sendTask = Task.Run(() => SendLoopAsync(ws, ct), ct);
            _keepaliveTask = Task.Run(() => KeepaliveLoopAsync(ws, ct), ct);

            // 再接続が有効なときだけ、上限 (60 分) 前の約 55 分でセッションを更新する。
            var refreshDueTime = options.MaxReconnectAttempts > 0
                ? SessionRefreshInterval
                : Timeout.InfiniteTimeSpan;
            _sessionRefreshTimer.Change(refreshDueTime, Timeout.InfiniteTimeSpan);

            // setup 完了まで成功したときだけ、次の障害に備えて試行回数を戻す。
            Interlocked.Exchange(ref _reconnectAttempts, 0);
        }
        catch (WebSocketException ex) when (ex.InnerException is HttpRequestException httpEx)
        {
            var kind = httpEx.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => OpenAIApiErrorKind.InvalidApiKey,
                System.Net.HttpStatusCode.Forbidden => OpenAIApiErrorKind.Forbidden,
                // 429 / 503 は公式が exponential backoff での再試行を案内する一時的な失敗。致命にはしない。
                System.Net.HttpStatusCode.TooManyRequests => OpenAIApiErrorKind.RateLimit,
                System.Net.HttpStatusCode.ServiceUnavailable => OpenAIApiErrorKind.ServiceUnavailable,
                _ => OpenAIApiErrorKind.Unknown,
            };
            var friendlyMsg = DescribeConnectionFailure(ex, options.ApiKey);
            LogException(friendlyMsg, ex, isError: true);
            if (kind != OpenAIApiErrorKind.Unknown)
            {
                var apiEx = new OpenAIApiException(
                    kind, friendlyMsg, RedactApiKey(ex.Message, options.ApiKey), GeminiOriginalLabel);
                // 401/403 など致命的な失敗は再接続しても回復しない。ネットワーク復帰で同じ無効キーを再試行させない。
                if (apiEx.IsFatal) _shouldReconnect = false;
                ErrorReceived?.Invoke(apiEx);
                SetState(apiEx.IsFatal ? ConnectionState.Failed : ConnectionState.Disconnected);
                throw apiEx;
            }
            var connectionError = WrapWebSocketException(ex, options.ApiKey);
            ErrorReceived?.Invoke(connectionError);
            SetState(ConnectionState.Disconnected);
            throw connectionError;
        }
        catch (OpenAIApiException)
        {
            // setup が Gemini の error で終了した。ProcessMessage が通知と致命判定を済ませているので二重通知しない。
            throw;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                // 利用者の停止による中断は失敗として通知しない。
                SetState(ConnectionState.Disconnected);
                throw;
            }
            if (ex is InvalidOperationException && !ContainsSecret(ex, options.ApiKey))
            {
                // このクラス自身が投げた、キーを含まない説明つきの失敗。
                Logger.Error(ex.Message);
                ErrorReceived?.Invoke(ex);
                SetState(ConnectionState.Disconnected);
                throw;
            }
            var connectionError = WrapConnectionError(ex, options.ApiKey);
            LogException(connectionError.Message, ex, isError: true);
            ErrorReceived?.Invoke(connectionError);
            SetState(ConnectionState.Disconnected);
            throw connectionError;
        }
    }

    /// <summary>受信ループが終了しているか、socket が Open でない (setup 完了直後の切断の検知用)。</summary>
    internal static bool IsSessionDead(WebSocket ws, Task? receiveTask)
        => ws.State != WebSocketState.Open || receiveTask is { IsCompleted: true };

    /// <summary>setup メッセージの JSON を組み立てる。transcription は setup 直下、translationConfig は generationConfig 内。</summary>
    internal static byte[] BuildSetupMessage(GeminiLiveConnectionOptions options)
    {
        var setup = new
        {
            setup = new
            {
                model = ModelName,
                generationConfig = new
                {
                    responseModalities = new[] { "AUDIO" },
                    translationConfig = new
                    {
                        targetLanguageCode = MapToGeminiLanguageCode(options.OutputLanguage),
                        echoTargetLanguage = options.EchoTargetLanguage,
                    },
                },
                // 字幕には出力側の書き起こしだけを使う (inputAudioTranscription は要求しない)。
                outputAudioTranscription = new { },
            },
        };
        return JsonSerializer.SerializeToUtf8Bytes(setup);
    }

    private static async Task SendSetupAsync(ClientWebSocket ws, GeminiLiveConnectionOptions options, CancellationToken ct)
    {
        Logger.Info($"Gemini Live setup 送信: model='{ModelName}' targetLang='{MapToGeminiLanguageCode(options.OutputLanguage)}' echo={options.EchoTargetLanguage}");
        await ws.SendAsync(BuildSetupMessage(options), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    // setupComplete を最大 10 秒待つ。タイムアウトは接続失敗として扱う (応答のないセッションへ音声を流さない)。
    // timeout はテストで短縮するための引数 (製品経路は既定の 10 秒)。
    internal static async Task WaitForSetupCompleteAsync(
        Task setupCompleteTask, CancellationToken ct, TimeSpan? timeout = null)
    {
        var limit = timeout ?? SetupTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(limit);
        try
        {
            await setupCompleteTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Gemini の setupComplete を {limit.TotalSeconds:F0} 秒以内に受信できませんでした。接続先やプロキシ、回線の状態を確認してください。");
        }
    }

    private static string ResolveLang(string? lang)
        => string.IsNullOrWhiteSpace(lang) ? "ja" : lang;

    // 現行 UI の言語コードを Gemini Live Translate の BCP-47 へ写像する。
    // zh / pt は variant (zh-Hans / zh-Hant, pt-BR / pt-PT) が必要なため、簡体・ブラジルを既定にする。
    private static readonly Dictionary<string, string> GeminiLanguageCodeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "zh-Hans",
        ["pt"] = "pt-BR",
    };

    internal static string MapToGeminiLanguageCode(string? lang)
    {
        var resolved = ResolveLang(lang);
        return GeminiLanguageCodeMap.TryGetValue(resolved, out var mapped) ? mapped : resolved;
    }

    // Gemini error 用の日本語補助メッセージ。OpenAIApiException.FriendlyMessageFor は OpenAI の案内 URL を含むため使わない。
    internal static string GeminiFriendlyMessageFor(OpenAIApiErrorKind kind, string originalMessage) => kind switch
    {
        OpenAIApiErrorKind.QuotaExceeded =>
            "Gemini API のクォータ / 課金上限を超過しました。 Google Cloud / AI Studio で課金設定・残量を確認してください (https://console.cloud.google.com/billing)。",
        OpenAIApiErrorKind.InvalidApiKey =>
            "Gemini API キーが無効です。 設定画面で正しいキーを入力するか、 Google AI Studio で再発行してください (https://aistudio.google.com/app/apikey)。",
        OpenAIApiErrorKind.RateLimit =>
            "Gemini API のレート制限に達しました。 しばらく待ってから再試行してください。",
        OpenAIApiErrorKind.ServiceUnavailable =>
            "Gemini API のサーバーが一時的に利用できません。 しばらく待ってから再試行してください。",
        OpenAIApiErrorKind.Forbidden =>
            "Gemini API へのアクセス権限がありません。 モデル (gemini-4-live-translate) の利用可否や API の有効化状況を確認してください。",
        OpenAIApiErrorKind.BadRequest =>
            "Gemini API リクエストが不正でした。 翻訳先の言語設定を確認してください。",
        _ => string.IsNullOrWhiteSpace(originalMessage)
            ? "Gemini API から不明なエラーが返されました。"
            : $"Gemini API エラー: {originalMessage}",
    };

    // Gemini error を種別へ分類する。数値 code より gRPC status (google.rpc.Code 由来) を優先し、
    // PERMISSION_DENIED / UNAUTHENTICATED を致命として拾う。RESOURCE_EXHAUSTED (429) は一時的なレート制限も含むため、
    // 文言にクォータ / 課金が含まれるときだけ致命の QuotaExceeded とし、それ以外は再試行する RateLimit にする。
    // UNAVAILABLE / DEADLINE_EXCEEDED は一時的なサーバー側の問題 (ServiceUnavailable)。status 不明時は OpenAI 分類へ委譲する。
    internal static OpenAIApiErrorKind ClassifyGeminiError(string? message, string? code, string? status)
    {
        var s = status?.Trim() ?? string.Empty;
        if (s.Equals("UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase))
            return OpenAIApiErrorKind.InvalidApiKey;
        if (s.Equals("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase))
            return OpenAIApiErrorKind.Forbidden;
        if (s.Equals("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase))
            return MentionsQuotaOrBilling(message) ? OpenAIApiErrorKind.QuotaExceeded : OpenAIApiErrorKind.RateLimit;
        if (s.Equals("INVALID_ARGUMENT", StringComparison.OrdinalIgnoreCase)
            || s.Equals("FAILED_PRECONDITION", StringComparison.OrdinalIgnoreCase)
            || s.Equals("NOT_FOUND", StringComparison.OrdinalIgnoreCase))
            return OpenAIApiErrorKind.BadRequest;
        if (s.Equals("UNAVAILABLE", StringComparison.OrdinalIgnoreCase)
            || s.Equals("DEADLINE_EXCEEDED", StringComparison.OrdinalIgnoreCase))
            return OpenAIApiErrorKind.ServiceUnavailable;
        return OpenAIApiException.Classify(message, string.IsNullOrEmpty(s) ? code : $"{code} {s}");
    }

    // クォータ / 課金の上限超過を示す文言か ("exceeded your current quota" は quota を含む)。
    private static bool MentionsQuotaOrBilling(string? message)
        => !string.IsNullOrEmpty(message)
           && (message.Contains("quota", StringComparison.OrdinalIgnoreCase)
               || message.Contains("billing", StringComparison.OrdinalIgnoreCase));

    /// <summary>keepalive 用の無音を送るべきか。最後の送信から間隔以上経っていれば true。時刻は呼び出し側が渡す。</summary>
    internal static bool ShouldSendKeepalive(long lastSendTickMs, long nowTickMs, long intervalMs = KeepaliveIntervalMs)
        => nowTickMs >= lastSendTickMs && nowTickMs - lastSendTickMs >= intervalMs;

    /// <summary><c>realtimeInput.audio</c> メッセージの JSON を組み立てる (data は base64)。</summary>
    internal static byte[] BuildAudioMessage(ReadOnlySpan<byte> pcm16)
    {
        var bufferWriter = new ArrayBufferWriter<byte>(pcm16.Length * 4 / 3 + 128);
        using var jsonWriter = new Utf8JsonWriter(bufferWriter);
        WriteAudioMessage(jsonWriter, pcm16);
        jsonWriter.Flush();
        return bufferWriter.WrittenSpan.ToArray();
    }

    // {"realtimeInput":{"audio":{"data":"<base64>","mimeType":"audio/pcm;rate=16000"}}}
    private static void WriteAudioMessage(Utf8JsonWriter jsonWriter, ReadOnlySpan<byte> pcm16)
    {
        jsonWriter.WriteStartObject();
        jsonWriter.WriteStartObject("realtimeInput"u8);
        jsonWriter.WriteStartObject("audio"u8);
        jsonWriter.WriteBase64String("data"u8, pcm16);
        jsonWriter.WriteString("mimeType"u8, AudioMimeType);
        jsonWriter.WriteEndObject();
        jsonWriter.WriteEndObject();
        jsonWriter.WriteEndObject();
    }

    private async Task SendLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        // string / byte[] の中間確保を避け、Utf8JsonWriter でループ間再利用のバッファへ直接書く。
        var bufferWriter = new ArrayBufferWriter<byte>(initialCapacity: 8192);
        var jsonWriter = new Utf8JsonWriter(bufferWriter, new JsonWriterOptions { SkipValidation = true });
        // キューに溜まった複数チャンクを連結して 1 回の送信にまとめ、遅延時の追いつきを速くする。
        var audioBatch = new ArrayBufferWriter<byte>(initialCapacity: 16384);
        var channel = _sendChannel!;

        try
        {
            await foreach (var firstChunk in channel.Reader.ReadAllAsync(ct))
            {
                if (ws.State != WebSocketState.Open) continue;

                SendBatchDrainer.Drain(audioBatch, firstChunk, channel.Reader);

                bufferWriter.ResetWrittenCount();
                jsonWriter.Reset(bufferWriter);
                WriteAudioMessage(jsonWriter, audioBatch.WrittenSpan);
                await jsonWriter.FlushAsync(ct).ConfigureAwait(false);

                await _wsSendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await ws.SendAsync(bufferWriter.WrittenMemory, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
                finally
                {
                    _wsSendLock.Release();
                }
                Interlocked.Exchange(ref _lastSendTickMs, Environment.TickCount64);
                // 送信した PCM16 (16 kHz mono, 2 byte/sample) のサンプル数を累積する。
                Interlocked.Add(ref _totalAudioInputSamples16kHz, audioBatch.WrittenCount / 2);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            var connectionError = WrapConnectionError(ex, _options.ApiKey);
            LogException($"Gemini WebSocket 送信ループエラー: {connectionError.Message}", ex, isError: true);
            ErrorReceived?.Invoke(connectionError);
        }
        finally
        {
            await jsonWriter.DisposeAsync().ConfigureAwait(false);
        }
    }

    // 無通信 120 秒の切断を避けるため、最後の送信から約 60 秒で無音 PCM を送る。
    // 実音の統計・デバッグ録音には含めない (SendAudio / チャネルを通さず直接送る)。
    private async Task KeepaliveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var message = BuildAudioMessage(new byte[KeepaliveSilenceBytes]);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(KeepaliveCheckMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!ReferenceEquals(ws, _ws) || ws.State != WebSocketState.Open || _state != ConnectionState.Connected)
                    continue;
                if (!ShouldSendKeepalive(Interlocked.Read(ref _lastSendTickMs), Environment.TickCount64))
                    continue;

                await _wsSendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await ws.SendAsync(message, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
                finally
                {
                    _wsSendLock.Release();
                }
                Interlocked.Exchange(ref _lastSendTickMs, Environment.TickCount64);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // 送信失敗は受信ループの切断検知と再接続に任せ、ここでは記録だけ行う。
            LogException($"Gemini keepalive 送信失敗: {ex.GetType().Name}", ex, isError: false);
        }
    }

    // 一度大きなメッセージ (出力音声) を受信しても内部バッファを抱え続けない。
    private const int MessageStreamCapacityThreshold = 256 * 1024;
    // 異常に大きなメッセージによるメモリ消費を防ぐ上限。
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        var messageStream = new MemoryStream();
        // サーバーが閉じた理由。setup 中の close を利用者へ伝えるために保持する。
        WebSocketCloseStatus? closeStatus = null;
        string? closeDescription = null;

        try
        {
            while (!ct.IsCancellationRequested && ReferenceEquals(ws, _ws) && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                // 切断・再接続と競合した旧セッションの受信は新しい出力へ流さない。
                if (ct.IsCancellationRequested || !ReferenceEquals(ws, _ws)) break;

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // ValueWebSocketReceiveResult は終了コードを持たないため、ws の値を使う。
                    closeStatus = ws.CloseStatus;
                    closeDescription = ws.CloseStatusDescription;
                    // 1008 (無通信) などの原因を診断できるよう、終了コードと理由を残す。
                    Logger.Warn($"Gemini WebSocket サーバーからクローズ受信: status={ws.CloseStatus} reason='{RedactApiKey(LogFormatting.TruncateForLog(ws.CloseStatusDescription), _options.ApiKey)}'");
                    break;
                }

                messageStream.Write(buffer, 0, result.Count);
                if (messageStream.Length > MaxMessageBytes)
                    throw new InvalidOperationException("Gemini から受信したメッセージが上限サイズを超えました。");
                if (!result.EndOfMessage) continue;

                // Gemini の JSON は Binary フレームで届くことがあるため、フレーム種別は見ずに本文を解釈する。
                ProcessMessage(messageStream.GetBuffer().AsMemory(0, (int)messageStream.Length));
                messageStream.SetLength(0);

                if (messageStream.Capacity > MessageStreamCapacityThreshold)
                {
                    messageStream.Dispose();
                    messageStream = new MemoryStream();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            var connectionError = WrapWebSocketException(ex, _options.ApiKey);
            LogException($"Gemini WebSocket 受信エラー: {connectionError.Message}", ex, isError: false);
            // setup 中の失敗は接続処理 (ConnectWebSocketAsync) が 1 回だけ通知するため、ここでは通知しない。
            if (!ct.IsCancellationRequested && !FaultSetupIfConnecting(connectionError))
                ErrorReceived?.Invoke(connectionError);
        }
        catch (Exception ex)
        {
            LogException("Gemini WebSocket 受信ループ予期しないエラー", ex, isError: true);
            if (!ct.IsCancellationRequested)
            {
                var notification = SanitizeForNotification(ex, _options.ApiKey);
                if (!FaultSetupIfConnecting(notification))
                    ErrorReceived?.Invoke(notification);
            }
        }
        finally
        {
            messageStream.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (ct.IsCancellationRequested || !ReferenceEquals(ws, _ws)) return;

        // setup 完了前に閉じられた場合は、接続処理 (ConnectAsync / 再接続ループ) に失敗として返す。
        // ここから再接続を起動すると、進行中の接続試行と競合する。
        if (_state == ConnectionState.Connecting)
        {
            HandleCloseDuringSetup(closeStatus, closeDescription);
            return;
        }

        // サーバー主導のクローズでは state が Connected のまま残るため、Reconnecting に倒してから再接続する。
        if (_shouldReconnect && _state == ConnectionState.Connected)
            SetState(ConnectionState.Reconnecting);
        _ = Task.Run(() => TryReconnectAsync(), CancellationToken.None);
    }

    /// <summary>
    /// 接続中 (setup 待ち) の失敗を、通知ではなく setup 待ちの失敗として接続処理へ渡す。
    /// 接続処理が失敗を 1 回だけ通知するため、受信ループからの二重通知を防ぐ。接続中でなければ何もせず false。
    /// </summary>
    internal bool FaultSetupIfConnecting(Exception ex)
    {
        if (_state != ConnectionState.Connecting) return false;
        FaultSetupHandshake(ex);
        return true;
    }

    /// <summary>
    /// setup 完了前にサーバーが接続を閉じたときの処理。閉じた理由 (キーは伏せる) を例外の文言に入れて接続処理へ渡す。
    /// 理由が致命的 (キー無効・権限・クォータ) と分類できるときは <see cref="OpenAIApiException"/> として通知し、再接続を止める。
    /// </summary>
    internal void HandleCloseDuringSetup(WebSocketCloseStatus? status, string? description)
    {
        var apiKey = _options.ApiKey;
        var reason = RedactApiKey(LogFormatting.TruncateForLog(description), apiKey);
        var code = status is null ? null : ((int)status.Value).ToString(System.Globalization.CultureInfo.InvariantCulture);

        var kind = ClassifyGeminiError(reason, code, null);
        if (kind is OpenAIApiErrorKind.QuotaExceeded or OpenAIApiErrorKind.InvalidApiKey or OpenAIApiErrorKind.Forbidden)
        {
            ReportApiError(kind, reason, code ?? string.Empty, null);
            return;
        }

        var detail = status is null && string.IsNullOrEmpty(reason)
            ? string.Empty
            : $"（{status}: {reason}）";
        FaultSetupHandshake(new InvalidOperationException(
            $"Gemini setup 中にサーバーが接続を閉じました (setupComplete 未受信){detail}。"));
    }

    // 深ネスト JSON による攻撃を防ぐ MaxDepth 制限。
    private static readonly JsonDocumentOptions s_jsonDocumentOptions = new() { MaxDepth = 32 };

    /// <summary>受信 JSON 1 件を処理する。テストからは本物の WebSocket を介さず直接 JSON を渡す。</summary>
    internal void ProcessMessage(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, s_jsonDocumentOptions);
            var root = doc.RootElement;
            // 配列・プリミティブの root は無視する (以降の TryGetProperty が例外になるため)。
            if (root.ValueKind != JsonValueKind.Object) return;

            foreach (var prop in root.EnumerateObject())
            {
                LogFirstSighting(prop.Name);
                break;
            }

            // 1 つのメッセージに serverContent と usageMetadata が同居し得るため、排他にせず順に処理する。
            if (root.TryGetProperty("setupComplete", out _))
            {
                _setupCompleteTcs?.TrySetResult();
            }

            if (root.TryGetProperty("serverContent", out var serverContent)
                && serverContent.ValueKind == JsonValueKind.Object)
            {
                ProcessServerContent(serverContent);
            }

            if (root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                TryAccumulateUsage(usage);
            }

            // goAway: 切断の約 50 秒前の予告。再接続が有効なときだけ即座に予定更新する。
            if (root.TryGetProperty("goAway", out _))
            {
                RequestSessionRefresh("goAway 受信");
            }

            if (root.TryGetProperty("error", out var err))
            {
                ProcessError(err);
            }
        }
        catch (JsonException ex)
        {
            Logger.Warn("Gemini JSON パースエラー", ex);
        }
    }

    private void ProcessServerContent(JsonElement serverContent)
    {
        // 翻訳テキストは outputTranscription.text を常に delta として流す。
        // 句点分割・最大文字数・idle 確定はパイプライン側が担当する。
        // ⚠️ 増分か累積かは実機で要確認 (累積なら前回 text との差分化が必要)。
        if (serverContent.TryGetProperty("outputTranscription", out var outTr)
            && outTr.ValueKind == JsonValueKind.Object
            && outTr.TryGetProperty("text", out var textEl)
            && textEl.ValueKind == JsonValueKind.String)
        {
            var text = textEl.GetString();
            if (!string.IsNullOrEmpty(text))
            {
                var count = Interlocked.Increment(ref _totalDeltaCount);
                if (LogFormatting.ShouldLogAtCount(count))
                    Logger.Info($"Gemini outputTranscription #{count}: '{LogFormatting.TruncateForLog(text, 20)}' 長={text.Length}");
                TranscriptDeltaReceived?.Invoke(text);
            }
        }

        // 出力音声 (modelTurn の inlineData) は字幕では使わず、コスト見積もり用に長さだけ集計して捨てる。
        if (serverContent.TryGetProperty("modelTurn", out var modelTurn)
            && modelTurn.ValueKind == JsonValueKind.Object
            && modelTurn.TryGetProperty("parts", out var parts)
            && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("inlineData", out var inline)
                    && inline.ValueKind == JsonValueKind.Object
                    && inline.TryGetProperty("data", out var data)
                    && data.ValueKind == JsonValueKind.String)
                {
                    var bytes = InlineDataDecodedLength(data);
                    if (bytes > 0)
                    {
                        lock (_outputUsageLock) _currentConnectionOutputAudioBytes += bytes;
                    }
                }
            }
        }

        // turnComplete: 1 発話の区切り。空の completed を流して未確定分の確定を促す。
        if (serverContent.TryGetProperty("turnComplete", out var tc) && tc.ValueKind == JsonValueKind.True)
        {
            TranscriptCompleted?.Invoke("");
        }
    }

    /// <summary>base64 文字列をデコードせずに、復号後のバイト数を求める。</summary>
    internal static long Base64DecodedLength(string base64)
    {
        if (base64.Length == 0) return 0;
        var padding = 0;
        if (base64[^1] == '=') padding++;
        if (base64.Length > 1 && base64[^2] == '=') padding++;
        return (long)base64.Length * 3 / 4 - padding;
    }

    /// <summary>base64 の UTF-8 バイト列 (両端の引用符を除く) をデコードせずに、復号後のバイト数を求める。</summary>
    internal static long Base64DecodedLength(ReadOnlySpan<byte> base64Utf8)
    {
        if (base64Utf8.Length == 0) return 0;
        var padding = 0;
        if (base64Utf8[^1] == (byte)'=') padding++;
        if (base64Utf8.Length > 1 && base64Utf8[^2] == (byte)'=') padding++;
        return (long)base64Utf8.Length * 3 / 4 - padding;
    }

    /// <summary>
    /// JSON 文字列要素の base64 の復号後バイト数を求める。escape を含まなければ string を作らず生の UTF-8 のまま数え、
    /// escape を含む場合だけ <see cref="JsonElement.GetString"/> へ戻る。span は呼び出し中だけ使い、保持しない。
    /// </summary>
    private static long InlineDataDecodedLength(JsonElement data)
    {
        var raw = JsonMarshal.GetRawUtf8Value(data);
        if (raw.Length >= 2 && raw.IndexOf((byte)'\\') < 0)
            return Base64DecodedLength(raw[1..^1]);

        var encoded = data.GetString();
        return string.IsNullOrEmpty(encoded) ? 0 : Base64DecodedLength(encoded);
    }

    // usageMetadata の出力音声トークンを best-effort で拾う。同一接続内の報告値は累積とみなして最大値を採り、
    // 接続をまたぐ分は RollOutputUsageToNextConnection で確定済み合計へ足す。
    // ⚠️ 形式 (responseTokensDetails の modality / tokenCount) と累積か否かは実機で要確認。
    private void TryAccumulateUsage(JsonElement usage)
    {
        if (!usage.TryGetProperty("responseTokensDetails", out var details) || details.ValueKind != JsonValueKind.Array)
            return;

        long audioTokens = 0;
        foreach (var detail in details.EnumerateArray())
        {
            if (detail.ValueKind == JsonValueKind.Object
                && detail.TryGetProperty("modality", out var modality)
                && modality.ValueKind == JsonValueKind.String
                && string.Equals(modality.GetString(), "AUDIO", StringComparison.OrdinalIgnoreCase)
                && detail.TryGetProperty("tokenCount", out var tokenCount)
                && tokenCount.TryGetInt64(out var tokens) && tokens > 0)
            {
                audioTokens += tokens;
            }
        }
        if (audioTokens <= 0) return;

        lock (_outputUsageLock)
        {
            if (audioTokens > _currentConnectionServerReportedTokens)
                _currentConnectionServerReportedTokens = audioTokens;
        }
    }

    private void ProcessError(JsonElement err)
    {
        var apiKey = _options.ApiKey;
        var originalMessage = "Unknown error";
        var code = "";
        string? status = null;
        if (err.ValueKind == JsonValueKind.Object)
        {
            if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                originalMessage = m.GetString() ?? originalMessage;
            if (err.TryGetProperty("code", out var c))
                code = c.ToString();
            if (err.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                status = st.GetString();
        }
        else if (err.ValueKind == JsonValueKind.String)
        {
            originalMessage = err.GetString() ?? originalMessage;
        }
        originalMessage = RedactApiKey(originalMessage, apiKey);

        // gRPC status を種別判定に含める。含めないと PERMISSION_DENIED が非致命に倒れ、再接続を続けてしまう。
        var kind = ClassifyGeminiError(originalMessage, code, status);
        ReportApiError(kind, originalMessage, code, status);
    }

    // Gemini の error (サーバー通知・setup 中の close の理由) を通知し、致命なら再接続を止めて setup 待ちを失敗させる。
    private OpenAIApiException ReportApiError(OpenAIApiErrorKind kind, string originalMessage, string code, string? status)
    {
        var apiKey = _options.ApiKey;
        var friendly = RedactApiKey(GeminiFriendlyMessageFor(kind, originalMessage), apiKey);
        var ex = new OpenAIApiException(kind, friendly, originalMessage, GeminiOriginalLabel);
        Logger.Error($"Gemini API エラー (kind={kind} code='{code}' status='{status}'): {LogFormatting.TruncateForLog(originalMessage)}");

        if (ex.IsFatal)
        {
            Logger.Warn($"Gemini API 致命的エラー検知 ({kind}) — 自動再接続を停止して Failed 状態に倒します");
            _shouldReconnect = false;
        }

        // 具体的な原因を先に通知し、Failed の汎用切断通知に置き換えられないようにする。
        ErrorReceived?.Invoke(ex);
        if (ex.IsFatal) SetState(ConnectionState.Failed);
        // setup 待ちを error で失敗させる。待たせるとタイムアウトまで進み、拒否済みセッションへ音声を送る事故になる。
        FaultSetupHandshake(ex);
        return ex;
    }

    private void LogFirstSighting(string eventType)
    {
        bool isFirst;
        lock (_seenEventTypesLock)
        {
            isFirst = _seenEventTypes.Count < MaxSeenEventTypes && _seenEventTypes.Add(eventType);
        }
        if (isFirst)
            Logger.Info($"Gemini Live event 初見: '{LogFormatting.TruncateForLog(eventType, 40)}'");
    }

    /// <summary>テスト用: 接続済みの状態を作る (実接続なし)。予定更新・再接続の判定を検証するために使う。</summary>
    internal void AttachConnectedSessionForTest(
        GeminiLiveConnectionOptions options, ConnectionState state = ConnectionState.Connected)
    {
        _options = options;
        _shouldReconnect = true;
        SetState(state);
    }

    /// <summary>
    /// 予定更新 (55 分タイマー・goAway) を要求する。再接続を許可しない設定、停止済み、未接続のときは何もしない。
    /// 再接続カウンタを戻し、初回の待機なしで新セッションへ張り替える。
    /// </summary>
    internal bool RequestSessionRefresh(string reason)
    {
        if (_options.MaxReconnectAttempts <= 0 || !_shouldReconnect || _state != ConnectionState.Connected)
            return false;

        Logger.Info($"Gemini セッション予定更新を開始します ({reason})");
        Interlocked.Increment(ref _sessionRefreshRequestCount);
        Interlocked.Exchange(ref _reconnectAttempts, 0);
        SetState(ConnectionState.Reconnecting);
        var runner = ReconnectRunner;
        _ = Task.Run(() => runner is null ? TryReconnectAsync(skipInitialDelay: true) : runner(true), CancellationToken.None);
        return true;
    }

    private void OnSessionRefreshTimerElapsed(object? state)
        => RequestSessionRefresh($"約 {SessionRefreshInterval.TotalMinutes:F0} 分経過");

    private async Task TryReconnectAsync(bool skipInitialDelay = false)
    {
        // 複数経路から同時に呼ばれても 1 つだけが実行される。
        if (Interlocked.CompareExchange(ref _reconnectInFlight, 1, 0) != 0)
            return;

        try
        {
            while (_shouldReconnect
                   && _state != ConnectionState.Connected
                   && _state != ConnectionState.Failed)
            {
                var options = _options;
                var currentAttempt = Interlocked.Increment(ref _reconnectAttempts);
                if (currentAttempt > options.MaxReconnectAttempts)
                {
                    Logger.Error($"Gemini 再接続上限 ({options.MaxReconnectAttempts}) 到達");
                    _shouldReconnect = false;
                    SetState(ConnectionState.Failed);
                    ErrorReceived?.Invoke(new InvalidOperationException(
                        $"再接続の上限（{options.MaxReconnectAttempts}回）に達しました。接続を確認してください。"));
                    return;
                }

                SetState(ConnectionState.Reconnecting);
                var baseDelay = ReconnectBackoff.ComputeBaseDelayMs(currentAttempt, options.ReconnectDelayMs);
                var delay = ReconnectBackoff.ApplyJitter(baseDelay, Random.Shared.NextDouble());
                // 予定更新の初回は障害回復待ちが不要。失敗後の再試行は通常の backoff を使う。
                if (skipInitialDelay)
                {
                    delay = 0;
                    skipInitialDelay = false;
                }
                Logger.Info($"Gemini 再接続試行 {currentAttempt}/{options.MaxReconnectAttempts}（{delay}ms 後、base={baseDelay}ms）");

                var ct = _cts?.Token ?? CancellationToken.None;
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }

                if (!_shouldReconnect) return;

                try
                {
                    await _connectLock.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                try
                {
                    if (!_shouldReconnect) return;
                    if (_state == ConnectionState.Connected) return;

                    await CleanupAsync().ConfigureAwait(false);

                    _cts = new CancellationTokenSource();
                    _sendChannel = CreateSendChannel();

                    await ConnectWebSocketAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    LogException("Gemini 再接続失敗", ex, isError: false);
                    // 失敗しても次の試行へ進む。
                }
                finally
                {
                    _connectLock.Release();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconnectInFlight, 0);
        }
    }

    private void SetState(ConnectionState state)
    {
        _state = state;
        StateChanged?.Invoke(state);
    }

    // ───────── API キーの秘匿 ─────────

    /// <summary>
    /// 文字列中の <c>key=</c> の値 (API キー) を伏せる。<paramref name="apiKey"/> が分かるときは、
    /// その値そのもの (URL エスケープ後を含む) も伏せる。ErrorReceived・接続テストの文言・ログ・例外メッセージは必ず通す。
    /// </summary>
    internal static string RedactApiKey(string? text, string? apiKey = null)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var result = text;
        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= 4)
        {
            result = result.Replace(apiKey, RedactedValue, StringComparison.Ordinal);
            var escaped = Uri.EscapeDataString(apiKey);
            if (!string.Equals(escaped, apiKey, StringComparison.Ordinal))
                result = result.Replace(escaped, RedactedValue, StringComparison.Ordinal);
        }

        const string marker = "key=";
        var sb = new StringBuilder(result.Length);
        var pos = 0;
        while (pos < result.Length)
        {
            var found = result.IndexOf(marker, pos, StringComparison.OrdinalIgnoreCase);
            if (found < 0) break;

            var valueStart = found + marker.Length;
            // "monkey=" のような別の語の一部は対象にしない。
            if (found > 0 && IsKeyNameChar(result[found - 1]))
            {
                sb.Append(result, pos, valueStart - pos);
                pos = valueStart;
                continue;
            }

            var end = valueStart;
            while (end < result.Length && IsKeyValueChar(result[end])) end++;
            sb.Append(result, pos, valueStart - pos).Append(RedactedValue);
            pos = end;
        }
        sb.Append(result, pos, result.Length - pos);
        return sb.ToString();
    }

    // "api_key=" や "x-api-key=" の区切り文字 (_ -) は別の語とみなさず、伏せる対象にする。
    private static bool IsKeyNameChar(char c) => char.IsLetterOrDigit(c);

    private static bool IsKeyValueChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '%' or '.' or '~' or '*';

    /// <summary>利用者向けの接続失敗の文言 (OpenAI 側と同じ分類) を作り、API キーを伏せる。</summary>
    internal static string DescribeConnectionFailure(Exception ex, string? apiKey)
        => RedactApiKey(OpenAIRealtimeClient.DescribeConnectionError(ex), apiKey);

    /// <summary>キーを含まない WebSocketException へ包み直す。元の例外のチェーンにキーがあれば内部例外へ残さない。</summary>
    internal static WebSocketException WrapWebSocketException(WebSocketException ex, string? apiKey)
        => new(ex.WebSocketErrorCode, DescribeConnectionFailure(ex, apiKey), SafeInner(ex, apiKey));

    /// <summary>キーを含まない InvalidOperationException へ包み直す。元の例外のチェーンにキーがあれば内部例外へ残さない。</summary>
    internal static InvalidOperationException WrapConnectionError(Exception ex, string? apiKey)
        => new(DescribeConnectionFailure(ex, apiKey), SafeInner(ex, apiKey));

    /// <summary>ErrorReceived へ渡す例外。チェーンのどこかにキーがあれば、伏せた文言の例外へ置き換える。</summary>
    internal static Exception SanitizeForNotification(Exception ex, string? apiKey)
        => ContainsSecret(ex, apiKey) ? new InvalidOperationException(RedactApiKey(ex.Message, apiKey)) : ex;

    // 例外チェーンのどこかのメッセージにキーが含まれるか。
    internal static bool ContainsSecret(Exception ex, string? apiKey)
    {
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
        {
            var message = cause.Message;
            if (!string.Equals(RedactApiKey(message, apiKey), message, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // キーを含む例外は内部例外として保持しない (通知を受け取る側がログへ出してもキーが漏れないようにする)。
    internal static Exception? SafeInner(Exception ex, string? apiKey)
        => ContainsSecret(ex, apiKey) ? null : ex;

    // 例外オブジェクトをそのままログへ渡すと内部例外のメッセージ経由でキーが出る場合があるため、安全なときだけ渡す。
    private void LogException(string message, Exception ex, bool isError)
    {
        var safeMessage = RedactApiKey(message, _options.ApiKey);
        var safeException = SafeInner(ex, _options.ApiKey);
        if (isError)
        {
            if (safeException is null) Logger.Error(safeMessage);
            else Logger.Error(safeMessage, safeException);
        }
        else
        {
            if (safeException is null) Logger.Warn(safeMessage);
            else Logger.Warn(safeMessage, safeException);
        }
    }
}
