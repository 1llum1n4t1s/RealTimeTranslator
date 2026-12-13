using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

[TestClass]
public sealed class CostEstimatorTests
{
    // ───────── EstimateTokensFromAudioSeconds ─────────

    [TestMethod]
    public void EstimateTokensFromAudioSeconds_OneSecond_Returns100()
    {
        Assert.AreEqual(100L, CostEstimator.EstimateTokensFromAudioSeconds(1.0));
    }

    [TestMethod]
    public void EstimateTokensFromAudioSeconds_TenSeconds_Returns1000()
    {
        Assert.AreEqual(1000L, CostEstimator.EstimateTokensFromAudioSeconds(10.0));
    }

    [TestMethod]
    public void EstimateTokensFromAudioSeconds_Zero_ReturnsZero()
    {
        Assert.AreEqual(0L, CostEstimator.EstimateTokensFromAudioSeconds(0.0));
    }

    [TestMethod]
    [DataRow(-5.0, DisplayName = "負の秒数")]
    [DataRow(double.NaN, DisplayName = "NaN")]
    [DataRow(double.PositiveInfinity, DisplayName = "正の無限大")]
    public void EstimateTokensFromAudioSeconds_InvalidSeconds_ReturnsZero(double seconds)
    {
        Assert.AreEqual(0L, CostEstimator.EstimateTokensFromAudioSeconds(seconds));
    }

    // ───────── EstimateTokensFromSamples ─────────

    [TestMethod]
    public void EstimateTokensFromSamples_16kHzOneSecond_Returns100()
    {
        Assert.AreEqual(100L, CostEstimator.EstimateTokensFromSamples(16000, 16000));
    }

    [TestMethod]
    public void EstimateTokensFromSamples_24kHzOneSecond_Returns100()
    {
        Assert.AreEqual(100L, CostEstimator.EstimateTokensFromSamples(24000, 24000));
    }

    [TestMethod]
    public void EstimateTokensFromSamples_InvalidSampleRate_ReturnsZero()
    {
        Assert.AreEqual(0L, CostEstimator.EstimateTokensFromSamples(16000, 0));
        Assert.AreEqual(0L, CostEstimator.EstimateTokensFromSamples(16000, -1));
    }

    // ───────── ResolveRatePerMillion: 現行モデル (2026-05) ─────────

    [TestMethod]
    [DataRow("gpt-realtime-2", DisplayName = "gpt-realtime-2")]
    [DataRow("gpt-realtime-1.5", DisplayName = "gpt-realtime-1.5")]
    [DataRow("gpt-realtime", DisplayName = "gpt-realtime（版なし）")]
    // gpt-realtime-translate は per-minute 課金だが、 安全側 (過大評価) で
    // 現行フルレート相当を見積もる。 詳細は実際の OpenAI 課金で確認。
    [DataRow("gpt-realtime-translate", DisplayName = "gpt-realtime-translate")]
    public void ResolveRatePerMillion_CurrentFullModels_ReturnsCurrentFullRate32(string model)
    {
        Assert.AreEqual(32m, CostEstimator.ResolveRatePerMillion(model));
    }

    [TestMethod]
    public void ResolveRatePerMillion_GptRealtimeMini_ReturnsMiniRate10()
    {
        Assert.AreEqual(10m, CostEstimator.ResolveRatePerMillion("gpt-realtime-mini"));
    }

    [TestMethod]
    public void ResolveRatePerMillion_GptRealtimeMiniDated_ReturnsMiniRate10()
    {
        // 日付付きバリアント (gpt-realtime-mini-2025-10-06 等) も mini レート
        Assert.AreEqual(10m, CostEstimator.ResolveRatePerMillion("gpt-realtime-mini-2025-10-06"));
    }

    // ───────── ResolveRatePerMillion: 旧モデル (deprecated、 互換維持) ─────────

    [TestMethod]
    public void ResolveRatePerMillion_LegacyGpt4oRealtime_ReturnsLegacyFullRate100()
    {
        // 旧 settings.json 互換: 旧フルモデルは旧価格 $100/1M で見積もる
        Assert.AreEqual(100m, CostEstimator.ResolveRatePerMillion("gpt-4o-realtime-preview"));
    }

    [TestMethod]
    public void ResolveRatePerMillion_LegacyGpt4oMiniRealtime_ReturnsLegacyMiniRate10()
    {
        Assert.AreEqual(10m, CostEstimator.ResolveRatePerMillion("gpt-4o-mini-realtime-preview"));
    }

    // ───────── ResolveRatePerMillion: フォールバック ─────────

    [TestMethod]
    [DataRow(null, DisplayName = "null")]
    [DataRow("", DisplayName = "空文字列")]
    // 不明モデルは安全側 (過大評価) で現行フルレート扱い
    [DataRow("future-model-name", DisplayName = "不明モデル")]
    public void ResolveRatePerMillion_NullEmptyOrUnknown_DefaultsToCurrentFullRate32(string? model)
    {
        Assert.AreEqual(32m, CostEstimator.ResolveRatePerMillion(model));
    }

    [TestMethod]
    public void ResolveRatePerMillion_CaseInsensitive_DetectsCurrentMini()
    {
        Assert.AreEqual(10m, CostEstimator.ResolveRatePerMillion("GPT-REALTIME-MINI"));
    }

