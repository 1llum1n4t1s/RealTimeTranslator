using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// 送話・試聴が共有する出力リング (最大2秒) の特性テスト。
/// 無音の蓄積抑制、2秒上限、レート変更、Mute、Read のゼロ補完を両方の構成で同じ内容で確かめ、
/// ゲーム PTT のゲートと上限超過の診断値は送話の構成だけで確かめる。
/// </summary>
[TestClass]
public sealed class VoiceOutputBufferTests
{
    private const int DeviceRate = 8000;
    private const int Capacity = DeviceRate * 2;

    private const string VoiceOverflow = "音声出力が2秒の上限を超えたため、仮想マイクへの出力を停止しました。";
    private const string VoiceRateChanged = "再生中に音声のサンプリングレートが変更されました。";
    private const string PlaybackOverflow = "試聴音声が2秒の上限を超えたため、試聴を停止しました。";
    private const string PlaybackRateChanged = "試聴中に音声のサンプリングレートが変更されました。";

    private static VoiceOutputRingBuffer Create(bool isVoice) => isVoice
        ? new VoiceOutputRingBuffer(DeviceRate, VoiceOverflow, VoiceRateChanged, includeOverflowDiagnostics: true)
        : new VoiceOutputRingBuffer(DeviceRate, PlaybackOverflow, PlaybackRateChanged, includeOverflowDiagnostics: false);

    private static string OverflowMessage(bool isVoice) => isVoice ? VoiceOverflow : PlaybackOverflow;

    private static string RateChangedMessage(bool isVoice) => isVoice ? VoiceRateChanged : PlaybackRateChanged;

