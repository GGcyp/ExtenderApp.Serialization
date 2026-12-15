using System.Buffers;

namespace ExtenderApp.Serialization;

/// <summary>共享默认配置。自定义注册请使用 CreateBuilder 创建独立实例。</summary>
public static class BinarySerializer
{
    public static BinarySerialization Default { get; } = BinarySerialization.CreateDefault();
    public static SerializationBuilder CreateBuilder() => BinarySerialization.CreateBuilder();

    public static byte[] Serialize<T>(T value, int? targetVersion = null) => Default.Serialize(value, targetVersion);
    public static void Serialize<T>(ref SpanWriter<byte> writer, T value, int? targetVersion = null)
        => Default.Serialize(ref writer, value, targetVersion);
    public static void Serialize<T>(IBufferWriter<byte> writer, T value, int? targetVersion = null)
        => Default.Serialize(writer, value, targetVersion);
    public static void Serialize<T>(T value, out IMemoryOwner<byte> buffer) => Default.Serialize(value, out buffer);
    public static T Deserialize<T>(ReadOnlySpan<byte> data) => Default.Deserialize<T>(data);
    public static T Deserialize<T>(ref SpanReader<byte> reader) => Default.Deserialize<T>(ref reader);
    public static T Deserialize<T>(ref SequenceReader<byte> reader) => Default.Deserialize<T>(ref reader);
    public static long GetLength<T>(T value, int? targetVersion = null) => Default.GetLength(value, targetVersion);
    public static bool TrySerialize<T>(Span<byte> destination, T value, out int written, int? targetVersion = null)
        => Default.TrySerialize(destination, value, out written, targetVersion);
    public static BinaryReadStatus TryDeserialize<T>(ReadOnlySpan<byte> data, out T value, out int consumed)
        => Default.TryDeserialize(data, out value, out consumed);
}
