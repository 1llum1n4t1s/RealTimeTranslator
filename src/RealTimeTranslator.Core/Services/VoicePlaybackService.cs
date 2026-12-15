using NAudio.CoreAudioApi;
using NAudio.Wave;
using RealTimeTranslator.Core.Interfaces;
using RealTimeTranslator.Core.Models;

namespace RealTimeTranslator.Core.Services;

/// <summary>訳音声を明示的に選択した通常の再生機器で試聴する。</summary>
public sealed class VoicePlaybackService : IVoicePlaybackService
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private Session? _session;
    private long _sessionId;
    private bool _disposed;

    public long SessionId => Interlocked.Read(ref _sessionId);
    public event Action<long, Exception>? ErrorReceived;

    public IReadOnlyList<VoiceAudioDevice> GetOutputs()
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = new List<VoiceAudioDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                // 1 台の照会失敗 (取り外し中など) で試聴先の一覧全体を失敗させず、その機器だけを外す。
                try
                {
                    if (IsPlaybackDevice(device))
                        devices.Add(new VoiceAudioDevice(device.ID, device.FriendlyName, false));
                }
                catch (Exception exception)
                {
                    LoggerService.LogException("試聴先の機器を確認できなかったため候補から外しました。", exception);
                }
            }
        }
        return devices.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static bool IsPlaybackDevice(MMDevice device) =>
        device.State == DeviceState.Active && device.DataFlow == DataFlow.Render
        && !WaveLinkDeviceIdentity.IsWaveLinkAdapter(device);

    public async Task StartAsync(string deviceId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = Volatile.Read(ref _session);
            if (current is { Active: true } && current.DeviceId == deviceId)
                return;

            await StopCoreAsync().ConfigureAwait(false);
            // WASAPI の停止通知が UI の SynchronizationContext を捕捉しない場所で構築する。
            await Task.Run(() =>
            {
                var session = new Session(Interlocked.Increment(ref _sessionId), deviceId);
                try
                {
                    session.Initialize();
                    session.Player!.PlaybackStopped += (_, args) =>
                        Fault(session, args.Exception ?? new IOException("訳音声の試聴が停止しました。"));
                    Volatile.Write(ref _session, session);
                    ct.ThrowIfCancellationRequested();
                    session.Player.Play();
                    ct.ThrowIfCancellationRequested();
                    if (!session.Active)
                        throw new IOException("訳音声の試聴を開始できませんでした。");
                }
                catch
                {
                    Interlocked.CompareExchange(ref _session, null, session);
                    session.Dispose();
                    throw;
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public void Write(byte[] pcm16, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(pcm16);
        if (sampleRate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (pcm16.Length % sizeof(short) != 0)
            throw new ArgumentException("PCM16 音声はサンプル境界に揃えてください。", nameof(pcm16));

        var session = Volatile.Read(ref _session);
        if (session is null || !session.Active || pcm16.Length == 0)
            return;
        try
        {
            session.Output!.Append(pcm16, sampleRate);
        }
        catch (Exception exception)
        {
            Fault(session, exception);
        }
    }

    public void Clear() => Volatile.Read(ref _session)?.Output?.Clear();

    private void Fault(Session session, Exception exception)
    {
        if (!session.Deactivate())
            return;
        // 再生スレッド上で破棄すると自身を待つため、停止と通知は別タスクで行う。
        _ = Task.Run(async () =>
        {
            var notify = false;
            await _lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(Volatile.Read(ref _session), session))
                {
                    notify = true;
                    await StopCoreAsync().ConfigureAwait(false);
                }
            }
            catch (Exception stopException)
            {
                exception = new AggregateException("試聴の停止処理にも失敗しました。", exception, stopException);
            }
            finally
            {
                _lifecycle.Release();
            }
            // 通知の購読者はこの識別子を確認し、新しい試聴セッションへ適用しない。
            if (!notify || Volatile.Read(ref _disposed) || SessionId != session.Id)
                return;
            try
            {
                ErrorReceived?.Invoke(session.Id, exception);
            }
            catch (Exception handlerException)
            {
                LoggerService.LogException("試聴のエラー通知に失敗しました。", handlerException);
            }
        });
    }

    public async Task StopAsync()
    {
        Volatile.Read(ref _session)?.Deactivate();
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session is null)
            return;
        session.Deactivate();
        await Task.Run(session.Dispose).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Read(ref _session)?.Deactivate();
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            // 通知の購読者からの Stop / Dispose 再入も安全に完了させる。
            _lifecycle.Release();
        }
    }

    private sealed class Session(long id, string deviceId) : IDisposable
    {
        private int _active = 1;
        private MMDevice? _device;
        public long Id { get; } = id;
        public string DeviceId { get; } = deviceId;
        public bool Active => Volatile.Read(ref _active) != 0;
        public WasapiPlayer? Player { get; private set; }
        public VoiceOutputRingBuffer? Output { get; private set; }

        public void Initialize()
        {
            using var enumerator = new MMDeviceEnumerator();
            _device = enumerator.GetDevice(DeviceId);
            if (!IsPlaybackDevice(_device))
                throw new InvalidOperationException("選択した試聴機器が使用できません。ヘッドホンまたはスピーカーを選び直してください。");
            Player = new WasapiPlayerBuilder().WithDevice(_device).WithSharedMode().WithLatency(20).Build();
            Output = new VoiceOutputRingBuffer(
                Player.DeviceMixFormat.SampleRate,
                "試聴音声が2秒の上限を超えたため、試聴を停止しました。",
                "試聴中に音声のサンプリングレートが変更されました。",
                includeOverflowDiagnostics: false);
            Player.Init(Output);
        }

        public bool Deactivate()
        {
            var wasActive = Interlocked.Exchange(ref _active, 0) != 0;
            Output?.Mute();
            return wasActive;
        }

        public void Dispose()
        {
            Deactivate();
            try
            {
                Player?.Dispose();
            }
            finally
            {
                _device?.Dispose();
            }
        }
    }
}
