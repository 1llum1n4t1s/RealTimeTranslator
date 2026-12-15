namespace RealTimeTranslator.Core.Services;

/// <summary>
/// 再接続の待ち時間を計算する状態を持たない補助。OpenAI / Gemini の両クライアントが共用する。
/// </summary>
internal static class ReconnectBackoff
{
    /// <summary>待ち時間の下限 (ms)。jitter 適用後の値に掛ける。</summary>
    internal const int MinDelayMs = 100;

    /// <summary>待ち時間の上限 (ms)。指数増加後と jitter 適用後の両方に掛ける。</summary>
    internal const int MaxDelayMs = 30000;

    /// <summary>jitter の幅 (±20%)。</summary>
    private const double JitterRange = 0.4;

    /// <summary>
    /// 試行回数に応じた指数 backoff の基準値 (ms) を返す。1 回目は <paramref name="reconnectDelayMs"/> そのもの。
    /// </summary>
    /// <param name="attempt">1 から始まる再接続の試行回数。</param>
    /// <param name="reconnectDelayMs">初回の待ち時間 (ms)。</param>
    internal static int ComputeBaseDelayMs(int attempt, int reconnectDelayMs)
    {
        var shift = Math.Min(attempt - 1, 30);
        return (int)Math.Min((long)reconnectDelayMs << shift, MaxDelayMs);
    }

    /// <summary>
    /// 基準値へ ±20% の jitter を加え、100〜30000 ms に収める。同期した再接続で接続先へ集中アクセスしないための処理。
    /// </summary>
    /// <param name="baseDelayMs"><see cref="ComputeBaseDelayMs"/> の結果。</param>
    /// <param name="randomUnit">0 以上 1 未満の乱数 (<see cref="Random.NextDouble"/> の値)。</param>
    internal static int ApplyJitter(int baseDelayMs, double randomUnit)
    {
        var jitterPercent = (randomUnit * JitterRange) - (JitterRange / 2);
        return (int)Math.Clamp(baseDelayMs * (1.0 + jitterPercent), MinDelayMs, MaxDelayMs);
    }
}
