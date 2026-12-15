using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Formatters;

/// <summary>旧协议数值标记。保留旧版小整数按原始位模式扩展的规则。</summary>
internal sealed class UnManagedFornatter<T> : BinaryFormatter<T> where T : unmanaged
{
    public override int DefaultLength => Unsafe.SizeOf<T>() + 1;

    private static int Width(byte mark) => mark switch
    {
        BinaryOptions.Int8 or BinaryOptions.UInt8 => 1,
        BinaryOptions.Int16 or BinaryOptions.UInt16 => 2,
        BinaryOptions.Int32 or BinaryOptions.UInt32 or BinaryOptions.Float32 => 4,
        BinaryOptions.Int64 or BinaryOptions.UInt64 or BinaryOptions.Float64 => 8,
        _ => throw new InvalidDataException($"无效的旧协议数字标记 {mark}。")
    };

    private static byte Encode(T value, out ulong bits)
    {
        bits = Unsafe.SizeOf<T>() switch
        {
            1 => Unsafe.As<T, byte>(ref value),
            2 => Unsafe.As<T, ushort>(ref value),
            4 => Unsafe.As<T, uint>(ref value),
            8 => Unsafe.As<T, ulong>(ref value),
            _ => throw new NotSupportedException()
        };
        if (typeof(T) == typeof(float)) return BinaryOptions.Float32;
        if (typeof(T) == typeof(double)) return BinaryOptions.Float64;
        return unchecked((long)bits) switch
        {
            > uint.MaxValue => BinaryOptions.UInt64,
            > ushort.MaxValue => BinaryOptions.UInt32,
            > byte.MaxValue => BinaryOptions.UInt16,
            > 0 => BinaryOptions.UInt8,
            > sbyte.MinValue => BinaryOptions.Int8,
            > short.MinValue => BinaryOptions.Int16,
            > int.MinValue => BinaryOptions.Int32,
            _ => BinaryOptions.Int64
        };
    }

    public override long GetLength(T value) => Width(Encode(value, out _)) + 1;

    public override void Serialize(IBufferWriter<byte> writer, T value)
    {
        var span = new SpanWriter<byte>(writer.GetSpan(DefaultLength));
        Serialize(ref span, value);
        writer.Advance(span.Consumed);
    }

    public override void Serialize(ref SpanWriter<byte> writer, T value)
    {
        byte mark = Encode(value, out ulong bits);
        int size = Width(mark);
        Span<byte> raw = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(raw, bits);
        writer.Write(mark);
        raw[(8 - size)..].CopyTo(writer.UnwrittenSpan);
        writer.Advance(size);
    }

    public override T Deserialize(ref SequenceReader<byte> reader)
    {
        if (!reader.TryPeek(out byte mark)) throw new EndOfStreamException();
        Span<byte> raw = stackalloc byte[Width(mark) + 1];
        if (!reader.TryCopyTo(raw)) throw new EndOfStreamException();
        var span = new SpanReader<byte>(raw);
        T result = Deserialize(ref span);
        reader.Advance(span.Consumed);
        return result;
    }

    public override T Deserialize(ref SpanReader<byte> reader)
    {
        if (!reader.TryRead(out byte mark)) throw new EndOfStreamException();
        int size = Width(mark);
        if (reader.Remaining < size) throw new EndOfStreamException();
        if (size > Unsafe.SizeOf<T>()) throw new InvalidDataException("旧协议数值超出目标宽度。");
        var raw = reader.UnreadSpan[..size];
        reader.Advance(size);
        if (mark is BinaryOptions.Float32 or BinaryOptions.Float64)
        {
            if (typeof(T) == typeof(float))
            {
                float f = BinaryPrimitives.ReadSingleBigEndian(raw);
                return Unsafe.As<float, T>(ref f);
            }
            if (typeof(T) != typeof(double)) throw new InvalidDataException("数值类型不匹配。");
            double d = size == 4 ? BinaryPrimitives.ReadSingleBigEndian(raw) : BinaryPrimitives.ReadDoubleBigEndian(raw);
            return Unsafe.As<double, T>(ref d);
        }
        long bits = mark switch
        {
            BinaryOptions.Int8 => (sbyte)raw[0],
            BinaryOptions.UInt8 => raw[0],
            BinaryOptions.Int16 => BinaryPrimitives.ReadInt16BigEndian(raw),
            BinaryOptions.UInt16 => BinaryPrimitives.ReadUInt16BigEndian(raw),
            BinaryOptions.Int32 => BinaryPrimitives.ReadInt32BigEndian(raw),
            BinaryOptions.UInt32 => BinaryPrimitives.ReadUInt32BigEndian(raw),
            _ => BinaryPrimitives.ReadInt64BigEndian(raw)
        };
        if (typeof(T) == typeof(float) || typeof(T) == typeof(double))
            throw new InvalidDataException("数值类型不匹配。");
        ref byte first = ref Unsafe.As<long, byte>(ref bits);
        return Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref first, BitConverter.IsLittleEndian ? 0 : 8 - Unsafe.SizeOf<T>()));
    }
}
