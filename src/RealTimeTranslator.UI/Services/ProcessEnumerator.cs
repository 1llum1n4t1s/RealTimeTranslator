using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NAudio.CoreAudioApi;
using RealTimeTranslator.Core.Services;
using RealTimeTranslator.UI.ViewModels;

namespace RealTimeTranslator.UI.Services;

/// <summary>
/// OS から読み取ったプロセス 1 件分のスナップショット (純粋な絞り込み・並べ替えの入力)。
/// </summary>
internal sealed record ProcessSnapshot(int Id, string Name, string ProductName, string Title, bool HasMainWindow);

/// <summary>復元で選ぶプロセスを決めた理由 (ログ用)。</summary>
internal enum ProcessRestoreReason
{
    /// <summary>変更なし (復元対象なし、または現在の選択を維持)。</summary>
    None,
    /// <summary>保存した PID に一致した。</summary>
    ById,
    /// <summary>保存したプロセス名に一致した。</summary>
    ByName,
    /// <summary>先頭を既定選択した。</summary>
    First,
}

/// <summary>
/// プロセス一覧の列挙。 OS からの読み取り (Process / MMDevice) と、
/// スナップショットからの絞り込み・並べ替え・復元先の決定 (純粋関数) を分ける。
/// </summary>
internal static class ProcessEnumerator
{
    /// <summary>
    /// 一覧に載せるプロセスか判定する (純粋関数)。
    /// オーディオセッションを持つ PID があればそれだけ (タイトル空でもよい)。
    /// 無ければメインウィンドウを持ちタイトルが空でないプロセス。 自分自身は常に除外。
    /// </summary>
    internal static bool IsCandidate(ProcessSnapshot snapshot, IReadOnlySet<int> activePids, int currentProcessId)
    {
        if (snapshot.Id == currentProcessId)
        {
            return false;
        }

        if (activePids.Count > 0)
        {
            return activePids.Contains(snapshot.Id);
        }

        return snapshot.HasMainWindow && !string.IsNullOrWhiteSpace(snapshot.Title);
    }

    /// <summary>
    /// スナップショットを絞り込み、名前 → ID の順に並べた ProcessInfo 一覧にする (純粋関数)。
    /// </summary>
    internal static List<ProcessInfo> Build(IEnumerable<ProcessSnapshot> snapshots, IReadOnlySet<int> activePids, int currentProcessId)
    {
        return snapshots
            .Where(s => IsCandidate(s, activePids, currentProcessId))
            .OrderBy(s => s.Name)
            .ThenBy(s => s.Id)
            .Select(s => new ProcessInfo
            {
                Id = s.Id,
                Name = s.Name,
                ProductName = s.ProductName,
                Title = s.Title,
            })
            .ToList();
    }

    /// <summary>
    /// 前回選択の復元先を決める (純粋関数)。 戻り値が <paramref name="current"/> と同じ参照なら選び直し不要。
    /// PID が一致したら、すでに選択中と同じ参照でもそれを返して確定する
    /// (名前一致へ落ちると、同名で PID が小さい別プロセスへ選び直してしまうため)。
    /// </summary>
    internal static ProcessInfo? ResolveRestoreTarget(
        IReadOnlyList<ProcessInfo> processes,
        ProcessInfo? current,
        string? savedName,
        int savedId,
        out ProcessRestoreReason reason)
    {
        reason = ProcessRestoreReason.None;
        if (processes.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(savedName))
        {
            // PID が保存されていれば、同名が複数ある場合でも正しいプロセス (音声を出している方) を復元する。
            if (savedId > 0)
            {
                var matchById = processes.FirstOrDefault(p => p.Id == savedId);
                if (matchById != null)
                {
                    reason = ProcessRestoreReason.ById;
                    return matchById;
                }
            }

            var matchByName = processes.FirstOrDefault(p =>
                p.Name.Equals(savedName, StringComparison.OrdinalIgnoreCase));
            if (matchByName != null)
            {
                reason = ProcessRestoreReason.ByName;
                return matchByName;
            }
        }

        if (current != null)
        {
            return current;
        }

        reason = ProcessRestoreReason.First;
        return processes[0];
    }

    /// <summary>
    /// OS から現在のプロセス一覧を読み取り、絞り込み・並べ替え済みの一覧を返す。
    /// 実機 (Process / MMDevice) 依存。 UI スレッドを塞ぐ数百 ms の処理。
    /// </summary>
    internal static List<ProcessInfo> Enumerate(int currentProcessId)
    {
        var activePids = GetActiveAudioProcessIds();
        LoggerService.LogInfo($"RefreshProcesses: オーディオセッションを持つプロセスID = {activePids.Count}個");
        if (activePids.Count == 0)
        {
            LoggerService.LogInfo("RefreshProcesses: オーディオセッションを持つプロセスがないため、フォールバック処理を実行（メインウィンドウを持つプロセスを表示）");
        }

        var snapshots = ReadSnapshots(activePids, currentProcessId);
        var list = Build(snapshots, activePids, currentProcessId);
        LoggerService.LogInfo($"RefreshProcesses: {(activePids.Count > 0 ? "オーディオセッションを持つ" : "フォールバックで")}プロセス {list.Count} 個を特定（自分自身を除外）");
        return list;
    }

