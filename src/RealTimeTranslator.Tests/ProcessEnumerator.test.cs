using RealTimeTranslator.UI.Services;
using RealTimeTranslator.UI.ViewModels;

namespace RealTimeTranslator.Tests;

/// <summary>
/// プロセス一覧の絞り込み・並べ替えと、前回選択の復元先決定 (純粋関数) のテスト。
/// OS からの読み取り (Process / MMDevice) は実機確認の対象でここでは扱わない。
/// </summary>
[TestClass]
public class ProcessEnumeratorTests
{
    private const int CurrentPid = 1;

    private static ProcessSnapshot Snap(int id, string name, string title = "", bool hasWindow = false)
        => new(id, name, string.Empty, title, hasWindow);

    private static ProcessInfo Info(int id, string name)
        => new() { Id = id, Name = name };

    [TestMethod]
    public void セッションを持つPIDがあるとき_そのPIDだけが載りタイトルが空でもよい()
    {
        var snapshots = new[]
        {
            Snap(10, "chrome", title: string.Empty, hasWindow: false),
            Snap(20, "notepad", title: "メモ", hasWindow: true),
        };

        var result = ProcessEnumerator.Build(snapshots, new HashSet<int> { 10 }, CurrentPid);

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual(10, result[0].Id);
        Assert.AreEqual(string.Empty, result[0].Title);
    }

    [TestMethod]
    public void セッションを持つPIDがないとき_メインウィンドウがありタイトルが空でないものだけが載る()
    {
        var snapshots = new[]
        {
            Snap(10, "a", title: "A", hasWindow: true),
            Snap(11, "b", title: "B", hasWindow: false),
            Snap(12, "c", title: "  ", hasWindow: true),
            Snap(13, "d", title: string.Empty, hasWindow: true),
        };

        var result = ProcessEnumerator.Build(snapshots, new HashSet<int>(), CurrentPid);

        CollectionAssert.AreEqual(new[] { 10 }, result.Select(p => p.Id).ToArray());
    }

    [TestMethod]
    public void 自分自身は両方の経路で除外される()
    {
        var snapshots = new[]
        {
            Snap(CurrentPid, "self", title: "自分", hasWindow: true),
            Snap(10, "other", title: "他", hasWindow: true),
        };

        var withSessions = ProcessEnumerator.Build(snapshots, new HashSet<int> { CurrentPid, 10 }, CurrentPid);
        var fallback = ProcessEnumerator.Build(snapshots, new HashSet<int>(), CurrentPid);

        CollectionAssert.AreEqual(new[] { 10 }, withSessions.Select(p => p.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 10 }, fallback.Select(p => p.Id).ToArray());
    }

    [TestMethod]
    public void 並び順は名前_IDの順で_スナップショットの値がProcessInfoへ写る()
    {
        var snapshots = new[]
        {
            new ProcessSnapshot(30, "b", "製品B", "題B", true),
            new ProcessSnapshot(25, "a", "製品A2", "題A2", true),
            new ProcessSnapshot(12, "a", "製品A1", "題A1", true),
        };

        var result = ProcessEnumerator.Build(snapshots, new HashSet<int> { 30, 25, 12 }, CurrentPid);

        CollectionAssert.AreEqual(new[] { 12, 25, 30 }, result.Select(p => p.Id).ToArray());
        Assert.AreEqual("a", result[0].Name);
        Assert.AreEqual("製品A1", result[0].ProductName);
        Assert.AreEqual("題A1", result[0].Title);
    }

    [TestMethod]
    public void 同名が複数あるとき_保存したPIDのプロセスへ復元される()
    {
        var small = Info(100, "chrome");
        var large = Info(200, "chrome");

        var target = ProcessEnumerator.ResolveRestoreTarget(
            new[] { small, large }, current: null, savedName: "chrome", savedId: 200, out var reason);

        Assert.AreSame(large, target);
        Assert.AreEqual(ProcessRestoreReason.ById, reason);
    }

    [TestMethod]
    public void PID一致が選択中と同じ参照なら_同名でPIDが小さい別プロセスへ選び直さない()
    {
        var small = Info(100, "chrome");
        var large = Info(200, "chrome");

        var target = ProcessEnumerator.ResolveRestoreTarget(
            new[] { small, large }, current: large, savedName: "chrome", savedId: 200, out var reason);

        Assert.AreSame(large, target);
        Assert.AreEqual(ProcessRestoreReason.ById, reason);
    }

    [TestMethod]
    public void 一覧の更新で選択中が古い参照のとき_同じPIDの新しい参照が返る()
    {
        var oldSelected = Info(200, "chrome");
        var refreshed = Info(200, "chrome");

        var target = ProcessEnumerator.ResolveRestoreTarget(
            new[] { Info(100, "chrome"), refreshed }, current: oldSelected, savedName: "chrome", savedId: 200, out _);

        Assert.AreSame(refreshed, target);
    }

    [TestMethod]
    public void PIDが見つからないとき_名前一致へ復元される()
    {
        var first = Info(100, "chrome");
        var second = Info(200, "Chrome");

        var target = ProcessEnumerator.ResolveRestoreTarget(
            new[] { Info(50, "other"), first, second }, current: null, savedName: "chrome", savedId: 999, out var reason);

        Assert.AreSame(first, target);
        Assert.AreEqual(ProcessRestoreReason.ByName, reason);
    }

    [TestMethod]
    public void 保存がなく選択もないとき_先頭を既定選択し_選択があれば維持する()
    {
        var a = Info(10, "a");
        var b = Info(20, "b");

        var none = ProcessEnumerator.ResolveRestoreTarget(
            new[] { a, b }, current: null, savedName: string.Empty, savedId: 0, out var noneReason);
        var kept = ProcessEnumerator.ResolveRestoreTarget(
            new[] { a, b }, current: b, savedName: null, savedId: 0, out var keptReason);

        Assert.AreSame(a, none);
        Assert.AreEqual(ProcessRestoreReason.First, noneReason);
        Assert.AreSame(b, kept);
        Assert.AreEqual(ProcessRestoreReason.None, keptReason);
    }

    [TestMethod]
    public void 一覧が空のとき_復元先はない()
    {
        var target = ProcessEnumerator.ResolveRestoreTarget(
            Array.Empty<ProcessInfo>(), current: null, savedName: "chrome", savedId: 1, out var reason);

        Assert.IsNull(target);
        Assert.AreEqual(ProcessRestoreReason.None, reason);
    }
}
