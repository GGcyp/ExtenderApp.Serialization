using System.Collections.Frozen;

namespace ExtenderApp.Serialization;

internal sealed class KnownTypeCodec : IBinaryFormatter<Type?>
{
    private readonly FrozenDictionary<int, Type> _types;
    private readonly FrozenDictionary<Type, int> _ids;

    internal KnownTypeCodec(Dictionary<int, Type> types)
    {
        _types = types.ToFrozenDictionary();
        _ids = types.ToFrozenDictionary(pair => pair.Value, pair => pair.Key);
    }

    public void Serialize(ref BinaryWriter writer, Type? value)
    {
        if (value is null) { writer.WriteNil(); return; }
        if (!_ids.TryGetValue(value, out int id))
            throw new NotSupportedException($"未注册类型 {value}。");
        writer.WriteInt32(id);
    }

    public Type? Deserialize(ref BinaryReader reader)
    {
        if (reader.TryReadNil()) return null;
        return _types.TryGetValue(reader.ReadInt32(), out var type)
            ? type : throw new InvalidDataException("未知的类型编号。");
    }
}
