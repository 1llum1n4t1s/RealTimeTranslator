using System.Buffers;
using System.Threading.Channels;

namespace RealTimeTranslator.Core.Services;

/// <summary>
/// 送信 Channel に溜まった PCM チャンクを 1 つの batch へ連結する状態を持たない補助。
/// Channel の所有と drop の計数は呼び出し側が持つ。
/// </summary>
internal static class SendBatchDrainer
{
    /// <summary>
    /// <paramref name="batch"/> を空にしてから <paramref name="firstChunk"/> を書き、
    /// <paramref name="reader"/> から非ブロッキングで取れる追加チャンクを続けて連結する。
    /// キューが空なら <paramref name="firstChunk"/> だけの batch になる。
    /// </summary>
    internal static void Drain(ArrayBufferWriter<byte> batch, byte[] firstChunk, ChannelReader<byte[]> reader)
    {
        batch.ResetWrittenCount();
        Append(batch, firstChunk);
        while (reader.TryRead(out var extraChunk))
        {
            Append(batch, extraChunk);
        }
    }

    private static void Append(ArrayBufferWriter<byte> batch, byte[] chunk)
    {
        var span = batch.GetSpan(chunk.Length);
        chunk.CopyTo(span);
        batch.Advance(chunk.Length);
    }
}
