using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using RealTimeTranslator.Core.Interfaces;
using RealTimeTranslator.Core.Models;
using RealTimeTranslator.Core.Services;
using RealTimeTranslator.UI.Services;

namespace RealTimeTranslator.UI.ViewModels;

/// <summary>
/// メインウィンドウのViewModel
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    private bool _disposed;

    private readonly ITranslationPipelineService _pipelineService;
    private readonly IAudioCaptureService _audioCaptureService;
    // プレビュー専用レベルモニタ (「開始」前に選択プロセスの音量をメーター表示する。 OpenAI 非送信)。
    private readonly IAudioLevelMonitor _levelMonitor;
    private readonly OverlayViewModel _overlayViewModel;
    private AppSettings _settings;
    private readonly IUpdateService _updateService;
    private readonly SettingsViewModel _settingsViewModel;
    // rere B1-003 完遂: DPAPI 復号は ISettingsService 経由に統一 (Service Locator アンチパターン解消)。
    private readonly ISettingsService _settingsService;
    // 翻訳ログタブ用 ViewModel。 OnSubtitleGenerated で確定字幕が来るたびに AddEntry を呼んで永続化 + UI 反映する。
    private readonly TranslationLogViewModel _translationLogViewModel;
    // 翻訳ログ用のセッション ID (Start 押下ごとに発行される短縮 Guid)。
    // 「どのセッションの翻訳か」を ADV ログで判別できるようにするため。
    private string _currentSessionId = string.Empty;
    // 走行中セッションの再開要否を判定するための OpenAI 実効設定スナップショット。
    private string _lastActiveConfigSignature;
    private readonly IDisposable? _settingsChangeSubscription;
    private readonly System.Threading.Lock _cancellationLock = new();
    private CancellationTokenSource? _processingCancellation;
    private int _unexpectedCaptureStopInFlight;
    // プレビューモニタが現在計測中のプロセス ID。 同一プロセス再選択時に無駄な Stop/Start を避けるため。
    // 「更新」ボタンで RestoreLastSelectedProcess が同じプロセスを再選択しても再起動しない (フリーズ予防)。
    private int _previewMonitorProcessId;

    [ObservableProperty]
    public partial ObservableCollection<ProcessInfo> Processes { get; set; } = new();

    [ObservableProperty]
    public partial ProcessInfo? SelectedProcess { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "停止中";

    [ObservableProperty]
    public partial IBrush StatusColor { get; set; } = Brushes.Gray;

    [ObservableProperty]
    public partial double ProcessingLatency { get; set; }

    [ObservableProperty]
    public partial double TranslationLatency { get; set; }

    /// <summary>
    /// OpenAI API キーが設定済みかどうか（空白のみは未設定扱い）。
    /// 未設定だと CanStart が常に false になり、UI 側で警告メッセージを表示する。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial bool IsApiKeyConfigured { get; set; }

    /// <summary>未設定警告に出す文言 (選択中の字幕プロバイダーに合わせる)。</summary>
    [ObservableProperty]
    public partial string ApiKeyMissingMessage { get; set; } = "OpenAI API キーが未設定です。";

    /// <summary>
    /// バージョンタブの「更新の確認」ボタン押下中フラグ。
    /// ボタンの IsEnabled / 連打防止に使う。
    /// </summary>
    [ObservableProperty]
    public partial bool IsCheckingUpdate { get; set; }

    /// <summary>
    /// バージョンタブに表示する更新チェックのステータスメッセージ。
    /// 既存の OnUpdateStatusChanged 経由で更新する。
    /// </summary>
    [ObservableProperty]
    public partial string UpdateStatusText { get; set; } = string.Empty;

    // ───────── 送信統計 / コスト見える化 (案 G) ─────────
    // OpenAI Realtime API の input audio token を「いま使ってる量 / 推定コスト」として
    // メイン画面に表示する。 ダラダラ垂れ流しによる課金事故防止が目的。

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CumulativeStatsText))]
    public partial long InputAudioTokens { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CumulativeStatsText))]
    public partial decimal EstimatedCostUsd { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CumulativeStatsText))]
    public partial TimeSpan SessionDuration { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CumulativeStatsText))]
    public partial double SkippedSecondsByVad { get; set; }

    /// <summary>
    /// メイン画面に出す統計サマリ。 IsRunning にかかわらず Pipeline の StatsUpdated を反映する
    /// (Stop 後も「今回のセッションで何 tokens 使ったか」が見える)。
    /// </summary>
    public string CumulativeStatsText
    {
        get
        {
            if (SessionDuration == TimeSpan.Zero && InputAudioTokens == 0)
            {
                return string.Empty;
            }
            var savedText = SkippedSecondsByVad > 0
                ? $" / 🚫 VAD 節約 {FormatDuration(TimeSpan.FromSeconds(SkippedSecondsByVad))}"
                : string.Empty;
            // Gemini は入出力の音声秒数からの「有料枠での目安」なので、 OpenAI の推定と表記を分ける。
            return _statsProvider == TranslationProvider.Gemini
                ? $"⏱ {FormatDuration(SessionDuration)} / 🪙 約 {InputAudioTokens:N0} tokens (有料枠の目安) / 💰 約 ${EstimatedCostUsd:F4} (有料枠の目安){savedText}"
                : $"⏱ {FormatDuration(SessionDuration)} / 🪙 {InputAudioTokens:N0} tokens / 💰 ${EstimatedCostUsd:F4}{savedText}";
        }
    }

    // 直近のセッション開始時に確定した字幕プロバイダー (Stop 後の統計表示でも区別を保つ)。
    private TranslationProvider _statsProvider = TranslationProvider.OpenAI;

    /// <summary>統計表示のツールチップ。 プロバイダーごとの見積もりの前提を説明する。</summary>
    public string CumulativeStatsToolTip => _statsProvider == TranslationProvider.Gemini
        ? "Gemini の token 数とコストは、 入力・出力の音声秒数から有料枠の単価で計算した目安です。 無料枠では入出力とも課金されません。 実際の請求は Google AI Studio で確認してください。"
        : "OpenAI のサーバー使用量 (取得できない場合は送信秒数からの推定) から計算した目安です。 実際の請求は OpenAI ダッシュボードで確認してください。";

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        return $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    /// <summary>
    /// バージョンタブのコピーライト表示。AssemblyCopyrightAttribute から取得。
    /// </summary>
    public string CopyrightText { get; } = LoadCopyrightText();

    private static string LoadCopyrightText()
    {
        try
        {
            var assembly = typeof(MainViewModel).Assembly;
            return assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright
                   ?? "Copyright © 2024-2026 ゆろち";
        }
        catch
        {
            return "Copyright © 2024-2026 ゆろち";
        }
    }

    /// <summary>
    /// タイトルバーに表示するアプリバージョン（Lhamiel と統一）。
    /// AssemblyInformationalVersion から取得し、'+' 以降のビルドメタを除去。
    /// </summary>
    public string VersionText { get; } = LoadVersionText();

    private static string LoadVersionText()
    {
        try
        {
            var assembly = typeof(MainViewModel).Assembly;
            var raw = assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString(3)
                      ?? "0.0.0";
            return raw.Contains('+') ? raw.Split('+')[0] : raw;
        }
        catch
        {
            return "0.0.0";
        }
    }

    /// <summary>
    /// 開始ボタンが有効かどうか
    /// </summary>
    public bool CanStart => SelectedProcess != null && !IsRunning && IsApiKeyConfigured;

    /// <summary>選択中の字幕プロバイダーの API キーが設定済みかを判定する。</summary>
    private static bool ComputeApiKeyConfigured(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(GetActiveApiKey(settings));

    private static string GetActiveApiKey(AppSettings settings) =>
        settings.SubtitleProvider == TranslationProvider.Gemini
            ? settings.Gemini.ApiKey
            : settings.OpenAIRealtime.ApiKey;

    private static string GetProviderDisplayName(TranslationProvider provider) =>
        provider == TranslationProvider.Gemini ? "Gemini" : "OpenAI";

    /// <summary>選択中の字幕プロバイダーに合わせた「API キー未設定」の警告文言。</summary>
    private static string BuildApiKeyMissingMessage(AppSettings settings) =>
        $"{GetProviderDisplayName(settings.SubtitleProvider)} API キーが未設定です。";

    /// <summary>ステータス表示の文字と色を組で設定する。</summary>
    private void SetStatus(string text, IBrush brush)
    {
        StatusText = text;
        StatusColor = brush;
    }

    // 翻訳ログと表示には字幕セッションの翻訳先 (OpenAI・Gemini 共通値) を使う。
    private static string GetActiveOutputLanguage(AppSettings settings) =>
        settings.OpenAIRealtime.OutputLanguage ?? string.Empty;

    // 接続開始時に固定されるプロバイダー・API キー・翻訳先・Echo の変更で再開を要求する。
    // Echo は Gemini 選択時だけ署名に含める (OpenAI 選択中の Gemini 設定変更では止めない)。
    private static string GetActiveConfigSignature(AppSettings settings)
    {
        var provider = settings.SubtitleProvider == TranslationProvider.Gemini
            ? TranslationProvider.Gemini
            : TranslationProvider.OpenAI;
        var echo = provider == TranslationProvider.Gemini
            ? settings.Gemini.EchoTargetLanguage.ToString()
            : string.Empty;
        return $"{provider}|{GetActiveApiKey(settings)}|{settings.OpenAIRealtime.OutputLanguage}|{echo}";
    }

    public SettingsViewModel SettingsVM => _settingsViewModel;
    public VoiceTranslationViewModel? Voice { get; }

    /// <summary>翻訳ログタブの ViewModel を MainWindow.axaml から binding 経由でアクセスする用。</summary>
    public TranslationLogViewModel TranslationLogVM => _translationLogViewModel;

    /// <summary>
    /// MainViewModel コンストラクタ
    /// </summary>
    public MainViewModel(
        ITranslationPipelineService pipelineService,
        IAudioCaptureService audioCaptureService,
        OverlayViewModel overlayViewModel,
        IOptionsMonitor<AppSettings> optionsMonitor,
        IUpdateService updateService,
        SettingsViewModel settingsViewModel,
        ISettingsService settingsService,
        TranslationLogViewModel translationLogViewModel,
        IVoiceActivityDetector vad,
        IAudioLevelMonitor levelMonitor,
        VoiceTranslationViewModel? voice = null)
    {
        Voice = voice;
        _pipelineService = pipelineService;
        _audioCaptureService = audioCaptureService;
        _levelMonitor = levelMonitor;
        _overlayViewModel = overlayViewModel;
        _settingsService = settingsService;
        _translationLogViewModel = translationLogViewModel;
        _settings = optionsMonitor.CurrentValue;
        _lastActiveConfigSignature = GetActiveConfigSignature(_settings);
        IsApiKeyConfigured = ComputeApiKeyConfigured(_settings);
        ApiKeyMissingMessage = BuildApiKeyMissingMessage(_settings);

        // 設定変更のイベントを購読。settings.json は DPAPI 暗号化済み API キーで保存されているため、
        // hot-reload された AppSettings も in-place で復号してから消費する。
        _settingsChangeSubscription = optionsMonitor.OnChange(newSettings =>
        {
            // 設定保存のたびに reloadOnChange ファイル監視で発火する診断ログ。 位置ドラッグ等で頻発するため Debug に降格。
            LoggerService.LogDebug("Settings updated detected in MainViewModel.");
            _settingsService.DecryptApiKey(newSettings);
            _settings = newSettings;
            // CodeRabbit 指摘 (outside-diff): hot-reload で settings が外部変更/別経路保存されたとき、
            // プレビューメーターのゲインが旧値のまま残らないよう最新の InputGainDb を流す。
            // (走行中は本番メーターを使うが、 GainDb の同期自体は無害。 プレビュー再開時に正しい値で出る。)
            _levelMonitor.GainDb = newSettings.AudioCapture.Preprocessing.InputGainDb;
            // API キーの設定状態を UI スレッドで反映（CanStart 再評価が走る）
            Dispatcher.UIThread.Post(() =>
            {
                IsApiKeyConfigured = ComputeApiKeyConfigured(newSettings);
                ApiKeyMissingMessage = BuildApiKeyMissingMessage(newSettings);
            });
        });

        _updateService = updateService;
        _settingsViewModel = settingsViewModel;

        _pipelineService.SubtitleGenerated += OnSubtitleGenerated;
        _pipelineService.StatsUpdated += OnPipelineStatsUpdated;
        _pipelineService.AutoPaused += OnPipelineAutoPaused;
        _pipelineService.ErrorOccurred += OnPipelineError;
        _pipelineService.AudioLevelUpdated += OnAudioLevelUpdated;

        // プレビューモニタの計測値も同じメーターへ流す (翻訳停止中の表示用)。
        _levelMonitor.GainDb = _settings.AudioCapture.Preprocessing.InputGainDb;
        _levelMonitor.LevelUpdated += OnAudioLevelUpdated;

        _audioCaptureService.CaptureStatusChanged += OnCaptureStatusChanged;

        _settingsViewModel.SettingsSaved += OnSettingsSaved;
        // 入力ゲインスライダーの変更をプレビューメーターへ即反映 (autosave の 500ms 遅延を待たない)。
        _settingsViewModel.PropertyChanged += OnSettingsViewModelPropertyChanged;

        _updateService.StatusChanged += OnUpdateStatusChanged;
        // UpdateAvailable イベントは廃止 (v1.0.12 から VelopackUpdateDialog.Avalonia に置換)。
        // 検出 → DL → Apply → Restart まで UpdateService 内のダイアログで完結する。
        _updateService.UpdateSettings(_settings.Update);

        // rere F-007 対応: SettingsViewModel の SanitizeSettings で背景色等が黙って矯正された場合、
        // ユーザーが気づけるよう起動直後にバナーで通知する (1 度のみ)。 ログだけでは UI ユーザーが見ない。
        // /rere #D-003 対応: FireRedVadDetector 構築失敗で NullVoiceActivityDetector にサイレント fallback
        // していた場合も同じバナーで警告。 これがないと「VAD 有効と信じてプレイ → 1 時間後に課金事故」になる
        // (gpt-realtime-2 で約 $11.5/時間)。 ログだけでは一般ユーザーが気づけない。
        var warnings = new List<string>(_settingsViewModel.SanitizeWarnings);
        if (vad is NullVoiceActivityDetector)
        {
            const string vadFallbackMessage =
                "⚠️ VAD が無効です (FireRed モデルまたは CMVN のロード失敗の可能性)。 BGM や効果音も翻訳サービスに送信され、送信量が増えます。ログで「FireRedVadDetector 初期化失敗」を確認してください。";
            warnings.Add(vadFallbackMessage);
            LoggerService.LogError(vadFallbackMessage);
        }
        // /rere #F-002 対応: DebugRecordSentAudio が ON のままセッションを開始すると 170MB/h (OpenAI 24kHz。 Gemini 16kHz は 115MB/h) の
        // ディスク消費が起きる。 ユーザーが「字幕が来ない」調査の途中で ON にしたまま忘れる事故を
        // 構造的に防ぐため、 起動時に明示バナーで通知する (NullVoiceActivityDetector 経路と同型)。
        if (_settings.AudioCapture.DebugRecordSentAudio)
        {
            warnings.Add("📼 デバッグ録音が ON です (OpenAI は約 170MB/h、 Gemini は約 115MB/h のディスク消費中)。 確認が終わったら「音声処理」タブで OFF に戻してください。");
        }
        if (warnings.Count > 0)
        {
            // これらは API エラーではなく「お知らせ」(デバッグ録音 ON / VAD fallback / 設定矯正) なので
            // オレンジのお知らせバナーで表示する。 赤の「OpenAI API エラー」バナーには載せない。
            ShowNoticeBanner(string.Join(" / ", warnings));
        }

        // RefreshProcesses は Process.GetProcesses + 全 audio session 列挙で 100-500ms かかるため、
        // 起動クリティカルパス（コンストラクタ同期実行）から外して MainWindow 表示後に走らせる。
        Dispatcher.UIThread.Post(() =>
        {
            // 初回の選択復元は RefreshProcesses の末尾で行われる (ここで重ねて呼ばない)。
            RefreshProcesses();
            LoggerService.LogInfo("アプリケーションを起動しました");
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 字幕が生成されたときのハンドラー。
    ///
    /// /opop P2-MEM-F (v1.0.33): partial (delta) は AddOrUpdateSubtitle 内部で Dispatcher.UIThread.Post
    /// するので、 外側の RunOnUiThread closure を 1 段削減 (旧: 2 段 dispatch、 新: 1 段)。
    /// 50Hz partial で 60 分 = 約 8 MB / 60min Gen0 圧を削減。
    /// 確定字幕 (item.IsFinal) のみログ + 翻訳ログタブ追加で UI thread が必要なので RunOnUiThread 維持。
    /// </summary>
    private void OnSubtitleGenerated(object? sender, SubtitleItem item)
    {
        _overlayViewModel.AddOrUpdateSubtitle(item);
        if (!item.IsFinal) return;
        // partial(delta) は OverlayWindow に既にリアルタイム反映されているので、
        // ログと翻訳ログタブには確定字幕 (done) のみ流す。
        // /opop P2-MEM-F: ここで早期 return 済みのため、 RunOnUiThread 内の `if (item.IsFinal)` ガードは冗長で削除。
        RunOnUiThread(() =>
        {
            var text = item.TranslatedText;
            var outputLanguage = GetActiveOutputLanguage(_settings);
            // ⭐ rere P1 #2 / A3-001 / F-3 修正: PII 漏洩経路を抑制。
            // 翻訳テキスト全文をログファイル化すると、 Issue 添付時に視聴コンテンツのセリフ
            // や会議の機微発話が公開リポに残る経路がある。 Core 側 (TranslationPipelineService /
            // OpenAIRealtimeClient) と同じ 40 文字 truncate をここでも適用する。
            // 全文は翻訳ログタブ (TranslationLogViewModel) にだけ渡し、 通常のログには出さない。
            var truncated = text.Length <= 40 ? text : text[..40] + "...";
            LoggerService.LogInfo($"[確定] →{outputLanguage} {truncated}");

            // 翻訳ログタブ用にフル文字列を永続化 (TSV にファイル追記 + ObservableCollection に追加)。
            // 確定字幕のみ。 partial は対象外 (1 セグメントの中間状態を残しても意味がない)。
            var processName = SelectedProcess is { ProductName: { Length: > 0 } pn } ? pn
                            : SelectedProcess?.Name ?? string.Empty;
            var entry = new TranslationLogEntry(
                Timestamp: DateTime.Now,
                Language: outputLanguage,
                SessionId: _currentSessionId,
                ProcessName: processName,
                Text: text);
            _translationLogViewModel.AddEntry(entry);
        });
    }

    // ゲイン適用後ピーク (dBFS) を SettingsViewModel (= 音声処理タブ/メインのメーター DataContext) に流す。
    // 発火元は本番パイプライン (_pipelineService) と プレビューモニタ (_levelMonitor) の両方。
    // 翻訳中はパイプライン、 停止中はプレビューが値を出すが、 排他制御 (OnIsRunningChanged で切替) しているため
    // 同時には片方しか流れない。
    private void OnAudioLevelUpdated(object? sender, AudioLevelEventArgs e)
    {
        Dispatcher.UIThread.Post(() => _settingsViewModel.UpdateInputLevel(e.PeakDb));
    }

    // 翻訳の開始/停止に合わせてプレビューモニタを切り替える。
    // - 開始 (true): プレビューを止める (本番パイプラインが同じ音を扱い本番メーターに切替。 二重キャプチャ防止)。
    // - 停止 (false): プレビューを再開して「開始前メーター」表示に戻す。
    partial void OnIsRunningChanged(bool value)
    {
        if (value)
        {
            _previewMonitorProcessId = 0; // 停止後に同一プロセスでプレビュー再開できるようリセット
            _levelMonitor.Stop();
        }
        else
        {
            _settingsViewModel.ResetInputLevel();
            StartPreviewMonitor();
        }
    }

    // 入力ゲインスライダー変更をプレビューメーターへ即時反映する (autosave 500ms 待ちを回避)。
    private void OnSettingsViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.InputGainDb))
        {
            _levelMonitor.GainDb = _settingsViewModel.InputGainDb;
        }
    }

    // 選択中プロセスのプレビュー計測を (再) 開始する。 翻訳実行中・プロセス未選択・API 計測不要時は何もしない。
    // 失敗しても silent-fail (AudioLevelMonitor 側でメーターは無音に倒れる)。
    private void StartPreviewMonitor()
    {
        if (IsRunning) return; // 翻訳中は本番メーターを使う
        var proc = SelectedProcess;
        if (proc == null)
        {
            if (_previewMonitorProcessId != 0)
            {
                _previewMonitorProcessId = 0;
                _levelMonitor.Stop();
            }
            return;
        }
        // 同一プロセスを再選択しただけ (「更新」ボタンで同じプロセスが復元される等) なら、
        // 無駄な Stop/Start を起こさない。 ゲインだけ最新化して return。
        // これがないと RefreshProcesses のたびにプレビューキャプチャを停止→再起動し、
        // StopCapture の WASAPI native 待ちが UI を詰まらせる原因になる。
        if (proc.Id == _previewMonitorProcessId && _levelMonitor.IsMonitoring)
        {
            _levelMonitor.GainDb = _settingsViewModel.InputGainDb;
            return;
        }
        _previewMonitorProcessId = proc.Id;
        _levelMonitor.GainDb = _settingsViewModel.InputGainDb;
        _ = _levelMonitor.StartAsync(proc.Id);
    }

    /// <summary>
    /// パイプライン統計が更新されたときのハンドラー
    /// </summary>
    private void OnPipelineStatsUpdated(object? sender, PipelineStatsEventArgs e)
    {
        RunOnUiThread(() =>
        {
            ProcessingLatency = e.ProcessingLatency;
            TranslationLatency = e.TranslationLatency;
            if (!string.IsNullOrEmpty(e.StatusText) && IsRunning)
            {
                StatusText = e.StatusText;
            }
            // 統計は IsRunning に関係なく反映 (Stop 後も最終値を残してユーザーが確認できるように)。
            // 0 で上書きされるケース (途中で Pipeline が誤って 0 を送る) は今のところ無いはずだが、
            // 念のため StartAsync の最初は明示的に 0 を送るので問題ない。
            InputAudioTokens = e.InputAudioTokensEstimate;
            EstimatedCostUsd = e.EstimatedCostUsd;
            SessionDuration = e.SessionDuration;
            SkippedSecondsByVad = e.SkippedSecondsByVad;
        });
    }

    /// <summary>処理用 CTS を取消・破棄して null にする（_cancellationLock 内）。</summary>
    private void CancelAndClearProcessingCts()
    {
        lock (_cancellationLock)
        {
            _processingCancellation?.Cancel();
            _processingCancellation?.Dispose();
            _processingCancellation = null;
        }
    }

    private void OnPipelineAutoPaused(object? sender, AutoPausedEventArgs e)
    {
        RunOnUiThread(() =>
        {
            CancelAndClearProcessingCts();

            IsRunning = false;
            SetStatus($"⏸️ 約{(int)e.SilenceDuration.TotalSeconds}秒間 speech 未検出のため自動停止しました", Brushes.Gray);
            LoggerService.LogInfo("無音が続いたため自動停止しました。開始ボタンから再開できます。");
        });
    }

    /// <summary>
    /// パイプラインでエラーが発生したときのハンドラー
    /// </summary>
    private void OnPipelineError(object? sender, Exception ex)
    {
        RunOnUiThread(() =>
        {
            LoggerService.LogException($"TranslationPipelineService Error: {ex.Message}", ex);

            // 2026-05-17 ゆろさんクォータ超過ログ対応:
            // OpenAI API の致命エラー (Quota / InvalidApiKey / Forbidden) は UI に警告バナーで表示する。
            // 一過性エラー (RateLimit / BadRequest / Unknown) はログのみで、 バナーは出さない (自動再接続で復旧する想定)。
            if (ex is OpenAIApiException apiEx && apiEx.IsFatal)
            {
                ShowApiErrorBanner(apiEx.FriendlyMessage);
            }
        });
    }

    /// <summary>UI 上部に表示する通知バナーの表示状態。</summary>
    [ObservableProperty]
    public partial bool IsErrorBannerVisible { get; set; }

    /// <summary>バナーに表示するメッセージ本文。</summary>
    [ObservableProperty]
    public partial string ErrorBannerMessage { get; set; } = string.Empty;

    /// <summary>バナーのタイトル (「OpenAI API エラー」 or 「お知らせ」)。 種別に応じて出し分ける。</summary>
    [ObservableProperty]
    public partial string ErrorBannerTitle { get; set; } = "お知らせ";

    /// <summary>バナー左のアイコン (❌ = API エラー / 📢 = お知らせ)。</summary>
    [ObservableProperty]
    public partial string ErrorBannerIcon { get; set; } = "📢";

    /// <summary>バナーの背景色 (API エラー=赤系 / お知らせ=オレンジ系)。</summary>
    [ObservableProperty]
    public partial IBrush ErrorBannerBackground { get; set; } = NoticeBackground;

    /// <summary>バナーの枠線色。</summary>
    [ObservableProperty]
    public partial IBrush ErrorBannerBorderBrush { get; set; } = NoticeBorder;

    // バナーの色定義 (API エラー=赤 / お知らせ=オレンジ)。 上のプロパティ初期値 (お知らせ色) からも参照する。
    private static readonly IBrush ApiErrorBackground = new SolidColorBrush(Color.Parse("#33FF4444"));
    private static readonly IBrush ApiErrorBorder = new SolidColorBrush(Color.Parse("#FFFF4444"));
    private static readonly IBrush NoticeBackground = new SolidColorBrush(Color.Parse("#33FFA500"));
    private static readonly IBrush NoticeBorder = new SolidColorBrush(Color.Parse("#FFFFA500"));

    /// <summary>API の致命エラーを赤バナー (タイトル「OpenAI API エラー」 / 「Gemini API エラー」) で表示する。</summary>
    private void ShowApiErrorBanner(string message)
    {
        ErrorBannerTitle = $"{GetProviderDisplayName(_statsProvider)} API エラー";
        ErrorBannerIcon = "❌";
        ErrorBannerBackground = ApiErrorBackground;
        ErrorBannerBorderBrush = ApiErrorBorder;
        ErrorBannerMessage = message;
        IsErrorBannerVisible = true;
    }

    /// <summary>エラーではないお知らせ (デバッグ録音 ON / VAD fallback / 設定矯正) をオレンジバナー (タイトル「お知らせ」) で表示する。</summary>
    private void ShowNoticeBanner(string message)
    {
        ErrorBannerTitle = "お知らせ";
        ErrorBannerIcon = "📢";
        ErrorBannerBackground = NoticeBackground;
        ErrorBannerBorderBrush = NoticeBorder;
        ErrorBannerMessage = message;
        IsErrorBannerVisible = true;
    }

    /// <summary>バナーを閉じる (ユーザーが内容を確認した後)。</summary>
    [RelayCommand]
    private void DismissErrorBanner()
    {
        IsErrorBannerVisible = false;
        ErrorBannerMessage = string.Empty;
    }

    private async void OnSettingsSaved(object? sender, SettingsSavedEventArgs e)
    {
        // rere F-006: 単一 catch で全例外を StatusColor=Red に倒すと、 軽微な UpdateSettings 例外でも
        // 「翻訳が壊れた」と誤解される。 個別 try/catch に分けてどの段階で失敗したかを区別する。
        // 致命的な StopAsync 失敗のみ Red にし、 ApplySettings / UpdateSettings はログ + 軽い通知に留める。

        try
        {
            _audioCaptureService.ApplySettings(e.Settings.AudioCapture);
        }
        catch (Exception ex)
        {
            LoggerService.LogException("OnSettingsSaved: AudioCapture 設定適用エラー", ex);
            // 翻訳本体は止まっていない可能性が高いので StatusColor は変えない
        }

        try
        {
            _updateService.UpdateSettings(e.Settings.Update);
        }
        catch (Exception ex)
        {
            LoggerService.LogException("OnSettingsSaved: Update 設定適用エラー", ex);
            // 翻訳本体は止まっていない可能性が高いので StatusColor は変えない
        }

        try
        {
            // API設定が変更されたかを、前回保存した値と比較して判定
            // （SettingsViewModel が同一 AppSettings インスタンスを編集するため、
            //   e.Settings と _settings は同一参照になる。別途保持した前回値と比較する）
            // OpenAI の API キーと翻訳先言語を前回の接続設定と比較する。
            var newSignature = GetActiveConfigSignature(e.Settings);
            var newOutputLang = GetActiveOutputLanguage(e.Settings);
            var apiSettingsChanged = _lastActiveConfigSignature != newSignature;

            // rere レビュー B1-007: ApplySettingsAsync は dead code として削除済み。
            // 設定変更は IOptionsMonitor.OnChange 経由で各サービスに自動伝播するため呼び出し不要。
            _lastActiveConfigSignature = newSignature;

            // API設定変更時のみパイプラインを停止（表示設定だけの変更では停止しない）
            if (apiSettingsChanged && IsRunning)
            {
                await StopAsync();
                SetStatus("API設定変更のため停止しました。再開時に新しい設定が反映されます。", Brushes.Orange);
                LoggerService.LogInfo($"API設定変更を検知したため停止しました。再開時に新しい設定が反映されます。翻訳先: {newOutputLang}");
                return;
            }

            LoggerService.LogInfo($"設定変更を反映しました。翻訳先: {newOutputLang}");
        }
        catch (Exception ex)
        {
            // パイプライン停止失敗等の致命系のみ StatusColor=Red。
            LoggerService.LogException("OnSettingsSaved: パイプライン停止/状態反映エラー", ex);
            SetStatus("設定変更時のパイプライン操作でエラーが発生しました", Brushes.Red);
        }
    }

    private void OnUpdateStatusChanged(object? sender, UpdateStatusChangedEventArgs e)
    {
        RunOnUiThread(() =>
        {
            LoggerService.LogInfo($"更新: {e.Message}");
            // バージョンタブの「更新の確認」結果表示にもメッセージを流す (テキストブロックに UpdateStatusText が出る)。
            UpdateStatusText = e.Message;
            if (!IsRunning && e.Status == UpdateStatus.Failed)
            {
                SetStatus("更新エラー", Brushes.Red);
            }
        });
    }

    /// <summary>
    /// バージョンタブの「更新の確認」ボタン。
    /// 手動チェック結果は UpdateService 内部で VelopackUpdateDialog.Avalonia の
    /// UpdateDialogWindow を開いて表示する (DL/Apply/Restart 全部委譲)。
    /// </summary>
    [RelayCommand]
    private async Task CheckForUpdateAsync()
    {
        if (IsCheckingUpdate) return;

        IsCheckingUpdate = true;
        UpdateStatusText = "更新を確認しています...";
        try
        {
            await _updateService.CheckForUpdateAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LoggerService.LogError($"CheckForUpdateAsync 失敗: {ex.Message}");
            RunOnUiThread(() => UpdateStatusText = $"更新確認でエラー: {ex.Message}");
        }
        finally
        {
            RunOnUiThread(() => IsCheckingUpdate = false);
        }
    }

    /// <summary>
    /// バージョンタブの「ログフォルダを開く」ボタン (rere P2 F-2 修正)。
    /// ユーザーが Issue 提出時に該当日付のログを添付しやすくする。
    /// </summary>
    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            var logsDir = LoggerService.GetLogFilePath();
            if (!Directory.Exists(logsDir))
                Directory.CreateDirectory(logsDir);
            Process.Start(new ProcessStartInfo { FileName = logsDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LoggerService.LogException("OpenLogsFolder 失敗", ex);
            UpdateStatusText = $"ログフォルダを開けませんでした: {ex.Message}";
        }
    }

    /// <summary>
    /// バージョンタブの「設定フォルダを開く」ボタン (rere P2 F-2 修正)。
    /// API キーの紛失 / 移行時に settings.json の場所を素早く見せる。
    /// </summary>
    [RelayCommand]
    private void OpenSettingsFolder()
    {
        try
        {
            var settingsDir = SettingsService.SettingsDirectory;
            if (!Directory.Exists(settingsDir))
                Directory.CreateDirectory(settingsDir);
            Process.Start(new ProcessStartInfo { FileName = settingsDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LoggerService.LogException("OpenSettingsFolder 失敗", ex);
            UpdateStatusText = $"設定フォルダを開けませんでした: {ex.Message}";
        }
    }

    /// <summary>
    /// バージョンタブの「ご意見・ご要望」ボタン。GitHub Issues を既定ブラウザで開く。
    /// </summary>
    [RelayCommand]
    private void OpenFeedbackLink()
    {
        const string url = "https://github.com/1llum1n4t1s/RealTimeTranslator/issues";
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LoggerService.LogError($"OpenFeedbackLink 失敗: {ex.Message}");
            UpdateStatusText = $"ブラウザを起動できませんでした: {ex.Message}";
        }
    }

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    /// <summary>
    /// プロセス一覧を更新する。
    /// Processes / SelectedProcess を更新するため UI スレッドから呼ぶこと
    /// (呼び出し元は RefreshProcessesCommand と、コンストラクタの Dispatcher.UIThread.Post のみ)。
    /// OS からの読み取りと絞り込み・並べ替えは <see cref="ProcessEnumerator"/> が担当する。
    /// </summary>
    [RelayCommand]
    private void RefreshProcesses()
    {
        Dispatcher.UIThread.VerifyAccess();

        var processes = ProcessEnumerator.Enumerate(Environment.ProcessId);

        Processes.Clear();
        foreach (var process in processes)
        {
            Processes.Add(process);
        }
        // 起動時の初回復元もここで行う (コンストラクタ側からは呼ばない)。
        RestoreLastSelectedProcess();

        LoggerService.LogInfo($"RefreshProcesses: プロセス一覧を更新しました（{Processes.Count}件）");
    }

    /// <summary>
    /// 翻訳処理を開始する
    /// </summary>
    [RelayCommand]
    private async Task StartAsync()
    {
        if (SelectedProcess == null)
            return;

        try
        {
            // スレッドセーフにCancellationTokenSourceを置き換え
            lock (_cancellationLock)
            {
                _processingCancellation?.Cancel();
                _processingCancellation?.Dispose();
                _processingCancellation = new CancellationTokenSource();
            }
            IsRunning = true;
            SetStatus("起動中...", Brushes.Orange);

            // 翻訳ログ用のセッション ID を発行 (短縮 Guid 8 文字)。
            // 翻訳ログタブで「どのキャプチャセッションの翻訳か」を判別できるようにするため。
            _currentSessionId = Guid.NewGuid().ToString("N")[..8];

            // GameProfile（ホットワード / 辞書 / InitialPrompt）は OpenAI Realtime API 移行で削除済み。
            // 必要なら API の `instructions` フィールドにマップして復活させる。

            // 統計表示とエラーバナーのプロバイダー名は、 開始時に確定したものを使う。
            _statsProvider = _settings.SubtitleProvider == TranslationProvider.Gemini
                ? TranslationProvider.Gemini
                : TranslationProvider.OpenAI;
            OnPropertyChanged(nameof(CumulativeStatsText));
            OnPropertyChanged(nameof(CumulativeStatsToolTip));

            LoggerService.LogInfo($"翻訳開始（{GetProviderDisplayName(_statsProvider)}、 翻訳先: {GetActiveOutputLanguage(_settings)}）");

            await _pipelineService.StartAsync(_processingCancellation.Token);

            SetStatus("音声の再生を待機中...", Brushes.Orange);
            var selectedPid = SelectedProcess.Id;
            LoggerService.LogInfo($"[キャプチャ開始] 表示PID={selectedPid}, Name={SelectedProcess.Name}, DisplayName={SelectedProcess.DisplayName}");
            LoggerService.LogDebug($"StartAsync: Starting audio capture for process: {SelectedProcess.Name} (PID: {selectedPid}, Title: {SelectedProcess.Title})");
            var captureStarted = await _audioCaptureService.StartCaptureWithRetryAsync(
                selectedPid,
                _processingCancellation.Token);

            if (!captureStarted)
            {
                await _pipelineService.StopAsync();
                IsRunning = false;
                SetStatus("停止中", Brushes.Gray);
                LoggerService.LogInfo("音声キャプチャがキャンセルされました。");
                return;
            }

            SetStatus("実行中", Brushes.Green);
            LoggerService.LogInfo($"'{SelectedProcess.DisplayName}' の音声キャプチャを開始しました");
        }
        catch (Exception ex)
        {
            // pipeline 開始後に WASAPI キャプチャ開始が例外になった場合も接続を残さない。
            // 起動失敗時は字幕をクリアしない (clearSubtitles: false)。
            await CancelAndStopPipelineAsync(
                "StartAsync: 起動失敗後のパイプライン停止が 10 秒を超過しました。",
                "StartAsync: 起動失敗後のパイプライン停止にも失敗しました。",
                clearSubtitles: false);
            IsRunning = false;
            SetStatus("エラー", Brushes.Red);
            LoggerService.LogException($"StartAsync Error: {ex.GetType().FullName}: {ex.Message}", ex);
            if (ex.InnerException != null)
            {
                LoggerService.LogException($"InnerException: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}", ex.InnerException);
            }
        }
    }

    /// <summary>
    /// 翻訳処理を停止する
    /// </summary>
    [RelayCommand]
    private async Task StopAsync()
    {
        await CancelAndStopPipelineAsync(
            "StopAsync: pipelineService.StopAsync が 10 秒を超えたため UI を先に進めます（後始末はバックグラウンド継続）",
            "StopAsync: pipelineService.StopAsync で例外が発生しました。",
            clearSubtitles: true);

        IsRunning = false;
        SetStatus("停止中", Brushes.Gray);
        LoggerService.LogInfo("音声キャプチャを停止しました");
    }

    /// <summary>
    /// 処理用 CTS を取り消し、 パイプライン停止を外側 10 秒で打ち切って待つ共通手順 (停止・起動失敗・予期しない停止で共用)。
    /// 呼び出し元は UI スレッドで再開する (ConfigureAwait(true)) ので、 戻った後の UI プロパティ更新はそのまま行える。
    /// <paramref name="clearSubtitles"/> が true のときは字幕もクリアする (起動失敗時は false)。
    /// </summary>
    private async Task CancelAndStopPipelineAsync(string timeoutLogMessage, string failureLogMessage, bool clearSubtitles)
    {
        // スレッドセーフにCancellationTokenSourceをクリーンアップ
        CancelAndClearProcessingCts();

        // pipelineService.StopAsync は内部で WASAPI 停止 (Task.Run+3s) + audio task (2s) +
        // WS close (3s) の wait を順次含む。 全体で最大 ~8s だが通常は数百ms 以下で完了する。
        // 何らかの異常で詰まった場合に UI を永久に固まらせないよう外側 10s でタイムアウトさせ、
        // 超過したらバックグラウンドで完了させて UI は先に進める。
        // ⚠️ _audioCaptureService.StopCapture() を UI スレッドから直接呼ぶと NAudio/WASAPI の
        // native callback 完了待ちでフリーズするため (2026-05-17 観測)、 ここでは呼ばない。
        // pipelineService.StopAsync の内部で Task.Run 経由で停止する設計に変更済み。
        try
        {
            await _pipelineService.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            LoggerService.LogWarning(timeoutLogMessage);
        }
        catch (Exception ex)
        {
            LoggerService.LogException(failureLogMessage, ex);
        }

        if (clearSubtitles)
        {
            _overlayViewModel.ClearSubtitles();
        }
    }

    private void OnCaptureStatusChanged(object? sender, CaptureStatusEventArgs e)
    {
        RunOnUiThread(() =>
        {
            if (e.Error is not null)
            {
                SetStatus(e.Message, Brushes.Red);
                LoggerService.LogWarning(e.Message);

                // isWaiting=false は開始成功/キャンセルにも使われるため停止条件にはできない。
                // AudioCaptureService が明示した予期しない停止だけを 1 回処理し、接続と処理タスクを残さない。
                if (IsRunning && Interlocked.CompareExchange(ref _unexpectedCaptureStopInFlight, 1, 0) == 0)
                    _ = HandleUnexpectedCaptureStopAsync(e.Message);
                return;
            }

            if (e.IsWaiting)
            {
                // 待機中の通知は約 1 秒ごとに繰り返し来る (経過秒・試行回数だけが変わる) のでステータス表示だけにし、
                // ファイルログへは流さない。
                SetStatus(e.Message, Brushes.Orange);
                return;
            }
            LoggerService.LogInfo(e.Message);
        });
    }

    private async Task HandleUnexpectedCaptureStopAsync(string message)
    {
        try
        {
            await CancelAndStopPipelineAsync(
                "予期しないキャプチャ停止後のパイプライン停止が 10 秒を超過しました。",
                "予期しないキャプチャ停止後のパイプライン停止に失敗しました。",
                clearSubtitles: true);

            IsRunning = false;
            // StopAsync の StatsUpdated が「停止」で上書きしても、利用者が原因を確認できる表示を最後に残す。
            SetStatus(message, Brushes.Red);
        }
        finally
        {
            Interlocked.Exchange(ref _unexpectedCaptureStopInFlight, 0);
        }
    }


    // OnSelectedProcessChanged は選択の保存とプレビュー再開の副作用のため partial void で持つ。
    // CanStart はこのフックで明示的に通知する。
    partial void OnSelectedProcessChanged(ProcessInfo? value)
    {
        OnPropertyChanged(nameof(CanStart));
        SaveLastSelectedProcess(value);
        // プロセスを切り替えたら、 そのプロセスの音量をプレビューメーターに出す (翻訳停止中のみ)。
        StartPreviewMonitor();
    }
    // IsRunning / IsApiKeyConfigured の CanStart 通知は
    // [NotifyPropertyChangedFor(nameof(CanStart))] でフィールド側に集約済み (手動 OnPropertyChanged 排除)。

    private void RestoreLastSelectedProcess()
    {
        if (Processes.Count == 0)
        {
            return;
        }

        // 保存元は SettingsViewModel の _settings (hot reload で差し替わる MainViewModel._settings ではない)。
        var (savedName, savedId) = _settingsViewModel.GetSavedSelectedProcess();

        // 復元先の決定は純粋関数に切り出している。
        // 欠陥修正: PID が一致したら「すでに選択中と同じ」でも確定して抜ける。
        // 以前は PID の分岐を抜けて名前一致へ落ち、同名で PID が小さい別プロセスへ選び直していた。
        var target = ProcessEnumerator.ResolveRestoreTarget(Processes, SelectedProcess, savedName, savedId, out var reason);
        if (target == null || ReferenceEquals(target, SelectedProcess))
        {
            return;
        }

        // 保存名に一致するものが無いときの先頭の既定選択は、保存値を書き換えない。
        // (ゲームより先に起動した場合に、保存していたゲームが先頭プロセスで上書きされるのを防ぐ)
        _suppressSelectedProcessSave = reason == ProcessRestoreReason.First;
        try
        {
            SelectedProcess = target;
        }
        finally
        {
            _suppressSelectedProcessSave = false;
        }

        switch (reason)
        {
            case ProcessRestoreReason.ById:
                LoggerService.LogInfo($"前回選択したプロセス '{target.DisplayName}' を復元しました（PID 一致）");
                break;
            case ProcessRestoreReason.ByName:
                LoggerService.LogInfo($"前回選択したプロセス '{target.DisplayName}' を復元しました");
                break;
            case ProcessRestoreReason.First:
                LoggerService.LogInfo($"最初のプロセス '{target.DisplayName}' を既定選択しました");
                break;
        }
    }

    // 保存は SettingsViewModel 経由 (autosave と同じ保存元) に一本化する。 値が変わったときだけ書かれる。
    private bool _suppressSelectedProcessSave;

    private void SaveLastSelectedProcess(ProcessInfo? process)
    {
        if (process == null || _suppressSelectedProcessSave)
        {
            return;
        }

        _settingsViewModel.SaveLastSelectedProcess(process.Name, process.Id);
    }

    // ───── メインウィンドウサイズの保存 / 復元 (v1.0.41) ─────
    // Codex 指摘 [3329103856]: 実体は SettingsViewModel に集約し、 ここは委譲のみ。
    // 保存元を autosave と同じ _settings インスタンス (SettingsViewModel 側) に一本化することで、
    // 「リサイズ保存 → 別設定変更の autosave が古いサイズで上書き」する巻き戻りレースを防ぐ。

    /// <summary>保存済みウィンドウサイズ (MainWindow が起動時の復元に使う)。 SettingsViewModel に委譲。</summary>
    public (double Width, double Height)? GetSavedWindowSize() => _settingsViewModel.GetSavedWindowSize();

    /// <summary>ウィンドウサイズ変更を保存 (MainWindow のリサイズから呼ばれる)。 SettingsViewModel に委譲。</summary>
    public void SaveWindowSize(double width, double height) => _settingsViewModel.SaveWindowSize(width, height);

    /// <summary>
    /// MainViewModel のディスポーズ
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        LoggerService.LogDebug("MainViewModel.Dispose: 開始");

        try
        {
            // UIスレッドでのデッドロックを回避するため Task.Run 経由で呼び出す
            Task.Run(() => _pipelineService.StopAsync()).GetAwaiter().GetResult();
            LoggerService.LogInfo("MainViewModel.Dispose: パイプライン停止完了");
        }
        catch (Exception ex)
        {
            LoggerService.LogError($"MainViewModel.Dispose: パイプライン停止エラー: {ex.Message}");
        }

        try
        {
            _audioCaptureService.StopCapture();
            LoggerService.LogInfo("MainViewModel.Dispose: 音声キャプチャ停止完了");
        }
        catch (Exception ex)
        {
            LoggerService.LogError($"MainViewModel.Dispose: 音声キャプチャ停止エラー: {ex.Message}");
        }

        try
        {
            _levelMonitor.Dispose();
            LoggerService.LogInfo("MainViewModel.Dispose: レベルモニタ停止完了");
        }
        catch (Exception ex)
        {
            LoggerService.LogError($"MainViewModel.Dispose: レベルモニタ停止エラー: {ex.Message}");
        }

        CancelAndClearProcessingCts();

        _settingsChangeSubscription?.Dispose();

        _pipelineService.SubtitleGenerated -= OnSubtitleGenerated;
        _pipelineService.StatsUpdated -= OnPipelineStatsUpdated;
        _pipelineService.AutoPaused -= OnPipelineAutoPaused;
        _pipelineService.ErrorOccurred -= OnPipelineError;
        _audioCaptureService.CaptureStatusChanged -= OnCaptureStatusChanged;
        _settingsViewModel.SettingsSaved -= OnSettingsSaved;
        _updateService.StatusChanged -= OnUpdateStatusChanged;
        // UpdateAvailable イベント解除も不要 (v1.0.12 で廃止)

        LoggerService.LogInfo("MainViewModel.Dispose: イベントハンドラ解除完了");

        _disposed = true;
        GC.SuppressFinalize(this);
        LoggerService.LogInfo("MainViewModel.Dispose: 完了");
    }
}

