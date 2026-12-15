using System.Buffers.Binary;

namespace ExtenderApp.Serialization;

internal enum Token : byte
{
    Nil, False, True, Signed, Unsigned, Single, Double, String, Bytes,
    Array, Map, Tagged, Compact, Versioned
}

internal static class Frame
{
    internal const int Size = 10;
    internal const byte Protocol = 2;

    internal static void Write(Span<byte> header, int length)
    {
        "EAS!"u8.CopyTo(header);
        header[4] = Protocol;
        header[5] = 0;
        BinaryPrimitives.WriteInt32BigEndian(header[6..], length);
    }

    internal static int Read(ReadOnlySpan<byte> header, int limit)
    {
        if (header.Length < Size) throw new EndOfStreamException("帧头不完整。");
        if (!header[..4].SequenceEqual("EAS!"u8)) throw new InvalidDataException("不是 EAS 数据帧。");
        if (header[4] != Protocol || header[5] != 0)
            throw new UnsupportedVersionException($"不支持协议 {header[4]} 或标志 {header[5]}。");
        int length = BinaryPrimitives.ReadInt32BigEndian(header[6..]);
        if (length <= 0 || length > limit) throw new InvalidDataException("帧长度超出范围。");
        return length;
    }
}
