using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>
/// 提供 V2 内置标量的读写实现，并按声明类型创建格式化器。
/// </summary>
internal static class Builtins
{
    private delegate void Write<T>(ref BinaryWriter w, T value);
    private delegate T Read<T>(ref BinaryReader r);

    private sealed class Scalar<T>(Write<T> write, Read<T> read) : IBinaryFormatter<T>
    {
        public void Serialize(ref BinaryWriter writer, T value) => write(ref writer, value);
        public T Deserialize(ref BinaryReader reader) => read(ref reader);
    }

    private static readonly Dictionary<Type, object> Scalars = CreateScalars();

    /// <summary>
    /// 创建 V2 内置标量的读写映射。
    /// </summary>
    /// <returns>以声明类型为键的标量格式化器表。</returns>
    private static Dictionary<Type, object> CreateScalars()
    {
        var result = new Dictionary<Type, object>();
        void Add<T>(Write<T> write, Read<T> read) => result.Add(typeof(T), new Scalar<T>(write, read));
        Add<bool>((ref BinaryWriter w, bool v) => w.WriteBoolean(v), (ref BinaryReader r) => r.ReadBoolean());
        Add<sbyte>((ref BinaryWriter w, sbyte v) => w.WriteInt32(v), (ref BinaryReader r) => checked((sbyte)r.ReadInt32()));
        Add<short>((ref BinaryWriter w, short v) => w.WriteInt32(v), (ref BinaryReader r) => checked((short)r.ReadInt32()));
        Add<int>((ref BinaryWriter w, int v) => w.WriteInt32(v), (ref BinaryReader r) => r.ReadInt32());
        Add<long>((ref BinaryWriter w, long v) => w.WriteInt64(v), (ref BinaryReader r) => r.ReadInt64());
        Add<byte>((ref BinaryWriter w, byte v) => w.WriteUInt32(v), (ref BinaryReader r) => checked((byte)r.ReadUInt32()));
        Add<ushort>((ref BinaryWriter w, ushort v) => w.WriteUInt32(v), (ref BinaryReader r) => checked((ushort)r.ReadUInt32()));
        Add<uint>((ref BinaryWriter w, uint v) => w.WriteUInt32(v), (ref BinaryReader r) => r.ReadUInt32());
        Add<ulong>((ref BinaryWriter w, ulong v) => w.WriteUInt64(v), (ref BinaryReader r) => r.ReadUInt64());
        Add<char>((ref BinaryWriter w, char v) => w.WriteUInt32(v), (ref BinaryReader r) => checked((char)r.ReadUInt32()));
        Add<float>((ref BinaryWriter w, float v) => w.WriteSingle(v), (ref BinaryReader r) => r.ReadSingle());
        Add<double>((ref BinaryWriter w, double v) => w.WriteDouble(v), (ref BinaryReader r) => r.ReadDouble());
        Add<string?>((ref BinaryWriter w, string? v) => w.WriteString(v), (ref BinaryReader r) => r.ReadString());
        Add<byte[]?>((ref BinaryWriter w, byte[]? v) =>
        {
            if (v is null) w.WriteNil(); else w.WriteBytes(v);
        }, (ref BinaryReader r) => r.ReadBytes());
        Add<Memory<byte>>((ref BinaryWriter w, Memory<byte> v) => w.WriteBytes(v.Span),
            (ref BinaryReader r) => r.ReadBytes() ?? throw new InvalidDataException());
        Add<ReadOnlyMemory<byte>>((ref BinaryWriter w, ReadOnlyMemory<byte> v) => w.WriteBytes(v.Span),
            (ref BinaryReader r) => r.ReadBytes() ?? throw new InvalidDataException());
        Add<TimeSpan>((ref BinaryWriter w, TimeSpan v) => w.WriteInt64(v.Ticks),
            (ref BinaryReader r) => TimeSpan.FromTicks(r.ReadInt64()));
        Add<DateTime>((ref BinaryWriter w, DateTime v) => w.WriteInt64(v.ToBinary()),
            (ref BinaryReader r) =>
            {
                try { return DateTime.FromBinary(r.ReadInt64()); }
                catch (ArgumentException e) { throw new InvalidDataException("日期无效。", e); }
            });
        Add<DateTimeOffset>((ref BinaryWriter w, DateTimeOffset v) =>
        {
            w.WriteArrayHeader(2);
            w.WriteInt64(v.UtcTicks);
            w.WriteInt32((int)(v.Offset.Ticks / TimeSpan.TicksPerMinute));
        }, (ref BinaryReader r) =>
        {
            if (r.ReadArrayHeader() != 2) throw new InvalidDataException("DateTimeOffset 需要 UTC 刻度和偏移分钟数。");
            long utcTicks = r.ReadInt64();
            int minutes = r.ReadInt32();
            if (minutes is < -840 or > 840) throw new InvalidDataException("时间偏移量超出正负 14 小时。");
            try
            {
                var offset = TimeSpan.FromTicks(minutes * TimeSpan.TicksPerMinute);
                return new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(offset);
            }
            catch (ArgumentException e) { throw new InvalidDataException("带偏移量的日期时间无效。", e); }
        });
        Add<DateOnly>((ref BinaryWriter w, DateOnly v) => w.WriteInt32(v.DayNumber),
            (ref BinaryReader r) =>
            {
                try { return DateOnly.FromDayNumber(r.ReadInt32()); }
                catch (ArgumentOutOfRangeException e) { throw new InvalidDataException("日期天数无效。", e); }
            });
        Add<TimeOnly>((ref BinaryWriter w, TimeOnly v) => w.WriteInt64(v.Ticks),
            (ref BinaryReader r) =>
            {
                try { return new TimeOnly(r.ReadInt64()); }
                catch (ArgumentOutOfRangeException e) { throw new InvalidDataException("日内时间刻度无效。", e); }
            });
        Add<Guid>((ref BinaryWriter w, Guid v) =>
        {
            Span<byte> bytes = stackalloc byte[16];
            v.TryWriteBytes(bytes, bigEndian: true, out _);
            w.WriteBytes(bytes);
        }, (ref BinaryReader r) =>
        {
            Span<byte> bytes = stackalloc byte[16];
            r.ReadBytes(bytes);
            return new Guid(bytes, bigEndian: true);
        });
        Add<decimal>((ref BinaryWriter w, decimal v) =>
        {
            Span<int> parts = stackalloc int[4];
            decimal.GetBits(v, parts);
            w.WriteArrayHeader(4);
            foreach (int part in parts) w.WriteInt32(part);
        }, (ref BinaryReader r) =>
        {
            if (r.ReadArrayHeader() != 4) throw new InvalidDataException();
            Span<int> parts = stackalloc int[4];
            for (int i = 0; i < 4; i++) parts[i] = r.ReadInt32();
            try { return new decimal(parts); }
            catch (ArgumentException e) { throw new InvalidDataException("无效 decimal。", e); }
        });
        Add<Version?>(WriteVersion, (ref BinaryReader r) =>
            r.ReadString() is not { } s ? null : Version.TryParse(s, out var v) ? v : throw new InvalidDataException());
        Add<Uri?>((ref BinaryWriter w, Uri? v) =>
        {
            if (v is null)
            {
                w.WriteNil();
                return;
            }
            // V2 stores only the original text. Keep reading old text, but do not emit values that lose meaning.
            var text = v.OriginalString;
            if (!Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out var parsed) ||
                parsed.IsAbsoluteUri != v.IsAbsoluteUri ||
                (v.IsAbsoluteUri && !string.Equals(parsed.AbsoluteUri, v.AbsoluteUri, StringComparison.Ordinal)))
                throw new NotSupportedException("This URI cannot round-trip in the V2 string format. Use a custom formatter.");
            w.WriteString(text);
        }, (ref BinaryReader r) =>
            r.ReadString() is not { } s ? null : Uri.TryCreate(s, UriKind.RelativeOrAbsolute, out var v) ? v : throw new InvalidDataException());
        Add<IPAddress?>((ref BinaryWriter w, IPAddress? v) => w.WriteString(v?.ToString()), (ref BinaryReader r) =>
            r.ReadString() is not { } s ? null : IPAddress.TryParse(s, out var v) ? v : throw new InvalidDataException());
        Add<IPEndPoint?>(WriteEndPoint, (ref BinaryReader r) =>
            r.ReadString() is not { } s ? null : IPEndPoint.TryParse(s, out var v) ? v : throw new InvalidDataException());
        return result;
    }

    #region 文本标量写入

    /// <summary>
    /// 将版本号的实际分量直接格式化为 UTF-8，保留未指定的构建号和修订号。
    /// </summary>
    /// <param name="writer">当前帧的写入器或长度计数器。</param>
    /// <param name="value">待写入的版本号，允许为空。</param>
    private static void WriteVersion(ref BinaryWriter writer, Version? value)
    {
        if (value is null) { writer.WriteNil(); return; }

        // 四个非负 Int32 分量各最多十位，分隔符占三字节。
        Span<byte> text = stackalloc byte[43];
        if (!value.TryFormat(text, out int length)) throw new InvalidOperationException("版本号格式化失败。");
        writer.WriteUtf8String(text[..length]);
    }

    /// <summary>
    /// 直接写入 IP 端点文本，保留 IPv6 方括号、作用域和派生类型的格式化行为。
    /// </summary>
    /// <param name="writer">当前帧的写入器或长度计数器。</param>
    /// <param name="value">待写入的 IP 端点，允许为空。</param>
    private static void WriteEndPoint(ref BinaryWriter writer, IPEndPoint? value)
    {
        if (value is null) { writer.WriteNil(); return; }

        var address = value.Address;
        // 框架的只读地址常量使用 IPAddress 的内部派生类型。
        if (value.GetType() != typeof(IPEndPoint) ||
            (address.GetType() != typeof(IPAddress) && address.GetType() != IPAddress.Any.GetType()))
        {
            writer.WriteString(value.ToString());
            return;
        }

        // 地址最多 45 字节，作用域最多 11 字节，方括号、冒号和端口最多 8 字节。
        Span<byte> text = stackalloc byte[64];
        bool ipv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        int length = 0;
        if (ipv6) text[length++] = (byte)'[';
        if (!address.TryFormat(text[length..], out int written)) throw new InvalidOperationException("IP 地址格式化失败。");
        length += written;
        if (ipv6) text[length++] = (byte)']';
        text[length++] = (byte)':';
        if (!Utf8Formatter.TryFormat(value.Port, text[length..], out written)) throw new InvalidOperationException("端口格式化失败。");
        writer.WriteUtf8String(text[..(length + written)]);
    }

    #endregion

    internal static IBinaryFormatter<T> Create<T>(SerializationContext context)
    {
        var type = typeof(T);
        if (Scalars.TryGetValue(type, out var scalar)) return (IBinaryFormatter<T>)scalar;
        if (type.IsEnum) return new EnumCodec<T>();
        if (type.IsSZArray) return Construct<T>(typeof(SequenceCodec<,>), type.GetElementType()!, type);
        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            var args = type.GenericTypeArguments;
            if (def == typeof(Nullable<>)) return Construct<T>(typeof(OptionalCodec<>), args);
            if (def == typeof(Memory<>) || def == typeof(ReadOnlyMemory<>))
                return Construct<T>(typeof(MemoryCodec<>), args);
            if (def == typeof(Dictionary<,>) || def == typeof(ConcurrentDictionary<,>) ||
                def == typeof(SortedList<,>) || def == typeof(SortedDictionary<,>))
                return Construct<T>(typeof(MapCodec<,,>), args[0], args[1], type);
            if (def == typeof(List<>) || def == typeof(Queue<>) || def == typeof(Stack<>) ||
                def == typeof(LinkedList<>) || def == typeof(HashSet<>) || def == typeof(SortedSet<>) ||
                def == typeof(ValueOrList<>))
                return Construct<T>(typeof(SequenceCodec<,>), args[0], type);
        }

        if (type.IsAbstract || type.IsArray || type == typeof(object) || type.IsPointer ||
            typeof(Delegate).IsAssignableFrom(type) || typeof(System.Collections.IEnumerable).IsAssignableFrom(type))
            throw new NotSupportedException($"请为 {type} 注册格式化器。");
        return new ObjectCodec<T>(context);
    }

    private static IBinaryFormatter<T> Construct<T>(Type definition, params Type[] arguments)
        => (IBinaryFormatter<T>)Activator.CreateInstance(definition.MakeGenericType(arguments))!;
}

