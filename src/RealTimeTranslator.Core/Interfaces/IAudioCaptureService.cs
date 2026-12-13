namespace RealTimeTranslator.Core.Interfaces;

using RealTimeTranslator.Core.Models;

/// <summary>
/// 音声キャプチャサービスのインターフェース
/// プロセス単位のループバックキャプチャを提供
/// </summary>
public interface IAudioCaptureService : IDisposable
{
    /// <summary>
    /// 指定したプロセスIDの音声キャプチャを開始（オーディオセッションが見つかるまで待機）
    /// </summary>
    /// <param name="processId">対象プロセスID</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <returns>キャプチャ開始に成功したかどうか</returns>
    Task<bool> StartCaptureWithRetryAsync(int processId, CancellationToken cancellationToken);

    /// <summary>
    /// 音声キャプチャを停止
    /// </summary>
    void StopCapture();

    /// <summary>
    /// キャプチャ中かどうか
    /// </summary>
    bool IsCapturing { get; }

    /// <summary>
    /// 設定を再適用
    /// </summary>
    /// <param name="settings">音声キャプチャ設定</param>
    void ApplySettings(AudioCaptureSettings settings);

    /// <summary>
    /// 音声データが利用可能になったときに発火するイベント
    /// </summary>
    event EventHandler<AudioDataEventArgs>? AudioDataAvailable;

    /// <summary>
    /// キャプチャ状態が変化したときに発火するイベント
    /// </summary>
    event EventHandler<CaptureStatusEventArgs>? CaptureStatusChanged;
}

/// <summary>キャプチャ状態変更イベント引数。</summary>
/// <param name="Message">ユーザー向け状態メッセージ。</param>
/// <param name="IsWaiting">音声セッション待機中なら <see langword="true"/>。</param>
/// <param name="Error">実行中のキャプチャが予期せず停止した原因。通常の状態遷移では <see langword="null"/>。</param>
public sealed record CaptureStatusEventArgs(string Message, bool IsWaiting = false, Exception? Error = null);

/// <summary>音声データイベント引数 (キャプチャ形式 48kHz mono float32 の 100 ms チャンク + タイムスタンプ)。</summary>
public sealed record AudioDataEventArgs(float[] AudioData, DateTime Timestamp);
