using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Interfaces;
using RealTimeTranslator.Core.Models;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// TranslationPipelineService の嫌がらせ (Adversarial) テスト (stst 隊員2-7)。
/// 境界値 / 並行性 / リソース枯渇 / 状態遷移 / 型パンチ / 環境異常 の6カテゴリを統合。
/// 対象は字幕分断ロジック (OnTranscriptDelta / OnTranscriptCompleted / FinalizePendingPartial / アイドル確定)。
/// SentenceSplit テストが扱う基本の句点分割・小数点保護・強制分割は SentenceSplit 側に任せ、
/// 本ファイルは極端入力・並行実行・リソース上限・停止後の遅延イベントなど、 そこにない観点を扱う。
/// (一部の境界ケースは SentenceSplit 側の入力と近いが、 done 経路・SegmentId・類似重複抑制との組み合わせを見る。)
/// </summary>
[TestClass]
public sealed class TranslationPipelineServiceAdversarialTests
{
    // ════════ 共通テストダブル ════════
    // TestRealtimeTranscriber / TestVoiceActivityDetector は TestDoubles.cs に共通化 (rere v1.0.32 #B2-004)。
    // 例外を投げる ThrowOnResetVad のみ本ファイル内に残置。

    private static (TranslationPipelineService pipeline, TestRealtimeTranscriber transcriber, List<SubtitleItem> emitted) CreatePipeline()
        => TranslationPipelineTestFixture.Create();

    // ════════ 隊員3 (並行性) 専用ヘルパー (lock 集計) ════════
    private static (TranslationPipelineService pipeline, TestRealtimeTranscriber transcriber, List<SubtitleItem> emitted, object sync) CreateConcurrentPipeline(double displayDuration = 5.0)
    {
        var transcriber = new TestRealtimeTranscriber();
        var audio = new TestAudioCaptureService();
        var settings = new AppSettings
        {
            OpenAIRealtime = new OpenAIRealtimeSettings
            {
                ApiKey = "test-key",
                Endpoint = "wss://api.openai.com/v1/realtime/translations",
                Model = "gpt-realtime-translate",
                OutputLanguage = "ja",
            },
            Overlay = new OverlaySettings { DisplayDuration = displayDuration },
            AudioCapture = new AudioCaptureSettings { EnableVad = false, AutoPauseOnSilenceSec = 0 }
        };
        var monitor = new StubOptionsMonitor(settings);
        var settingsService = new TestSettingsService();
        var vad = new TestVoiceActivityDetector();
        var pipeline = new TranslationPipelineService(audio, transcriber, monitor, settingsService, vad);
        var emitted = new List<SubtitleItem>();
        var sync = new object();
        pipeline.SubtitleGenerated += (_, item) => { lock (sync) { emitted.Add(item); } };
        return (pipeline, transcriber, emitted, sync);
    }

    private static List<SubtitleItem> SnapshotEmitted(List<SubtitleItem> emitted, object sync)
    {
        lock (sync) { return new List<SubtitleItem>(emitted); }
    }

    private static string FormatExceptions(ConcurrentBag<Exception> exceptions)
    {
        if (exceptions.IsEmpty) return "(なし)";
        return string.Join(" | ", exceptions.Take(5).Select(e => $"{e.GetType().Name}: {e.Message}"));
    }

    // ════════ 隊員5 (状態遷移) 専用ヘルパー (lock 集計) ════════
    private static (TranslationPipelineService pipeline, TestRealtimeTranscriber transcriber, List<SubtitleItem> emitted, object gate) CreateStatePipeline(double displayDuration = 5.0)
    {
        var transcriber = new TestRealtimeTranscriber();
        var audio = new TestAudioCaptureService();
        var settings = new AppSettings
        {
            OpenAIRealtime = new OpenAIRealtimeSettings
            {
                ApiKey = "test-key",
                Endpoint = "wss://api.openai.com/v1/realtime/translations",
                Model = "gpt-realtime-translate",
                OutputLanguage = "ja",
            },
            Overlay = new OverlaySettings { DisplayDuration = displayDuration }
        };
        var monitor = new StubOptionsMonitor(settings);
        var settingsService = new TestSettingsService();
        var vad = new TestVoiceActivityDetector();
        var pipeline = new TranslationPipelineService(audio, transcriber, monitor, settingsService, vad);
        var emitted = new List<SubtitleItem>();
        var gate = new object();
        pipeline.SubtitleGenerated += (_, item) => { lock (gate) { emitted.Add(item); } };
        return (pipeline, transcriber, emitted, gate);
    }

    private static List<SubtitleItem> SnapshotFinals(List<SubtitleItem> emitted, object gate)
    {
        lock (gate) { return emitted.Where(x => x.IsFinal).ToList(); }
    }

    private static Exception? Record(Action act)
    {
        try { act(); return null; }
        catch (Exception ex) { return ex; }
    }

    private static async Task<Exception?> RecordAsync(Func<Task> act)
    {
        try { await act(); return null; }
        catch (Exception ex) { return ex; }
    }

