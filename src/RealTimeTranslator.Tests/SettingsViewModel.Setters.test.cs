using RealTimeTranslator.Core.Models;
using RealTimeTranslator.Core.Services;
using RealTimeTranslator.UI.ViewModels;

namespace RealTimeTranslator.Tests;

/// <summary>
/// SettingsViewModel の手書き setter が共通で守る契約を固定する。
/// 「値が違えば代入 → 通知 (プロパティ名) → 保存予約」「同じ値・許容差内・null は何も起こさない」
/// (ComboBox が値を返してきたときの保存ループ防止)。 setter の実装方式を変えても契約が崩れないための回帰テスト。
/// 保存の予約は FlushPendingSaveAsync で確定させ、 保存サービスの呼び出し回数で観測する
/// (Flush 後の Avalonia UI thread への通知は観測しない)。
/// </summary>
[TestClass]
public sealed class SettingsViewModelSettersTests
{
    private sealed class CountingSettingsService : ISettingsService
    {
        public int SaveCount { get; private set; }
        public void ResetForTest() => SaveCount = 0;
        public Task SaveAsync(AppSettings settings)
        {
            SaveCount++;
            return Task.CompletedTask;
        }
        public void DecryptApiKey(AppSettings settings) { }
    }

    private sealed class Fixture
    {
        public required AppSettings Settings { get; init; }
        public required OverlayViewModel Overlay { get; init; }
        public required SettingsViewModel Vm { get; init; }
        public required CountingSettingsService Service { get; init; }
        public List<string?> Changed { get; } = new();

        /// <summary>保留中の保存を確定し、 これまでの保存回数を返す。</summary>
        public async Task<int> FlushAsync()
        {
            await Vm.FlushPendingSaveAsync();
            return Service.SaveCount;
        }
    }

    /// <summary>組み立て直後の矯正保存を確定して回数を 0 に戻し、 以降の通知だけを記録する状態で返す。</summary>
    private static async Task<Fixture> CreateAsync(Action<AppSettings>? configure = null)
    {
        var settings = new AppSettings();
        configure?.Invoke(settings);
        var monitor = new StubOptionsMonitor(settings);
        var overlay = new OverlayViewModel(monitor);
        var service = new CountingSettingsService();
        var vm = new SettingsViewModel(monitor, service, overlay);
        await vm.FlushPendingSaveAsync();
        var fixture = new Fixture { Settings = settings, Overlay = overlay, Vm = vm, Service = service };
        service.ResetForTest();
        vm.PropertyChanged += (_, e) => fixture.Changed.Add(e.PropertyName);
        return fixture;
    }

    // ───────── 値が違うとき ─────────

    [TestMethod]
    public async Task 文字列は大文字小文字違いも別の値として通知し保存を予約する()
    {
        var f = await CreateAsync();

        f.Vm.ApiKey = "key";
        f.Vm.ApiKey = "KEY";

        CollectionAssert.AreEqual(new[] { nameof(SettingsViewModel.ApiKey), nameof(SettingsViewModel.ApiKey) }, f.Changed);
        Assert.AreEqual("KEY", f.Settings.OpenAIRealtime.ApiKey);
        Assert.AreEqual(1, await f.FlushAsync(), "連続変更は1回の保存にまとまるはず");
    }

    [TestMethod]
    public async Task 選択肢は値で比較し_値が違えば選択肢の値を保存する()
    {
        var f = await CreateAsync();

        f.Vm.SelectedAutoPauseOption = new AutoPauseOption(60, "1 分");

        CollectionAssert.AreEqual(new[] { nameof(SettingsViewModel.SelectedAutoPauseOption) }, f.Changed);
        Assert.AreEqual(60, f.Settings.AudioCapture.AutoPauseOnSilenceSec);
        Assert.AreEqual(1, await f.FlushAsync());
    }