    private static byte[] Pcm(params short[] samples)
    {
        var bytes = new byte[samples.Length * sizeof(short)];
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * sizeof(short)), samples[i]);
        return bytes;
    }

    private static byte[] Repeat(short value, int count) => Pcm(Enumerable.Repeat(value, count).ToArray());

    private static float[] ReadFloats(VoiceOutputRingBuffer buffer, int count)
    {
        var bytes = new byte[count * sizeof(float)];
        var read = buffer.Read(bytes);
        Assert.AreEqual(bytes.Length, read);
        return MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray();
    }

    private sealed class FakeGate
    {
        public bool Allow { get; set; } = true;
        public List<int> TryReadArguments { get; } = [];
        public int ClearCount { get; private set; }
        public int ClearPendingCount { get; private set; }

        public VoiceOutputGate ToGate() => new(
            samples => { TryReadArguments.Add(samples); return Allow; },
            () => ClearCount++,
            () => ClearPendingCount++);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 実音が待機していない間の無音は積まず後続の実音が先頭から読める(bool isVoice)
    {
        var buffer = Create(isVoice);

        // 2秒ちょうど (上限と同数) の無音を何度送っても積まれず、上限にも達しない。
        for (var i = 0; i < 3; i++) buffer.Append(Repeat(0, Capacity), DeviceRate);
        buffer.Append(Pcm(16384, 8192), DeviceRate);

        CollectionAssert.AreEqual(new[] { 0.5f, 0.25f, 0f }, ReadFloats(buffer, 3));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 実音が待機している間の無音は積まれる(bool isVoice)
    {
        var buffer = Create(isVoice);

        buffer.Append(Pcm(16384, 16384), DeviceRate);
        buffer.Append(Repeat(0, 3), DeviceRate);
        buffer.Append(Pcm(8192), DeviceRate);

        CollectionAssert.AreEqual(new[] { 0.5f, 0.5f, 0f, 0f, 0f, 0.25f }, ReadFloats(buffer, 6));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 無音だけでもリサンプラは進み実音の後のフィルタ末尾は積まれる(bool isVoice)
    {
        var buffer = Create(isVoice);
        const int inputRate = DeviceRate / 2;

        buffer.Append(Repeat(16384, 400), inputRate);
        ReadFloats(buffer, Capacity); // 待機分をすべて読み出して空にする。

        var tail = new List<float>();
        for (var i = 0; i < 5; i++)
        {
            buffer.Append(Repeat(0, 400), inputRate);
            tail.AddRange(ReadFloats(buffer, Capacity));
        }

        // 無音のチャンクがリサンプラを通らなければ、実音の末尾は一度も出てこない。
        Assert.IsTrue(tail.Any(sample => sample != 0f));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 最初から無音だけならリサンプルしても何も積まない(bool isVoice)
    {
        var buffer = Create(isVoice);

        for (var i = 0; i < 3; i++) buffer.Append(Repeat(0, 400), DeviceRate / 2);

        Assert.IsTrue(ReadFloats(buffer, 64).All(sample => sample == 0f));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 単一チャンクの上限は無音でも変換前の長さで判定される(bool isVoice)
    {
        var buffer = Create(isVoice);

        var sameRate = Assert.ThrowsExactly<IOException>(() => buffer.Append(Repeat(0, Capacity + 1), DeviceRate));
        Assert.AreEqual(OverflowMessage(isVoice), sameRate.Message);

        // 入力 4000Hz の 8001 サンプルは、機器レートへ換算すると 16002 サンプルで上限を超える。
        var resampled = Assert.ThrowsExactly<IOException>(() => buffer.Append(Repeat(0, Capacity / 2 + 1), DeviceRate / 2));
        Assert.AreEqual(OverflowMessage(isVoice), resampled.Message);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 待機分との合計は実音待機中だけ上限判定され超えると例外になる(bool isVoice)
    {
        var buffer = Create(isVoice);

        // 上限ちょうどまでは積める。
        buffer.Append(Repeat(16384, Capacity), DeviceRate);
        var overflow = Assert.ThrowsExactly<IOException>(() => buffer.Append(Repeat(0, 1), DeviceRate));
        Assert.AreEqual(OverflowMessage(isVoice), overflow.Message);

        // 実音 1 サンプルが待機中なら、無音 2 秒分は合計で超える。
        var other = Create(isVoice);
        other.Append(Pcm(16384), DeviceRate);
        var otherOverflow = Assert.ThrowsExactly<IOException>(() => other.Append(Repeat(0, Capacity), DeviceRate));
        Assert.AreEqual(OverflowMessage(isVoice), otherOverflow.Message);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 待機分があるときのレート変更は例外になる(bool isVoice)
    {
        var buffer = Create(isVoice);
        buffer.Append(Pcm(16384, 16384), DeviceRate);

        var error = Assert.ThrowsExactly<IOException>(() => buffer.Append(Pcm(16384), DeviceRate / 2));

        Assert.AreEqual(RateChangedMessage(isVoice), error.Message);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void 待機分が空ならレート変更は差し替えられる(bool isVoice)
    {
        var buffer = Create(isVoice);
        buffer.Append(Pcm(16384), DeviceRate);
        ReadFloats(buffer, 1);

        buffer.Append(Repeat(16384, 100), DeviceRate / 2);
        buffer.Clear();
        buffer.Append(Pcm(16384, 8192, 4096), DeviceRate);

        // Clear でレートが未設定へ戻り、リサンプラも外れるので、同じレートの入力はそのまま読める。
        CollectionAssert.AreEqual(new[] { 0.5f, 0.25f, 0.125f }, ReadFloats(buffer, 3));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void Clearで待機分が捨てられレート変更の例外にならない(bool isVoice)
    {
        var buffer = Create(isVoice);
        buffer.Append(Pcm(16384, 16384), DeviceRate);

        buffer.Clear();
        buffer.Append(Repeat(0, 100), DeviceRate / 2);

        // 破棄された待機分は戻らず、無音は積まれない。
        Assert.IsTrue(ReadFloats(buffer, 8).All(sample => sample == 0f));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void Mute後のAppendは無視され上限超過でも例外にならない(bool isVoice)
    {
        var buffer = Create(isVoice);
        buffer.Append(Pcm(16384, 16384), DeviceRate);

        buffer.Mute();
        buffer.Append(Repeat(16384, Capacity * 2), DeviceRate);
        buffer.Append(Pcm(16384), DeviceRate / 2);

        Assert.IsTrue(ReadFloats(buffer, 4).All(sample => sample == 0f));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "送話")]
    [DataRow(false, DisplayName = "試聴")]
    public void Readは不足分をゼロで埋めて要求どおりの長さを返す(bool isVoice)
    {
        var buffer = Create(isVoice);
        buffer.Append(Pcm(16384, 8192), DeviceRate);

        CollectionAssert.AreEqual(new[] { 0.5f, 0.25f, 0f, 0f, 0f }, ReadFloats(buffer, 5));
        CollectionAssert.AreEqual(new[] { 0f, 0f }, ReadFloats(buffer, 2));
    }

    [TestMethod]
    public void 送話はゲートがfalseを返す間は消費せず許可後に読み出せる()
    {
        var gate = new FakeGate { Allow = false };
        var buffer = Create(isVoice: true);
        buffer.SetGate(gate.ToGate());
        buffer.Append(Pcm(16384, 16384), DeviceRate);

        CollectionAssert.AreEqual(new[] { 0f, 0f }, ReadFloats(buffer, 2));
        gate.Allow = true;
        CollectionAssert.AreEqual(new[] { 0.5f, 0.5f }, ReadFloats(buffer, 2));
        CollectionAssert.AreEqual(new[] { 2, 2 }, gate.TryReadArguments);
    }

    [TestMethod]
    public void 送話は末尾の無音をゲートへ渡す実音位置に数えない()
    {
        var gate = new FakeGate();
        var buffer = Create(isVoice: true);
        buffer.SetGate(gate.ToGate());
        buffer.Append(Pcm(16384, 0, 8192, 0, 0), DeviceRate);

        ReadFloats(buffer, 5);

        CollectionAssert.AreEqual(new[] { 3 }, gate.TryReadArguments);
    }

    [TestMethod]
    public void 送話は読み出し範囲に実音がなければゲートを呼ばない()
    {
        var gate = new FakeGate();
        var buffer = Create(isVoice: true);
        buffer.SetGate(gate.ToGate());
        buffer.Append(Pcm(16384, 0, 0, 0), DeviceRate);

        ReadFloats(buffer, 1);
        ReadFloats(buffer, 3);

        CollectionAssert.AreEqual(new[] { 1 }, gate.TryReadArguments);
    }

    [TestMethod]
    public void 送話のClearとClearPendingOutputとMuteは別のゲート操作を呼ぶ()
    {
        var gate = new FakeGate();
        var buffer = Create(isVoice: true);
        buffer.SetGate(gate.ToGate());

        buffer.Clear();
        Assert.AreEqual(1, gate.ClearCount);
        Assert.AreEqual(0, gate.ClearPendingCount);

        buffer.ClearPendingOutput();
        Assert.AreEqual(1, gate.ClearCount);
        Assert.AreEqual(1, gate.ClearPendingCount);

        buffer.Mute();
        Assert.AreEqual(2, gate.ClearCount);
        Assert.AreEqual(1, gate.ClearPendingCount);
    }

    [TestMethod]
    public void 送話の上限超過は診断値を現行と同じキーと順序で持つ()
    {
        var buffer = Create(isVoice: true);

        var error = Assert.ThrowsExactly<IOException>(() => buffer.Append(Repeat(0, Capacity + 1), DeviceRate));

        var keys = error.Data.Keys.Cast<string>().ToList();
        CollectionAssert.AreEqual(new[]
        {
            "OutputQueuedMilliseconds",
            "OutputQueuedNonSilentSamples",
            "OutputQueuedPeak",
            "OutputIncomingMilliseconds",
            "OutputInputPeak",
            "OutputInputSilent",
            "OutputReadCalls",
            "OutputReadSamples",
            "OutputLastReadAgeMilliseconds",
            "OutputSampleRate",
            "OutputInputSampleRate",
        }, keys);
        Assert.AreEqual(0d, error.Data["OutputQueuedMilliseconds"]);
        Assert.AreEqual(0, error.Data["OutputQueuedNonSilentSamples"]);
        Assert.AreEqual(true, error.Data["OutputInputSilent"]);
        Assert.AreEqual(0L, error.Data["OutputReadCalls"]);
        Assert.AreEqual(-1d, error.Data["OutputLastReadAgeMilliseconds"]);
        Assert.AreEqual(DeviceRate, error.Data["OutputSampleRate"]);
        Assert.AreEqual(DeviceRate, error.Data["OutputInputSampleRate"]);
    }

    [TestMethod]
    public void 試聴の上限超過は診断値を持たない()
    {
        var buffer = Create(isVoice: false);

        var single = Assert.ThrowsExactly<IOException>(() => buffer.Append(Repeat(0, Capacity + 1), DeviceRate));
        Assert.AreEqual(0, single.Data.Count);

        buffer.Append(Repeat(16384, Capacity), DeviceRate);
        var total = Assert.ThrowsExactly<IOException>(() => buffer.Append(Pcm(16384), DeviceRate));
        Assert.AreEqual(0, total.Data.Count);
    }
}
