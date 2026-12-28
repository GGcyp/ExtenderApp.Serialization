using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>
/// 在单个已验证的帧内读取，跨段时只复制当前值所需的字节。
/// </summary>
public ref struct BinaryReader
{
    private readonly SerializationContext _context;
    private ReadOnlySpan<byte> _span;
    private SequenceReader<byte> _sequence;

    /// <summary>
    /// 分段帧的结束位置，按原序列已消费的字节数计。连续输入以零表示，直接使用跨度边界。
    /// </summary>
    private readonly long _frameEnd;

    private int _depth;

    public int Version { get; internal set; }

    /// <summary>
    /// 当前帧迁移前的根版本，未编码版本时为零。
    /// </summary>
    internal int RootVersion { get; private set; }

    /// <summary>
    /// 当前帧尚未读取的字节数，不包括后续帧。
    /// </summary>
    public int Remaining => _frameEnd == 0 ? _span.Length : (int)(_frameEnd - _sequence.Consumed);

    /// <summary>
    /// 解码成功后用于提交位置的原序列游标。
    /// </summary>
    internal SequenceReader<byte> SequenceCursor => _sequence;

    /// <summary>
    /// 当前载荷是否由分段游标读取。
    /// </summary>
    internal bool IsSegmented => _frameEnd != 0;

    /// <summary>
    /// 当前段中属于本帧的连续字节。
    /// </summary>
    private ReadOnlySpan<byte> Head
    {
        get
        {
            if (_frameEnd == 0) return _span;
            var head = _sequence.UnreadSpan;
            int remaining = (int)(_frameEnd - _sequence.Consumed);
            return head.Length <= remaining ? head : head[..remaining];
        }
    }

    internal BinaryReader(SerializationContext context, ReadOnlySpan<byte> span)
    {
        _context = context;
        _span = span;
    }

    /// <summary>
    /// 对已验证长度的跨段载荷建立独立游标，记录当前帧的结束位置。
    /// </summary>
    /// <param name="context">当前序列化上下文。</param>
    /// <param name="sequence">已跳过帧头的读取器副本。</param>
    /// <param name="size">本帧的载荷字节数。</param>
    internal BinaryReader(SerializationContext context, SequenceReader<byte> sequence, int size)
    {
        _context = context;
        _sequence = sequence;
        _frameEnd = sequence.Consumed + size;
    }

    /// <summary>
    /// 在当前帧内推进读取位置。
    /// </summary>
    /// <param name="n">需要跳过的字节数。</param>
    private void Advance(int n)
    {
        if ((uint)n > Remaining) throw new InvalidDataException("值超过帧边界。");
        if (_frameEnd != 0) _sequence.Advance(n);
        else _span = _span[n..];
    }

    /// <summary>
    /// 从本帧读取一个字节，禁止跨越帧尾。
    /// </summary>
    /// <returns>当前位置的字节。</returns>
    private byte Byte()
    {
        if (_frameEnd != 0)
        {
            if (_sequence.Consumed == _frameEnd || !_sequence.TryRead(out byte b))
                throw new InvalidDataException("帧内数据不足。");
            return b;
        }
        if (_span.IsEmpty) throw new InvalidDataException("帧内数据不足。");
        byte value = _span[0];
        _span = _span[1..];
        return value;
    }

    /// <summary>
    /// 按当前段的有效长度边复制边推进，只遍历一次输入片段。
    /// </summary>
    /// <param name="destination">必须由当前帧填满的目标区域。</param>
    private void Copy(scoped Span<byte> destination)
    {
        if (destination.Length > Remaining) throw new InvalidDataException("帧内数据不足。");
        if (_frameEnd == 0)
        {
            _span[..destination.Length].CopyTo(destination);
            _span = _span[destination.Length..];
            return;
        }
        while (!destination.IsEmpty)
        {
            var head = _sequence.UnreadSpan;
            if (head.Length <= 1)
            {
                // 单字节片段无需调用块复制，读取时直接进入下一段。
                if (!_sequence.TryRead(out destination[0])) throw new InvalidDataException("帧内数据不足。");
                destination = destination[1..];
                continue;
            }
            int n = Math.Min(head.Length, destination.Length);
            head[..n].CopyTo(destination);
            _sequence.Advance(n);
            destination = destination[n..];
        }
    }

    private void Expect(Token token)
    {
        if (Byte() != (byte)token) throw new InvalidDataException($"预期 {token}。");
    }

    #region 变长整数

    /// <summary>
    /// 读取不带类型标记的长度、编号或整数载荷。
    /// </summary>
    /// <returns>解码后的无符号数值。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong VarUInt() => ReadVarUInt(Head, 0);

    /// <summary>
    /// 校验整数标记，尽量一次推进标记和载荷。
    /// </summary>
    /// <param name="token">预期的整数标记。</param>
    /// <returns>尚未还原符号的整数。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ReadTaggedUInt(Token token)
    {
        var head = Head;
        if (head.Length >= 2 && head[0] == (byte)token)
            return ReadVarUInt(head[1..], 1);

        Expect(token);
        return ReadSplitUInt();
    }

    /// <summary>
    /// 解码连续片段中的短整数，标记和载荷只推进一次。
    /// </summary>
    /// <param name="data">从首个编码字节开始的连续片段。</param>
    /// <param name="prefix">尚未推进的标记字节数。</param>
    /// <returns>解码后的无符号数值。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ReadVarUInt(ReadOnlySpan<byte> data, int prefix)
    {
        if (!data.IsEmpty && data[0] < 128)
        {
            if (_frameEnd != 0) _sequence.Advance(prefix + 1);
            else _span = data[1..];
            return data[0];
        }
        if (data.Length >= 2 && data[1] is > 0 and < 128)
        {
            if (_frameEnd != 0) _sequence.Advance(prefix + 2);
            else _span = data[2..];
            return (uint)((data[0] & 127) | (data[1] << 7));
        }
        return ReadWideUInt(data, prefix);
    }

    /// <summary>
    /// 展开三至五字节的编码，较长整数在当前片段内继续累积。
    /// </summary>
    /// <param name="data">从首个编码字节开始的连续片段。</param>
    /// <param name="prefix">尚未推进的标记字节数。</param>
    /// <returns>经规范性及溢出检查的无符号数值。</returns>
    private ulong ReadWideUInt(scoped ReadOnlySpan<byte> data, int prefix)
    {
        if (data.Length < 3 || data[1] == 0) return ReadSplitUInt(prefix);
        ulong value = (uint)((data[0] & 127) | ((data[1] & 127) << 7) | ((data[2] & 127) << 14));
        if (data[2] < 128) return FinishUInt(value, data[2], prefix + 3);

        if (data.Length < 4) return ReadSplitUInt(prefix);
        value |= (uint)(data[3] & 127) << 21;
        if (data[3] < 128) return FinishUInt(value, data[3], prefix + 4);

        if (data.Length < 5) return ReadSplitUInt(prefix);
        value |= (ulong)(data[4] & 127) << 28;
        if (data[4] < 128) return FinishUInt(value, data[4], prefix + 5);

        for (int i = 5; i < data.Length; i++)
        {
            byte b = data[i];
            if (i == 9 && b > 1) throw new InvalidDataException("无效变长整数。");
            value |= (ulong)(b & 127) << (i * 7);
            if (b < 128) return FinishUInt(value, b, prefix + i + 1);
        }
        return ReadSplitUInt(prefix);
    }

    /// <summary>
    /// 检查多字节整数的末组并一次性提交连续片段中的读取位置。
    /// </summary>
    /// <param name="value">已合并的数值。</param>
    /// <param name="last">末组字节。</param>
    /// <param name="size">包含可选标记在内的总长度。</param>
    /// <returns>规范编码的整数。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong FinishUInt(ulong value, byte last, int size)
    {
        if (last == 0) throw new InvalidDataException("无效变长整数。");
        if (_frameEnd != 0) _sequence.Advance(size);
        else _span = _span[size..];
        return value;
    }

    /// <summary>
    /// 读取跨段整数，检查截断、冗余结尾和第十字节溢出。
    /// </summary>
    /// <param name="prefix">尚未推进的标记字节数。</param>
    /// <returns>解码后的无符号数值。</returns>
    private ulong ReadSplitUInt(int prefix = 0)
    {
        if (prefix != 0) Advance(prefix);
        ulong value = 0;
        for (int shift = 0; shift <= 63; shift += 7)
        {
            byte b;
            if (_frameEnd != 0)
            {
                if (_sequence.Consumed == _frameEnd || !_sequence.TryRead(out b))
                    throw new InvalidDataException("帧内数据不足。");
            }
            else b = Byte();
            if ((shift == 63 && b > 1) || (shift > 0 && b == 0))
                throw new InvalidDataException("无效变长整数。");
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw new InvalidDataException("变长整数溢出。");
    }

    /// <summary>
    /// 在当前帧内按段读取内置整数集合，校验每项的标记、编码和数值范围。
    /// </summary>
    /// <typeparam name="T">集合格式化器已确认的内置 32 位或 64 位整数类型。</typeparam>
    /// <param name="items">按集合顺序接收整数的目标区。</param>
#if NET8_0
    // .NET 8 内联分段解码后，连续读取循环会保留额外的范围检查。
    [MethodImpl(MethodImplOptions.NoInlining)]
#endif
    internal void ReadSegmentedIntegerItems<T>(scoped Span<T> items)
    {
        var token = typeof(T) == typeof(int) || typeof(T) == typeof(long) ? Token.Signed : Token.Unsigned;
        int i = 0;
        while (i < items.Length)
        {
            if (_sequence.UnreadSpan.Length >= 3)
            {
                var data = Head;
                int length = data.Length;
                while (data.Length >= 3 && data[0] == (byte)token)
                {
                    ulong n = data[1];
                    if (n < 128) data = data[2..];
                    else if (data[2] is > 0 and < 128)
                    {
                        n = (n & 127) | ((uint)data[2] << 7);
                        data = data[3..];
                    }
                    else
                    {
                        int size = DecodeWideItem<T>(data, out n);
                        if (size == 0)
                        {
                            // 一并提交前面的元素和已校验的标记，直接读取载荷，避免在段尾重复探测宽值。
                            _sequence.Advance(length - data.Length + 1);
                            goto ReadPayload;
                        }
                        data = data[size..];
                    }

                    StoreInteger(ref items[i++], n);
                    if (i == items.Length) break;
                }
                if (data.Length != length)
                {
                    _sequence.Advance(length - data.Length);
                    if (i == items.Length || data.IsEmpty) continue;
                }
            }

            Expect(token);
        ReadPayload:
#if NET10_0
            StoreInteger(ref items[i++], ReadSplitIntegerItem());
#else
            StoreInteger(ref items[i++], ReadSplitUInt());
#endif
        }
    }

#if NET10_0
    /// <summary>
    /// 读取分段集合的整数载荷。帧内足以容纳最长编码时，省去逐字节的帧尾检查。
    /// </summary>
    /// <returns>校验后的无符号载荷，符号还原和窄化由集合读取器完成。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ReadSplitIntegerItem()
    {
        if (_frameEnd - _sequence.Consumed < 10) return ReadSplitUInt();

        ulong value = 0;
        for (int shift = 0; shift < 63; shift += 7)
        {
            if (!_sequence.TryRead(out byte b)) throw new InvalidDataException("帧内数据不足。");
            if (b < 128)
            {
                if (b == 0 && shift != 0) throw new InvalidDataException("无效变长整数。");
                return value | ((ulong)b << shift);
            }
            value |= (ulong)(b & 127) << shift;
        }

        // 前九组均未终止时，第十字节只能编码最高位。
        if (!_sequence.TryRead(out byte last)) throw new InvalidDataException("帧内数据不足。");
        if (last != 1) throw new InvalidDataException("无效变长整数。");
        return value | (1UL << 63);
    }
#endif

    /// <summary>
    /// 解码段内具有至少三个载荷字节的整数，片段不足或编码异常时交由标量读取器处理。
    /// </summary>
    /// <typeparam name="T">决定最大编码宽度的整数类型。</typeparam>
    /// <param name="data">从当前整数标记开始的帧内连续字节。</param>
    /// <param name="value">成功时返回未还原符号的整数。</param>
    /// <returns>包含标记的字节数，需要标量读取时返回零。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DecodeWideItem<T>(ReadOnlySpan<byte> data, out ulong value)
    {
        int width = Unsafe.SizeOf<T>() == 4 ? 5 : 10;
        value = 0;
        if (data.Length <= width || data[2] == 0) return 0;
        value = (uint)((data[1] & 127) | ((data[2] & 127) << 7));
        for (int i = 3; i < width; i++)
        {
            byte b = data[i];
            value |= (ulong)(b & 127) << ((i - 1) * 7);
            if (b < 128) return b == 0 ? 0 : i + 1;
        }
        byte last = data[width];
        if (last == 0 || last > (width == 5 ? 15 : 1)) return 0;
        value |= (ulong)last << ((width - 1) * 7);
        return width + 1;
    }

    /// <summary>
    /// 按目标整数类型还原符号并检查窄化转换的范围。
    /// </summary>
    /// <typeparam name="T">目标集合的内置整数类型。</typeparam>
    /// <param name="item">接收解码值的元素。</param>
    /// <param name="value">尚未还原符号的变长整数。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInteger<T>(ref T item, ulong value)
    {
        if (typeof(T) == typeof(int))
        {
            uint bits = checked((uint)value);
            Unsafe.As<T, int>(ref item) = (int)(bits >> 1) ^ -(int)(bits & 1);
        }
        else if (typeof(T) == typeof(uint)) Unsafe.As<T, uint>(ref item) = checked((uint)value);
        else if (typeof(T) == typeof(long)) Unsafe.As<T, long>(ref item) = (long)(value >> 1) ^ -(long)(value & 1);
        else Unsafe.As<T, ulong>(ref item) = value;
    }

    #endregion

    private int Length(int limit)
    {
        var length = VarUInt();
        if (length > (ulong)limit) throw new InvalidDataException("长度或编号超出范围。");
        return (int)length;
    }

    public bool TryReadNil()
    {
        if (Head.IsEmpty || Head[0] != (byte)Token.Nil) return false;
        Advance(1);
        return true;
    }

    public bool ReadBoolean() => (Token)Byte() switch
    {
        Token.True => true,
        Token.False => false,
        _ => throw new InvalidDataException("无效布尔值。")
    };

    /// <summary>
    /// 读取带符号标记的整数并还原 ZigZag 编码。
    /// </summary>
    /// <returns>原始有符号整数。</returns>
    public long ReadInt64()
    {
        ulong n = ReadTaggedUInt(Token.Signed);
        return (long)(n >> 1) ^ -(long)(n & 1);
    }

    /// <summary>
    /// 读取带无符号标记的整数。
    /// </summary>
    /// <returns>原始无符号整数。</returns>
    public ulong ReadUInt64() => ReadTaggedUInt(Token.Unsigned);

    /// <summary>
    /// 直接读取连续的一至两字节整数，较长值和分段输入共用完整解码路径。
    /// </summary>
    /// <returns>还原符号且在 Int32 范围内的整数。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32()
    {
        var data = _span;
        if (data.Length >= 3 && data[0] == (byte)Token.Signed)
        {
            int n = data[1];
            if (n < 128)
            {
                _span = data[2..];
                return (n >> 1) ^ -(n & 1);
            }
            if (data[2] is > 0 and < 128)
            {
                n = (n & 127) | (data[2] << 7);
                _span = data[3..];
                return (n >> 1) ^ -(n & 1);
            }
            ulong encoded = ReadWideUInt(data[1..], 1);
            uint bits = checked((uint)encoded);
            return (int)(bits >> 1) ^ -(int)(bits & 1);
        }
        return checked((int)ReadInt64());
    }

    public uint ReadUInt32() => checked((uint)ReadUInt64());

    public float ReadSingle()
    {
        Expect(Token.Single);
        if (_span.Length >= 4)
        {
            float value = BinaryPrimitives.ReadSingleBigEndian(_span);
            _span = _span[4..];
            return value;
        }
        Span<byte> data = stackalloc byte[4];
        Copy(data);
        return BinaryPrimitives.ReadSingleBigEndian(data);
    }

    public double ReadDouble()
    {
        Expect(Token.Double);
        if (_span.Length >= 8)
        {
            double value = BinaryPrimitives.ReadDoubleBigEndian(_span);
            _span = _span[8..];
            return value;
        }
        Span<byte> data = stackalloc byte[8];
        Copy(data);
        return BinaryPrimitives.ReadDoubleBigEndian(data);
    }

    public string? ReadString()
    {
        if (TryReadNil()) return null;
        Expect(Token.String);
        int size = LengthAfterPrefix();
        try
        {
            if (Head.Length >= size)
            {
                string result = BinaryWriter.Utf8.GetString(Head[..size]);
                Advance(size);
                return result;
            }

            var rented = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                Copy(rented.AsSpan(0, size));
                return BinaryWriter.Utf8.GetString(rented, 0, size);
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("无效 UTF-8。", ex); }
    }

    private int LengthAfterPrefix()
    {
        int n = Length(int.MaxValue);
        if (n > Remaining) throw new InvalidDataException("声明的长度超过剩余数据。");
        return n;
    }

    public byte[]? ReadBytes()
    {
        if (TryReadNil()) return null;
        Expect(Token.Bytes);
        var bytes = GC.AllocateUninitializedArray<byte>(LengthAfterPrefix());
        Copy(bytes);
        return bytes;
    }

    public void ReadBytes(scoped Span<byte> destination)
    {
        Expect(Token.Bytes);
        if (LengthAfterPrefix() != destination.Length) throw new InvalidDataException("字节数量不匹配。");
        Copy(destination);
    }

    /// <summary>
    /// 将非空字节字段直接读到调用方管理的容量内，返回实际长度。
    /// </summary>
    /// <param name="destination">调用方提供的目标空间，可大于实际内容。</param>
    /// <returns>写入的字节数。</returns>
    public int ReadBytesTo(scoped Span<byte> destination)
    {
        Expect(Token.Bytes);
        int length = LengthAfterPrefix();
        if (length > destination.Length) throw new ArgumentException("目标缓冲区不足。", nameof(destination));
        Copy(destination[..length]);
        return length;
    }

    /// <summary>
    /// 读取字节字段，先校验长度边界，再向调用方申请空间。
    /// </summary>
    /// <param name="destination">管理缓冲区所有权的写入器。</param>
    /// <param name="maxLength">允许读取的最大字节数。</param>
    /// <returns>提交的字节数。</returns>
    public int ReadBytesTo(IBufferWriter<byte> destination, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        Expect(Token.Bytes);
        int length = LengthAfterPrefix();
        if (length > maxLength) throw new InvalidDataException("字节字段超过允许长度。");
        if (length == 0) return 0;
        Copy(destination.GetSpan(length)[..length]);
        destination.Advance(length);
        return length;
    }

    public int ReadArrayHeader() => Header(Token.Array);
    public int ReadMapHeader() => Header(Token.Map);
    public int ReadObjectHeader(BinaryLayout layout = BinaryLayout.Tagged)
        => Header(layout == BinaryLayout.Tagged ? Token.Tagged : Token.Compact);

    private int Header(Token token)
    {
        Expect(token);
        return Count(token);
    }

    private int Count(Token token)
    {
        int count = Length(_context.Options.MaxCollectionCount);
        int width = token is Token.Map or Token.Tagged ? 2 : 1;
        if (count > Remaining / width) throw new InvalidDataException("容器元素数量超出帧边界。");
        return count;
    }

    public int ReadFieldId()
    {
        int id = Length(int.MaxValue);
        return id > 0 ? id : throw new InvalidDataException("编号必须大于零。");
    }

    /// <summary>
    /// 读取版本包装，独立嵌套值不改变根版本。
    /// </summary>
    /// <returns>当前值在帧内声明的版本。</returns>
    internal int ReadVersion()
    {
        Expect(Token.Versioned);
        int version = ReadFieldId();
        if (_depth == 1) RootVersion = version;
        return version;
    }

    internal readonly void CheckDepth()
    {
        if (_depth >= _context.Options.MaxDepth) throw new InvalidDataException("超出嵌套深度限制。");
    }

    internal void EnterDepth()
    {
        CheckDepth();
        _depth++;
    }

    public T Read<T>()
    {
        EnterDepth();
        try
        {
            var codec = _context.Get<T>();
            return _depth == 1 || codec.Independent ? codec.Read(ref this) : ReadBody(codec.Body);
        }
        finally { ExitDepth(); }
    }

    internal T ReadBody<T>() => ReadBody(_context.Get<T>().Body);

    internal VersionPlan<T> Plan<T>() => _context.Get<T>();
    internal void ExitDepth() => _depth--;
    internal T ReadElement<T>(VersionPlan<T> plan)
        => plan.Independent ? plan.Read(ref this) : ReadBody(plan.Body);

    internal T ReadBody<T>(IBinaryFormatter<T> formatter)
    {
        int before = Remaining;
        var value = formatter.Deserialize(ref this);
        if (before == Remaining) throw new InvalidOperationException($"{formatter.GetType()} 未读取值。");
        return value;
    }

    /// <summary>递归跳过一个完整值，包括未知字段、容器和独立版本包装。</summary>
    public void Skip()
    {
        // A version envelope adds metadata, not nesting. Read it without recursion.
        var tag = (Token)Byte();
        while (tag == Token.Versioned)
        {
            ReadFieldId();
            tag = (Token)Byte();
        }

        // Only containers recurse. Scalar payloads (including decimal's raw parts) do not.
        switch (tag)
        {
            case Token.Nil:
            case Token.False:
            case Token.True: break;
            case Token.Signed:
            case Token.Unsigned: VarUInt(); break;
            case Token.Single: Advance(4); break;
            case Token.Double: Advance(8); break;
            case Token.Bytes:
            case Token.String: Advance(LengthAfterPrefix()); break;
            case Token.Tagged:
            case Token.Array:
            case Token.Map:
            case Token.Compact:
                EnterDepth();
                try
                {
                    int count = Count(tag);
                    for (int i = 0; i < count; i++)
                    {
                        if (tag == Token.Tagged) ReadFieldId();
                        if (tag == Token.Map) Skip();
                        Skip();
                    }
                }
                finally { ExitDepth(); }
                break;
            default: throw new InvalidDataException("未知值标记。");
        }
    }
}
