using System.Buffers;
using ExtenderApp.Serialization.Formatters;

namespace ExtenderApp.Serialization;

/// <summary>独立的序列化环境。默认使用带帧头的 V2 协议。</summary>
public sealed class BinarySerialization
{
    private readonly SerializationContext? _context;
    private readonly BinaryFormatterResolver? _legacy;

    /// <summary>保留旧版解析器的无帧读写行为。新代码请使用 CreateDefault 或 CreateBuilder。</summary>
    public BinarySerialization(BinaryFormatterResolver binaryFormatterResolver)
        => _legacy = binaryFormatterResolver ?? throw new ArgumentNullException(nameof(binaryFormatterResolver));

    internal BinarySerialization(SerializationContext context, Action<BinaryFormatterStore>? legacyRead)
    {
        _context = context;
        if (legacyRead is not null) _legacy = CreateLegacyResolver(legacyRead);
    }

    private static BinaryFormatterResolver CreateLegacyResolver(Action<BinaryFormatterStore>? configure)
    {
        var store = BinaryFormatterStoreBootstrap.CreateStoreWithBuiltInFormatters();
        configure?.Invoke(store);
        return new BinaryFormatterResolver(store);
    }

    public static BinarySerialization CreateLegacy(Action<BinaryFormatterStore>? configure = null)
        => new(CreateLegacyResolver(configure));
    public static BinarySerialization CreateDefault() => new(SerializationContext.Default, null);
    public static SerializationBuilder CreateBuilder() => new();

    /// <summary>返回当前根类型的结构版本。0 表示没有 V2 结构版本包装。</summary>
    public int GetCurrentVersion<T>() => _context?.Get<T>().Current ?? 0;
    public bool CanReadVersion<T>(int version) => _context?.Get<T>().CanRead(version) == true;
    public bool CanWriteVersion<T>(int version) => _context?.Get<T>().CanWrite(version) == true;

    public byte[] Serialize<T>(T value) => Serialize(value, null);

    public byte[] Serialize<T>(T value, int? targetVersion)
    {
        // 内置字节块的帧长已知，直接填满结果数组，避免中间缓冲和第二次复制。
        if (typeof(T) == typeof(byte[]) && value is byte[] bytes && targetVersion is null &&
            _context is not null && _context.Get<T>().UsesBuiltin)
        {
            int size = 1 + BinaryWriter.VarSize((uint)bytes.Length) + bytes.Length;
            if (size > _context.Options.MaxPayloadBytes) throw new InvalidDataException("超过最大帧长度。");
            var frame = GC.AllocateUninitializedArray<byte>(Frame.Size + size);
            Frame.Write(frame, size);
            var writer = new BinaryWriter(_context, frame.AsSpan(Frame.Size));
            writer.WriteBytes(bytes);
            return frame;
        }

        var sequence = Encode(value, targetVersion);
        try
        {
            var header = _context is null ? 0 : Frame.Size;
            int length = sequence.Written;
            var result = GC.AllocateUninitializedArray<byte>(checked(length + header));
            if (header != 0) Frame.Write(result, length);
            sequence.WrittenSpan.CopyTo(result.AsSpan(header));
            return result;
        }
        finally { sequence.Dispose(); }
    }

    private PooledWriter Encode<T>(T value, int? target)
    {
        var sequence = _context is null ? new PooledWriter() : PooledWriter.Rent();
        try
        {
            if (_context is null)
            {
                CheckLegacyTarget(target);
                _legacy!.GetFormatter<T>().Serialize(sequence, value);
            }
            else
            {
                var writer = new BinaryWriter(_context, sequence);
                writer.WriteValue(value, target);
            }
            return sequence;
        }
        catch
        {
            sequence.Dispose();
            throw;
        }
    }

    private static void CheckLegacyTarget(int? target)
    {
        if (target.HasValue) throw new UnsupportedVersionException("旧版协议不支持指定 V2 结构版本。");
    }

    public void Serialize<T>(ref SpanWriter<byte> writer, T value) => Serialize(ref writer, value, null);

