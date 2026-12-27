using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>
/// V2 值写入器。连续空间、分段输出和计数共用相同编码。
/// </summary>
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

    /// <summary>
    /// 取得内置整数的变长编码载荷，有符号数先执行 ZigZag 转换。
    /// </summary>
    /// <typeparam name="T">内置的 32 位或 64 位整数类型。</typeparam>
    /// <param name="item">原始整数。</param>
    /// <returns>不带标记的无符号载荷。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong IntegerPayload<T>(T item)
    {
        if (typeof(T) == typeof(int)) return ZigZag(Unsafe.As<T, int>(ref item));
        if (typeof(T) == typeof(uint)) return Unsafe.As<T, uint>(ref item);
        if (typeof(T) == typeof(ulong)) return Unsafe.As<T, ulong>(ref item);
        long n = Unsafe.As<T, long>(ref item);
        return unchecked((ulong)((n << 1) ^ (n >> 63)));
    }

    /// <summary>
    /// 按每七位的编码分界批量计算精确长度，包含每个整数的标记。
    /// </summary>
    /// <typeparam name="T">内置的 32 位或 64 位整数类型。</typeparam>
    /// <param name="values">待编码的整数序列。</param>
    /// <returns>不含集合头的字节数。</returns>
    private static int IntegerItemsLength<T>(ReadOnlySpan<T> values)
    {
        // 右移一位后可用有符号向量比较。ZigZag 的结果右移一位等于原值异或符号掩码。
        int length = checked(values.Length * 2);
        if (Vector.IsHardwareAccelerated && Unsafe.SizeOf<T>() == 4 &&
            values.Length >= Vector<int>.Count && values.Length <= int.MaxValue / 6)
        {
            var extra = Vector<int>.Zero;
            do
            {
                var items = Vector.LoadUnsafe(ref Unsafe.As<T, int>(ref MemoryMarshal.GetReference(values)));
                var magnitude = typeof(T) == typeof(int) ? items ^ (items >> 31) : items >>> 1;
                // 比较成立时对应通道为 -1，每超过一个七位分界就多占一字节。
                extra -= Vector.GreaterThan(magnitude, new Vector<int>((1 << 6) - 1));
                extra -= Vector.GreaterThan(magnitude, new Vector<int>((1 << 13) - 1));
                extra -= Vector.GreaterThan(magnitude, new Vector<int>((1 << 20) - 1));
                extra -= Vector.GreaterThan(magnitude, new Vector<int>((1 << 27) - 1));
                values = values[Vector<int>.Count..];
            }
            while (values.Length >= Vector<int>.Count);
            length += Vector.Sum(extra);
        }
        else if (Vector.IsHardwareAccelerated && Unsafe.SizeOf<T>() == 8 &&
            values.Length >= Vector<long>.Count && values.Length <= int.MaxValue / 11)
        {
            var extra = Vector<long>.Zero;
            do
            {
                var items = Vector.LoadUnsafe(ref Unsafe.As<T, long>(ref MemoryMarshal.GetReference(values)));
                // 用负数比较生成符号掩码，避免不支持 64 位算术右移的平台逐项模拟。
                var magnitude = typeof(T) == typeof(long) ? items ^ Vector.LessThan(items, Vector<long>.Zero) : items >>> 1;
                extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 6) - 1));
                var wide = Vector.GreaterThan(magnitude, new Vector<long>((1L << 13) - 1));
                if (wide != Vector<long>.Zero)
                {
                    extra -= wide;
                    extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 20) - 1));
                    extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 27) - 1));
                    extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 34) - 1));
                    extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 41) - 1));
                    extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 48) - 1));
                    extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 55) - 1));
                    extra -= Vector.GreaterThan(magnitude, new Vector<long>((1L << 62) - 1));
                }
                values = values[Vector<long>.Count..];
            }
            while (values.Length >= Vector<long>.Count);
            length += (int)Vector.Sum(extra);
        }
        foreach (T item in values) length = checked(length + (VarSize(IntegerPayload(item)) - 1));
        return length;
    }

    /// <summary>
    /// 写入内置整数集合。在已有空间和载荷限额均充足时直接单遍编码。
    /// </summary>
    /// <typeparam name="T">由集合格式化器确认的内置 32 位或 64 位整数类型。</typeparam>
    /// <param name="values">按集合顺序排列的整数。</param>
    internal void WriteIntegerItems<T>(ReadOnlySpan<T> values)
    {
        // 每项包含一个标记和最多五个或十个编码字节。池化输出只按实际长度租用空间。
        int width = Unsafe.SizeOf<T>() == 4 ? 6 : 11;
        byte token = (byte)(typeof(T) == typeof(int) || typeof(T) == typeof(long) ? Token.Signed : Token.Unsigned);
        bool direct = _output is null && !_countOnly &&
            values.Length <= (Math.Min(_span.Length, _context.Options.MaxPayloadBytes) - Written) / width;
        int length = direct ? values.Length * width : IntegerItemsLength(values);
        var bytes = Reserve(length);
        if (_countOnly)
        {
            Commit(length);
            return;
        }

        int offset = 0;
        foreach (T item in values)
        {
            ulong n = IntegerPayload(item);
            bytes[offset++] = token;
            while (n >= 128)
            {
                bytes[offset++] = (byte)(n | 128);
                n >>= 7;
            }
            bytes[offset++] = (byte)n;
        }
        if (!direct && offset != length) throw new InvalidOperationException("编码期间整数集合发生变化。");
        Commit(offset);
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

    /// <summary>
    /// 按字符串协议写入内置格式化器生成的 UTF-8 文本。
    /// </summary>
    /// <param name="value">已经格式化的有效 UTF-8 字节。</param>
    internal void WriteUtf8String(scoped ReadOnlySpan<byte> value)
    {
        TaggedUInt(Token.String, (uint)value.Length);
        Raw(value);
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