    [TestMethod]
    public void ResolveRatePerMillion_CaseInsensitive_DetectsLegacyFull()
    {
        Assert.AreEqual(100m, CostEstimator.ResolveRatePerMillion("GPT-4O-REALTIME-PREVIEW"));
    }

    // ───────── EstimateUsd: 現行モデル ─────────

    [TestMethod]
    public void EstimateUsd_CurrentFullRate_OneMillionTokens_Returns32Usd()
    {
        Assert.AreEqual(32m, CostEstimator.EstimateUsd("gpt-realtime-2", 1_000_000));
    }

    [TestMethod]
    public void EstimateUsd_CurrentMiniRate_OneMillionTokens_Returns10Usd()
    {
        Assert.AreEqual(10m, CostEstimator.EstimateUsd("gpt-realtime-mini", 1_000_000));
    }

    [TestMethod]
    public void EstimateUsd_GptRealtimeTranslate_OneHourAudio_ApproxExpected()
    {
        // gpt-realtime-translate (現使用デフォルト) を audio input rate で見積もる場合:
        // 1 時間 = 3600 秒 × 100 tokens/sec = 360,000 tokens × $32/1M = $11.52
        // (実際は per-minute 課金で OpenAI 公式は $2/h 前後だが、 安全側で過大評価する)
        var tokens = CostEstimator.EstimateTokensFromAudioSeconds(3600);
        Assert.AreEqual(360_000L, tokens);
        var usd = CostEstimator.EstimateUsd("gpt-realtime-translate", tokens);
        Assert.AreEqual(11.52m, usd);
    }

    [TestMethod]
    public void EstimateUsd_CurrentMini_OneHourAudio_ApproxExpected()
    {
        // 1 時間 = 360,000 tokens × $10/1M = $3.6
        var tokens = CostEstimator.EstimateTokensFromAudioSeconds(3600);
        Assert.AreEqual(3.6m, CostEstimator.EstimateUsd("gpt-realtime-mini", tokens));
    }

    // ───────── EstimateUsd: 旧モデル ─────────

    [TestMethod]
    public void EstimateUsd_LegacyFullRate_OneMillionTokens_Returns100Usd()
    {
        Assert.AreEqual(100m, CostEstimator.EstimateUsd("gpt-4o-realtime-preview", 1_000_000));
    }

    [TestMethod]
    public void EstimateUsd_LegacyMiniRate_OneMillionTokens_Returns10Usd()
    {
        Assert.AreEqual(10m, CostEstimator.EstimateUsd("gpt-4o-mini-realtime-preview", 1_000_000));
    }

    [TestMethod]
    public void EstimateUsd_LegacyFullRate_OneHourAudio_ApproxExpected36()
    {
        // 旧モデル: 360,000 tokens × $100/1M = $36 (旧 README / memory bank と整合)
        var tokens = CostEstimator.EstimateTokensFromAudioSeconds(3600);
        Assert.AreEqual(36m, CostEstimator.EstimateUsd("gpt-4o-realtime-preview", tokens));
    }

    // ───────── EstimateUsd: エッジケース ─────────

    [TestMethod]
    public void EstimateUsd_ZeroTokens_ReturnsZero()
    {
        Assert.AreEqual(0m, CostEstimator.EstimateUsd("gpt-realtime-2", 0));
    }

    [TestMethod]
    public void EstimateUsd_NegativeTokens_ReturnsZero()
    {
        Assert.AreEqual(0m, CostEstimator.EstimateUsd("gpt-realtime-2", -100));
    }

    // ───────── Gemini Live (gemini-4-live-translate) ─────────

    [TestMethod]
    public void EstimateGeminiLiveTranslateUsd_入力60秒は0_00525ドル()
    {
        Assert.AreEqual(0.00525m, CostEstimator.EstimateGeminiLiveTranslateUsd(60, 0));
    }

    [TestMethod]
    public void EstimateGeminiLiveTranslateUsd_出力60秒は0_0315ドル()
    {
        Assert.AreEqual(0.0315m, CostEstimator.EstimateGeminiLiveTranslateUsd(0, 60));
    }

    [TestMethod]
    public void EstimateGeminiLiveTranslateUsd_入力と出力は合算される()
    {
        Assert.AreEqual(0.03675m, CostEstimator.EstimateGeminiLiveTranslateUsd(60, 60));
    }

    [TestMethod]
    [DataRow(-5.0, DisplayName = "負の秒数")]
    [DataRow(double.NaN, DisplayName = "NaN")]
    [DataRow(double.PositiveInfinity, DisplayName = "正の無限大")]
    public void EstimateGeminiLiveTranslateUsd_不正な秒数は0として扱う(double seconds)
    {
        Assert.AreEqual(0m, CostEstimator.EstimateGeminiLiveTranslateUsd(seconds, seconds));
        Assert.AreEqual(0L, CostEstimator.EstimateGeminiLiveTokens(seconds, seconds));
    }

    [TestMethod]
    public void EstimateGeminiLiveTokens_入力と出力の合計秒数に25を掛ける()
    {
        Assert.AreEqual(3000L, CostEstimator.EstimateGeminiLiveTokens(60, 60));
    }
}
