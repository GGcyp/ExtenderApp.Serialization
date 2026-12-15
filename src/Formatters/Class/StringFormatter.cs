using System.Buffers;
using System.Buffers.Binary;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Formatters;

/// <summary>旧协议将空串和 null 合并为 Nil。其余字符串使用带长度前缀的 UTF-8。</summary>
internal sealed class StringFormatter : ResolverFormatter<string>
{
    public StringFormatter(BinaryFormatterResolver resolver) : base(resolver) { }

    private static int Header(int chars, int bytes) =>
        chars < byte.MaxValue && bytes <= byte.MaxValue ? 2 :
        chars < ushort.MaxValue && bytes <= ushort.MaxValue ? 3 : 5;

    public override long GetLength(string value)
    {
        if (string.IsNullOrEmpty(value)) return NilLength;
        int bytes = BinaryWriter.Utf8.GetByteCount(value);
        return (long)bytes + Header(value.Length, bytes);
    }

    public override void Serialize(IBufferWriter<byte> writer, string value)
    {
        var span = new SpanWriter<byte>(writer.GetSpan(checked((int)GetLength(value))));
        Serialize(ref span, value);
        writer.Advance(span.Consumed);
    }

    public override void Serialize(ref SpanWriter<byte> writer, string value)
    {
        if (string.IsNullOrEmpty(value)) { WriteNil(ref writer); return; }
        int bytes = BinaryWriter.Utf8.GetByteCount(value);
        int header = Header(value.Length, bytes);
        var span = writer.UnwrittenSpan[..checked(header + bytes)];
        switch (header)
        {
            case 2: span[0] = BinaryOptions.Str8; span[1] = (byte)bytes; break;
            case 3: span[0] = BinaryOptions.Str16; BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)bytes); break;
            default: span[0] = BinaryOptions.Str32; BinaryPrimitives.WriteInt32BigEndian(span[1..], bytes); break;
        }
        BinaryWriter.Utf8.GetBytes(value, span[header..]);
        writer.Advance(span.Length);
    }

    private static int Size(byte mark) => mark switch
    {
        BinaryOptions.Str8 => 1,
        BinaryOptions.Str16 => 2,
        BinaryOptions.Str32 => 4,
        _ => throw new InvalidDataException("无效的旧协议字符串标记。")
    };

    private static int Length(ReadOnlySpan<byte> bytes, long remaining)
    {
        int length = bytes.Length switch
        {
            1 => bytes[0],
            2 => BinaryPrimitives.ReadUInt16BigEndian(bytes),
            _ => BinaryPrimitives.ReadInt32BigEndian(bytes)
        };
        if (length < 0 || length > remaining) throw new InvalidDataException("旧协议字符串长度无效。");
        return length;
    }

    public override string Deserialize(ref SpanReader<byte> reader)
    {
        if (!reader.TryRead(out byte mark)) throw new EndOfStreamException();
        if (mark == BinaryOptions.Nil) return string.Empty;
        int size = Size(mark);
        if (reader.Remaining < size) throw new EndOfStreamException();
        int length = Length(reader.UnreadSpan[..size], reader.Remaining - size);
        string result = BinaryWriter.Utf8.GetString(reader.UnreadSpan.Slice(size, length));
        reader.Advance(size + length);
        return result;
    }

    public override string Deserialize(ref SequenceReader<byte> reader)
    {
        if (!reader.TryRead(out byte mark)) throw new EndOfStreamException();
        if (mark == BinaryOptions.Nil) return string.Empty;
        Span<byte> header = stackalloc byte[Size(mark)];
        if (!reader.TryRead(header)) throw new EndOfStreamException();
        int length = Length(header, reader.Remaining);
        var bytes = new byte[length];
        if (!reader.TryRead(bytes)) throw new EndOfStreamException();
        return BinaryWriter.Utf8.GetString(bytes);
    }
}
