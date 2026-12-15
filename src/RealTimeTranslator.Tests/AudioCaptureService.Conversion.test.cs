using Microsoft.VisualStudio.TestTools.UnitTesting;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

using RealTimeTranslator.Core.Services;

namespace RealTimeTranslator.Tests;

/// <summary>
/// AudioCaptureService の変換・chunk 化の高速経路 (A-2) の回帰テスト。
/// (a) 16bit PCM 直接変換が旧 NAudio 経路 (RawSourceWaveStream + ToSampleProvider + StereoToMonoSampleProvider) と
///     ビット単位で一致すること。
/// (b) 偽 recorder へ様々な大きさの callback を与え、発火する chunk の内容・順序・サイズ・別配列性が旧挙動
///     (Queue ベース: 4800 サンプルごとに切り出し、1 秒超は先頭から破棄) と一致すること。
/// </summary>
[TestClass]
public sealed class AudioCaptureServiceConversionTests
{
    private const int SamplesPerChunk = 4800; // 48kHz * 100ms

    /// <summary>旧経路 (ConvertToFloat 相当) の参照実装。</summary>
    private static float[] ReferenceConvert(byte[] bytes, WaveFormat format)
    {
        var totalSamples = bytes.Length / (format.BitsPerSample / 8);
        using var stream = new MemoryStream(bytes, 0, bytes.Length, false);
        using var rawStream = new RawSourceWaveStream(stream, format);
        var sourceProvider = rawStream.ToSampleProvider();
        if (format.Channels == 1)
        {
            var mono = new float[totalSamples];
            var read = sourceProvider.Read(mono);
            return mono.AsSpan(0, read).ToArray();
        }
        var stereoToMono = new StereoToMonoSampleProvider(sourceProvider);
        var monoCount = totalSamples / 2;
        var samples = new float[monoCount];
        var readMono = stereoToMono.Read(samples);
        return samples.AsSpan(0, readMono).ToArray();
    }

    private static int[] ToBits(ReadOnlySpan<float> values)
    {
        var bits = new int[values.Length];
        for (var i = 0; i < values.Length; i++)
            bits[i] = BitConverter.SingleToInt32Bits(values[i]);
        return bits;
    }

