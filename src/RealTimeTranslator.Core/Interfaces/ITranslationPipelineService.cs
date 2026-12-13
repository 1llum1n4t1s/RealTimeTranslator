using RealTimeTranslator.Core.Models;

namespace RealTimeTranslator.Core.Interfaces;

/// <summary>
/// 翻訳パイプラインサービスのインターフェース
/// 音声キャプチャ、VAD、ASR、翻訳の一連のパイプライン処理を管理します
/// </summary>
public interface ITranslationPipelineService : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// 字幕が生成されたときに発火するイベント
    /// </summary>
    event EventHandler<SubtitleItem>? SubtitleGenerated;

    /// <summary>
    /// パイプラインの統計情報が更新されたときに発火するイベント
    /// </summary>
    event EventHandler<PipelineStatsEventArgs>? StatsUpdated;

    /// <summary>
    /// 無音継続による自動停止が完了したときに発火するイベント
    /// </summary>
    event EventHandler<AutoPausedEventArgs>? AutoPaused;

    /// <summary>
    /// エラーが発生したときに発火するイベント
    /// </summary>
    event EventHandler<Exception>? ErrorOccurred;

    /// <summary>
    /// 入力音声のレベルメーター更新時に発火するイベント (ゲイン適用後ピーク dBFS、 約 50ms 間隔)
    /// </summary>
    event EventHandler<AudioLevelEventArgs>? AudioLevelUpdated;

    /// <summary>
    /// パイプラインを開始します
    /// </summary>
    /// <param name="token">キャンセルトークン</param>
    /// <returns>非同期操作のタスク</returns>
    Task StartAsync(CancellationToken token);

    /// <summary>
    /// パイプラインを停止します
    /// </summary>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <returns>非同期操作のタスク</returns>
    Task StopAsync(CancellationToken cancellationToken = default);

    // 設定の再適用 API は持たない。StartAsync が設定を取得し直し、実行中の変更は
    // IOptionsMonitor.OnChange 経由で必要な箇所にだけ伝わる (OpenAI 設定は次の StartAsync から有効)。
}

/// <summary>無音継続による自動停止の情報。</summary>
public sealed class AutoPausedEventArgs : EventArgs
{
    public AutoPausedEventArgs(TimeSpan silenceDuration)
    {
        SilenceDuration = silenceDuration;
    }

    /// <summary>最後の speech 検出から自動停止までの経過時間。</summary>
    public TimeSpan SilenceDuration { get; }
}

/// <summary>
/// パイプラインの統計情報イベント引数
/// </summary>
public class PipelineStatsEventArgs : EventArgs
{
    /// <summary>
    /// 処理全体のレイテンシ（ミリ秒）
    /// </summary>
    public double ProcessingLatency { get; set; }

    /// <summary>
    /// 翻訳のレイテンシ（ミリ秒）
    /// </summary>
    public double TranslationLatency { get; set; }

    /// <summary>
    /// ステータステキスト
    /// </summary>
    public string StatusText { get; set; } = string.Empty;

    // ───────── token / cost / session 統計 (見える化保険) ─────────

    /// <summary>
    /// セッション開始からの累積 audio input tokens 推定値。
    /// サーバー usage が取得できた場合はその値、 取れない場合は送信秒数からの fallback。
    /// </summary>
    public long InputAudioTokensEstimate { get; set; }

    /// <summary>
    /// セッション開始からの累積推定コスト (USD)。 モデル不明時は現行フル料金 ($32/1M) で過大評価寄り。
    /// </summary>
    public decimal EstimatedCostUsd { get; set; }

    /// <summary>セッション継続時間 (Start からの経過)。</summary>
    public TimeSpan SessionDuration { get; set; }

    /// <summary>VAD ゲートで OpenAI 送信をスキップした (= token 節約した) 音声秒数の累積。</summary>
    public double SkippedSecondsByVad { get; set; }
}
