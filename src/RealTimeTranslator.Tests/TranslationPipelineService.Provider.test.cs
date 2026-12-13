using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Interfaces;
using RealTimeTranslator.Core.Models;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// 字幕プロバイダー (OpenAI / Gemini Live) の開始時確定と、送信レートのセッション値化を検証する。
/// 送信レートは OpenAI 24 kHz (768 サンプル = 1536 バイト/フレーム)、Gemini 16 kHz (512 サンプル = 1024 バイト/フレーム)。
/// </summary>
[TestClass]
public sealed class TranslationPipelineServiceProviderTests
{
    /// <summary>確率を外から切り替えられる VAD。</summary>
    private sealed class SwitchableVad : IVoiceActivityDetector
    {
        public float Prob { get; set; } = 1f;
        public int RequiredFrameSize => 512;
        public int SampleRate => 16000;
        public float DetectSpeechProb(ReadOnlySpan<float> frame16kHz) => Prob;
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class SpyDebugAudioRecorder : IDebugAudioRecorder
    {
        public int LastSampleRate { get; private set; }
        public bool IsRecording { get; private set; }
#pragma warning disable CS0067 // WriteFailed は本テストでは発火しない
        public event Action<Exception>? WriteFailed;
#pragma warning restore CS0067
        public void StartSession(string sessionId, int sampleRate) { LastSampleRate = sampleRate; IsRecording = true; }
        public void WritePcm16(ReadOnlySpan<byte> pcm16) { }
        public void StopSession() => IsRecording = false;
    }

    private sealed class Fixture
    {
        public required TranslationPipelineService Pipeline { get; init; }
        public required AppSettings Settings { get; init; }
        public required TestAudioCaptureService Audio { get; init; }
        public required TestRealtimeTranscriber OpenAi { get; init; }
        public TestGeminiLiveTranscriber? Gemini { get; init; }
        public required SwitchableVad Vad { get; init; }
        public required SpyDebugAudioRecorder Recorder { get; init; }
        public List<SubtitleItem> Emitted { get; } = new();
        public List<PipelineStatsEventArgs> Stats { get; } = new();
    }

    private static Fixture Create(
        TranslationProvider provider,
        bool withGemini = true,
        string geminiKey = "gemini-test-key")
    {
        var settings = new AppSettings
        {
            SubtitleProvider = provider,
            OpenAIRealtime = new OpenAIRealtimeSettings
            {
                ApiKey = "openai-test-key",
                OutputLanguage = "en",
                ReconnectDelayMs = 1234,
                MaxReconnectAttempts = 7,
            },
            Gemini = new GeminiLiveSettings { ApiKey = geminiKey, EchoTargetLanguage = false },
        };
        var audio = new TestAudioCaptureService();
        var openAi = new TestRealtimeTranscriber();
        var gemini = withGemini ? new TestGeminiLiveTranscriber() : null;
        var vad = new SwitchableVad();
        var recorder = new SpyDebugAudioRecorder();
        var pipeline = new TranslationPipelineService(
            audio, openAi, new StubOptionsMonitor(settings), new TestSettingsService(), vad, recorder, gemini);
        var fixture = new Fixture
        {
            Pipeline = pipeline,
            Settings = settings,
            Audio = audio,
            OpenAi = openAi,
            Gemini = gemini,
            Vad = vad,
            Recorder = recorder,
        };
        pipeline.SubtitleGenerated += (_, item) => fixture.Emitted.Add(item);
        pipeline.StatsUpdated += (_, stats) => fixture.Stats.Add(stats);
        return fixture;
    }