    public void Serialize<T>(ref SpanWriter<byte> writer, T value, int? targetVersion)
    {
        if (_context is null)
        {
            CheckLegacyTarget(targetVersion);
            _legacy!.GetFormatter<T>().Serialize(ref writer, value);
            return;
        }
        if (writer.Remaining < Frame.Size) throw new DestinationTooSmallException();
        var body = new BinaryWriter(_context, writer.UnwrittenSpan[Frame.Size..]);
        body.WriteValue(value, targetVersion);
        Frame.Write(writer.UnwrittenSpan, body.Written);
        writer.Advance(body.Written + Frame.Size);
    }

    public bool TrySerialize<T>(Span<byte> destination, T value, out int written, int? targetVersion = null)
    {
        if (_context is null)
        {
            var bytes = Serialize(value, targetVersion);
            bool fits = bytes.AsSpan().TryCopyTo(destination);
            written = fits ? bytes.Length : 0;
            return fits;
        }
        var writer = new SpanWriter<byte>(destination);
        try
        {
            Serialize(ref writer, value, targetVersion);
            written = writer.Consumed;
            return true;
        }
        catch (DestinationTooSmallException)
        {
            written = 0;
            return false;
        }
    }

    public void Serialize<T>(IBufferWriter<byte> writer, T value) => Serialize(writer, value, null);

