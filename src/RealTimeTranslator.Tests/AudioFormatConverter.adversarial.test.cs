using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// AudioFormatConverter の嫌がらせテスト
/// </summary>
[TestClass]
public sealed class AudioFormatConverterAdversarialTests
{
    // ═══════════════════════════════════════════════════════════════
    // 🗡️ カテゴリ1: 境界値・極端入力（Boundary Assault）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="boundary" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    [DataRow(1.0f, DisplayName = "上限ちょうど")]
    // float が 1.0 を超える場合（オーバードライブ音声）
    [DataRow(5.0f, DisplayName = "上限超過 5.0")]
    [DataRow(float.PositiveInfinity, DisplayName = "正の無限大")]
    public void Float32ToPcm16_PositiveBeyondOrAtLimit_ShouldClampTo32767(float input)
    {
        var result = AudioFormatConverter.Float32ToPcm16([input]);
        var value = BitConverter.ToInt16(result, 0);
        Assert.AreEqual((short)32767, value);
    }

    /// <adversarial category="boundary" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    [DataRow(-1.0f, DisplayName = "下限ちょうど")]
    [DataRow(-5.0f, DisplayName = "下限超過 -5.0")]
    [DataRow(float.NegativeInfinity, DisplayName = "負の無限大")]
    public void Float32ToPcm16_NegativeBeyondOrAtLimit_ShouldClampToMinus32767(float input)
    {
        var result = AudioFormatConverter.Float32ToPcm16([input]);
        var value = BitConverter.ToInt16(result, 0);
        Assert.AreEqual((short)-32767, value);
    }

    /// <adversarial category="boundary" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Float32ToPcm16_NaN_ShouldConvertToZero()
    {
        // rere A2-005: NaN は実装依存の変換に任せず、明示的に 0 (無音) へ倒す。
        var result = AudioFormatConverter.Float32ToPcm16([float.NaN]);
        Assert.AreEqual(2, result.Length, "NaN入力でも2バイト（1サンプル分）のPCM16を返すべき");
        Assert.AreEqual((short)0, BitConverter.ToInt16(result, 0), "NaN は 0 (無音) になるべき");
    }

    /// <adversarial category="boundary" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Float32ToPcm16_ByteOrderShouldBeLittleEndian()
    {
        // PCM16 LE: 0x00FF = 255 → bytes[0]=0xFF, bytes[1]=0x00
        var result = AudioFormatConverter.Float32ToPcm16([0.5f]);
        var value = BitConverter.ToInt16(result, 0);
        Assert.IsTrue(value > 0, "0.5f は正のPCM16値になるべき");
        Assert.AreEqual(result[0], (byte)(value & 0xFF), "下位バイトが先（LE）");
        Assert.AreEqual(result[1], (byte)((value >> 8) & 0xFF), "上位バイトが後（LE）");
    }

    // ═══════════════════════════════════════════════════════════════
    // 🔀 カテゴリ4: 状態遷移の矛盾（State Machine Abuse）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="state" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Float32ToPcm16_OutputLengthIsAlways2xInput()
    {
        for (int size = 0; size <= 100; size++)
        {
            var input = new float[size];
            var result = AudioFormatConverter.Float32ToPcm16(input);
            Assert.AreEqual(size * 2, result.Length,
                $"入力 {size} サンプル → 出力 {size * 2} バイトであるべき");
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // 🎭 カテゴリ5: 型パンチ・プロトコル違反（Type Punching）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="type" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Float32ToPcm16_Subnormals_ShouldNotCrash()
    {
        // 非正規化浮動小数点数（極めて小さい値）
        var subnormals = new[] { float.Epsilon, -float.Epsilon, 1e-38f, -1e-38f };
        var result = AudioFormatConverter.Float32ToPcm16(subnormals);
        Assert.AreEqual(8, result.Length);
        // 極めて小さいので全て0に変換されるべき
        for (int i = 0; i < 4; i++)
        {
            var value = BitConverter.ToInt16(result, i * 2);
            Assert.AreEqual((short)0, value, $"サブノーマル index {i} は0になるべき");
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // 🔁 Pcm16ToFloat32（送話・試聴の出力バッファが共用する逆変換）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="boundary" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Pcm16ToFloat32_BoundaryValues_ShouldScaleBy32768()
    {
        // 送話と試聴で同じ音量になる契約: short / 32768。最小値は -1.0、最大値は 1.0 未満。
        short[] values = [short.MinValue, -1, 0, 1, short.MaxValue];
        var bytes = new byte[values.Length * 2];
        for (int i = 0; i < values.Length; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 2), values[i]);

        var result = AudioFormatConverter.Pcm16ToFloat32(bytes);

        Assert.AreEqual(values.Length, result.Length);
        for (int i = 0; i < values.Length; i++)
            Assert.AreEqual(values[i] / 32768f, result[i], $"index {i}");
    }

    /// <adversarial category="boundary" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Pcm16ToFloat32_OddByteCount_ShouldIgnoreTrailingByte()
    {
        var result = AudioFormatConverter.Pcm16ToFloat32([0x00, 0x40, 0x7F]);
        Assert.AreEqual(1, result.Length);
        Assert.AreEqual(0.5f, result[0]);
        Assert.AreEqual(0, AudioFormatConverter.Pcm16ToFloat32([]).Length);
    }
}