    /// <summary>100 ms (48 kHz mono) の正弦波チャンク。</summary>
    private static float[] Chunk100ms()
    {
        var data = new float[4800];
        for (int i = 0; i < data.Length; i++) data[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
        return data;
    }

    private static void Feed(Fixture f, int chunks)
    {
        for (int i = 0; i < chunks; i++)
            f.Pipeline.ProcessAudioWithVadGate(Chunk100ms(), f.Settings.AudioCapture);
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task Gemini選択ではGeminiへ共通値つきで接続しOpenAIへは接続しないこと()
    {
        var f = Create(TranslationProvider.Gemini);
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);

            Assert.AreEqual(1, f.Gemini!.ConnectCallCount);
            Assert.AreEqual(0, f.OpenAi.ConnectCallCount, "OpenAI client へは接続しない");
            var options = f.Gemini.LastOptions!;
            Assert.AreEqual("gemini-test-key", options.ApiKey);
            Assert.AreEqual("en", options.OutputLanguage, "言語は OpenAIRealtime の共通値");
            Assert.AreEqual(1234, options.ReconnectDelayMs);
            Assert.AreEqual(7, options.MaxReconnectAttempts);
            Assert.IsFalse(options.EchoTargetLanguage, "エコー指定は Gemini 設定の値");
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
        Assert.AreEqual(1, f.Gemini!.DisconnectCallCount);
        Assert.AreEqual(0, f.OpenAi.DisconnectCallCount);
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task OpenAI選択ではOpenAIへ接続しGeminiへは接続しないこと()
    {
        var f = Create(TranslationProvider.OpenAI);
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);

            Assert.AreEqual(1, f.OpenAi.ConnectCallCount);
            Assert.AreEqual(0, f.Gemini!.ConnectCallCount);
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task Gemini選択でclientが無いと開始時にエラーになること()
    {
        var f = Create(TranslationProvider.Gemini, withGemini: false);
        Exception? notified = null;
        f.Pipeline.ErrorOccurred += (_, ex) => notified = ex;
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => f.Pipeline.StartAsync(CancellationToken.None));

            Assert.IsNotNull(notified);
            Assert.AreEqual(0, f.OpenAi.ConnectCallCount, "OpenAI へ黙って切り替えない");
        }
        finally
        {
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    [DataRow("")]
    [DataRow("   ")]
    public async Task GeminiのAPIキーが空だと開始時にエラーになること(string key)
    {
        var f = Create(TranslationProvider.Gemini, geminiKey: key);
        Exception? notified = null;
        f.Pipeline.ErrorOccurred += (_, ex) => notified = ex;
        try
        {
            var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => f.Pipeline.StartAsync(CancellationToken.None));

            StringAssert.Contains(ex.Message, "Gemini APIキーが設定されていません");
            Assert.AreSame(ex, notified);
            Assert.AreEqual(0, f.Gemini!.ConnectCallCount);
        }
        finally
        {
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task OpenAI選択ではGeminiキーが空でも開始できること()
    {
        var f = Create(TranslationProvider.OpenAI, geminiKey: "");
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);
            Assert.AreEqual(1, f.OpenAi.ConnectCallCount);
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task 実行中に設定が変わってもプロバイダーは差し替わらないこと()
    {
        var f = Create(TranslationProvider.Gemini);
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);

            f.Settings.SubtitleProvider = TranslationProvider.OpenAI;
            Feed(f, 5);

            Assert.IsFalse(f.Gemini!.SentChunkLengths.IsEmpty, "実行中は Gemini へ送り続ける");
            Assert.IsTrue(f.OpenAi.SentChunkLengths.IsEmpty, "OpenAI へは送らない");
            Assert.AreEqual(1, f.Gemini.ConnectCallCount);
            Assert.AreEqual(0, f.OpenAi.ConnectCallCount);
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task 非アクティブなclientのイベントは無視されること()
    {
        var f = Create(TranslationProvider.Gemini);
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);

            f.OpenAi.RaiseDone("無関係な文。");
            Assert.AreEqual(0, f.Emitted.Count(x => x.IsFinal), "非アクティブな OpenAI のイベントは字幕にしない");

            f.Gemini!.RaiseDone("こんにちは。");
            Assert.IsTrue(WaitUntil(() => f.Emitted.Any(x => x.IsFinal && x.TranslatedText == "こんにちは。")),
                "アクティブな Gemini のイベントは字幕になる");
            Assert.AreEqual(1, f.Emitted.Count(x => x.IsFinal));
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task 次の開始で設定のプロバイダーへ切り替わること()
    {
        var f = Create(TranslationProvider.Gemini);
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);
            await f.Pipeline.StopAsync();

            f.Settings.SubtitleProvider = TranslationProvider.OpenAI;
            await f.Pipeline.StartAsync(CancellationToken.None);

            Assert.AreEqual(1, f.OpenAi.ConnectCallCount);
            f.Gemini!.RaiseDone("旧プロバイダーの遅延通知。");
            Assert.AreEqual(0, f.Emitted.Count(x => x.IsFinal), "切替後は Gemini のイベントを無視する");
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    [DataRow(TranslationProvider.Gemini, 1024)]
    [DataRow(TranslationProvider.OpenAI, 1536)]
    public async Task VAD経路の発話と無音paddingがフレーム単位で送られること(TranslationProvider provider, int frameBytes)
    {
        var f = Create(provider);
        f.Settings.AudioCapture.VadHangoverMs = 0; // 発話終了後すぐ Silence へ移し、padding を送らせる
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);

            f.Vad.Prob = 1f;
            Feed(f, 5);
            var queue = provider == TranslationProvider.Gemini ? f.Gemini!.SentChunkLengths : f.OpenAi.SentChunkLengths;
            int speechChunks = queue.Count;
            Assert.IsTrue(speechChunks > 0, "発話フレームが送られる");

            f.Vad.Prob = 0f;
            Feed(f, 10);

            Assert.IsTrue(queue.Count > speechChunks + 5, "無音 padding が送られる");
            Assert.IsTrue(queue.All(len => len == frameBytes),
                $"全送信が 1 フレーム ({frameBytes} バイト) 単位であること");
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task Gemini選択のPreRoll復元バッチが1024バイト単位になること()
    {
        var f = Create(TranslationProvider.Gemini);
        f.Settings.AudioCapture.VadHangoverMs = 0;
        f.Settings.AudioCapture.VadPreRollMs = 96; // 3 フレーム保持
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);

            f.Vad.Prob = 0f;
            Feed(f, 5);              // Silence のまま pre-roll を貯める (padding は未開始なので送信なし)
            var before = f.Gemini!.SentChunkLengths.Count;
            f.Vad.Prob = 1f;
            Feed(f, 1);              // 発話開始: pre-roll + 現在フレームが 1 バッチで送られる

            var added = f.Gemini.SentChunkLengths.Skip(before).ToList();
            Assert.IsTrue(added.Count > 0);
            Assert.IsTrue(added.All(len => len % 1024 == 0), "復元バッチも 1024 バイトの整数倍");
            Assert.IsTrue(added.Any(len => len > 1024), "pre-roll を含むバッチが送られる");
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    [DataRow(TranslationProvider.Gemini, 3200)]
    [DataRow(TranslationProvider.OpenAI, 4800)]
    public async Task VAD無効経路は接続先の送信レートで送られること(TranslationProvider provider, int bytesPer100ms)
    {
        var f = Create(provider);
        f.Settings.AudioCapture.EnableVad = false;
        const int chunks = 10;
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);
            var queue = provider == TranslationProvider.Gemini ? f.Gemini!.SentChunkLengths : f.OpenAi.SentChunkLengths;

            for (int i = 0; i < chunks; i++) f.Audio.RaiseAudio(Chunk100ms());

            double target = bytesPer100ms * chunks;
            Assert.IsTrue(WaitUntil(() => queue.Sum() >= target * 0.85),
                $"送信レート相当のバイト数 (約 {target}) に達する");
            Thread.Sleep(200); // 残りの処理を待つ (過剰送信の検出用)
            Assert.IsTrue(queue.Sum() <= target * 1.02, "送信レート以上のデータは送られない");
            Assert.IsTrue(queue.All(len => len % 2 == 0), "PCM16 の 2 バイト境界");
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    [DataRow(TranslationProvider.Gemini, 16000)]
    [DataRow(TranslationProvider.OpenAI, 24000)]
    public async Task デバッグ録音のレートがセッションの送信レートになること(TranslationProvider provider, int expectedRate)
    {
        var f = Create(provider);
        f.Settings.AudioCapture.DebugRecordSentAudio = true;
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);

            Assert.IsTrue(f.Recorder.IsRecording);
            Assert.AreEqual(expectedRate, f.Recorder.LastSampleRate);
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task Geminiの統計は入力と出力の音声秒数から算出されること()
    {
        var f = Create(TranslationProvider.Gemini);
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);
            f.Gemini!.TotalAudioInputSamples24kHz = 24000L * 60; // 入力 60 秒 (24 kHz 換算)
            f.Gemini.ModelOutputAudioSeconds = 60;
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }

        var last = f.Stats[^1];
        Assert.AreEqual(3000L, last.InputAudioTokensEstimate, "(60 + 60) 秒 × 25 tokens");
        Assert.AreEqual(0.03675m, last.EstimatedCostUsd, "入力 $0.00525 + 出力 $0.0315");
    }

    [TestMethod]
    [TestCategory("Provider")]
    public async Task OpenAIの統計は従来どおりOpenAI単価で算出されること()
    {
        var f = Create(TranslationProvider.OpenAI);
        try
        {
            await f.Pipeline.StartAsync(CancellationToken.None);
            f.OpenAi.TotalAudioInputSamples24kHz = 24000L * 10; // 10 秒 = 1000 tokens
        }
        finally
        {
            await f.Pipeline.StopAsync();
            await f.Pipeline.DisposeAsync();
        }

        var last = f.Stats[^1];
        Assert.AreEqual(1000L, last.InputAudioTokensEstimate);
        Assert.AreEqual(CostEstimator.EstimateUsd(f.Settings.OpenAIRealtime.Model, 1000), last.EstimatedCostUsd);
    }
}
