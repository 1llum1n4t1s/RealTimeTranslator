using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Interfaces;
using RealTimeTranslator.Core.Models;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// GeminiLiveClient の嫌がらせ + プロトコル互換テスト。
/// 実キー・実接続は使わない。受信は <c>ProcessMessage</c> へ JSON を直接渡し、接続は失敗前提の経路だけを検証する。
/// </summary>
[TestClass]
public sealed class GeminiLiveClientAdversarialTests
{
    private const string FakeKey = "AIzaSyDummyKey1234567890abcdef";

    private static GeminiLiveConnectionOptions Options(
        string apiKey = FakeKey, string language = "ja", bool echo = true, int maxReconnect = 3)
        => new(apiKey, language, echo, ReconnectDelayMs: 1000, MaxReconnectAttempts: maxReconnect);

    private static void Process(GeminiLiveClient client, string json)
        => client.ProcessMessage(Encoding.UTF8.GetBytes(json));

    // ═══════════════════════════════════════════════════════════════
    // 状態遷移
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 初期状態は切断でありInputSampleRateは16000()
    {
        using var client = new GeminiLiveClient();
        Assert.AreEqual(ConnectionState.Disconnected, client.State);
        Assert.AreEqual(16000, client.InputSampleRate);
        Assert.AreEqual(0L, client.ServerReportedAudioInputTokens);
        Assert.AreEqual(0d, client.ModelOutputAudioSeconds);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task 接続前の切断と二重Disposeで落ちない()
    {
        var client = new GeminiLiveClient();
        await client.DisconnectAsync();
        await client.DisconnectAsync();
        Assert.AreEqual(ConnectionState.Disconnected, client.State);
        await client.DisposeAsync();
        await client.DisposeAsync();
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続前の音声送信は空と巨大でも落ちない()
    {
        using var client = new GeminiLiveClient();
        client.SendAudio(new byte[3200]);
        client.SendAudio([]);
        client.SendAudio(new byte[1_000_000]);
        Assert.AreEqual(0L, client.DroppedAudioChunkCount);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task OpenAI設定での接続はNotSupportedExceptionになる()
    {
        await using var client = new GeminiLiveClient();
        IRealtimeTranscriber transcriber = client;
        await Assert.ThrowsExactlyAsync<NotSupportedException>(
            () => transcriber.ConnectAsync(new OpenAIRealtimeSettings()));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task キャンセル済みトークンでの接続は再接続を武装せず接続ロックも残さない()
    {
        await using var client = new GeminiLiveClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => client.ConnectAsync(Options(), cts.Token));
        Assert.IsFalse(client.ReconnectArmed, "キャンセルされた接続で再接続を武装しない");

        // 接続ロックを保持したままなら、次の接続が待ち続ける。通信前に失敗する接続が即座に返ることで解放を確かめる。
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.ConnectAsync(Options(apiKey: "")));
        Assert.AreEqual(ConnectionState.Disconnected, client.State);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task APIキー空の接続は通信前に失敗しErrorReceivedが発火する()
    {
        await using var client = new GeminiLiveClient();
        Exception? received = null;
        client.ErrorReceived += ex => received = ex;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.ConnectAsync(Options(apiKey: "")));

        Assert.AreEqual(ConnectionState.Disconnected, client.State);
        Assert.IsNotNull(received, "失敗時は ErrorReceived が発火する");
        Assert.IsFalse(client.ReconnectArmed, "初回接続の失敗では再接続を武装解除する");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task 接続テストはAPIキー空なら通信せずfalseを返す()
    {
        var (success, message) = await GeminiLiveClient.TestConnectionAsync(Options(apiKey: " "));
        Assert.IsFalse(success);
        Assert.IsFalse(string.IsNullOrEmpty(message));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task 新しい接続開始で出力音声秒数とドロップ数がリセットされる()
    {
        await using var client = new GeminiLiveClient();
        var oneSecond = Convert.ToBase64String(new byte[48000]);
        Process(client, "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"" + oneSecond + "\"}}]}}}");
        Assert.AreEqual(1.0, client.ModelOutputAudioSeconds, 1e-9, "前提: 48000 byte = 24 kHz PCM16 の 1 秒");
        client.RollOutputUsageToNextConnection();
        Process(client, "{\"usageMetadata\":{\"responseTokensDetails\":[{\"modality\":\"AUDIO\",\"tokenCount\":25}]}}");
        client.AddSendStatsForTest(samples16kHz: 1600, droppedChunks: 3);
        Assert.AreEqual(2.0, client.ModelOutputAudioSeconds, 1e-9, "前提: 確定済み 1 秒 + 現接続 25 トークン (1 秒)");
        Assert.AreEqual(3L, client.DroppedAudioChunkCount, "前提: 非 0");
        Assert.AreEqual(2400L, client.TotalAudioInputSamples24kHz, "前提: 非 0");

        // 通信前に失敗する接続でも、統計のリセットは ConnectWebSocketAsync より前に行われる。
        try { await client.ConnectAsync(Options(apiKey: "")); }
        catch (InvalidOperationException) { /* 失敗は想定通り */ }

        Assert.AreEqual(0d, client.ModelOutputAudioSeconds);
        Assert.AreEqual(0L, client.DroppedAudioChunkCount);
        Assert.AreEqual(0L, client.TotalAudioInputSamples24kHz);
    }

    // ═══════════════════════════════════════════════════════════════
    // エンドポイント検証
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続URIは定数のendpointにエスケープ済みキーを付ける()
    {
        var uri = GeminiLiveClient.BuildValidatedUri("a+b/c=d");
        Assert.AreEqual("wss", uri.Scheme);
        Assert.AreEqual("generativelanguage.googleapis.com", uri.IdnHost);
        Assert.AreEqual("?key=a%2Bb%2Fc%3Dd", uri.Query);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続URI検証はws_userinfo_別hostを拒否する()
    {
        const string good = "generativelanguage.googleapis.com";
        Assert.ThrowsExactly<InvalidOperationException>(
            () => GeminiLiveClient.BuildValidatedUri(FakeKey, $"ws://{good}/ws"));
        Assert.ThrowsExactly<InvalidOperationException>(
            () => GeminiLiveClient.BuildValidatedUri(FakeKey, $"wss://user:pass@{good}/ws"));
        Assert.ThrowsExactly<InvalidOperationException>(
            () => GeminiLiveClient.BuildValidatedUri(FakeKey, "wss://evil.example.com/ws"));
        Assert.ThrowsExactly<InvalidOperationException>(
            () => GeminiLiveClient.BuildValidatedUri(FakeKey, $"wss://{good}.evil.example.com/ws"));
        // 資格情報を送る前に拒否することが目的なので、許可 host は例外にならない。
        GeminiLiveClient.BuildValidatedUri(FakeKey, $"wss://{good}/ws");
    }

    // ═══════════════════════════════════════════════════════════════
    // setup JSON の構造
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void setup_JSONはtranscriptionがsetup直下でtranslationConfigがgenerationConfig内にある()
    {
        using var doc = JsonDocument.Parse(GeminiLiveClient.BuildSetupMessage(Options(language: "en", echo: false)));
        var setup = doc.RootElement.GetProperty("setup");

        Assert.AreEqual("models/gemini-4-live-translate", setup.GetProperty("model").GetString());
        Assert.AreEqual(JsonValueKind.Object, setup.GetProperty("outputAudioTranscription").ValueKind,
            "outputAudioTranscription は setup 直下");
        Assert.IsFalse(setup.TryGetProperty("inputAudioTranscription", out _), "原文の書き起こしは要求しない");

        var generation = setup.GetProperty("generationConfig");
        Assert.IsFalse(generation.TryGetProperty("outputAudioTranscription", out _), "generationConfig 内に置かない");
        Assert.IsFalse(generation.TryGetProperty("inputAudioTranscription", out _));
        Assert.AreEqual("AUDIO", generation.GetProperty("responseModalities")[0].GetString());

        var translation = generation.GetProperty("translationConfig");
        Assert.AreEqual("en", translation.GetProperty("targetLanguageCode").GetString());
        Assert.IsFalse(translation.GetProperty("echoTargetLanguage").GetBoolean());
        Assert.IsFalse(setup.TryGetProperty("translationConfig", out _), "translationConfig は setup 直下に置かない");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void setup_JSONは中国語とポルトガル語をvariantへ写像しAPIキーを含まない()
    {
        var zh = Encoding.UTF8.GetString(GeminiLiveClient.BuildSetupMessage(Options(language: "zh")));
        using (var doc = JsonDocument.Parse(zh))
        {
            Assert.AreEqual("zh-Hans", doc.RootElement.GetProperty("setup").GetProperty("generationConfig")
                .GetProperty("translationConfig").GetProperty("targetLanguageCode").GetString());
        }
        Assert.IsFalse(zh.Contains(FakeKey), "setup にキーを入れない");

        Assert.AreEqual("zh-Hans", GeminiLiveClient.MapToGeminiLanguageCode("zh"));
        Assert.AreEqual("pt-BR", GeminiLiveClient.MapToGeminiLanguageCode("pt"));
        Assert.AreEqual("en", GeminiLiveClient.MapToGeminiLanguageCode("en"));
        Assert.AreEqual("ko", GeminiLiveClient.MapToGeminiLanguageCode("ko"));
        Assert.AreEqual("ja", GeminiLiveClient.MapToGeminiLanguageCode(""));
        Assert.AreEqual("ja", GeminiLiveClient.MapToGeminiLanguageCode(null));
    }

    // ═══════════════════════════════════════════════════════════════
    // 受信メッセージ
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void outputTranscriptionはdeltaとして流れる()
    {
        using var client = new GeminiLiveClient();
        string? delta = null;
        client.TranscriptDeltaReceived += d => delta = d;

        Process(client, "{\"serverContent\":{\"outputTranscription\":{\"text\":\"こんにちは\"}}}");

        Assert.AreEqual("こんにちは", delta);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void turnCompleteは空のcompletedになる()
    {
        using var client = new GeminiLiveClient();
        string? completed = null;
        client.TranscriptCompleted += t => completed = t;

        Process(client, "{\"serverContent\":{\"turnComplete\":true}}");

        Assert.AreEqual("", completed, "累積全文を渡さず、確定の境界だけを通知する");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void inputTranscriptionと音声のみのmodelTurnは字幕を発火しない()
    {
        using var client = new GeminiLiveClient();
        var deltaCount = 0;
        var completedCount = 0;
        client.TranscriptDeltaReceived += _ => deltaCount++;
        client.TranscriptCompleted += _ => completedCount++;

        Process(client, "{\"serverContent\":{\"inputTranscription\":{\"text\":\"original\"}}}");
        Process(client, "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"AAAA\"}}]}}}");

        Assert.AreEqual(0, deltaCount);
        Assert.AreEqual(0, completedCount);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 型の違う値や壊れたJSONは例外にならない()
    {
        using var client = new GeminiLiveClient();
        Process(client, "{not valid json");
        Process(client, "{}");
        Process(client, "[]");
        Process(client, "\"text\"");
        Process(client, "{\"serverContent\":[]}");
        Process(client, "{\"serverContent\":{\"outputTranscription\":{\"text\":123}}}");
        Process(client, "{\"serverContent\":{\"modelTurn\":{\"parts\":[1,{\"inlineData\":[]},{\"inlineData\":{\"data\":5}}]}}}");
        Process(client, "{\"usageMetadata\":{\"responseTokensDetails\":\"x\"}}");
        Process(client, "{\"error\":42}");
        Assert.AreEqual(0d, client.ModelOutputAudioSeconds);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void setupCompleteでsetup待ちが完了する()
    {
        using var client = new GeminiLiveClient();
        var tcs = client.PrepareSetupHandshake();

        Process(client, "{\"setupComplete\":{}}");

        Assert.IsTrue(tcs.Task.IsCompletedSuccessfully);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void error受信でsetup待ちが失敗しErrorReceivedが発火する()
    {
        using var client = new GeminiLiveClient();
        Exception? received = null;
        client.ErrorReceived += ex => received = ex;
        var tcs = client.PrepareSetupHandshake();

        Process(client, "{\"error\":{\"code\":400,\"message\":\"invalid model\"}}");

        Assert.IsNotNull(received);
        Assert.IsTrue(tcs.Task.IsFaulted, "タイムアウトまで待たず、拒否されたセッションを Connected にしない");
        Assert.IsInstanceOfType<OpenAIApiException>(tcs.Task.Exception!.InnerException);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 致命的なstatusのerrorは再接続を止めFailedにする()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options());
        OpenAIApiException? received = null;
        client.ErrorReceived += ex => received = ex as OpenAIApiException;

        Process(client, "{\"error\":{\"code\":403,\"status\":\"PERMISSION_DENIED\",\"message\":\"no access\"}}");

        Assert.IsNotNull(received);
        Assert.IsTrue(received.IsFatal);
        Assert.IsFalse(client.ReconnectArmed);
        Assert.AreEqual(ConnectionState.Failed, client.State);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void gRPC_statusは致命種別へ分類される()
    {
        Assert.AreEqual(OpenAIApiErrorKind.InvalidApiKey, GeminiLiveClient.ClassifyGeminiError("auth", "401", "UNAUTHENTICATED"));
        Assert.AreEqual(OpenAIApiErrorKind.Forbidden, GeminiLiveClient.ClassifyGeminiError("denied", "403", "PERMISSION_DENIED"));
        Assert.AreEqual(OpenAIApiErrorKind.BadRequest, GeminiLiveClient.ClassifyGeminiError("bad", "400", "INVALID_ARGUMENT"));
        Assert.AreEqual(OpenAIApiErrorKind.QuotaExceeded, GeminiLiveClient.ClassifyGeminiError("exceeded your current quota", "", null));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void RESOURCE_EXHAUSTEDは既定で再試行するRateLimitでクォータ文言のときだけ致命になる()
    {
        // 一時的な 429 は致命にせず再試行する。
        Assert.AreEqual(OpenAIApiErrorKind.RateLimit,
            GeminiLiveClient.ClassifyGeminiError("Too many requests, slow down", "429", "RESOURCE_EXHAUSTED"));
        Assert.AreEqual(OpenAIApiErrorKind.RateLimit, GeminiLiveClient.ClassifyGeminiError("", "429", "RESOURCE_EXHAUSTED"));
        Assert.AreEqual(OpenAIApiErrorKind.RateLimit, GeminiLiveClient.ClassifyGeminiError(null, null, "resource_exhausted"));

        Assert.AreEqual(OpenAIApiErrorKind.QuotaExceeded,
            GeminiLiveClient.ClassifyGeminiError("quota exceeded", "429", "RESOURCE_EXHAUSTED"));
        Assert.AreEqual(OpenAIApiErrorKind.QuotaExceeded,
            GeminiLiveClient.ClassifyGeminiError("You exceeded your current quota", "429", "RESOURCE_EXHAUSTED"));
        Assert.AreEqual(OpenAIApiErrorKind.QuotaExceeded,
            GeminiLiveClient.ClassifyGeminiError("Check your plan and Billing details", "429", "RESOURCE_EXHAUSTED"));

        Assert.IsFalse(new OpenAIApiException(OpenAIApiErrorKind.RateLimit, "f", "o").IsFatal, "一時的な 429 は字幕と音声取得を止めない");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void UNAVAILABLEとDEADLINE_EXCEEDEDは一時的なサーバー不調として致命にならない()
    {
        foreach (var status in new[] { "UNAVAILABLE", "DEADLINE_EXCEEDED" })
        {
            var kind = GeminiLiveClient.ClassifyGeminiError("temp", "503", status);
            Assert.AreEqual(OpenAIApiErrorKind.ServiceUnavailable, kind, status);
            Assert.IsFalse(new OpenAIApiException(kind, "f", "o").IsFatal, status);
        }
        var message = GeminiLiveClient.GeminiFriendlyMessageFor(OpenAIApiErrorKind.ServiceUnavailable, "x");
        Assert.IsTrue(message.Contains("一時的に利用できません"), message);
        Assert.IsFalse(message.Contains("レート制限"), "レート制限の文言と混ぜない");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 一時的な429のerrorは再接続を止めず通知だけする()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options());
        OpenAIApiException? received = null;
        client.ErrorReceived += ex => received = ex as OpenAIApiException;

        Process(client, "{\"error\":{\"code\":429,\"status\":\"RESOURCE_EXHAUSTED\",\"message\":\"slow down\"}}");

        Assert.IsNotNull(received);
        Assert.AreEqual(OpenAIApiErrorKind.RateLimit, received.Kind);
        Assert.IsTrue(client.ReconnectArmed, "致命ではないため再接続は有効のまま");
        Assert.AreEqual(ConnectionState.Connected, client.State);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void Gemini向けの案内文はOpenAIを案内しない()
    {
        foreach (var kind in new[]
        {
            OpenAIApiErrorKind.InvalidApiKey, OpenAIApiErrorKind.QuotaExceeded,
            OpenAIApiErrorKind.Forbidden, OpenAIApiErrorKind.BadRequest, OpenAIApiErrorKind.RateLimit,
            OpenAIApiErrorKind.ServiceUnavailable, OpenAIApiErrorKind.Unknown,
        })
        {
            var msg = GeminiLiveClient.GeminiFriendlyMessageFor(kind, "x");
            Assert.IsFalse(msg.Contains("OpenAI"), $"{kind}: OpenAI を案内してはいけない → {msg}");
            Assert.IsFalse(msg.Contains("openai.com"), $"{kind}: OpenAI の URL を案内してはいけない → {msg}");
        }
        var keyMsg = GeminiLiveClient.GeminiFriendlyMessageFor(OpenAIApiErrorKind.InvalidApiKey, "x");
        Assert.IsTrue(keyMsg.Contains("aistudio.google.com"));
    }

    // ═══════════════════════════════════════════════════════════════
    // goAway と予定更新
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task goAwayは再接続が有効なとき初回待機なしで予定更新する()
    {
        using var client = new GeminiLiveClient();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ReconnectRunner = skipInitialDelay =>
        {
            started.TrySetResult(skipInitialDelay);
            return Task.CompletedTask;
        };
        client.AttachConnectedSessionForTest(Options(maxReconnect: 3));

        Process(client, "{\"goAway\":{\"timeLeft\":\"50s\"}}");

        Assert.IsTrue(await started.Task.WaitAsync(TimeSpan.FromSeconds(5)), "初回の待機を省く");
        Assert.AreEqual(1, client.SessionRefreshRequestCount);
        Assert.AreEqual(ConnectionState.Reconnecting, client.State);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task goAwayは再接続が無効なら予定更新しない()
    {
        using var client = new GeminiLiveClient();
        var started = false;
        client.ReconnectRunner = _ =>
        {
            started = true;
            return Task.CompletedTask;
        };
        client.AttachConnectedSessionForTest(Options(maxReconnect: 0));

        Process(client, "{\"goAway\":{\"timeLeft\":\"50s\"}}");
        await Task.Delay(100);

        Assert.AreEqual(0, client.SessionRefreshRequestCount);
        Assert.IsFalse(started);
        Assert.AreEqual(ConnectionState.Connected, client.State, "切断されない");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task goAwayは未接続や停止済みでは予定更新しない()
    {
        using var client = new GeminiLiveClient();
        client.ReconnectRunner = _ => Task.CompletedTask;

        Process(client, "{\"goAway\":{}}");
        client.AttachConnectedSessionForTest(Options(), ConnectionState.Reconnecting);
        Process(client, "{\"goAway\":{}}");
        await client.DisconnectAsync();
        Process(client, "{\"goAway\":{}}");
        await Task.Delay(100);

        Assert.AreEqual(0, client.SessionRefreshRequestCount);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void ネットワーク復帰は再接続が無効な設定では再接続しない()
    {
        using var client = new GeminiLiveClient();
        Assert.IsFalse(client.ShouldReconnectOnNetworkRestored(), "接続前 (武装解除) は再接続しない");

        client.AttachConnectedSessionForTest(Options(maxReconnect: 0), ConnectionState.Reconnecting);
        Assert.IsFalse(client.ShouldReconnectOnNetworkRestored(), "MaxReconnectAttempts = 0 では復帰検知でも再接続しない");

        client.AttachConnectedSessionForTest(Options(maxReconnect: 3), ConnectionState.Reconnecting);
        Assert.IsTrue(client.ShouldReconnectOnNetworkRestored());

        client.AttachConnectedSessionForTest(Options(maxReconnect: 3), ConnectionState.Connected);
        Assert.IsFalse(client.ShouldReconnectOnNetworkRestored(), "接続済みなら不要");
    }

    // ═══════════════════════════════════════════════════════════════
    // keepalive
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void keepalive判定は最後の送信から60秒以上で真になる()
    {
        Assert.IsFalse(GeminiLiveClient.ShouldSendKeepalive(1_000, 1_000));
        Assert.IsFalse(GeminiLiveClient.ShouldSendKeepalive(1_000, 60_999));
        Assert.IsTrue(GeminiLiveClient.ShouldSendKeepalive(1_000, 61_000));
        Assert.IsTrue(GeminiLiveClient.ShouldSendKeepalive(1_000, 200_000));
        Assert.IsFalse(GeminiLiveClient.ShouldSendKeepalive(10_000, 5_000), "時刻が巻き戻っても送らない");
        Assert.IsTrue(GeminiLiveClient.ShouldSendKeepalive(0, 30_000, intervalMs: 30_000));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void keepaliveの無音は100msの16kHz_PCM16でaudioメッセージになる()
    {
        Assert.AreEqual(3200, GeminiLiveClient.KeepaliveSilenceBytes);
        Assert.AreEqual(60_000L, GeminiLiveClient.KeepaliveIntervalMs);

        var silence = new byte[GeminiLiveClient.KeepaliveSilenceBytes];
        using var doc = JsonDocument.Parse(GeminiLiveClient.BuildAudioMessage(silence));
        var audio = doc.RootElement.GetProperty("realtimeInput").GetProperty("audio");
        Assert.AreEqual("audio/pcm;rate=16000", audio.GetProperty("mimeType").GetString());
        var decoded = Convert.FromBase64String(audio.GetProperty("data").GetString()!);
        Assert.AreEqual(3200, decoded.Length);
        Assert.IsTrue(decoded.All(b => b == 0));
    }

    // ═══════════════════════════════════════════════════════════════
    // 集計
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 出力音声秒数はinlineDataのbase64長から集計される()
    {
        using var client = new GeminiLiveClient();
        // 24 kHz PCM16 mono の 0.5 秒 = 24000 byte。パディングあり・なしの長さでも誤差が出ない。
        var half = Convert.ToBase64String(new byte[24000]);
        var json = "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"" + half + "\"}}]}}}";

        Process(client, json);
        Assert.AreEqual(0.5, client.ModelOutputAudioSeconds, 1e-9);
        Process(client, json);
        Assert.AreEqual(1.0, client.ModelOutputAudioSeconds, 1e-9, "複数チャンクを累積する");

        Assert.AreEqual(0L, GeminiLiveClient.Base64DecodedLength(""));
        Assert.AreEqual(1L, GeminiLiveClient.Base64DecodedLength("AA=="));
        Assert.AreEqual(2L, GeminiLiveClient.Base64DecodedLength("AAA="));
        Assert.AreEqual(3L, GeminiLiveClient.Base64DecodedLength("AAAA"));
        Assert.AreEqual(Convert.FromBase64String(half).Length, GeminiLiveClient.Base64DecodedLength(half));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void base64長のUTF8版はstring版と同じ値を返す()
    {
        Assert.AreEqual(0L, GeminiLiveClient.Base64DecodedLength(ReadOnlySpan<byte>.Empty));
        foreach (var length in new[] { 1, 2, 3, 4, 5, 24000, 24001, 24002 })
        {
            var encoded = Convert.ToBase64String(new byte[length]);
            var stringResult = GeminiLiveClient.Base64DecodedLength(encoded);
            Assert.AreEqual((long)length, stringResult, $"padding を含む string 版の前提 (length={length})");
            var utf8Result = GeminiLiveClient.Base64DecodedLength(Encoding.UTF8.GetBytes(encoded));
            Assert.AreEqual(stringResult, utf8Result, $"length={length}");
        }
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 出力音声はescapeを含むinlineDataでも同じ秒数になる()
    {
        using var client = new GeminiLiveClient();
        // 先頭の 'A' を A で escape する (生 UTF-8 経路ではなく GetString 経路になる)。
        var half = Convert.ToBase64String(new byte[24000]);
        var escaped = "\\u0041" + half[1..];
        var json = "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"" + escaped + "\"}}]}}}";

        Process(client, json);
        Assert.AreEqual(0.5, client.ModelOutputAudioSeconds, 1e-9);

        // padding 1 / 2 の escape: '=' を = にしても長さは同じ。
        var padded = "AA\\u003d\\u003d";
        var paddedJson = "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"" + padded + "\"}}]}}}";
        Process(client, paddedJson);
        Assert.AreEqual(0.5 + 1.0 / 48000, client.ModelOutputAudioSeconds, 1e-9);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void usageMetadataの出力音声トークンがあれば秒数に優先する()
    {
        using var client = new GeminiLiveClient();
        var oneSecond = Convert.ToBase64String(new byte[48000]);
        Process(client, "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"" + oneSecond + "\"}}]}}}");
        Assert.AreEqual(1.0, client.ModelOutputAudioSeconds, 1e-9);

        // 同一メッセージに serverContent と usageMetadata が同居しても両方処理される。
        Process(client,
            "{\"serverContent\":{\"turnComplete\":true},\"usageMetadata\":{\"responseTokensDetails\":["
            + "{\"modality\":\"TEXT\",\"tokenCount\":99},{\"modality\":\"AUDIO\",\"tokenCount\":50}]}}");
        Assert.AreEqual(2.0, client.ModelOutputAudioSeconds, 1e-9, "50 トークン / 25 トークン毎秒 = 2 秒");

        // 同一接続内では小さい値で巻き戻さない。
        Process(client, "{\"usageMetadata\":{\"responseTokensDetails\":[{\"modality\":\"AUDIO\",\"tokenCount\":10}]}}");
        Assert.AreEqual(2.0, client.ModelOutputAudioSeconds, 1e-9);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 出力音声秒数とトークンは再接続をまたいで累積する()
    {
        using var client = new GeminiLiveClient();
        const string tokens50 = "{\"usageMetadata\":{\"responseTokensDetails\":[{\"modality\":\"AUDIO\",\"tokenCount\":50}]}}";
        const string tokens10 = "{\"usageMetadata\":{\"responseTokensDetails\":[{\"modality\":\"AUDIO\",\"tokenCount\":10}]}}";

        Process(client, tokens50);
        Assert.AreEqual(2.0, client.ModelOutputAudioSeconds, 1e-9);

        // 再接続: 直前の接続の 2 秒を確定し、新しい接続は 0 から数える。巻き戻らない。
        client.RollOutputUsageToNextConnection();
        Assert.AreEqual(2.0, client.ModelOutputAudioSeconds, 1e-9, "確定直後に過少にならない");
        Process(client, tokens10);
        Assert.AreEqual(2.4, client.ModelOutputAudioSeconds, 1e-9, "新しい接続の 10 トークンが足される");

        // 2 回目の再接続。
        client.RollOutputUsageToNextConnection();
        Process(client, tokens50);
        Assert.AreEqual(4.4, client.ModelOutputAudioSeconds, 1e-9);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 再接続後にトークン報告が無い間は現接続のinlineData秒数を足す()
    {
        using var client = new GeminiLiveClient();
        var halfSecond = Convert.ToBase64String(new byte[24000]);
        var audio = "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"" + halfSecond + "\"}}]}}}";

        // 1 本目の接続はトークンを報告した。2 本目はまだ報告が無く、byte 数から出す。
        Process(client, "{\"usageMetadata\":{\"responseTokensDetails\":[{\"modality\":\"AUDIO\",\"tokenCount\":25}]}}");
        client.RollOutputUsageToNextConnection();
        Process(client, audio);

        Assert.AreEqual(1.5, client.ModelOutputAudioSeconds, 1e-9, "確定済み 1 秒 + 現接続 inlineData 0.5 秒");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task 新しいStartは確定済みの出力音声秒数も0へ戻す()
    {
        await using var client = new GeminiLiveClient();
        var oneSecond = Convert.ToBase64String(new byte[48000]);
        Process(client, "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"data\":\"" + oneSecond + "\"}}]}}}");
        client.RollOutputUsageToNextConnection();
        Assert.AreEqual(1.0, client.ModelOutputAudioSeconds, 1e-9, "前提: 確定済みの 1 秒");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.ConnectAsync(Options(apiKey: "")));

        Assert.AreEqual(0d, client.ModelOutputAudioSeconds);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 入力サンプル数は16kから24kへ3_2倍で換算される()
    {
        Assert.AreEqual(0L, GeminiLiveClient.ToSamples24kHz(0));
        Assert.AreEqual(1500L, GeminiLiveClient.ToSamples24kHz(1000));
        Assert.AreEqual(2400L, GeminiLiveClient.ToSamples24kHz(1600), "100 ms (16 kHz) = 100 ms (24 kHz)");
        Assert.AreEqual(10_000L * 3 / 2, GeminiLiveClient.ToSamples24kHz(10_000));
    }

    // ═══════════════════════════════════════════════════════════════
    // API キーの秘匿
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void RedactApiKeyはkeyの値を伏せる()
    {
        var url = $"wss://generativelanguage.googleapis.com/ws/x?key={FakeKey}&alt=json";
        var redacted = GeminiLiveClient.RedactApiKey(url);
        Assert.IsFalse(redacted.Contains(FakeKey));
        Assert.AreEqual("wss://generativelanguage.googleapis.com/ws/x?key=***&alt=json", redacted);

        Assert.AreEqual("request failed (KEY=***).", GeminiLiveClient.RedactApiKey($"request failed (KEY={FakeKey})."));
        Assert.AreEqual("api_key=***", GeminiLiveClient.RedactApiKey("api_key=abc123"));
        Assert.AreEqual("monkey=banana", GeminiLiveClient.RedactApiKey("monkey=banana"), "別の語の一部は対象にしない");
        Assert.AreEqual("", GeminiLiveClient.RedactApiKey(null));
        Assert.AreEqual("キーなしの文", GeminiLiveClient.RedactApiKey("キーなしの文"));
        var once = GeminiLiveClient.RedactApiKey($"?key={FakeKey}");
        Assert.AreEqual(once, GeminiLiveClient.RedactApiKey(once), "二重に適用しても変わらない");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void RedactApiKeyはキーそのものとURLエスケープ後も伏せる()
    {
        const string key = "ab+cd/ef=ghijkl";
        var escaped = Uri.EscapeDataString(key);
        var text = $"raw={key} escaped={escaped} 文末";

        var redacted = GeminiLiveClient.RedactApiKey(text, key);

        Assert.IsFalse(redacted.Contains(key));
        Assert.IsFalse(redacted.Contains(escaped));
        Assert.IsTrue(redacted.EndsWith("文末"));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void ErrorReceivedの文言にAPIキーが含まれない()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options(apiKey: FakeKey));
        Exception? received = null;
        client.ErrorReceived += ex => received = ex;

        // サーバーがエラー文へ URL やキーを反映してきた場合を想定する。
        Process(client,
            "{\"error\":{\"code\":400,\"message\":\"bad request to wss://h/ws?key=" + FakeKey + " and raw " + FakeKey + "\"}}");

        var apiError = received as OpenAIApiException;
        Assert.IsNotNull(apiError);
        Assert.IsFalse(apiError.Message.Contains(FakeKey), apiError.Message);
        Assert.IsFalse(apiError.FriendlyMessage.Contains(FakeKey));
        Assert.IsFalse(apiError.OriginalMessage.Contains(FakeKey));
        Assert.IsTrue(apiError.OriginalMessage.Contains("key=***"));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続オプションの文字列表現にAPIキーが含まれない()
    {
        var options = Options(apiKey: FakeKey, language: "en");

        var text = options.ToString();
        var interpolated = $"{options}";

        Assert.IsFalse(text.Contains(FakeKey), text);
        Assert.IsFalse(interpolated.Contains(FakeKey), interpolated);
        Assert.IsTrue(text.Contains("ApiKey = ***"), text);
        Assert.IsTrue(text.Contains("OutputLanguage = en"), "キー以外のメンバーは出す");
        Assert.IsTrue(Options(apiKey: "").ToString().Contains("ApiKey = ,"), "空のキーは空のまま");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 例外チェーンのキーはContainsSecretで検出されSafeInnerで落とされる()
    {
        var leaky = new InvalidOperationException("outer", new IOException($"inner wss://h/ws?key={FakeKey}"));
        var clean = new InvalidOperationException("outer", new IOException("inner"));

        Assert.IsTrue(GeminiLiveClient.ContainsSecret(leaky, FakeKey), "内部例外のキーも検出する");
        Assert.IsFalse(GeminiLiveClient.ContainsSecret(clean, FakeKey));
        Assert.IsNull(GeminiLiveClient.SafeInner(leaky, FakeKey), "キーを含む例外は内部例外として保持しない");
        Assert.AreSame(clean, GeminiLiveClient.SafeInner(clean, FakeKey));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void WebSocketExceptionの包み直しはキーを文言にも内部例外にも残さない()
    {
        var leaky = new WebSocketException(
            System.Net.WebSockets.WebSocketError.Faulted, "outer",
            new InvalidOperationException($"connect failed wss://h/ws?key={FakeKey}"));

        var wrapped = GeminiLiveClient.WrapWebSocketException(leaky, FakeKey);

        Assert.AreEqual(leaky.WebSocketErrorCode, wrapped.WebSocketErrorCode);
        Assert.IsNull(wrapped.InnerException);
        AssertChainHasNoSecret(wrapped);

        var clean = new WebSocketException(System.Net.WebSockets.WebSocketError.Faulted, "outer");
        Assert.AreSame(clean, GeminiLiveClient.WrapWebSocketException(clean, FakeKey).InnerException,
            "キーを含まない例外は診断のため内部例外に残す");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続エラーの包み直しとfallback文言はキーを伏せる()
    {
        // OpenAI 側の分類に当てはまらない例外は「通信エラー: {Message}」に倒れ、メッセージのキーがそのまま入る。
        var error = new InvalidOperationException($"unexpected failure for wss://h/ws?key={FakeKey}");

        var description = GeminiLiveClient.DescribeConnectionFailure(error, FakeKey);
        Assert.IsTrue(description.StartsWith("通信エラー: "), description);
        Assert.IsFalse(description.Contains(FakeKey), description);
        Assert.IsTrue(description.Contains("key=***"), description);

        var wrapped = GeminiLiveClient.WrapConnectionError(error, FakeKey);
        Assert.IsNull(wrapped.InnerException);
        AssertChainHasNoSecret(wrapped);

        // 受信ループが通知する例外。キーを含むチェーンは伏せた文言の例外へ置き換わる。
        var notification = GeminiLiveClient.SanitizeForNotification(error, FakeKey);
        Assert.AreNotSame(error, notification);
        AssertChainHasNoSecret(notification);

        var clean = new InvalidOperationException("no secret");
        Assert.AreSame(clean, GeminiLiveClient.SanitizeForNotification(clean, FakeKey));
    }

    private static void AssertChainHasNoSecret(Exception ex)
    {
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
            Assert.IsFalse(cause.Message.Contains(FakeKey), $"{cause.GetType().Name}: {cause.Message}");
    }

    // ═══════════════════════════════════════════════════════════════
    // 接続テストの setup 応答判定
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続テストはsetupCompleteだけを成功として扱う()
    {
        static (GeminiLiveClient.SetupResponseKind Kind, string? ErrorMessage) Inspect(string json)
            => GeminiLiveClient.InspectSetupResponse(Encoding.UTF8.GetBytes(json));

        Assert.AreEqual(GeminiLiveClient.SetupResponseKind.SetupComplete, Inspect("{\"setupComplete\":{}}").Kind);
        // setupComplete 以外 (読み飛ばして待ち続ける対象) は成功にしない。
        Assert.AreEqual(GeminiLiveClient.SetupResponseKind.Other, Inspect("{\"serverContent\":{}}").Kind);
        Assert.AreEqual(GeminiLiveClient.SetupResponseKind.Other, Inspect("{}").Kind);
        Assert.AreEqual(GeminiLiveClient.SetupResponseKind.Other, Inspect("[]").Kind);
        Assert.AreEqual(GeminiLiveClient.SetupResponseKind.Other, Inspect("{broken").Kind);

        var error = Inspect("{\"error\":{\"message\":\"API key not valid\"}}");
        Assert.AreEqual(GeminiLiveClient.SetupResponseKind.Error, error.Kind);
        Assert.AreEqual("API key not valid", error.ErrorMessage);
        Assert.AreEqual("不明なエラー", Inspect("{\"error\":{}}").ErrorMessage);
        Assert.AreEqual("plain", Inspect("{\"error\":\"plain\"}").ErrorMessage);
    }

    // ═══════════════════════════════════════════════════════════════
    // setup の待ち・setup 中の失敗
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task setupCompleteが届かなければタイムアウトで接続失敗になる()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => GeminiLiveClient.WaitForSetupCompleteAsync(never.Task, CancellationToken.None, TimeSpan.FromMilliseconds(50)));
        Assert.IsTrue(ex.Message.Contains("setupComplete"), ex.Message);

        // 受信済みなら待たずに終わる。
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.SetResult();
        await GeminiLiveClient.WaitForSetupCompleteAsync(done.Task, CancellationToken.None, TimeSpan.FromMilliseconds(50));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task 利用者の停止による取り消しはsetup待ちのタイムアウト扱いにならない()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => GeminiLiveClient.WaitForSetupCompleteAsync(never.Task, cts.Token, TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void setup中のcloseは理由を伏せて接続処理へ渡し二重通知しない()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options(apiKey: FakeKey), ConnectionState.Connecting);
        var tcs = client.PrepareSetupHandshake();
        var errorCount = 0;
        client.ErrorReceived += _ => errorCount++;

        client.HandleCloseDuringSetup(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, $"policy violation key={FakeKey}");

        Assert.IsTrue(tcs.Task.IsFaulted);
        var ex = tcs.Task.Exception!.InnerException!;
        Assert.IsNotInstanceOfType<OpenAIApiException>(ex, "致命と分類できない理由は通常の失敗");
        Assert.IsTrue(ex.Message.Contains("PolicyViolation"), ex.Message);
        Assert.IsTrue(ex.Message.Contains("policy violation"), "閉じた理由が利用者に届く");
        Assert.IsFalse(ex.Message.Contains(FakeKey), ex.Message);
        Assert.AreEqual(0, errorCount, "通知は接続処理が 1 回だけ行う");
        Assert.IsTrue(client.ReconnectArmed, "致命ではないため再接続は止めない");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void setup中のcloseの理由が致命ならOpenAIApiExceptionとして通知し再接続を止める()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options(apiKey: FakeKey), ConnectionState.Connecting);
        var tcs = client.PrepareSetupHandshake();
        var received = new List<Exception>();
        client.ErrorReceived += received.Add;

        client.HandleCloseDuringSetup(
            System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, "You exceeded your current quota, key=" + FakeKey);

        Assert.AreEqual(1, received.Count);
        var apiError = received[0] as OpenAIApiException;
        Assert.IsNotNull(apiError);
        Assert.AreEqual(OpenAIApiErrorKind.QuotaExceeded, apiError.Kind);
        Assert.IsTrue(apiError.IsFatal);
        Assert.IsFalse(apiError.Message.Contains(FakeKey), apiError.Message);
        Assert.IsFalse(client.ReconnectArmed);
        Assert.AreEqual(ConnectionState.Failed, client.State);
        Assert.IsTrue(tcs.Task.IsFaulted);
        Assert.AreSame(apiError, tcs.Task.Exception!.InnerException);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続中の受信失敗は通知せずsetup待ちの失敗として渡す()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options(), ConnectionState.Connecting);
        var tcs = client.PrepareSetupHandshake();
        var errorCount = 0;
        client.ErrorReceived += _ => errorCount++;

        var failure = new WebSocketException(System.Net.WebSockets.WebSocketError.ConnectionClosedPrematurely, "closed");
        Assert.IsTrue(client.FaultSetupIfConnecting(failure));

        Assert.AreEqual(0, errorCount, "接続処理が通知するため受信ループは通知しない");
        Assert.IsTrue(tcs.Task.IsFaulted);
        Assert.AreSame(failure, tcs.Task.Exception!.InnerException);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 接続済みの受信失敗はsetup待ちへ渡さず通知側に任せる()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options(), ConnectionState.Connected);
        var tcs = client.PrepareSetupHandshake();

        Assert.IsFalse(client.FaultSetupIfConnecting(new InvalidOperationException("late")));
        Assert.IsFalse(tcs.Task.IsCompleted);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 未接続のsocketや終了済みの受信タスクは切断とみなす()
    {
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        Assert.IsTrue(GeminiLiveClient.IsSessionDead(ws, null), "Open ではない socket は切断扱い");
        Assert.IsTrue(GeminiLiveClient.IsSessionDead(ws, Task.CompletedTask));
    }

    // ═══════════════════════════════════════════════════════════════
    // 予定更新 (55 分タイマー) の要求
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public async Task 予定更新の要求は接続中だけ受け付け二重に起動しない()
    {
        using var client = new GeminiLiveClient();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ReconnectRunner = skipInitialDelay =>
        {
            started.TrySetResult(skipInitialDelay);
            return Task.CompletedTask;
        };

        Assert.IsFalse(client.RequestSessionRefresh("未接続"), "接続前は更新しない");

        client.AttachConnectedSessionForTest(Options(maxReconnect: 3));
        Assert.IsTrue(client.RequestSessionRefresh("約 55 分経過"));
        Assert.IsTrue(await started.Task.WaitAsync(TimeSpan.FromSeconds(5)), "初回の待機なしで張り替える");
        Assert.AreEqual(ConnectionState.Reconnecting, client.State);

        Assert.IsFalse(client.RequestSessionRefresh("更新中の再要求"), "更新中は二重に起動しない");
        Assert.AreEqual(1, client.SessionRefreshRequestCount);
    }

    // ═══════════════════════════════════════════════════════════════
    // エラー文言の原文ラベル
    // ═══════════════════════════════════════════════════════════════

    [TestMethod]
    [TestCategory("Adversarial")]
    public void Geminiのerror文言の原文ラベルはGemini原文でOpenAI側は従来のまま()
    {
        using var client = new GeminiLiveClient();
        client.AttachConnectedSessionForTest(Options());
        Exception? received = null;
        client.ErrorReceived += ex => received = ex;

        Process(client, "{\"error\":{\"code\":400,\"status\":\"INVALID_ARGUMENT\",\"message\":\"bad language\"}}");

        Assert.IsNotNull(received);
        Assert.IsTrue(received.Message.Contains("Gemini 原文: bad language"), received.Message);
        Assert.IsFalse(received.Message.Contains("OpenAI"), received.Message);

        var openAi = new OpenAIApiException(OpenAIApiErrorKind.Unknown, "friendly", "orig");
        Assert.AreEqual("friendly（OpenAI 原文: orig）", openAi.Message, "OpenAI 側は無変更");
    }
}