    // 列挙中に終了したプロセスは各プロパティの読み取りで例外になるため、
    // プロセスごとに try の中で読み取り、そのプロセスだけ飛ばす (一覧全体の更新を止めない)。
    // Process の Dispose 前に全値を読み切り、スナップショットへ確定する。
    private static List<ProcessSnapshot> ReadSnapshots(IReadOnlySet<int> activePids, int currentProcessId)
    {
        var activeMode = activePids.Count > 0;
        var result = new List<ProcessSnapshot>();
        var rawProcesses = Process.GetProcesses();
        try
        {
            foreach (var p in rawProcesses)
            {
                try
                {
                    var id = p.Id;
                    // セッション保有 PID がある間は、それ以外のプロセスのウィンドウ情報などは読まない。
                    if (id == currentProcessId || (activeMode && !activePids.Contains(id)))
                    {
                        continue;
                    }

                    var snapshot = new ProcessSnapshot(
                        id,
                        p.ProcessName,
                        string.Empty,
                        p.MainWindowTitle ?? string.Empty,
                        activeMode || p.MainWindowHandle != IntPtr.Zero);

                    // 製品名は MainModule 経由で高コストなので、一覧に載る候補だけ読む。
                    if (IsCandidate(snapshot, activePids, currentProcessId))
                    {
                        snapshot = snapshot with { ProductName = TryGetProductName(p) };
                        LoggerService.LogDebug($"RefreshProcesses: プロセス追加 - {snapshot.Name} / Product='{snapshot.ProductName}' (PID: {snapshot.Id}, Title: '{snapshot.Title}')");
                    }

                    result.Add(snapshot);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    // セッション保有プロセスの読み取り失敗は重要 (一覧から欠ける)。 フォールバックは多数のため Debug。
                    if (activeMode)
                    {
                        LoggerService.LogError($"RefreshProcesses: プロセス情報取得エラー: {ex.GetType().Name}: {ex.Message}");
                    }
                    else
                    {
                        LoggerService.LogDebug($"RefreshProcesses: フォールバックでプロセスを読めず除外 ({ex.GetType().Name}): {ex.Message}");
                    }
                }
            }
        }
        finally
        {
            foreach (var p in rawProcesses)
            {
                p.Dispose();
            }
        }

        return result;
    }

    /// <summary>
    /// プロセスの MainModule から ProductName / FileDescription を best-effort で取得する。
    /// SYSTEM 権限プロセス・別 bitness プロセスでは MainModule 自体が読めず Win32Exception になるので静かに空文字を返す。
    /// </summary>
    private static string TryGetProductName(Process p)
    {
        try
        {
            // MainModule アクセスで Win32Exception (権限不足 / x86⇄x64 mismatch) が出やすい。
            var module = p.MainModule;
            if (module == null) return string.Empty;
            var fileName = module.FileName;
            if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;
            var info = FileVersionInfo.GetVersionInfo(fileName);
            // ProductName を優先、 取れなければ FileDescription、 どちらも無ければ空文字 (Name にフォールバック)。
            if (!string.IsNullOrWhiteSpace(info.ProductName)) return info.ProductName.Trim();
            if (!string.IsNullOrWhiteSpace(info.FileDescription)) return info.FileDescription.Trim();
            return string.Empty;
        }
        catch
        {
            // SYSTEM / Protected / 別 bitness → 静かに諦める。 表示は ProcessName にフォールバック。
            return string.Empty;
        }
    }

    /// <summary>
    /// 現在オーディオセッションを持つプロセスの ID を取得する (Expired は除外)。
    /// </summary>
    private static HashSet<int> GetActiveAudioProcessIds()
    {
        var processIds = new HashSet<int>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            LoggerService.LogDebug($"アクティブなオーディオデバイス数: {devices.Count}");

            var deviceIndex = 0;
            foreach (var device in devices)
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    LoggerService.LogDebug($"デバイス[{deviceIndex}]: {device.FriendlyName} オーディオセッション総数: {sessions.Count}");

                    for (var i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            var session = sessions[i];
                            var state = (int)session.State;
                            // 2 = Expired（終了済みセッションは対象外）
                            if (state == 2)
                            {
                                continue;
                            }

                            uint processId;
                            try
                            {
                                processId = session.GetProcessID;
                            }
                            catch (InvalidOperationException ex)
                            {
                                LoggerService.LogWarning($"デバイス[{deviceIndex}] セッション[{i}]: ProcessIDの取得失敗（IAudioSessionControl2未サポート）: {ex.Message}");
                                continue;
                            }
                            catch (System.Runtime.InteropServices.COMException ex)
                            {
                                LoggerService.LogWarning($"デバイス[{deviceIndex}] セッション[{i}]: ProcessIDの取得失敗（COMエラー）: HResult=0x{ex.HResult:X}, Message={ex.Message}");
                                continue;
                            }
                            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                            {
                                LoggerService.LogWarning($"デバイス[{deviceIndex}] セッション[{i}]: ProcessIDの取得失敗: {ex.GetType().Name}: {ex.Message}");
                                continue;
                            }

                            if (processId == 0)
                            {
                                LoggerService.LogWarning($"デバイス[{deviceIndex}] セッション[{i}]: ProcessIDが取得できませんでした（State={state}）");
                                continue;
                            }

                            var added = processIds.Add((int)processId);
                            LoggerService.LogDebug($"デバイス[{deviceIndex}] セッション[{i}]: ProcessID={processId} (State={state}){(added ? " を検出" : " は既に検出済み")}");
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                        {
                            LoggerService.LogError($"デバイス[{deviceIndex}] セッション[{i}]の情報取得に失敗: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    LoggerService.LogError($"デバイス[{deviceIndex}]の処理に失敗: {ex.GetType().Name}: {ex.Message}");
                }

                deviceIndex++;
            }

            LoggerService.LogInfo($"オーディオセッションを持つプロセスを{processIds.Count}個検出: [{string.Join(", ", processIds)}]");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            LoggerService.LogError($"オーディオセッション列挙に失敗: {ex.GetType().Name}: {ex.Message}\nStackTrace: {ex.StackTrace}");
        }

        return processIds;
    }
}
