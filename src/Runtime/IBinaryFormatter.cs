namespace ExtenderApp.Serialization;

/// <summary>读写一个自描述值。实例在同一序列化环境中共享，必须支持并发调用。</summary>
public interface IBinaryFormatter<T>
{
    void Serialize(ref BinaryWriter writer, T value);
    T Deserialize(ref BinaryReader reader);
}

/// <summary>读写时通过 reader.Version 或 writer.Version 获取实际结构版本。</summary>
public interface IVersionFormatter<T> : IBinaryFormatter<T>
{
    int Version { get; }
    bool CanRead(int version) => version == Version;
    bool CanWrite(int version) => version == Version;
}

public sealed class UnsupportedVersionException(string message) : NotSupportedException(message);

public enum BinaryReadStatus { Success, NeedMoreData, InvalidData, UnsupportedVersion }

public sealed record SerializationOptions
{
    public int MaxDepth { get; init; } = 64;
    public int MaxCollectionCount { get; init; } = 1_000_000;
    public int MaxPayloadBytes { get; init; } = 64 * 1024 * 1024;
}