    [TestMethod]
    public async Task 真偽値の字幕表示切替は代入_overlay反映_通知の順で行う()
    {
        var f = await CreateAsync();
        bool? settingAtNotify = null;
        bool? overlayAtNotify = null;
        f.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.ShowSubtitleOverlay))
            {
                settingAtNotify = f.Settings.Overlay.ShowSubtitleOverlay;
                overlayAtNotify = f.Overlay.IsOverlayVisible;
            }
        };

        f.Vm.ShowSubtitleOverlay = false;

        Assert.AreEqual(false, settingAtNotify, "通知の時点で設定へ代入済みのはず");
        Assert.AreEqual(false, overlayAtNotify, "通知の時点で overlay へ反映済みのはず");
        CollectionAssert.AreEqual(new[] { nameof(SettingsViewModel.ShowSubtitleOverlay) }, f.Changed);
        Assert.AreEqual(1, await f.FlushAsync());
    }

    [TestMethod]
    public async Task 許容差を超えるdouble変更は通知して保存を予約する()
    {
        var f = await CreateAsync();

        f.Vm.SelectedFontSize = 36d;

        CollectionAssert.AreEqual(new[] { nameof(SettingsViewModel.SelectedFontSize) }, f.Changed);
        Assert.AreEqual(36d, f.Settings.Overlay.FontSize);
        Assert.AreEqual(1, await f.FlushAsync());
    }

    // ───────── 何も起きないとき ─────────

    [TestMethod]
    public async Task 同じ値_許容差内_nullの選択では通知も保存もしない()
    {
        var f = await CreateAsync();
        double fontSize = f.Settings.Overlay.FontSize;
        string apiKey = f.Settings.OpenAIRealtime.ApiKey;
        int autoPause = f.Settings.AudioCapture.AutoPauseOnSilenceSec;

        f.Vm.SelectedFontSize = fontSize + 0.005; // 許容差 0.01 以内
        f.Vm.ApiKey = apiKey; // 同じ値
        f.Vm.SelectedAutoPauseOption = null; // null の選択肢は無視
        // 別インスタンスでも値 (Seconds) が同じなら同値
        f.Vm.SelectedAutoPauseOption = new AutoPauseOption(autoPause, "別の表示名");
        f.Vm.SelectedOutputLanguage = null;
        f.Vm.SelectedOutputLanguage = new OutputLanguageOption(f.Settings.OpenAIRealtime.OutputLanguage, "別の表示名");

        Assert.AreEqual(0, f.Changed.Count, "通知が出ないはず");
        Assert.AreEqual(fontSize, f.Settings.Overlay.FontSize, "許容差内では代入しないはず");
        Assert.AreEqual(0, await f.FlushAsync(), "保存が予約されないはず");
    }

    // ───────── 大文字小文字を区別しない 2 項目 ─────────

    [TestMethod]
    public async Task 背景色とフォント太さは大文字小文字違いだけなら何もしない()
    {
        var f = await CreateAsync(s =>
        {
            s.Overlay.BackgroundColorBase = "#0f1a4c";
            s.Overlay.FontWeight = "bold";
        });
        string composedBefore = f.Settings.Overlay.BackgroundColor;

        f.Vm.SelectedBackgroundColorBaseOption = new ColorOption("濃紺", "#0F1A4C");
        f.Vm.SelectedFontWeightOption = new FontWeightOption("Bold", "太字");

        Assert.AreEqual(0, f.Changed.Count);
        Assert.AreEqual("#0f1a4c", f.Settings.Overlay.BackgroundColorBase, "同値なら元の表記のままのはず");
        Assert.AreEqual("bold", f.Settings.Overlay.FontWeight);
        Assert.AreEqual(composedBefore, f.Settings.Overlay.BackgroundColor);
        Assert.AreEqual(0, await f.FlushAsync());
    }

    [TestMethod]
    public async Task 背景色とフォント太さは別の値なら通知して保存を予約する()
    {
        var f = await CreateAsync();

        f.Vm.SelectedBackgroundColorBaseOption = new ColorOption("白", "#FFFFFF");
        f.Vm.SelectedFontWeightOption = new FontWeightOption("Bold", "太字");

        CollectionAssert.AreEqual(
            new[] { nameof(SettingsViewModel.SelectedBackgroundColorBaseOption), nameof(SettingsViewModel.SelectedFontWeightOption) },
            f.Changed);
        Assert.AreEqual("Bold", f.Settings.Overlay.FontWeight);
        Assert.AreEqual(1, await f.FlushAsync());
    }

    // ───────── 背景色の保存形式 ─────────

    [TestMethod]
    public async Task 背景色と濃さを変えても保存形式のARGB文字列が同じ段で合成される()
    {
        var f = await CreateAsync();
        string? composedAtNotify = null;
        f.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.SelectedBackgroundColorBaseOption))
                composedAtNotify = f.Settings.Overlay.BackgroundColor;
        };

        f.Vm.SelectedBackgroundColorBaseOption = new ColorOption("白", "#FFFFFF");
        Assert.AreEqual("#FFFFFF", f.Settings.Overlay.BackgroundColorBase);
        Assert.AreEqual("#BFFFFFFF", composedAtNotify, "通知の時点で合成済みのはず (既定の濃さ 75%)");

        f.Vm.SelectedBackgroundOpacityOption = new OpacityOption(50, "標準 (50%)");
        Assert.AreEqual(50, f.Settings.Overlay.BackgroundOpacityPercent);
        Assert.AreEqual("#80FFFFFF", f.Settings.Overlay.BackgroundColor);
        Assert.AreEqual(
            SettingsViewModel.ComposeArgbHex(f.Settings.Overlay.BackgroundColorBase, f.Settings.Overlay.BackgroundOpacityPercent),
            f.Settings.Overlay.BackgroundColor);

        // 同じ濃さを再度選んでも合成し直さず、 通知も保存もしない
        int notifications = f.Changed.Count;
        f.Vm.SelectedBackgroundOpacityOption = new OpacityOption(50, "標準 (50%)");
        Assert.AreEqual(notifications, f.Changed.Count);
        Assert.AreEqual(1, await f.FlushAsync());
    }
}