internal sealed class OptionalCodec<T> : IBinaryFormatter<T?> where T : struct
{
    public void Serialize(ref BinaryWriter writer, T? value)
    {
        if (value.HasValue) writer.Write(value.Value);
        else writer.WriteNil();
    }

    public T? Deserialize(ref BinaryReader reader) => reader.TryReadNil() ? null : reader.Read<T>();
}

/// <summary>
/// 按枚举底层整数的符号和宽度读写 V2 值，保留未命名的枚举值。
/// </summary>
/// <typeparam name="T">已由内置格式化器入口确认的枚举类型。</typeparam>
internal sealed class EnumCodec<T> : IBinaryFormatter<T>
{
    /// <summary>
    /// 枚举底层的整数类型，决定同宽重解释所使用的数值类型。
    /// </summary>
    private static readonly TypeCode Code = Type.GetTypeCode(Enum.GetUnderlyingType(typeof(T)));

    /// <summary>
    /// 直接读取枚举的底层数值，按原有有符号或无符号标记写入。
    /// </summary>
    /// <param name="writer">载荷写入器。</param>
    /// <param name="value">待写入的枚举值。</param>
    public void Serialize(ref BinaryWriter writer, T value)
    {
        switch (Code)
        {
            case TypeCode.SByte: writer.WriteInt32(Unsafe.As<T, sbyte>(ref value)); break;
            case TypeCode.Byte: writer.WriteUInt32(Unsafe.As<T, byte>(ref value)); break;
            case TypeCode.Int16: writer.WriteInt32(Unsafe.As<T, short>(ref value)); break;
            case TypeCode.UInt16: writer.WriteUInt32(Unsafe.As<T, ushort>(ref value)); break;
            case TypeCode.Int32: writer.WriteInt32(Unsafe.As<T, int>(ref value)); break;
            case TypeCode.UInt32: writer.WriteUInt32(Unsafe.As<T, uint>(ref value)); break;
            case TypeCode.Int64: writer.WriteInt64(Unsafe.As<T, long>(ref value)); break;
            case TypeCode.UInt64: writer.WriteUInt64(Unsafe.As<T, ulong>(ref value)); break;
            default: throw new NotSupportedException($"不支持的枚举底层类型：{Code}。");
        }
    }