    // ════════ 隊員4 (リソース枯渇) 専用テストダブル + ファクトリ ════════
    private sealed class ThrowOnResetVad : IVoiceActivityDetector
    {
        public int RequiredFrameSize => 512;
        public int SampleRate => 16000;
        public float DetectSpeechProb(ReadOnlySpan<float> frame16kHz) => 0f;
        public void Reset() => throw new InvalidOperationException("reset failed");
        public void Dispose() { }
    }

    private static class ResourceTestPipelineFactory
    {
        private static AppSettings BuildSettings() => new()
        {
            OpenAIRealtime = new OpenAIRealtimeSettings
            {
                ApiKey = "test-key",
                Endpoint = "wss://api.openai.com/v1/realtime/translations",
                Model = "gpt-realtime-translate",
                OutputLanguage = "ja"
            }
        };

        public static (TranslationPipelineService pipeline, TestRealtimeTranscriber transcriber, List<SubtitleItem> emitted) Create()
        {
            var transcriber = new TestRealtimeTranscriber();
            var pipeline = CreateRaw(transcriber);
            var emitted = new List<SubtitleItem>();
            pipeline.SubtitleGenerated += (_, item) => emitted.Add(item);
            return (pipeline, transcriber, emitted);
        }

        public static TranslationPipelineService CreateRaw(TestRealtimeTranscriber transcriber)
        {
            var audio = new TestAudioCaptureService();
            var monitor = new StubOptionsMonitor(BuildSettings());
            var settingsService = new TestSettingsService();
            var vad = new TestVoiceActivityDetector();
            return new TranslationPipelineService(audio, transcriber, monitor, settingsService, vad);
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // 🗡️ 隊員2: 境界値・極端入力 (Boundary Assault)
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="boundary" severity="low" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptDelta_EmptyString_NoEmitNoCrash()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDelta("");
        Assert.AreEqual(0, emitted.Count, "空文字列の delta は早期 return で emit ゼロのはず");
    }

    /// <adversarial category="boundary" severity="low" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptDelta_WhitespaceOnly_NoFinalEmit()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDelta("   ");
        transcriber.RaiseDelta("\t\t");
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(0, finals.Count, "空白のみの delta では確定文 (IsFinal) emit ゼロのはず");
    }

