using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>在单个已验证的帧内读取，跨段时只复制当前值所需的字节。</summary>
public ref struct BinaryReader
{
    private readonly SerializationContext _context;
    private ReadOnlySpan<byte> _span;
    private SequenceReader<byte> _sequence;
    private readonly bool _segmented;
    private int _depth;

    public int Version { get; internal set; }
    public int Remaining => _segmented ? (int)_sequence.Remaining : _span.Length;
    private ReadOnlySpan<byte> Head => _segmented ? _sequence.UnreadSpan : _span;

    internal BinaryReader(SerializationContext context, ReadOnlySpan<byte> span)
    {
        _context = context;
        _span = span;
    }

    internal BinaryReader(SerializationContext context, ReadOnlySequence<byte> sequence)
    {
        _context = context;
        _segmented = !sequence.IsSingleSegment;
        if (_segmented) _sequence = new(sequence);
        else _span = sequence.FirstSpan;
    }

    private void Advance(int n)
    {
        if ((uint)n > Remaining) throw new InvalidDataException("值超过帧边界。");
        if (_segmented) _sequence.Advance(n);
        else _span = _span[n..];
    }

    private byte Byte()
    {
        if (Remaining == 0) throw new InvalidDataException("帧内数据不足。");
        if (_segmented && _sequence.TryRead(out byte b)) return b;
        byte value = _span[0];
        _span = _span[1..];
        return value;
    }

    private void Copy(scoped Span<byte> destination)
    {
        if (_segmented ? !_sequence.TryCopyTo(destination) : _span.Length < destination.Length)
            throw new InvalidDataException("帧内数据不足。");
        if (!_segmented) _span[..destination.Length].CopyTo(destination);
        Advance(destination.Length);
    }

    private void Expect(Token token)
    {
        if (Byte() != (byte)token) throw new InvalidDataException($"预期 {token}。");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong VarUInt()
    {
        // 连续输入的短整数不需要循环。跨段和长整数仍执行逐字节校验。
        if (!_span.IsEmpty)
        {
            byte first = _span[0];
            if (first < 128)
            {
                _span = _span[1..];
                return first;
            }
            if (_span.Length >= 2 && _span[1] is > 0 and < 128)
            {
                uint result = (uint)((first & 127) | (_span[1] << 7));
                _span = _span[2..];
                return result;
            }
        }
        return ReadLongOrSegmentedUInt();
    }

    private ulong ReadLongOrSegmentedUInt()
    {
        ulong value = 0;
        for (int shift = 0; shift <= 63; shift += 7)
        {
            byte b = Byte();
            if ((shift == 63 && b > 1) || (shift > 0 && b == 0))
                throw new InvalidDataException("无效变长整数。");
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw new InvalidDataException("变长整数溢出。");
    }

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

    public long ReadInt64()
    {
        Expect(Token.Signed);
        ulong n = VarUInt();
        return (long)(n >> 1) ^ -(long)(n & 1);
    }

    public ulong ReadUInt64()
    {
        Expect(Token.Unsigned);
        return VarUInt();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32()
    {
        if (_span.Length >= 2 && _span[0] == (byte)Token.Signed)
        {
            int n = _span[1];
            if (n < 128)
            {
                _span = _span[2..];
                return (n >> 1) ^ -(n & 1);
            }
            if (_span.Length >= 3 && _span[2] is > 0 and < 128)
            {
                n = (n & 127) | (_span[2] << 7);
                _span = _span[3..];
                return (n >> 1) ^ -(n & 1);
            }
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

    internal int ReadVersion()
    {
        Expect(Token.Versioned);
        return ReadFieldId();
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
