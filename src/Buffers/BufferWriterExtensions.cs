using System.Buffers;

namespace ExtenderApp.Serialization;

/// <summary>IBufferWriter 的单字节写入便捷方法；块写入使用 System.Buffers.BufferExtensions。</summary>
internal static class BufferWriterExtensions
{
    public static void Write(this IBufferWriter<byte> writer, byte value)
    {
        var span = writer.GetSpan(1);
        span[0] = value;
        writer.Advance(1);
    }
}
