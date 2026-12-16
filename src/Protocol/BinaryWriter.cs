using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>V2 值写入器。连续空间、分段输出和计数共用相同编码。</summary>
public ref struct BinaryWriter
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly SerializationContext _context;
    private readonly Span<byte> _span;
    private readonly PooledWriter? _output;
    private readonly bool _countOnly;
    private int _depth;
    public int Written { get; private set; }
    public int Version { get; internal set; }

    internal BinaryWriter(SerializationContext context, Span<byte> span)
    {
        _context = context;
        _span = span;
    }

    internal BinaryWriter(SerializationContext context, PooledWriter? output)
    {
        _context = context;
        _output = output;
        _countOnly = output is null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> Reserve(int size)
    {
        if (size > _context.Options.MaxPayloadBytes - Written)
            throw new InvalidDataException("超过最大帧长度。");
        if (_countOnly) return default;
        if (_output is not null) return _output.GetSpan(size)[..size];
        if (size > _span.Length - Written) throw new DestinationTooSmallException();
        return _span.Slice(Written, size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Commit(int size)
    {
        _output?.Advance(size);
        Written += size;
    }

    private void Raw(scoped ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty) return;
        var bytes = Reserve(value.Length);
        if (!_countOnly) value.CopyTo(bytes);
        Commit(value.Length);
    }

    private void Mark(Token token) => WriteByte((byte)token);

    private void WriteByte(byte value)
    {
        var span = Reserve(1);
        if (!_countOnly) span[0] = value;
        Commit(1);
    }

    internal static int VarSize(ulong value) => 1 + BitOperations.Log2(value) / 7;

    private static void PutVarUInt(Span<byte> bytes, ulong value)
    {
        int n = 0;
        while (value >= 128)
        {
            bytes[n++] = (byte)(value | 128);
            value >>= 7;
        }
        bytes[n] = (byte)value;
    }

    // 标记和变长值一次预留。计数模式仍执行相同的长度和上限检查。
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TaggedUInt(Token tag, ulong value)
    {
        int size = 1 + VarSize(value);
        var bytes = Reserve(size);
        if (!_countOnly)
        {
            bytes[0] = (byte)tag;
            if (value < 128) bytes[1] = (byte)value;
            else PutVarUInt(bytes[1..], value);
        }
        Commit(size);
    }

    public void WriteNil() => Mark(Token.Nil);
    public void WriteBoolean(bool value) => Mark(value ? Token.True : Token.False);
    private static uint ZigZag(int value) => unchecked((uint)((value << 1) ^ (value >> 31)));
    public void WriteInt32(int value) => TaggedUInt(Token.Signed, ZigZag(value));
    public void WriteUInt32(uint value) => WriteUInt64(value);

    public void WriteInt64(long value)
        => TaggedUInt(Token.Signed, unchecked((ulong)((value << 1) ^ (value >> 63))));

    public void WriteUInt64(ulong value)
        => TaggedUInt(Token.Unsigned, value);

    internal void WriteInt32Items(ReadOnlySpan<int> values)
    {
        // 先计算真实长度，避免按最坏情况分配，且精确大小的 Span 也能写入。
        int length = 0;
        foreach (int item in values) length = checked(length + 1 + VarSize(ZigZag(item)));
        var bytes = Reserve(length);
        if (!_countOnly)
        {
            int offset = 0;
            foreach (int item in values)
            {
                uint n = ZigZag(item);
                bytes[offset++] = (byte)Token.Signed;
                if (n < 128) bytes[offset++] = (byte)n;
                else if (n < 16384)
                {
                    bytes[offset++] = (byte)(n | 128);
                    bytes[offset++] = (byte)(n >> 7);
                }
                else
                {
                    PutVarUInt(bytes[offset..], n);
                    offset += VarSize(n);
                }
            }
            if (offset != length) throw new InvalidOperationException("编码期间整数集合发生变化。");
        }
        Commit(length);
    }

    public void WriteSingle(float value)
    {
        var bytes = Reserve(5);
        if (!_countOnly)
        {
            bytes[0] = (byte)Token.Single;
            BinaryPrimitives.WriteSingleBigEndian(bytes[1..], value);
        }
        Commit(5);
    }

    public void WriteDouble(double value)
    {
        var bytes = Reserve(9);
        if (!_countOnly)
        {
            bytes[0] = (byte)Token.Double;
            BinaryPrimitives.WriteDoubleBigEndian(bytes[1..], value);
        }
        Commit(9);
    }

    public void WriteString(string? value)
    {
        if (value is null) { WriteNil(); return; }
        int length = Utf8.GetByteCount(value);
        TaggedUInt(Token.String, (uint)length);
        if (length == 0) return;
        var span = Reserve(length);
        if (!_countOnly) Utf8.GetBytes(value, span);
        Commit(length);
    }

    public void WriteBytes(scoped ReadOnlySpan<byte> value)
    {
        TaggedUInt(Token.Bytes, (uint)value.Length);
        Raw(value);
    }

    public void WriteArrayHeader(int count) => Header(Token.Array, count);
    public void WriteMapHeader(int count) => Header(Token.Map, count);
    public void WriteObjectHeader(int count, BinaryLayout layout = BinaryLayout.Tagged)
        => Header(layout == BinaryLayout.Tagged ? Token.Tagged : Token.Compact, count);

    public void WriteFieldId(int id)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        if (id < 128) { WriteByte((byte)id); return; }
        int size = VarSize((uint)id);
        var bytes = Reserve(size);
        if (!_countOnly) PutVarUInt(bytes, (uint)id);
        Commit(size);
    }

    private void Header(Token token, int count)
    {
        if ((uint)count > _context.Options.MaxCollectionCount)
            throw new InvalidDataException("集合大小超出范围。");
        TaggedUInt(token, (uint)count);
    }

    internal void WriteVersion(int version)
    {
        TaggedUInt(Token.Versioned, (uint)version);
    }

    /// <summary>使用当前环境解析嵌套类型，遵循深度限制和独立版本策略。</summary>
    public void Write<T>(T value) => WriteValue(value, null);

    internal VersionPlan<T> Plan<T>() => _context.Get<T>();

    internal readonly void CheckDepth()
    {
        if (_depth >= _context.Options.MaxDepth) throw new InvalidDataException("超出嵌套深度限制。");
    }

    internal void EnterDepth()
    {
        CheckDepth();
        _depth++;
    }

    internal void ExitDepth() => _depth--;

    internal void WriteElement<T>(VersionPlan<T> plan, T value)
    {
        if (plan.Independent) plan.Write(ref this, value, null);
        else WriteBody(plan.Body, value);
    }

    internal void WriteBody<T>(IBinaryFormatter<T> formatter, T value)
    {
        int before = Written;
        formatter.Serialize(ref this, value);
        if (Written == before) throw new InvalidOperationException($"{formatter.GetType()} 未写入值。");
    }

    internal void WriteValue<T>(T value, int? targetVersion)
    {
        EnterDepth();
        try
        {
            var codec = _context.Get<T>();
            if (_depth == 1 || codec.Independent)
                codec.Write(ref this, value, targetVersion);
            else
                WriteBody(codec.Body, value);
        }
        finally { ExitDepth(); }
    }
}

internal sealed class DestinationTooSmallException() : ArgumentException("目标缓冲区不足。");
