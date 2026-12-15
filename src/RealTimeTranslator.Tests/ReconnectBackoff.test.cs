using System.Buffers;
using System.Threading.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

[TestClass]
public class ReconnectBackoffTests
{
    [TestMethod]
    public void 基準値は試行ごとに倍になり30秒で頭打ちになる()
    {
        Assert.AreEqual(1000, ReconnectBackoff.ComputeBaseDelayMs(1, 1000));
        Assert.AreEqual(2000, ReconnectBackoff.ComputeBaseDelayMs(2, 1000));
        Assert.AreEqual(4000, ReconnectBackoff.ComputeBaseDelayMs(3, 1000));
        Assert.AreEqual(30000, ReconnectBackoff.ComputeBaseDelayMs(6, 1000));
        Assert.AreEqual(30000, ReconnectBackoff.ComputeBaseDelayMs(100, 1000));
    }

    [TestMethod]
    public void 基準値は巨大な初期待ち時間でもオーバーフローせず30秒に収まる()
    {
        Assert.AreEqual(30000, ReconnectBackoff.ComputeBaseDelayMs(31, int.MaxValue));
        Assert.AreEqual(30000, ReconnectBackoff.ComputeBaseDelayMs(1000, int.MaxValue));
    }

    [TestMethod]
    public void 初期待ち時間が0なら基準値も0のまま()
    {
        Assert.AreEqual(0, ReconnectBackoff.ComputeBaseDelayMs(1, 0));
        Assert.AreEqual(0, ReconnectBackoff.ComputeBaseDelayMs(30, 0));
    }

    [TestMethod]
    public void jitterは基準値の前後20パーセントになる()
    {
        // 浮動小数点の切り捨てで 1 ms ずれ得るので、±1 ms を許容する。
        AssertNear(8000, ReconnectBackoff.ApplyJitter(10000, 0.0));
        AssertNear(10000, ReconnectBackoff.ApplyJitter(10000, 0.5));
        AssertNear(12000, ReconnectBackoff.ApplyJitter(10000, 1.0));
    }

    private static void AssertNear(int expected, int actual)
        => Assert.IsTrue(Math.Abs(expected - actual) <= 1, $"期待 {expected} 実際 {actual}");

    [TestMethod]
    public void jitter適用後は100から30000の範囲に収まる()
    {
        Assert.AreEqual(100, ReconnectBackoff.ApplyJitter(0, 0.5));
        Assert.AreEqual(100, ReconnectBackoff.ApplyJitter(50, 0.0));
        Assert.AreEqual(30000, ReconnectBackoff.ApplyJitter(30000, 1.0));
        AssertNear(24000, ReconnectBackoff.ApplyJitter(30000, 0.0));
    }

    [TestMethod]
    public void 送信batchは先頭チャンクとキューの残りを順に連結する()
    {
        var channel = Channel.CreateUnbounded<byte[]>();
        channel.Writer.TryWrite([3, 4]);
        channel.Writer.TryWrite([5]);
        var batch = new ArrayBufferWriter<byte>();
        batch.Write<byte>([9, 9, 9]);

        SendBatchDrainer.Drain(batch, [1, 2], channel.Reader);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, batch.WrittenSpan.ToArray());
        Assert.IsFalse(channel.Reader.TryRead(out _), "キューは空になる");
    }

    [TestMethod]
    public void 送信batchはキューが空なら先頭チャンクだけになる()
    {
        var channel = Channel.CreateUnbounded<byte[]>();
        var batch = new ArrayBufferWriter<byte>();

        SendBatchDrainer.Drain(batch, [7, 8], channel.Reader);

        CollectionAssert.AreEqual(new byte[] { 7, 8 }, batch.WrittenSpan.ToArray());
    }
}