    /// <summary>
    /// 按底层类型检查整数范围，并直接填充同宽的枚举值。
    /// </summary>
    /// <param name="reader">载荷读取器。</param>
    /// <returns>还原的枚举值。</returns>
    public T Deserialize(ref BinaryReader reader)
    {
        T value = default!;
        switch (Code)
        {
            case TypeCode.SByte: Unsafe.As<T, sbyte>(ref value) = checked((sbyte)reader.ReadInt32()); break;
            case TypeCode.Byte: Unsafe.As<T, byte>(ref value) = checked((byte)reader.ReadUInt32()); break;
            case TypeCode.Int16: Unsafe.As<T, short>(ref value) = checked((short)reader.ReadInt32()); break;
            case TypeCode.UInt16: Unsafe.As<T, ushort>(ref value) = checked((ushort)reader.ReadUInt32()); break;
            case TypeCode.Int32: Unsafe.As<T, int>(ref value) = reader.ReadInt32(); break;
            case TypeCode.UInt32: Unsafe.As<T, uint>(ref value) = reader.ReadUInt32(); break;
            case TypeCode.Int64: Unsafe.As<T, long>(ref value) = reader.ReadInt64(); break;
            case TypeCode.UInt64: Unsafe.As<T, ulong>(ref value) = reader.ReadUInt64(); break;
            default: throw new NotSupportedException($"不支持的枚举底层类型：{Code}。");
        }
        return value;
    }
}
