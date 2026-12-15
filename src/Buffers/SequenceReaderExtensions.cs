using System.Buffers;

namespace ExtenderApp.Serialization;

/// <summary>SequenceReader 的复制并推进辅助：与原适配器 TryRead(span) 语义一致。</summary>
internal static class SequenceReaderExtensions
{
    public static bool TryRead(this ref SequenceReader<byte> reader, scoped Span<byte> destination)
    {
        if (!reader.TryCopyTo(destination)) return false;
        reader.Advance(destination.Length);
        return true;
    }
}