    private static byte[] ToBytes(short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            bytes[i * 2] = (byte)(samples[i] & 0xFF);
            bytes[i * 2 + 1] = (byte)((samples[i] >> 8) & 0xFF);
        }
        return bytes;
    }

    private static short[] RandomShorts(int count, int seed)
    {
        var random = new Random(seed);
        var values = new short[count];
        for (var i = 0; i < count; i++)
            values[i] = (short)random.Next(short.MinValue, short.MaxValue + 1);
        return values;
    }

    private static float[] FastConvert(byte[] bytes, int channels)
    {
        var destination = new float[Math.Max(1, bytes.Length / (2 * channels))];
        var count = AudioCaptureService.ConvertPcm16ToMonoFloat(bytes, channels, destination);
        return destination.AsSpan(0, count).ToArray();
    }

    // ---- (a) 変換関数のビット一致 ----

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 高速変換_1chの端値と零が旧経路とビット一致する()
    {
        var bytes = ToBytes([short.MinValue, short.MaxValue, 0, 1, -1, 16384, -16384]);
        var format = new WaveFormat(48000, 16, 1);

        CollectionAssert.AreEqual(ToBits(ReferenceConvert(bytes, format)), ToBits(FastConvert(bytes, 1)));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 高速変換_2chの端値の組合せが旧経路とビット一致する()
    {
        short[] edges = [short.MinValue, short.MaxValue, 0, 1, -1];
        var interleaved = new List<short>();
        foreach (var left in edges)
        {
            foreach (var right in edges)
            {
                interleaved.Add(left);
                interleaved.Add(right);
            }
        }
        var bytes = ToBytes([.. interleaved]);
        var format = new WaveFormat(48000, 16, 2);

        CollectionAssert.AreEqual(ToBits(ReferenceConvert(bytes, format)), ToBits(FastConvert(bytes, 2)));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 高速変換_乱数の1chと2chが旧経路とビット一致する()
    {
        var bytes1 = ToBytes(RandomShorts(4800, 20260101));
        var bytes2 = ToBytes(RandomShorts(9600, 20260102));

        CollectionAssert.AreEqual(
            ToBits(ReferenceConvert(bytes1, new WaveFormat(48000, 16, 1))),
            ToBits(FastConvert(bytes1, 1)));
        CollectionAssert.AreEqual(
            ToBits(ReferenceConvert(bytes2, new WaveFormat(48000, 16, 2))),
            ToBits(FastConvert(bytes2, 2)));
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public void 高速変換_フレーム境界に満たない末尾バイトは旧経路と同じく捨てる()
    {
        var mono = ToBytes(RandomShorts(10, 7));
        var stereo = ToBytes(RandomShorts(10, 8));
        // 1ch: 奇数バイト / 2ch: 4 バイト境界に満たない 1・2・3 バイト
        byte[][] monoCases = [[.. mono, 0x12], [0x34]];
        byte[][] stereoCases = [[.. stereo, 0x01], [.. stereo, 0x01, 0x02], [.. stereo, 0x01, 0x02, 0x03], [0x01, 0x02, 0x03]];

        foreach (var bytes in monoCases)
        {
            CollectionAssert.AreEqual(
                ToBits(ReferenceConvert(bytes, new WaveFormat(48000, 16, 1))),
                ToBits(FastConvert(bytes, 1)),
                $"1ch 長さ {bytes.Length}");
        }
        foreach (var bytes in stereoCases)
        {
            CollectionAssert.AreEqual(
                ToBits(ReferenceConvert(bytes, new WaveFormat(48000, 16, 2))),
                ToBits(FastConvert(bytes, 2)),
                $"2ch 長さ {bytes.Length}");
        }
    }

    [TestMethod]
    public void 高速経路の対象判定_16bitPCMの1から2chだけが対象になる()
    {
        Assert.IsTrue(AudioCaptureService.CanUseFastPcm16Path(new WaveFormat(48000, 16, 1)));
        Assert.IsTrue(AudioCaptureService.CanUseFastPcm16Path(new WaveFormat(48000, 16, 2)));
        Assert.IsFalse(AudioCaptureService.CanUseFastPcm16Path(new WaveFormat(48000, 16, 3)));
        Assert.IsFalse(AudioCaptureService.CanUseFastPcm16Path(new WaveFormat(48000, 24, 2)));
        Assert.IsFalse(AudioCaptureService.CanUseFastPcm16Path(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)));
    }

    // ---- (b) chunk 化 ----

    private sealed class FakeRecorder(WaveFormat format) : AudioCaptureService.ICaptureRecorder
    {
        public WaveFormat WaveFormat { get; } = format;
        public CaptureState CaptureState { get; private set; } = CaptureState.Stopped;
#pragma warning disable CS0067
        public event CaptureDataAvailableHandler DataAvailable = delegate { };
        public event EventHandler<StoppedEventArgs> RecordingStopped = delegate { };
#pragma warning restore CS0067
        public void StartRecording() => CaptureState = CaptureState.Capturing;
        public void StopRecording() => CaptureState = CaptureState.Stopped;
        public void Dispose() { }

        public void Raise(byte[] bytes) => DataAvailable(bytes, default, 0, 0);
    }

    private static async Task<(AudioCaptureService Service, FakeRecorder Recorder, List<float[]> Chunks)> StartAsync(WaveFormat format)
    {
        var recorder = new FakeRecorder(format);
        var service = new AudioCaptureService((_, _) => Task.FromResult<AudioCaptureService.ICaptureRecorder>(recorder));
        var chunks = new List<float[]>();
        service.AudioDataAvailable += (_, e) => chunks.Add(e.AudioData);
        Assert.IsTrue(await service.StartCaptureWithRetryAsync(1234, CancellationToken.None));
        return (service, recorder, chunks);
    }

    /// <summary>旧挙動: 全 callback の mono 出力を連結し、4800 サンプルずつ切り出す (端数は未送出で残る)。</summary>
    private static List<float[]> ExpectedChunks(IEnumerable<byte[]> callbacks, WaveFormat format)
    {
        var all = new List<float>();
        foreach (var callback in callbacks)
            all.AddRange(ReferenceConvert(callback, format));
        var expected = new List<float[]>();
        for (var offset = 0; offset + SamplesPerChunk <= all.Count; offset += SamplesPerChunk)
            expected.Add(all.GetRange(offset, SamplesPerChunk).ToArray());
        return expected;
    }

    private static void AssertChunks(List<float[]> expected, List<float[]> actual)
    {
        Assert.AreEqual(expected.Count, actual.Count, "chunk 数");
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.AreEqual(SamplesPerChunk, actual[i].Length, $"chunk {i} のサイズ");
            CollectionAssert.AreEqual(ToBits(expected[i]), ToBits(actual[i]), $"chunk {i} の内容");
        }
        for (var i = 0; i < actual.Count; i++)
        {
            for (var j = i + 1; j < actual.Count; j++)
                Assert.AreNotSame(actual[i], actual[j], $"chunk {i} と {j} は別の配列");
        }
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task chunk化_様々な大きさのcallbackでも内容と順序とサイズが変わらない_2ch()
    {
        var format = new WaveFormat(48000, 16, 2);
        // 1 サンプル相当 (1 フレーム=4 バイト)、960 frame ちょうど (20ms)、複数 chunk を跨ぐ大きさ、端数バイト付き
        int[] frameCounts = [1, 960, 960, 3, 5000, 960, 12000, 1, 4799, 960, 960, 960, 960, 960];
        var callbacks = new List<byte[]>();
        var seed = 100;
        foreach (var frames in frameCounts)
            callbacks.Add(ToBytes(RandomShorts(frames * 2, seed++)));
        // 末尾の端数バイトは変換で捨てられる
        callbacks.Add([.. ToBytes(RandomShorts(960 * 2, seed++)), 0x7F, 0x01, 0x02]);

        var (service, recorder, chunks) = await StartAsync(format);
        try
        {
            foreach (var callback in callbacks)
                recorder.Raise(callback);

            AssertChunks(ExpectedChunks(callbacks, format), chunks);
        }
        finally
        {
            service.Dispose();
        }
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task chunk化_1chでも内容と順序とサイズが変わらない()
    {
        var format = new WaveFormat(48000, 16, 1);
        int[] sampleCounts = [1, 960, 4800, 4799, 1, 9601, 960];
        var callbacks = new List<byte[]>();
        var seed = 300;
        foreach (var count in sampleCounts)
            callbacks.Add(ToBytes(RandomShorts(count, seed++)));

        var (service, recorder, chunks) = await StartAsync(format);
        try
        {
            foreach (var callback in callbacks)
                recorder.Raise(callback);

            AssertChunks(ExpectedChunks(callbacks, format), chunks);
        }
        finally
        {
            service.Dispose();
        }
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task chunk化_1秒を超える1回のcallbackは旧挙動どおり先頭から破棄する()
    {
        var format = new WaveFormat(48000, 16, 2);
        const int frames = 60000; // 60000 サンプル > MaxBufferSize(48000) → 先頭 12000 サンプルを破棄 → 10 chunk
        var callback = ToBytes(RandomShorts(frames * 2, 900));
        var reference = ReferenceConvert(callback, format);
        var expected = new List<float[]>();
        for (var i = 0; i < 10; i++)
            expected.Add(reference.AsSpan(12000 + i * SamplesPerChunk, SamplesPerChunk).ToArray());

        var (service, recorder, chunks) = await StartAsync(format);
        try
        {
            recorder.Raise(callback);

            AssertChunks(expected, chunks);
        }
        finally
        {
            service.Dispose();
        }
    }

    [TestMethod]
    [TestCategory("Adversarial")]
    public async Task chunk化_発火したchunkを書き換えても後続のchunkに影響しない()
    {
        var format = new WaveFormat(48000, 16, 2);
        var callbacks = new List<byte[]>
        {
            ToBytes(RandomShorts(2 * 4800 * 2, 500)),
            ToBytes(RandomShorts(4800 * 2, 501)),
        };
        var expected = ExpectedChunks(callbacks, format);

        var recorder = new FakeRecorder(format);
        var service = new AudioCaptureService((_, _) => Task.FromResult<AudioCaptureService.ICaptureRecorder>(recorder));
        var snapshots = new List<int[]>();
        service.AudioDataAvailable += (_, e) =>
        {
            snapshots.Add(ToBits(e.AudioData));
            // pipeline の入力ゲイン適用のように、受け取った配列をその場で書き換える。
            Array.Fill(e.AudioData, 0f);
        };
        Assert.IsTrue(await service.StartCaptureWithRetryAsync(1234, CancellationToken.None));
        try
        {
            foreach (var callback in callbacks)
                recorder.Raise(callback);

            Assert.AreEqual(expected.Count, snapshots.Count, "chunk 数");
            for (var i = 0; i < expected.Count; i++)
                CollectionAssert.AreEqual(ToBits(expected[i]), snapshots[i], $"chunk {i} の内容");
        }
        finally
        {
            service.Dispose();
        }
    }
}
