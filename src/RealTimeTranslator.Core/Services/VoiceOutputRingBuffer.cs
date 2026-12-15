using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace RealTimeTranslator.Core.Services;

/// <summary>
/// 送話のゲーム PTT ゲートを、バッファのロック内から呼ぶ3つの操作へ分けたもの。
/// 失敗通知は Task.Run で外へ出される前提で、呼び出し側のロック（routing など）を取らない。
/// </summary>
internal sealed class VoiceOutputGate(Func<int, bool> tryRead, Action clear, Action clearPendingOutput)
{
    public bool TryRead(int samplesThroughLastSound) => tryRead(samplesThroughLastSound);
    public void Clear() => clear();
    public void ClearPendingOutput() => clearPendingOutput();

    public static VoiceOutputGate FromGamePtt(GamePushToTalkOutputGate gate)
        => new(gate.TryRead, gate.Clear, gate.ClearPendingOutput);
}

/// <summary>
/// 送話と試聴が各自のインスタンスで使う、最大2秒の出力リング。
/// 無音継続読み出しと書き込み・clear の順序を単一ロックで保証する。
/// </summary>
internal sealed class VoiceOutputRingBuffer(
    int sampleRate,
    string overflowMessage,
    string sampleRateChangedMessage,
    bool includeOverflowDiagnostics) : IWaveProvider
{
    private readonly Lock _sync = new();
    private readonly float[] _buffer = new float[sampleRate * 2];
    private int _start;
    private int _count;
    private int _nonSilentSamples;
    private bool _muted;
    private int _inputSampleRate;
    private StreamingResampler? _resampler;
    private long _readCalls;
    private long _readSamples;
    private long _lastReadTimestamp;
    private VoiceOutputGate? _gate;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);

    /// <summary>送話だけが接続する。null で切り離す。</summary>
    public void SetGate(VoiceOutputGate? gate)
    {
        lock (_sync) _gate = gate;
    }

    public void Append(byte[] pcm16, int inputSampleRate)
    {
        lock (_sync)
        {
            if (_muted) return;
            // 単一チャンクの上限は変換前に守る。待機分との合計は、無音とフィルタ末尾を判定してから確認する。
            if ((long)pcm16.Length * sampleRate / (sizeof(short) * inputSampleRate) > _buffer.Length)
                throw CreateOverflowException(pcm16, inputSampleRate);
            if (_inputSampleRate != inputSampleRate)
            {
                if (_count != 0)
                    throw new IOException(sampleRateChangedMessage);
                _inputSampleRate = inputSampleRate;
                _resampler = inputSampleRate == sampleRate ? null : new StreamingResampler(inputSampleRate, sampleRate);
            }
            var samples = AudioFormatConverter.Pcm16ToFloat32(pcm16);
            if (_resampler is not null) samples = _resampler.Resample(samples);
            // 末尾を押し出すため無音もリサンプルする。実音が残らない無音だけなら Read のゼロ補完へ任せる。
            // 既存キューは消さず、実音に続く間隔とフィルタの残留音は通常どおり保持する。
            if (_nonSilentSamples == 0 && samples.AsSpan().IndexOfAnyExcept(0f) < 0)
                return;
            if (samples.Length > _buffer.Length - _count)
                throw CreateOverflowException(pcm16, inputSampleRate);
            foreach (var sample in samples)
            {
                _buffer[(_start + _count++) % _buffer.Length] = sample;
                if (sample != 0f) _nonSilentSamples++;
            }
        }
    }

    // 診断値を付ける構成では、PCM 本文は保存せず、過負荷時だけ無音・受信量・再生の進捗を記録する。
    private IOException CreateOverflowException(byte[] pcm16, int inputSampleRate)
    {
        var exception = new IOException(overflowMessage);
        if (!includeOverflowDiagnostics) return exception;
        int peak = 0;
        for (var i = 0; i < pcm16.Length; i += sizeof(short))
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm16.AsSpan(i, sizeof(short)))));
        exception.Data["OutputQueuedMilliseconds"] = _count * 1000d / sampleRate;
        exception.Data["OutputQueuedNonSilentSamples"] = _nonSilentSamples;
        float queuedPeak = 0;
        for (var i = 0; i < _count; i++)
            queuedPeak = Math.Max(queuedPeak, Math.Abs(_buffer[(_start + i) % _buffer.Length]));
        exception.Data["OutputQueuedPeak"] = queuedPeak;
        exception.Data["OutputIncomingMilliseconds"] = pcm16.Length * 1000d / (sizeof(short) * inputSampleRate);
        exception.Data["OutputInputPeak"] = peak / 32768d;
        exception.Data["OutputInputSilent"] = peak == 0;
        exception.Data["OutputReadCalls"] = _readCalls;
        exception.Data["OutputReadSamples"] = _readSamples;
        exception.Data["OutputLastReadAgeMilliseconds"] = _lastReadTimestamp == 0
            ? -1d : Stopwatch.GetElapsedTime(_lastReadTimestamp).TotalMilliseconds;
        exception.Data["OutputSampleRate"] = sampleRate;
        exception.Data["OutputInputSampleRate"] = inputSampleRate;
        return exception;
    }

    public int Read(Span<byte> buffer)
    {
        lock (_sync)
        {
            buffer.Clear();
            var samples = MemoryMarshal.Cast<byte, float>(buffer);
            var available = Math.Min(samples.Length, _count);
            if (_gate is not null)
            {
                int lastSound = available - 1;
                while (lastSound >= 0 && _buffer[(_start + lastSound) % _buffer.Length] == 0f) lastSound--;
                if (lastSound >= 0 && !_gate.TryRead(lastSound + 1))
                {
                    _readCalls++;
                    _lastReadTimestamp = Stopwatch.GetTimestamp();
                    return buffer.Length;
                }
            }
            for (var i = 0; i < available; i++)
            {
                samples[i] = _buffer[(_start + i) % _buffer.Length];
                if (samples[i] != 0f) _nonSilentSamples--;
            }
            _start = (_start + available) % _buffer.Length;
            _count -= available;
            _readCalls++;
            _readSamples += available;
            _lastReadTimestamp = Stopwatch.GetTimestamp();
            return buffer.Length;
        }
    }

    public void Clear() => ClearCore(preservePlayedTail: false);

    public void ClearPendingOutput() => ClearCore(preservePlayedTail: true);

    private void ClearCore(bool preservePlayedTail)
    {
        lock (_sync)
        {
            _start = 0;
            _count = 0;
            _nonSilentSamples = 0;
            _inputSampleRate = 0;
            _resampler = null;
            if (preservePlayedTail) _gate?.ClearPendingOutput();
            else _gate?.Clear();
        }
    }

    public void Mute()
    {
        lock (_sync)
        {
            _muted = true;
            _start = 0;
            _count = 0;
            _nonSilentSamples = 0;
            _resampler = null;
            _gate?.Clear();
        }
    }
}
