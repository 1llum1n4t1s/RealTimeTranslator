using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using RealTimeTranslator.Core.Models;
using RealTimeTranslator.UI.ViewModels;

namespace RealTimeTranslator.Tests;

/// <summary>
/// 字幕プロバイダー選択 (<see cref="AppSettings.SubtitleProvider"/>) の設定読込往復と、
/// SettingsViewModel の選択状態プロパティを検証する。
/// </summary>
[TestClass]
public sealed class SubtitleProviderSettingsTests
{
    private static AppSettings BindFromJson(string json)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build();
        return configuration.Get<AppSettings>() ?? new AppSettings();
    }

    [TestMethod]
    [DataRow(TranslationProvider.OpenAI)]
    [DataRow(TranslationProvider.Gemini)]
    public void 保存形式のJSONをConfigurationBinderで読み込むとプロバイダーが往復する(TranslationProvider provider)
    {
        // 保存は既定の System.Text.Json (enum は数値)。起動時の読込は ConfigurationBinder。
        var json = JsonSerializer.Serialize(new AppSettings { SubtitleProvider = provider });

        Assert.AreEqual(provider, BindFromJson(json).SubtitleProvider);
    }

    [TestMethod]
    [DataRow("OpenAI", TranslationProvider.OpenAI)]
    [DataRow("Gemini", TranslationProvider.Gemini)]
    public void 文字列で書かれたプロバイダー名も読み込める(string name, TranslationProvider expected)
    {
        // settings.default.json は "SubtitleProvider": "OpenAI" と文字列で書いている。
        Assert.AreEqual(expected, BindFromJson($"{{ \"SubtitleProvider\": \"{name}\" }}").SubtitleProvider);
    }

    [TestMethod]
    public void SettingsViewModelの選択状態はプロバイダーに追従する()
    {
        var monitor = new StubOptionsMonitor(new AppSettings());
        var vm = new SettingsViewModel(monitor, new TestSettingsService(), new OverlayViewModel(monitor));

        Assert.IsTrue(vm.IsOpenAISelected);
        Assert.IsFalse(vm.IsGeminiSelected);

        vm.SubtitleProvider = TranslationProvider.Gemini;
        Assert.IsFalse(vm.IsOpenAISelected);
        Assert.IsTrue(vm.IsGeminiSelected);

        // false の通知 (トグルの選択解除) では状態を変えない。
        vm.IsOpenAISelected = false;
        Assert.AreEqual(TranslationProvider.Gemini, vm.SubtitleProvider);

        vm.IsOpenAISelected = true;
        Assert.AreEqual(TranslationProvider.OpenAI, vm.SubtitleProvider);
    }
}
