using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Models;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// <see cref="SettingsService.CloneWithEncryptedSecrets"/> のコピー漏れ回帰テスト。
///
/// <para>
/// 背景: このメソッドは各 *Settings を新インスタンスへ手書きコピーするため、 プロパティを追加したときに
/// ここへの追記を忘れると「settings.json に default が書き戻される」= ユーザーが手編集した値が
/// UI の autosave のたびに静かに消えるバグになる。 rere C2-001 (SilencePaddingMs / MaxPartialChars) に続き、
/// v1.0.49 で追加した DeltaIdleFinalizeMs でも同じ漏れが起きていた (Grok audit 指摘)。
/// </para>
/// </summary>
[TestClass]
public sealed class SettingsServiceCloneTests
{
    /// <summary>OpenAI の非 default 値を詰めた AppSettings を作る。</summary>
    private static AppSettings BuildNonDefaultSettings() => new()
    {
        OpenAIRealtime = new OpenAIRealtimeSettings
        {
            OutputLanguage = "en", SilencePaddingMs = 7000, MaxPartialChars = 120, DeltaIdleFinalizeMs = 9000,
        },
    };

    /// <summary>
    /// DeltaIdleFinalizeMs がクローンに引き継がれる (= 保存しても default 6000 に戻らない)。
    /// </summary>
    [TestMethod]
    public void CloneWithEncryptedSecrets_PreservesDeltaIdleFinalizeMs()
    {
        var source = BuildNonDefaultSettings();

        var clone = SettingsService.CloneWithEncryptedSecrets(source);

        Assert.AreEqual(9000, clone.OpenAIRealtime.DeltaIdleFinalizeMs, "OpenAI の DeltaIdleFinalizeMs が失われている");
    }

    /// <summary>DeltaIdleFinalizeMs=0 (アイドル確定を無効化する設定) も 0 のまま保たれる。</summary>
    [TestMethod]
    public void CloneWithEncryptedSecrets_PreservesZeroDeltaIdleFinalizeMs()
    {
        var source = BuildNonDefaultSettings();
        source.OpenAIRealtime.DeltaIdleFinalizeMs = 0;

        var clone = SettingsService.CloneWithEncryptedSecrets(source);

        Assert.AreEqual(0, clone.OpenAIRealtime.DeltaIdleFinalizeMs,
            "0 (無効化) が default 6000 に戻されると、 無効化した意図が autosave で消える");
    }

    /// <summary>既に回帰実績のある SilencePaddingMs / MaxPartialChars も同時に守られていることを固定する。</summary>
    [TestMethod]
    public void CloneWithEncryptedSecrets_PreservesSilencePaddingAndMaxPartialChars()
    {
        var source = BuildNonDefaultSettings();

        var clone = SettingsService.CloneWithEncryptedSecrets(source);

        Assert.AreEqual(7000, clone.OpenAIRealtime.SilencePaddingMs);
        Assert.AreEqual(120, clone.OpenAIRealtime.MaxPartialChars);
    }

    /// <summary>Gemini 関連の非 default 値を詰めた AppSettings を作る。</summary>
    private static AppSettings BuildGeminiSettings() => new()
    {
        SubtitleProvider = TranslationProvider.Gemini,
        Gemini = new GeminiLiveSettings { ApiKey = "gemini-plain-key", EchoTargetLanguage = false },
    };

    /// <summary>SubtitleProvider と Gemini.EchoTargetLanguage が保存用クローンに引き継がれる。</summary>
    [TestMethod]
    public void CloneWithEncryptedSecrets_PreservesSubtitleProviderAndGeminiEcho()
    {
        var clone = SettingsService.CloneWithEncryptedSecrets(BuildGeminiSettings());

        Assert.AreEqual(TranslationProvider.Gemini, clone.SubtitleProvider, "プロバイダー選択が autosave で OpenAI へ戻ってしまう");
        Assert.IsFalse(clone.Gemini.EchoTargetLanguage, "既定 true へ戻されてはならない");
    }

    /// <summary>Gemini の API キーは保存用クローンで暗号化され、元オブジェクトは平文のまま。</summary>
    [TestMethod]
    public void CloneWithEncryptedSecrets_EncryptsGeminiApiKeyAndKeepsSourcePlain()
    {
        var source = BuildGeminiSettings();

        var clone = SettingsService.CloneWithEncryptedSecrets(source);

        Assert.AreEqual("gemini-plain-key", source.Gemini.ApiKey, "元オブジェクトは平文のまま");
        Assert.IsFalse(string.IsNullOrEmpty(clone.Gemini.ApiKey));
        Assert.AreNotEqual("gemini-plain-key", clone.Gemini.ApiKey, "保存用クローンの API キーは暗号化される");
        Assert.AreNotSame(source.Gemini, clone.Gemini);
    }

    /// <summary>暗号化したクローンを DecryptInPlace で復号すると元の平文へ戻る (OpenAI / Gemini の両方)。</summary>
    [TestMethod]
    public void DecryptInPlace_RoundTripsGeminiAndOpenAiApiKeys()
    {
        var source = BuildGeminiSettings();
        source.OpenAIRealtime.ApiKey = "openai-plain-key";
        var clone = SettingsService.CloneWithEncryptedSecrets(source);

        DpapiHelper.DecryptInPlace(clone);

        Assert.AreEqual("gemini-plain-key", clone.Gemini.ApiKey);
        Assert.AreEqual("openai-plain-key", clone.OpenAIRealtime.ApiKey);
    }

    /// <summary>GeminiLiveSettings.Clone は独立コピーで、片方の変更が他方へ影響しない。</summary>
    [TestMethod]
    public void GeminiLiveSettingsClone_ReturnsIndependentCopy()
    {
        var original = new GeminiLiveSettings { ApiKey = "k", EchoTargetLanguage = false };

        var copy = original.Clone();
        copy.ApiKey = "changed";
        copy.EchoTargetLanguage = true;

        Assert.AreNotSame(original, copy);
        Assert.AreEqual("k", original.ApiKey);
        Assert.IsFalse(original.EchoTargetLanguage);
    }
}