/// <summary>
/// プロセス情報
/// </summary>
public class ProcessInfo
{
    /// <summary>
    /// プロセスID（表示・選択用）
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// プロセス名 (ProcessName。 例: "chrome", "Discord")
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 製品名 (FileVersionInfo.ProductName / FileDescription から取得。 例: "Google Chrome")。
    /// 取得できなければ空文字。 DisplayName で Name より優先される。
    /// </summary>
    public string ProductName { get; set; } = string.Empty;

    /// <summary>
    /// ウィンドウタイトル
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// 表示用の名前。 製品名が取れていれば「製品名 (PID: xxx) — タイトル」、 取れなければ「プロセス名 (PID: xxx) — タイトル」。
    /// </summary>
    public string DisplayName
    {
        get
        {
            string label = !string.IsNullOrWhiteSpace(ProductName) ? ProductName : Name;
            // Title が ProductName と完全一致 / 空 / ProcessName と同一なら冗長表示を避ける
            bool titleRedundant = string.IsNullOrWhiteSpace(Title) ||
                                  string.Equals(Title, label, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(Title, Name, StringComparison.OrdinalIgnoreCase);
            return titleRedundant
                ? $"{label} (PID: {Id})"
                : $"{label} (PID: {Id}) — {Title}";
        }
    }
}