    public void Serialize<T>(IBufferWriter<byte> writer, T value, int? targetVersion)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (_context is null)
        {
            CheckLegacyTarget(targetVersion);
            _legacy!.GetFormatter<T>().Serialize(writer, value);
            return;
        }
        // IBufferWriter.Advance 后不得回填已提交的头部。先在池中编码一次，再提交帧。
        var sequence = Encode(value, targetVersion);
        try
        {
            Frame.Write(writer.GetSpan(Frame.Size), sequence.Written);
            writer.Advance(Frame.Size);
            writer.Write(sequence.WrittenSpan);
        }
        finally { sequence.Dispose(); }
    }

    /// <summary>成功后池化缓冲区归调用方持有，使用完毕请 Dispose。</summary>
    public void Serialize<T>(T value, out IMemoryOwner<byte> buffer)
    {
        var sequence = Encode(value, null);
        try
        {
            int header = _context is null ? 0 : Frame.Size;
            int size = sequence.Written;
            var owner = MemoryPool<byte>.Shared.Rent(size + header);
            try
            {
                var destination = owner.Memory.Span[..(size + header)];
                if (header > 0) Frame.Write(destination, size);
                sequence.WrittenSpan.CopyTo(destination[header..]);
                buffer = new SlicedMemoryOwner(owner, size + header);
            }
            catch { owner.Dispose(); throw; }
        }
        finally { sequence.Dispose(); }
    }

    /// <summary>把租借内存切片为实际写入长度的所有者。</summary>
    private sealed class SlicedMemoryOwner(IMemoryOwner<byte> owner, int length) : IMemoryOwner<byte>
    {
        private IMemoryOwner<byte>? _owner = owner;
        private readonly int _length = length;

        public Memory<byte> Memory => _owner!.Memory.Slice(0, _length);

        public void Dispose()
        {
            var owner = _owner;
            _owner = null;
            owner?.Dispose();
        }
    }

    /// <summary>
    /// 完整读取一份 V2 数据，返回根类型迁移前的源结构版本。
    /// </summary>
    /// <typeparam name="T">目标根类型。</typeparam>
    /// <param name="data">恰好包含一个完整帧的数据。</param>
    /// <param name="sourceVersion">成功时为帧内根版本，无版本或读取失败时为空。</param>
    /// <returns>已按当前结构还原的值。</returns>
    public T Deserialize<T>(ReadOnlySpan<byte> data, out int? sourceVersion)
    {
        sourceVersion = null;
        if (_context is null) throw new NotSupportedException("旧协议没有 V2 根版本。");
        int length = Frame.Read(data, _context.Options.MaxPayloadBytes);
        if (data.Length - Frame.Size < length) throw new EndOfStreamException("帧尚未接收完整。");
        if (data.Length - Frame.Size != length) throw new InvalidDataException("单个值之后存在多余数据。");
        var body = new BinaryReader(_context, data[Frame.Size..]);
        var value = Decode<T>(ref body);
        if (body.RootVersion > 0) sourceVersion = body.RootVersion;
        return value;
    }

    /// <summary>
    /// 仅在完整消费分段输入中的唯一合法帧后交付源版本。
    /// </summary>
    /// <typeparam name="T">目标根类型。</typeparam>
    /// <param name="data">单个连续或分段帧。</param>
    /// <param name="sourceVersion">源根版本，无版本或读取失败时为空。</param>
    /// <returns>迁移后的业务值。</returns>
    public T Deserialize<T>(ReadOnlySequence<byte> data, out int? sourceVersion)
    {
        sourceVersion = null;
        if (data.IsSingleSegment) return Deserialize<T>(data.FirstSpan, out sourceVersion);
        if (_context is null) throw new NotSupportedException("旧协议没有 V2 根版本。");
        var cursor = new SequenceReader<byte>(data);
        var value = ReadFrame<T>(ref cursor, out int version);
        if (!cursor.End) throw new InvalidDataException("单个值之后存在多余数据。");
        if (version > 0) sourceVersion = version;
        return value;
    }

    /// <summary>
    /// 直接将单个 V2 字节串根值读入可复用缓冲区。
    /// </summary>
    /// <param name="data">完整帧。</param>
    /// <param name="destination">调用方拥有的可写内存。</param>
    /// <returns>有效字节长度。</returns>
    public int DeserializeBytes(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (_context is null) throw new NotSupportedException("仅支持 V2 帧。");
        int length = Frame.Read(data, _context.Options.MaxPayloadBytes);
        if (data.Length - Frame.Size != length) throw new InvalidDataException("需要单个完整帧。");
        var body = new BinaryReader(_context, data[Frame.Size..]);
        int count = body.ReadBytesTo(destination);
        if (body.Remaining != 0) throw new InvalidDataException("帧内存在未消费数据。");
        return count;
    }

    public T Deserialize<T>(ReadOnlySpan<byte> data)
    {
        if (_context is null) return DeserializeLegacy<T>(data);
        var reader = new SpanReader<byte>(data);
        var value = Deserialize<T>(ref reader);
        if (!reader.IsCompleted) throw new InvalidDataException("单个值之后存在多余数据。");
        return value;
    }

    /// <summary>仅用于来源明确的旧数据。V2 解析失败时不自动回退。</summary>
    public T DeserializeLegacy<T>(ReadOnlySpan<byte> data)
    {
        if (_legacy is null) throw new InvalidOperationException("请先使用 EnableLegacyRead 启用旧协议。");
        var reader = new SpanReader<byte>(data);
        var formatter = _legacy.GetFormatter<T>();
        var value = formatter is IBoundedLegacyFormatter<T> bounded
            ? bounded.DeserializeSingle(ref reader)
            : formatter.Deserialize(ref reader);
        if (!reader.IsCompleted) throw new InvalidDataException("旧版值之后存在多余数据。");
        return value;
    }

    public T Deserialize<T>(ref SpanReader<byte> reader)
    {
        if (_context is null) return _legacy!.GetFormatter<T>().Deserialize(ref reader);
        var span = reader.UnreadSpan;
        int size = Frame.Read(span, _context.Options.MaxPayloadBytes);
        if (span.Length - Frame.Size < size) throw new EndOfStreamException("帧尚未接收完整。");
        var body = new BinaryReader(_context, span.Slice(Frame.Size, size));
        var result = Decode<T>(ref body);
        reader.Advance(size + Frame.Size);
        return result;
    }

    /// <summary>
    /// 使用读取器副本解码一帧，仅在帧内数据恰好读完后提交位置。
    /// </summary>
    /// <typeparam name="T">要还原的根类型。</typeparam>
    /// <param name="reader">指向帧头的序列读取器，失败时保持原位置。</param>
    /// <returns>解码后的根值。</returns>
    public T Deserialize<T>(ref SequenceReader<byte> reader)
    {
        if (_context is null) return _legacy!.GetFormatter<T>().Deserialize(ref reader);
        return ReadFrame<T>(ref reader, out _);
    }

    /// <summary>
    /// 读取一帧并提交游标及根版本。
    /// </summary>
    /// <typeparam name="T">目标根类型。</typeparam>
    /// <param name="reader">帧读取位置。</param>
    /// <param name="version">编码中的根版本，无版本时为零。</param>
    /// <returns>解码的根对象。</returns>
    private T ReadFrame<T>(ref SequenceReader<byte> reader, out int version)
    {
        if (reader.Remaining < Frame.Size) throw new EndOfStreamException("帧头不完整。");
        Span<byte> header = stackalloc byte[Frame.Size];
        reader.TryCopyTo(header);
        int size = Frame.Read(header, _context!.Options.MaxPayloadBytes);
        if (reader.Remaining - Frame.Size < size) throw new EndOfStreamException("帧尚未接收完整。");
        var cursor = reader;
        cursor.Advance(Frame.Size);
        if (cursor.UnreadSpan.Length >= size)
        {
            var contiguous = new BinaryReader(_context, cursor.UnreadSpan[..size]);
            var value = Decode<T>(ref contiguous);
            version = contiguous.RootVersion;
            cursor.Advance(size);
            reader = cursor;
            return value;
        }

        // 直接沿用解码游标，避免为切片和提交位置分别遍历整条分段链。
        var body = new BinaryReader(_context, cursor, size);
        var result = Decode<T>(ref body);
        version = body.RootVersion;
        reader = body.SequenceCursor;
        return result;
    }

    private static T Decode<T>(ref BinaryReader body)
    {
        try
        {
            var value = body.Read<T>();
            if (body.Remaining != 0) throw new InvalidDataException("帧内存在未消费数据。");
            return value;
        }
        catch (OverflowException ex) { throw new InvalidDataException("数值超出类型范围。", ex); }
    }

    public BinaryReadStatus TryDeserialize<T>(ReadOnlySpan<byte> data, out T value, out int consumed)
    {
        value = default!;
        consumed = 0;
        var reader = new SpanReader<byte>(data);
        try
        {
            value = Deserialize<T>(ref reader);
            consumed = reader.Consumed;
            return BinaryReadStatus.Success;
        }
        catch (EndOfStreamException) { return BinaryReadStatus.NeedMoreData; }
        catch (UnsupportedVersionException) { return BinaryReadStatus.UnsupportedVersion; }
        catch (InvalidDataException) { return BinaryReadStatus.InvalidData; }
    }

    public long GetLength<T>(T value) => GetLength(value, null);

    public long GetLength<T>(T value, int? targetVersion)
    {
        if (_context is null)
        {
            CheckLegacyTarget(targetVersion);
            return _legacy!.GetFormatter<T>().GetLength(value);
        }
        var counter = new BinaryWriter(_context, output: null);
        counter.WriteValue(value, targetVersion);
        return counter.Written + Frame.Size;
    }

    /// <summary>旧 API 的长度提示。V2 返回最小帧长，精确长度请使用 GetLength。</summary>
    public long GetDefaulLength<T>() => _context is null ? _legacy!.GetFormatter<T>().DefaultLength : Frame.Size + 1;

    public bool TryGetFormatter<T>(out BinaryFormatter<T> formatter)
    {
        try
        {
            if (_context is null) formatter = _legacy!.GetFormatter<T>();
            else
            {
                _context.Get<T>();
                formatter = new FrameFormatter<T>(this);
            }
            return true;
        }
        catch (NotSupportedException) { formatter = null!; return false; }
    }

    private sealed class FrameFormatter<T>(BinarySerialization serializer) : BinaryFormatter<T>
    {
        public override int DefaultLength => Frame.Size + 1;
        public override void Serialize(ref SpanWriter<byte> writer, T value) => serializer.Serialize(ref writer, value);
        public override void Serialize(IBufferWriter<byte> writer, T value) => serializer.Serialize(writer, value);
        public override T Deserialize(ref SpanReader<byte> reader) => serializer.Deserialize<T>(ref reader);
        public override T Deserialize(ref SequenceReader<byte> reader) => serializer.Deserialize<T>(ref reader);
        public override long GetLength(T value) => serializer.GetLength(value);
    }
}
