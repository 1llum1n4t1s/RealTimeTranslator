using RealTimeTranslator.Core.Models;

namespace RealTimeTranslator.Core.Interfaces;

/// <summary>
/// Gemini Live API の字幕クライアント。<see cref="IRealtimeTranscriber"/> の OpenAI 向け
/// <c>ConnectAsync</c> は使わず、Gemini 専用の接続スナップショットで接続する。
/// </summary>
public interface IGeminiLiveTranscriber : IRealtimeTranscriber
{
    /// <summary>
    /// 接続中セッションでモデルが返した出力音声の累積秒数 (コスト見積もり用)。
    /// 接続 (<see cref="ConnectAsync(GeminiLiveConnectionOptions, CancellationToken)"/>) ごとに 0 へリセットされる。
    /// </summary>
    double ModelOutputAudioSeconds { get; }

    Task ConnectAsync(GeminiLiveConnectionOptions options, CancellationToken ct = default);
}