    /// <adversarial category="boundary" severity="med" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptDelta_MixedExclamationQuestion_EmitsEachTerminatorSeparately()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDelta("！？");
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(2, finals.Count, "「！？」は 2 件の完結文に分割されるはず");
        Assert.AreEqual("！", finals[0].TranslatedText);
        Assert.AreEqual("？", finals[1].TranslatedText);
    }

    /// <adversarial category="boundary" severity="med" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptDelta_TerminatorAtStringStart_EmitsLeadingTerminator()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDelta("。あ");
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(1, finals.Count, "先頭句点「。」が 1 件の完結文として emit されるはず");
        Assert.AreEqual("。", finals[0].TranslatedText, "trailing「あ」は確定されず句点のみ確定のはず");
    }

    /// <adversarial category="boundary" severity="med" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptDelta_ConsecutivePeriodsInMiddle_EmitsThreeSentences()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDelta("あ。。い。");
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(3, finals.Count, "「あ。。い。」は「あ。」「。」「い。」の 3 件に分割されるはず");
        Assert.AreEqual("あ。", finals[0].TranslatedText);
        Assert.AreEqual("。", finals[1].TranslatedText);
        Assert.AreEqual("い。", finals[2].TranslatedText);
    }

    /// <adversarial category="boundary" severity="high" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptDelta_EmojiBetweenTwoPeriods_SplitsAtTerminatorsKeepingEmojiIntact()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        var emoji = char.ConvertFromUtf32(0x1F602);
        transcriber.RaiseDelta($"あ。{emoji}。い");
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(2, finals.Count, "2 句点で 2 件の完結文に分割されるはず (trailing「い」は未確定)");
        Assert.AreEqual("あ。", finals[0].TranslatedText);
        Assert.AreEqual($"{emoji}。", finals[1].TranslatedText, "絵文字 + 句点が 1 文として割れずに emit されるはず");
        Assert.AreEqual(2, finals[1].TranslatedText.EnumerateRunes().Count(), "😂/。 の 2 Rune に健全デコードできるはず");
    }

    // v1.0.28 復活: D-7 fallback (句読点なし partial 強制分割) のテスト
    // v1.0.27 で削除されたが、 2026-05-24 ARC Raiders 実機ログで「partial が 127 文字まで育って
    // 完結文 emit=0」観測のため v1.0.28 で復活 (/rere #D-005)。

    /// <adversarial category="boundary" severity="high" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    [Timeout(15000)]
    public void OnTranscriptDelta_HugeNoTerminatorNoComma_ForcedSplitWithDedup()
    {
        // v1.0.28: 100,000 文字の同種文字連続 → D-7 fallback while ループで 80 文字単位に分割を試みる。
        // しかし同じ「x」x 80 が繰り返されるので Bigram Jaccard 類似重複抑制 (v1.0.20) で 1 件のみ
        // emit、 残りは類似抑制ログのみで _accumulatedText から消化される (= ハングしない)。
        var (pipeline, transcriber, emitted) = CreatePipeline();
        var huge = new string('x', 100_000);
        transcriber.RaiseDelta(huge);
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.IsTrue(finals.Count <= 1,
            $"v1.0.28 D-7 fallback: 同種文字繰り返しは類似抑制で 1 件以下に収束 (実際 {finals.Count})");
    }

    /// <adversarial category="state-machine" severity="high" />
    /// <test rere="v1.0.31 hotfix: 類似重複抑制の _accumulatedText 削除漏れ" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptDelta_SuppressedDuplicate_DoesNotLeakIntoNextPartial()
    {
        // 2026-05-26 23:53 実機ログ再現:
        //   1) 1 回目: 文 X を delta で送信 → 完結文 emit、 RecordEmission
        //   2) 2 回目: 同じ文 X を delta で送信 → 類似重複抑制 (Bigram Jaccard >= 0.7)
        //      旧実装 (v1.0.30) は抑制 only のとき _accumulatedText.Remove() が走らず、
        //      内部の累積バッファに X が残り続けた。
        //   3) 3 回目: 続きの delta「Y」を送信 → 「X + Y」が partial として漏れる UX バグになる。
        // 修正 (v1.0.31) で抑制 only でも _accumulatedText を削除するようにし、 3 回目の partial は
        // 「Y」だけが見えるのが正解。
        var (pipeline, transcriber, emitted) = CreatePipeline();

        // 1) 完結文 X を emit させる (RecordEmission で _recentEmittedSentences に登録)
        transcriber.RaiseDelta("制限時間です。");
        var firstFinals = emitted.Where(x => x.IsFinal).Select(x => x.TranslatedText).ToList();
        Assert.AreEqual(1, firstFinals.Count, "1 回目: 完結文 X を emit");
        Assert.AreEqual("制限時間です。", firstFinals[0]);

        // 2) 同一文 X を再送 → 類似抑制で IsFinal=true は増えない
        transcriber.RaiseDelta("制限時間です。");
        var secondFinals = emitted.Where(x => x.IsFinal).Select(x => x.TranslatedText).ToList();
        Assert.AreEqual(1, secondFinals.Count, "2 回目: 抑制で完結文 emit は増えない");

        // 3) 続きの delta「Y。」(句点付き) を送信 → 完結文として emit、 prefix に抑制 X を含まないこと
        // (partial 経路はタイマー throttle に依存するため、 完結文経路の方が決定的に検証できる)
        emitted.Clear();
        transcriber.RaiseDelta("続きです。");
        var finalsAfter = emitted.Where(x => x.IsFinal).Select(x => x.TranslatedText).ToList();
        Assert.AreEqual(1, finalsAfter.Count, "3 回目: 完結文として 1 件 emit されるはず");
        Assert.IsFalse(finalsAfter[0].StartsWith("制限時間です。"),
            $"v1.0.31 修正: 抑制された前文が新完結文に prefix として漏れていない (実際: '{finalsAfter[0]}')");
        Assert.AreEqual("続きです。", finalsAfter[0], "3 回目の完結文は Y のみで構成される");
    }

    /// <adversarial category="boundary" severity="med" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptCompleted_EmptyTranscriptWithNoPriorState_NoEmit()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDone("");
        Assert.AreEqual(0, emitted.Count(x => x.IsFinal), "空 done かつ事前 state 無しでは emit ゼロのはず");
    }

    /// <adversarial category="boundary" severity="high" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptCompleted_HardFinalizePunctuationlessTrailing_DistinctSegmentIds()
    {
        // OpenAI の空の完了通知を受けたときも、句読点なしの確定セグメントを
        // 空 done (hard finalize) で確定させる。 trailing を確定 + SegmentId 回転しないと、 連続する短い確定
        // ("Yes"→"No") が同一 SegmentId を再利用し overlay 上で上書きされる (Codex 指摘の回帰防止)。
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDelta("Yes");
        transcriber.RaiseDone("");
        transcriber.RaiseDelta("No");
        transcriber.RaiseDone("");

        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(2, finals.Count, "句読点なしの確定セグメント 2 件が個別に確定するはず");
        Assert.AreEqual("Yes", finals[0].TranslatedText);
        Assert.AreEqual("No", finals[1].TranslatedText);
        Assert.AreNotEqual(finals[0].SegmentId, finals[1].SegmentId,
            "連続する確定セグメントは別 SegmentId でなければ overlay 上で上書きされてしまう");
    }

    /// <adversarial category="boundary" severity="med" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptCompleted_WhitespaceOnlyTranscript_NoFinalEmit()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDone("   ");
        Assert.AreEqual(0, emitted.Count(x => x.IsFinal), "空白のみ done では IsFinal emit ゼロのはず");
    }

    /// <adversarial category="boundary" severity="med" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    public void OnTranscriptCompleted_OnlyPeriodTranscript_EmitsSinglePeriodFinal()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDone("。");
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(1, finals.Count, "done「。」は完結文 1 件 emit されるはず");
        Assert.AreEqual("。", finals[0].TranslatedText);
    }

    /// <adversarial category="boundary" severity="high" />
    [TestMethod]
    [TestCategory("SentenceSplitBoundary")]
    [Timeout(20000)]
    public void OnTranscriptCompleted_HugeNewPortionAccumulatedDiff_EmitsAllSentencesWithinTimeout()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 5000; i++) sb.Append('文').Append(i).Append('。');
        transcriber.RaiseDone(sb.ToString());
        var finals = emitted.Where(x => x.IsFinal).ToList();
        Assert.AreEqual(5000, finals.Count, "5000 文すべてが完結文として emit されるはず");
        Assert.AreEqual("文0。", finals[0].TranslatedText);
        Assert.AreEqual("文4999。", finals[^1].TranslatedText);
        Assert.AreEqual(5000, finals.Select(f => f.SegmentId).Distinct().Count(), "各文は別 SegmentId のはず");
    }

    // v1.0.27 棚卸し削除: OnTranscriptDelta_FallbackSplitWithMiddleDotTerminator_SplitsOnNakaguro
    // (D-7 句読点 fallback 廃止のため該当機能なし)

    // ═══════════════════════════════════════════════════════════════
    // ⚡ 隊員3: 並行性・レースコンディション (Concurrency Chaos)
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="concurrency" severity="critical" />
    [TestMethod]
    [TestCategory("Concurrency")]
    [Timeout(30000)]
    public void OnTranscriptDelta_ConcurrentRaiseFromManyThreads_NoCrashAndLockHolds()
    {
        var (pipeline, transcriber, emitted, sync) = CreateConcurrentPipeline();
        const int threadCount = 8;
        const int iterations = 200;
        var exceptions = new ConcurrentBag<Exception>();
        var startGate = new ManualResetEventSlim(false);

        var tasks = new Task[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            int threadIndex = t;
            tasks[t] = Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < iterations; i++)
                {
                    try { transcriber.RaiseDelta($"T{threadIndex}文{i}。"); }
                    catch (Exception ex) { exceptions.Add(ex); }
                }
            });
        }

        startGate.Set();
        Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(25)), "全 RaiseDelta タスクが 25 秒以内に完了するはず (デッドロックなし)");
        Assert.AreEqual(0, exceptions.Count, $"_textLock が効いていれば並行 RaiseDelta でも例外ゼロのはず。 実際: {FormatExceptions(exceptions)}");

        var snapshot = SnapshotEmitted(emitted, sync);
        foreach (var item in snapshot)
        {
            Assert.IsNotNull(item, "emit された SubtitleItem が null であってはならない");
            Assert.IsNotNull(item.SegmentId, "SegmentId が null であってはならない (データ破壊の兆候)");
            Assert.IsNotNull(item.TranslatedText, "TranslatedText が null であってはならない");
            Assert.IsNotNull(item.OriginalText, "OriginalText が null であってはならない");
        }
    }

    /// <adversarial category="concurrency" severity="critical" />
    [TestMethod]
    [TestCategory("Concurrency")]
    [Timeout(30000)]
    public void OnTranscriptDelta_And_OnTranscriptCompleted_RacingConcurrently_NoCrash()
    {
        var (pipeline, transcriber, emitted, sync) = CreateConcurrentPipeline();
        const int deltaThreads = 4;
        const int doneThreads = 4;
        const int iterations = 150;
        var exceptions = new ConcurrentBag<Exception>();
        var startGate = new ManualResetEventSlim(false);
        var tasks = new List<Task>();

        for (int t = 0; t < deltaThreads; t++)
        {
            int idx = t;
            tasks.Add(Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < iterations; i++)
                {
                    try { transcriber.RaiseDelta($"delta{idx}_{i}"); }
                    catch (Exception ex) { exceptions.Add(ex); }
                }
            }));
        }
        for (int t = 0; t < doneThreads; t++)
        {
            int idx = t;
            tasks.Add(Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < iterations; i++)
                {
                    try { transcriber.RaiseDone(i % 2 == 0 ? string.Empty : $"確定全文{idx}_{i}。"); }
                    catch (Exception ex) { exceptions.Add(ex); }
                }
            }));
        }

        startGate.Set();
        Assert.IsTrue(Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(25)), "delta/done 競合の全タスクが 25 秒以内に完了するはず (デッドロックなし)");
        Assert.AreEqual(0, exceptions.Count, $"delta と done が _textLock 下で交差しても例外ゼロのはず。 実際: {FormatExceptions(exceptions)}");

        var snapshot = SnapshotEmitted(emitted, sync);
        foreach (var item in snapshot)
        {
            Assert.IsNotNull(item.SegmentId, "競合下でも SegmentId は破壊されないはず");
            Assert.IsNotNull(item.TranslatedText, "競合下でも TranslatedText は破壊されないはず");
        }
    }

    // v1.0.27: OnIdleFinalizeTimer_RacingWithRaiseDoneAndDelta_NoCrash 削除済み
    // (最大寿命タイマー自体を廃止したため、 アイドルタイマー競合シナリオは存在しない)

    /// <adversarial category="concurrency" severity="high" />
    [TestMethod]
    [TestCategory("Concurrency")]
    [Timeout(30000)]
    public void OnTranscriptCompleted_DoubleRaiseDoneBurst_NoDuplicateExplosionAndNoCrash()
    {
        var (pipeline, transcriber, emitted, sync) = CreateConcurrentPipeline();
        const int threadCount = 2;
        const int iterations = 100;
        const string sameTranscript = "最初の文。次の文。最後の文。";
        var exceptions = new ConcurrentBag<Exception>();
        var startGate = new ManualResetEventSlim(false);

        var tasks = new Task[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < iterations; i++)
                {
                    try { transcriber.RaiseDone(sameTranscript); }
                    catch (Exception ex) { exceptions.Add(ex); }
                }
            });
        }

        startGate.Set();
        Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(25)), "二重 done 連打タスクが 25 秒以内に完了するはず");
        Assert.AreEqual(0, exceptions.Count, $"二重 done 連打でも _textLock 下で例外ゼロのはず。 実際: {FormatExceptions(exceptions)}");

        var finals = SnapshotEmitted(emitted, sync).Where(x => x.IsFinal).ToList();
        Assert.IsTrue(finals.Count <= threadCount * 3, $"二重 done でも確定文 emit は重複爆発せず {threadCount * 3} 件以下のはず。 実際: {finals.Count}");
        Assert.IsTrue(finals.Count >= 1, "少なくとも 1 回は新規ぶんとして確定文が emit されるはず");
    }

    /// <adversarial category="concurrency" severity="high" />
    [TestMethod]
    [TestCategory("Concurrency")]
    [Timeout(30000)]
    public async Task StopAsync_RacingWithRaiseDelta_NoCrashAndConverges()
    {
        var (pipeline, transcriber, emitted, sync) = CreateConcurrentPipeline();
        var exceptions = new ConcurrentBag<Exception>();

        await pipeline.StartAsync(CancellationToken.None);

        const int deltaCount = 300;
        var deltaPump = Task.Run(() =>
        {
            for (int i = 0; i < deltaCount; i++)
            {
                try { transcriber.RaiseDelta($"継続中の発話{i}"); }
                catch (Exception ex) { exceptions.Add(ex); }
            }
        });

        var stopTask = pipeline.StopAsync(CancellationToken.None);

        await deltaPump.WaitAsync(TimeSpan.FromSeconds(15));
        var stopCompleted = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(20))) == stopTask;
        Assert.IsTrue(stopCompleted, "StopAsync が delta 競合下でも 20 秒以内に完走するはず (デッドロックなし)");
        await stopTask;

        Assert.AreEqual(0, exceptions.Count, $"Stop と RaiseDelta が _textLock を奪い合っても例外ゼロのはず。 実際: {FormatExceptions(exceptions)}");

        try { transcriber.RaiseDelta("停止後の遅延 delta"); }
        catch (Exception ex) { exceptions.Add(ex); }
        Assert.AreEqual(0, exceptions.Count, "停止後の遅延 delta でもクラッシュしないはず");

        var snapshot = SnapshotEmitted(emitted, sync);
        foreach (var item in snapshot)
            Assert.IsNotNull(item.TranslatedText, "Stop 競合下でも emit された item は健全なはず");
    }

    /// <adversarial category="concurrency" severity="high" />
    [TestMethod]
    [TestCategory("Concurrency")]
    [Timeout(40000)]
    public async Task ConcurrentStartStop_RepeatedToggling_SerializedNoCrash()
    {
        var (pipeline, transcriber, emitted, sync) = CreateConcurrentPipeline();
        const int threadCount = 6;
        const int iterations = 15;
        var exceptions = new ConcurrentBag<Exception>();
        var startGate = new ManualResetEventSlim(false);

        var tasks = new Task[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            int idx = t;
            tasks[t] = Task.Run(async () =>
            {
                startGate.Wait();
                for (int i = 0; i < iterations; i++)
                {
                    try
                    {
                        if ((idx + i) % 2 == 0)
                            await pipeline.StartAsync(CancellationToken.None);
                        else
                            await pipeline.StopAsync(CancellationToken.None);
                    }
                    catch (Exception ex) { exceptions.Add(ex); }
                }
            });
        }

        startGate.Set();
        Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(30)), "Start/Stop トグルの全タスクが 30 秒以内に完了するはず (_startStopLock デッドロックなし)");
        Assert.AreEqual(0, exceptions.Count, $"_startStopLock で直列化されていれば Start/Stop 並行トグルで例外ゼロのはず。 実際: {FormatExceptions(exceptions)}");

        await pipeline.StopAsync(CancellationToken.None);
    }

    // ═══════════════════════════════════════════════════════════════
    // 💀 隊員4: リソース枯渇・DoS耐性 (Resource Exhaustion)
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="resource" severity="high" />
    [TestMethod]
    [TestCategory("ResourceExhaustion")]
    [Timeout(10000)]
    // プロセス全体の GC.GetTotalMemory 差分を見るため、他テストの割り当てと並列に動かさない。
    [DoNotParallelize]
    public void OnTranscriptDelta_TenThousandTerminatedDeltas_AccumulatedTextStaysBoundedAndMemoryDoesNotLeak()
    {
        var (pipeline, transcriber, emitted) = ResourceTestPipelineFactory.Create();
        try
        {
            const int count = 10_000;
            var before = GC.GetTotalMemory(true);
            // インデックスを含めて各 delta をユニークにし、類似重複抑制を回避
            for (int i = 0; i < count; i++) transcriber.RaiseDelta($"短文{i}。");
            var after = GC.GetTotalMemory(true);
            long retainedGrowth = after - before;

            int finals = emitted.Count(x => x.IsFinal);
            Assert.AreEqual(count, finals, $"句点付き delta {count} 件で完結文 {count} 件が emit されるはず (実際 {finals})");
            Assert.IsTrue(retainedGrowth < 8 * 1024 * 1024, $"1万件 delta 後の retained メモリ増加 {retainedGrowth / 1024}KB が 8MB 未満であるべき (メモリ線形性=leak しないこと)");
        }
        finally { pipeline.Dispose(); }
    }

    /// <adversarial category="resource" severity="high" />
    [TestMethod]
    [TestCategory("ResourceExhaustion")]
    [Timeout(10000)]
    // Stopwatch の経過時間閾値で判定するため、並列実行の CPU 競合を避ける。
    [DoNotParallelize]
    public void OnTranscriptDelta_NeverEndingMachineGunTalkWithoutComma_ForcedSplitWithinTimeout()
    {
        // v1.0.28: 「あ」を 50,000 件 delta → D-7 fallback で 80 文字到達のたびに切り出し試行。
        // 同じ「あ」x 80 が繰り返されるので Bigram Jaccard 類似抑制で 1 件以下に収束。
        // 重要なのは「ハングしない」「9 秒以内に完了」「O(n²) 劣化なし」(while ループで O(N))。
        var (pipeline, transcriber, emitted) = ResourceTestPipelineFactory.Create();
        try
        {
            const int count = 50_000;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < count; i++) transcriber.RaiseDelta("あ");
            sw.Stop();

            Assert.IsTrue(emitted.Count(x => x.IsFinal) <= 1,
                $"「あ」連続は類似重複抑制で 1 件以下に収束 (実際 {emitted.Count(x => x.IsFinal)})");
            Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(9),
                $"句点なし {count} 件の delta 処理が 9 秒未満で完了するべき (実際 {sw.Elapsed.TotalSeconds:F1}s) — D-7 fallback while ループの O(N) 性検証");
        }
        finally { pipeline.Dispose(); }
    }

    /// <adversarial category="resource" severity="high" />
    [TestMethod]
    [TestCategory("ResourceExhaustion")]
    [Timeout(10000)]
    // Stopwatch の経過時間閾値で判定するため、並列実行の CPU 競合を避ける。
    [DoNotParallelize]
    public void OnTranscriptCompleted_RepeatedHugeCumulativeTranscript_DiffExtractionDoesNotDegradeQuadratically()
    {
        var (pipeline, transcriber, emitted) = ResourceTestPipelineFactory.Create();
        try
        {
            const int sentences = 3_000;
            // 各文の bigram 集合を十分に異ならせて類似重複抑制の誤検出を回避。
            // 固定テキスト部分が bigram を支配すると Jaccard が閾値を超えるため、
            // ローテーションひらがな (46 種) をサフィックスに付けて多様性を保証する。
            var cumulative = new StringBuilder(sentences * 16);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < sentences; i++) { cumulative.Append($"節{i}{(char)(0x3042 + i % 46)}。"); transcriber.RaiseDone(cumulative.ToString()); }
            sw.Stop();

            int finals = emitted.Count(x => x.IsFinal);
            Assert.AreEqual(sentences, finals, $"累積 done {sentences} 回で新規ぶんのみ {sentences} 件 emit されるはず — 実際 {finals}");
            Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(9), $"数十KB 累積の done を {sentences} 回処理しても 9 秒未満で完了するべき (実際 {sw.Elapsed.TotalSeconds:F1}s)");
        }
        finally { pipeline.Dispose(); }
    }

    /// <adversarial category="resource" severity="medium" />
    [TestMethod]
    [TestCategory("ResourceExhaustion")]
    [Timeout(10000)]
    // プロセス全体の GC.GetTotalMemory 差分を見るため、他テストの割り当てと並列に動かさない。
    [DoNotParallelize]
    public void OnTranscriptCompleted_LongSessionThousandsOfSentences_MemoryGrowthWithinBudget()
    {
        var transcriber = new TestRealtimeTranscriber();
        var pipeline = ResourceTestPipelineFactory.CreateRaw(transcriber);
        int finalCount = 0;
        pipeline.SubtitleGenerated += (_, item) => { if (item.IsFinal) finalCount++; };
        try
        {
            const int sentences = 5_000;
            // 各文の bigram 集合を十分に異ならせて類似重複抑制の誤検出を回避。
            // 固定テキスト部分が bigram を支配すると Jaccard が閾値を超えるため、
            // ローテーションひらがな (46 種) をサフィックスに付けて多様性を保証する。
            var cumulative = new StringBuilder(sentences * 20);
            var before = GC.GetTotalMemory(true);
            for (int i = 0; i < sentences; i++) { cumulative.Append($"段{i}{(char)(0x3042 + i % 46)}。"); transcriber.RaiseDone(cumulative.ToString()); }
            var after = GC.GetTotalMemory(true);
            long retainedGrowth = after - before;

            Assert.AreEqual(sentences, finalCount, $"{sentences} 文の累積 done で確定 emit が {sentences} 件のはず (実際 {finalCount})");
            Assert.IsTrue(retainedGrowth < 12 * 1024 * 1024, $"長時間セッション {sentences} 文後の retained メモリ増加 {retainedGrowth / 1024}KB が 12MB 未満であるべき");
        }
        finally { pipeline.Dispose(); }
    }

    // ═══════════════════════════════════════════════════════════════
    // 🔀 隊員5: 状態遷移の矛盾 (State Machine Abuse)
    // ═══════════════════════════════════════════════════════════════

    // v1.0.27: OnTranscriptCompleted_DoneAfterMaxSegmentLifetimeFinalize_EmitsOnlyDiff 削除済み
    // (最大寿命タイマー廃止、 partial 連結方式廃止のため該当シナリオ消滅)

    /// <adversarial category="state" severity="high" />
    [TestMethod]
    [TestCategory("StateMachine")]
    public async Task OnTranscriptDelta_DeltaThenDoneAfterStop_DoesNotThrow()
    {
        var (pipeline, transcriber, emitted, gate) = CreateStatePipeline();
        await pipeline.StartAsync(CancellationToken.None);
        transcriber.RaiseDelta("途中まで。");
        await pipeline.StopAsync();

        int finalsBeforeLateEvents = SnapshotFinals(emitted, gate).Count;

        var ex = Record(() =>
        {
            transcriber.RaiseDelta("停止後の追加");
            transcriber.RaiseDone("停止後の追加だよ。");
        });

        Assert.IsNull(ex, $"Stop 後の遅延 delta/done で例外を投げてはいけない (実際: {ex})");
        Assert.IsTrue(SnapshotFinals(emitted, gate).Count >= finalsBeforeLateEvents, "Stop 後の遅延イベントで確定字幕数が減る (状態破壊) ことはないはず");
    }



    /// <adversarial category="state" severity="medium" />
    [TestMethod]
    [TestCategory("StateMachine")]
    public void OnTranscriptDelta_DeltaWhileReconnecting_StillEmits()
    {
        var (pipeline, transcriber, emitted, gate) = CreateStatePipeline();
        transcriber.RaiseStateChanged(ConnectionState.Reconnecting);
        transcriber.RaiseDelta("再接続中の発話。");

        var finals = SnapshotFinals(emitted, gate);
        Assert.AreEqual(1, finals.Count, "Reconnecting 中でも delta の句点分割は動き、 完結文 1 件 emit されるはず");
        Assert.AreEqual("再接続中の発話。", finals[0].TranslatedText);
    }



    // v1.0.27: OnMaxSegmentLifetimeTimer_MultipleConsecutiveFinalizes_EmitDistinctSegmentIds 削除済み
    // (最大寿命タイマー廃止のため該当シナリオ消滅)

    /// <adversarial category="state" severity="medium" />
    [TestMethod]
    [TestCategory("StateMachine")]
    public async Task StartStop_DoubleStartAndDoubleStop_AreIdempotent()
    {
        var (pipeline, transcriber, emitted, gate) = CreateStatePipeline();
        var ex = await RecordAsync(async () =>
        {
            await pipeline.StartAsync(CancellationToken.None);
            await pipeline.StartAsync(CancellationToken.None);
            await pipeline.StopAsync();
            await pipeline.StopAsync();
        });
        Assert.IsNull(ex, $"二重 Start / 二重 Stop は冪等で例外を投げてはいけない (実際: {ex})");
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task StartAsync_AfterConnectInitializationFailure_DisconnectsPartialSession()
    {
        var transcriber = new TestRealtimeTranscriber();
        var settings = new AppSettings
        {
            OpenAIRealtime = new OpenAIRealtimeSettings { ApiKey = "test-key" }
        };
        await using var pipeline = new TranslationPipelineService(
            new TestAudioCaptureService(),
            transcriber,
            new StubOptionsMonitor(settings),
            new TestSettingsService(),
            new ThrowOnResetVad());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => pipeline.StartAsync(CancellationToken.None));

        Assert.AreEqual(1, transcriber.ConnectCallCount);
        Assert.AreEqual(1, transcriber.DisconnectCallCount);
        Assert.AreEqual(ConnectionState.Disconnected, transcriber.State);
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(30000)]
    public async Task AutoPause_StopsEntirePipelineAndRaisesCompletionEvent()
    {
        var transcriber = new TestRealtimeTranscriber();
        var audio = new TestAudioCaptureService();
        var settings = new AppSettings
        {
            OpenAIRealtime = new OpenAIRealtimeSettings { ApiKey = "test-key" },
            AudioCapture = new AudioCaptureSettings
            {
                EnableVad = true,
                AutoPauseOnSilenceSec = 1,
            }
        };
        await using var pipeline = new TranslationPipelineService(
            audio,
            transcriber,
            new StubOptionsMonitor(settings),
            new TestSettingsService(),
            new TestVoiceActivityDetector());
        var paused = new TaskCompletionSource<AutoPausedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.AutoPaused += (_, e) => paused.TrySetResult(e);

        await pipeline.StartAsync(CancellationToken.None);
        var result = await paused.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.IsTrue(result.SilenceDuration >= TimeSpan.FromSeconds(1));
        Assert.AreEqual(1, transcriber.DisconnectCallCount, "自動PauseはWebSocketまで切断する");
        Assert.AreEqual(ConnectionState.Disconnected, transcriber.State);
        Assert.IsTrue(audio.StopCaptureCallCount >= 1, "自動Pauseはキャプチャを停止する");
    }

    // v1.0.27: OnMaxSegmentLifetimeTimer_AfterDeltaFullyTerminated_NoExtraEmit 削除済み
    // (最大寿命タイマー廃止のため該当シナリオ消滅)


    // ═══════════════════════════════════════════════════════════════
    // 🎭 隊員6: 型パンチ・プロトコル違反 (Type Punching)
    // ═══════════════════════════════════════════════════════════════

    // 次の型パンチ系は削除済み (対応する固有の検出は別テストが担う)。
    //   null の delta / done: 型 (string) で保証され、 client 側でも null は空文字へ正規化される。
    //   空文字列の連打: OnTranscriptDelta_EmptyString_NoEmitNoCrash と同じガード。
    //   孤立サロゲート / ゼロ幅 / 制御文字: 判定が char 単位 (Rune・正規化・Trim を使わない) で通常文字と同じ扱い。

    /// <adversarial category="type" severity="high" />
    [TestMethod]
    [TestCategory("TypePunch")]
    public void OnTranscriptCompleted_PartialMatchThenDiverges_SkipsAsMismatch()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        transcriber.RaiseDelta("ABC。");
        Assert.AreEqual(1, emitted.Count(x => x.IsFinal), "1 回目で 1 件確定");

        emitted.Clear();
        transcriber.RaiseDone("ABX。");
        Assert.AreEqual(0, emitted.Count(x => x.IsFinal), "途中分岐の done は prefix 不一致 skip で emit ゼロのはず");
    }

    /// <adversarial category="type" severity="high" />
    [TestMethod]
    [TestCategory("TypePunch")]
    public void OnTranscriptCompleted_NfcVsNfdSameGlyph_TreatedAsPrefixMismatch()
    {
        var (pipeline, transcriber, emitted) = CreatePipeline();
        var nfc = "が";
        var nfd = "が";
        transcriber.RaiseDelta(nfc + "ぎ。");
        Assert.AreEqual(1, emitted.Count(x => x.IsFinal), "1 回目で 1 件確定");

        emitted.Clear();
        transcriber.RaiseDone(nfd + "ぎ。");
        Assert.AreEqual(0, emitted.Count(x => x.IsFinal), "NFC/NFD は正規化されず prefix 不一致 skip になるはず");
    }

    /// <adversarial category="type" severity="medium" />
    [TestMethod]
    [TestCategory("TypePunch")]
    public void OnTranscriptDelta_FullWidthExclamationIsBoundary_HalfWidthLookalikeAlso()
    {
        var (p1, t1, e1) = CreatePipeline();
        t1.RaiseDelta("やった！");
        Assert.AreEqual(1, e1.Count(x => x.IsFinal), "全角！は句点境界として確定 emit されるはず");
        StringAssert.EndsWith(e1.First(x => x.IsFinal).TranslatedText, "！");

        var (p2, t2, e2) = CreatePipeline();
        t2.RaiseDelta("やった!");
        Assert.AreEqual(1, e2.Count(x => x.IsFinal), "半角!も句点境界として確定 emit されるはず");

        var (p3, t3, e3) = CreatePipeline();
        t3.RaiseDelta("続くよ…");
        Assert.AreEqual(0, e3.Count(x => x.IsFinal), "三点リーダ … は SentenceTerminators 外なので確定 emit されないはず");
    }

    // v1.0.27 棚卸し削除: 最大寿命タイマー / partial 連結方式関連テスト全廃。
    //   - OnTranscriptDelta_MaxSegmentLifetimeOne_MinimumBoundary_FinalizesExactlyOnce
    //   - OnTranscriptDelta_SilenceBetweenDeltas_DoesNotForceFinalizeAndConcatenates
    //   - OnTranscriptDelta_SilenceBetweenDeltas_PartialKeepsSameSegmentId
    //   - OnTranscriptDelta_MaxSegmentLifetimeAfterFinalize_NewSegmentRestartsTimer
    // v1.0.27 設計: server gap 対策は「VAD Silence 中の無音 PCM 継続送信」に置換。
}
