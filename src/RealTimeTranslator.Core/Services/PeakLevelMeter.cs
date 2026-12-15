using RealTimeTranslator.Core.Services.Audio;

namespace RealTimeTranslator.Core.Services;

/// <summary>
/// 入力レベルメーター用のピークホールド計測器。 約 50 ms の間引き窓の中で最大振幅を保持し、
/// 窓が開いたときだけ dBFS へ変換して返す。 単一スレッドからの呼び出しを前提とし、 排他はしない。
/// 呼び出し側は入力ゲイン適用後のサンプルを渡し、 プレビューと本番を同時に動かさない責務を持つ。
/// </summary>
internal sealed class PeakLevelMeter
{
    private static readonly TimeSpan EmitInterval = TimeSpan.FromMilliseconds(50);

    private DateTime _lastEmitUtc = DateTime.MinValue;
    private float _peakAccum;

    /// <summary>
    /// サンプルのピークを窓内の最大値へ反映する。 前回の通知から 50 ms 以上経っていれば、
    /// 窓内ピークを dBFS で返して窓をリセットする。
    /// </summary>
    /// <returns>通知すべき値が得られたとき <see langword="true"/>。</returns>
    public bool TryUpdate(ReadOnlySpan<float> samples, out float db)
    {
        float peak = _peakAccum;
        for (int i = 0; i < samples.Length; i++)
        {
            float a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        _peakAccum = peak;

        var now = DateTime.UtcNow;
        if (now - _lastEmitUtc < EmitInterval)
        {
            db = 0f;
            return false;
        }
        _lastEmitUtc = now;
        db = DspMath.AmplitudeToDb(_peakAccum);
        _peakAccum = 0f; // 間引き窓をリセット
        return true;
    }

    /// <summary>保持中のピークと間引き窓を初期状態へ戻す。</summary>
    public void Reset()
    {
        _lastEmitUtc = DateTime.MinValue;
        _peakAccum = 0f;
    }
}
