using System;

namespace RealTimeTranslator.UI.ViewModels;

/// <summary>
/// 入力レベルメーター (字幕側・ボイス通訳側) で共有する、 dB からメーター幅への換算とクリップ判定の定数。
/// 表示単位の文字列 (dB / dBFS) は各 ViewModel 側で持つ。
/// </summary>
internal static class LevelMeterMath
{
    /// <summary>メーター下限 (dBFS)。 これ以下は無音 (-∞) 扱い。</summary>
    public const double FloorDb = -60.0;

    /// <summary>
    /// クリップ判定のしきい値 (dBFS)。 PCM16 変換のクランプは振幅 1.0 (= 0 dBFS) で発生するため、
    /// float の丸め誤差で 0.0 ちょうどを取り逃がさないよう僅かに手前で判定する。
    /// </summary>
    public const double ClipThresholdDb = -0.1;

    /// <summary>
    /// クリップ点灯の保持時間。 レベル更新は約 50ms 間隔なので、 保持しないと瞬間的なクリップが
    /// 1 フレームだけ点灯して人間には視認できない。 OBS 等のメーターと同じくホールドさせる。
    /// </summary>
    public static readonly TimeSpan ClipHoldDuration = TimeSpan.FromSeconds(1.5);

    /// <summary>dB を下限 (<see cref="FloorDb"/>) から 0 dBFS までの 0..1 のメーター幅へ換算する。</summary>
    public static double ToNorm(double db) => Math.Clamp((db - FloorDb) / (0.0 - FloorDb), 0d, 1d);
}
