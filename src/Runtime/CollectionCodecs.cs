using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

internal sealed class SequenceCodec<T, TCollection> : IBinaryFormatter<TCollection>
    where TCollection : class, IEnumerable<T>
{
    public void Serialize(ref BinaryWriter writer, TCollection value)
    {
        if (value is null) { writer.WriteNil(); return; }
        int count = value.Count();
        writer.WriteArrayHeader(count);
        foreach (var item in value) writer.Write(item);
    }

    public TCollection Deserialize(ref BinaryReader reader)
    {
        if (reader.TryReadNil()) return null!;
        var count = reader.ReadArrayHeader();
        var type = typeof(TCollection);
        if (type == typeof(T[]) || type == typeof(Stack<T>))
        {
            var items = new T[count];
            for (int i = 0; i < count; i++) items[i] = reader.Read<T>();
            if (type == typeof(T[])) return (TCollection)(object)items;
            // Stack 枚举从栈顶开始，构造时要从栈底压入。
            Array.Reverse(items);
            return (TCollection)(object)new Stack<T>(items);
        }
        if (type == typeof(Queue<T>))
        {
            var queue = new Queue<T>(count);
            for (int i = 0; i < count; i++) queue.Enqueue(reader.Read<T>());
            return (TCollection)(object)queue;
        }
        ICollection<T> collection = type == typeof(List<T>) ? new List<T>(count)
            : type == typeof(LinkedList<T>) ? new LinkedList<T>()
            : type == typeof(HashSet<T>) ? new HashSet<T>(count)
            : type == typeof(SortedSet<T>) ? new SortedSet<T>()
            : new ValueOrList<T>(count);
        for (int i = 0; i < count; i++) collection.Add(reader.Read<T>());
        if (collection.Count != count)
            throw new InvalidDataException("Set elements are not distinct under the default comparer.");
        return (TCollection)collection;
    }
}

internal sealed class MemoryCodec<T> : IBinaryFormatter<Memory<T>>, IBinaryFormatter<ReadOnlyMemory<T>>
{
    private static void Write(ref BinaryWriter writer, ReadOnlySpan<T> items)
    {
        writer.WriteArrayHeader(items.Length);
        foreach (var item in items) writer.Write(item);
    }

    private static T[] Read(ref BinaryReader reader)
    {
        var items = new T[reader.ReadArrayHeader()];
        for (int i = 0; i < items.Length; i++) items[i] = reader.Read<T>();
        return items;
    }

    public void Serialize(ref BinaryWriter writer, Memory<T> value) => Write(ref writer, value.Span);
    public void Serialize(ref BinaryWriter writer, ReadOnlyMemory<T> value) => Write(ref writer, value.Span);
    Memory<T> IBinaryFormatter<Memory<T>>.Deserialize(ref BinaryReader reader) => Read(ref reader);
    ReadOnlyMemory<T> IBinaryFormatter<ReadOnlyMemory<T>>.Deserialize(ref BinaryReader reader) => Read(ref reader);
}

internal sealed class MapCodec<TKey, TValue, TMap> : IBinaryFormatter<TMap>
    where TKey : notnull where TMap : class, IDictionary<TKey, TValue>, new()
{
    public void Serialize(ref BinaryWriter writer, TMap value)
    {
        if (value is null) { writer.WriteNil(); return; }
        int count = value.Count;
        writer.WriteMapHeader(count);
        foreach (var pair in value)
        {
            writer.Write(pair.Key);
            writer.Write(pair.Value);
            count--;
        }
        if (count != 0) throw new InvalidOperationException("序列化期间字典大小发生变化。");
    }

    public TMap Deserialize(ref BinaryReader reader)
    {
        if (reader.TryReadNil()) return null!;
        int count = reader.ReadMapHeader();
        var map = new TMap();
        for (int i = 0; i < count; i++)
        {
            var key = reader.Read<TKey>();
            if (key is null || !map.TryAdd(key, reader.Read<TValue>()))
                throw new InvalidDataException("字典的键为空或重复。");
        }
        return map;
    }
}
