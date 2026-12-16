using System.Collections.Concurrent;
using System.Net;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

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
        Add<Version?>((ref BinaryWriter w, Version? v) => w.WriteString(v?.ToString()), (ref BinaryReader r) =>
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
        Add<IPEndPoint?>((ref BinaryWriter w, IPEndPoint? v) => w.WriteString(v?.ToString()), (ref BinaryReader r) =>
            r.ReadString() is not { } s ? null : IPEndPoint.TryParse(s, out var v) ? v : throw new InvalidDataException());
        return result;
    }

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

internal sealed class EnumCodec<T> : IBinaryFormatter<T>
{
    private static readonly Type Underlying = Enum.GetUnderlyingType(typeof(T));
    private static readonly bool Signed = Type.GetTypeCode(Underlying) is
        TypeCode.SByte or TypeCode.Int16 or TypeCode.Int32 or TypeCode.Int64;

    public void Serialize(ref BinaryWriter writer, T value)
    {
        if (Signed) writer.WriteInt64(Convert.ToInt64(value));
        else writer.WriteUInt64(Convert.ToUInt64(value));
    }

    public T Deserialize(ref BinaryReader reader)
    {
        object value = Signed ? (object)reader.ReadInt64() : reader.ReadUInt64();
        return (T)Enum.ToObject(typeof(T), Convert.ChangeType(value, Underlying));
    }
}
