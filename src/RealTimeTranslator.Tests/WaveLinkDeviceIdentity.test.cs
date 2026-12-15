using Microsoft.VisualStudio.TestTools.UnitTesting;
using NAudio.CoreAudioApi;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// WaveLinkDeviceIdentity.Classify (列挙・開始で共用する判定) の特性化テスト。
/// 実機の topology を使わず、readNode を差し替えて HardwareID 判定と用途判定を固定する。
/// </summary>
[TestClass]
public sealed class WaveLinkDeviceIdentityTests
{
    private const string UsbId = @"USB\VID_0FD9&PID_0096";
    private const string EnumId = @"TUSBAUDIO_ENUM\VID_0FD9&PID_0096&KS";

    /// <summary>adapter(1) → 親(2) → root(3) の3段ツリーを返す readNode。</summary>
    private static Func<uint, WaveLinkDeviceNode?> Tree(string[] adapterIds, string[]? parentIds = null) => node => node switch
    {
        1 => new WaveLinkDeviceNode(adapterIds, 2),
        2 => new WaveLinkDeviceNode(parentIds ?? [], 3),
        3 => new WaveLinkDeviceNode([], null),
        _ => null,
    };

    [TestMethod]
    [DataRow(UsbId)]
    [DataRow(EnumId)]
    [DataRow(@"usb\vid_0fd9&pid_0096")]
    public void Render_Wave_Link_の既知チャンネルは出力として許可する(string hardwareId)
    {
        var kind = WaveLinkDeviceIdentity.Classify(DataFlow.Render, "System", 1, Tree([hardwareId]));
        Assert.AreEqual(VoiceAudioDeviceKind.WaveLinkOutput, kind);
    }

    [TestMethod]
    public void 親ノードの_HardwareID_でも_Wave_Link_と判定する()
    {
        var kind = WaveLinkDeviceIdentity.Classify(DataFlow.Render, "Game", 1, Tree(["OTHER"], [EnumId]));
        Assert.AreEqual(VoiceAudioDeviceKind.WaveLinkOutput, kind);
    }

    [TestMethod]
    [DataRow("Wave Mic")]
    public void Render_Wave_Link_でも対象外チャンネルは使えない(string? description)
    {
        // 許可リスト外の説明 (Stream Mix・null を含む) は同じ判定分岐で Unavailable になる。
        var kind = WaveLinkDeviceIdentity.Classify(DataFlow.Render, description, 1, Tree([UsbId]));
        Assert.AreEqual(VoiceAudioDeviceKind.Unavailable, kind);
    }

    [TestMethod]
    public void Capture_Wave_Link_はマイクにしない()
    {
        var kind = WaveLinkDeviceIdentity.Classify(DataFlow.Capture, "Wave Mic", 1, Tree([UsbId]));
        Assert.AreEqual(VoiceAudioDeviceKind.Unavailable, kind);
    }

    [TestMethod]
    public void Wave_Link_以外の_Capture_はマイク_Render_は使えない()
    {
        Assert.AreEqual(VoiceAudioDeviceKind.Microphone,
            WaveLinkDeviceIdentity.Classify(DataFlow.Capture, "Mic", 1, Tree(["USB\\VID_1234&PID_5678"])));
        Assert.AreEqual(VoiceAudioDeviceKind.Unavailable,
            WaveLinkDeviceIdentity.Classify(DataFlow.Render, "System", 1, Tree(["USB\\VID_1234&PID_5678"])));
    }

    [TestMethod]
    public void HardwareID_は部分一致では_Wave_Link_と見なさない()
    {
        var kind = WaveLinkDeviceIdentity.Classify(DataFlow.Capture, "Mic", 1, Tree([UsbId + "&MI_00", "X" + EnumId]));
        Assert.AreEqual(VoiceAudioDeviceKind.Microphone, kind);
    }

    [TestMethod]
    public void ノード取得失敗と巡回と未対応方向は使えない()
    {
        Assert.AreEqual(VoiceAudioDeviceKind.Unavailable,
            WaveLinkDeviceIdentity.Classify(DataFlow.Capture, "Mic", 1, _ => null));
        Assert.AreEqual(VoiceAudioDeviceKind.Unavailable,
            WaveLinkDeviceIdentity.Classify(DataFlow.Capture, "Mic", 1, _ => new WaveLinkDeviceNode([], 1)));
        Assert.AreEqual(VoiceAudioDeviceKind.Unavailable,
            WaveLinkDeviceIdentity.Classify(DataFlow.All, "Mic", 1, Tree([])));
        Assert.AreEqual(VoiceAudioDeviceKind.Unavailable,
            WaveLinkDeviceIdentity.Classify(DataFlow.Capture, "Mic", null, Tree([])));
    }
}
