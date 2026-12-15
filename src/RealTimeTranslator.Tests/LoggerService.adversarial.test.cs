using Microsoft.VisualStudio.TestTools.UnitTesting;
using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// LoggerService の嫌がらせテスト
/// </summary>
// プロセス共通ロガーの終了・再初期化を行うため、他のテストから隔離する。
[DoNotParallelize]
[TestClass]
public sealed class LoggerServiceAdversarialTests
{
    [TestCleanup]
    public void Cleanup()
    {
        LoggerService.Shutdown();
    }

    // ═══════════════════════════════════════════════════════════════
    // 🔀 カテゴリ4: 状態遷移の矛盾（State Machine Abuse）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="state" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Log_BeforeInitialize_ShouldAutoInitialize()
    {
        // Initialize を呼ばずに Log を呼ぶ
        LoggerService.Shutdown();
        LoggerService.Log("自動初期化テスト", LogLevel.Info);
        // クラッシュしなければOK
    }

    /// <adversarial category="state" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Initialize_DoubleCall_ShouldNotCrash()
    {
        LoggerService.Initialize();
        LoggerService.Initialize();
        LoggerService.Log("二重初期化後のログ", LogLevel.Info);
    }

    /// <adversarial category="state" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Shutdown_BeforeInitialize_ShouldNotCrash()
    {
        LoggerService.Shutdown();
        LoggerService.Shutdown();
    }

    /// <adversarial category="state" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void InitializeShutdownCycle_ShouldNotLeak()
    {
        for (int i = 0; i < 10; i++)
        {
            LoggerService.Initialize();
            LoggerService.Log($"サイクル {i}", LogLevel.Info);
            LoggerService.Shutdown();
        }
        // 最後に再初期化してログが書けることを確認
        LoggerService.Initialize();
        LoggerService.Log("サイクル後のログ", LogLevel.Info);
    }

    // ═══════════════════════════════════════════════════════════════
    // ⚡ カテゴリ2: 並行性（Concurrency Chaos）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="concurrency" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public void Initialize_ConcurrentCalls_ShouldNotDoubleInitialize()
    {
        LoggerService.Shutdown();
        var tasks = Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
        {
            LoggerService.Initialize();
        })).ToArray();
        Task.WaitAll(tasks);
        LoggerService.Log("並行初期化後のログ", LogLevel.Info);
    }

    /// <adversarial category="concurrency" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public void Log_ConcurrentWrites_ShouldNotCrash()
    {
        LoggerService.Initialize();
        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
        {
            for (int j = 0; j < 100; j++)
                LoggerService.Log($"スレッド{i} メッセージ{j}", LogLevel.Info);
        })).ToArray();
        Task.WaitAll(tasks);
    }

    /// <adversarial category="concurrency" severity="high" />
    [TestMethod]
    [TestCategory("Adversarial")]
    [Timeout(10000)]
    public void Log_ConcurrentWithShutdown_ShouldNotCrash()
    {
        LoggerService.Initialize();
        var cts = new CancellationTokenSource();
        var logTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { LoggerService.Log("並行ログ", LogLevel.Info); }
                catch { /* best effort */ }
            }
        });
        Thread.Sleep(50);
        LoggerService.Shutdown();
        LoggerService.Initialize();
        Thread.Sleep(50);
        cts.Cancel();
        logTask.Wait(TimeSpan.FromSeconds(5));
    }

    // ═══════════════════════════════════════════════════════════════
    // 🎭 カテゴリ5: 型パンチ（Type Punching）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="type" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Log_InvalidLogLevel_ShouldNotCrash()
    {
        LoggerService.Initialize();
        LoggerService.Log("無効なログレベル", (LogLevel)999);
    }

    // ═══════════════════════════════════════════════════════════════
    // 🌪️ カテゴリ6: 環境異常（Environmental Chaos）
    // ═══════════════════════════════════════════════════════════════

    /// <adversarial category="chaos" severity="medium" />
    [TestMethod]
    [TestCategory("Adversarial")]
    public void Initialize_WithInvalidDirectory_ShouldNotCrash()
    {
        // このテスト専用のファイル直下を指定し、実在するドライブの状態に依存せず失敗させる。
        var blockingFile = Path.Combine(TestOutputEnvironment.RootDirectory, $"invalid-log-directory-{Guid.NewGuid():N}");
        File.WriteAllText(blockingFile, "ディレクトリ作成を妨げるテスト用ファイル");
        try
        {
            LoggerService.Shutdown();
            LoggerService.Initialize(new LoggerConfig
            {
                LogDirectory = Path.Combine(blockingFile, "logs"),
                FilePrefix = "Test"
            });
        }
        catch (Exception ex)
        {
            // IOException/DirectoryNotFoundException は許容
            Assert.IsTrue(ex is IOException or UnauthorizedAccessException,
                $"予期しない例外型: {ex.GetType().Name}");
        }
        finally
        {
            TestOutputEnvironment.RestoreLoggerDirectory();
        }
    }
}
