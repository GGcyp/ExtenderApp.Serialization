using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

// 同一容器的元素处于同一深度。非空时才解析一次元素类型，独立版本仍按元素处理。
internal static class SequenceItems<T>
{
    internal static void Write(ref BinaryWriter writer, List<T> items)
    {
        int count = items.Count;
        writer.WriteArrayHeader(count);
        if (count == 0) return;
        writer.EnterDepth();
        try
        {
            var plan = writer.Plan<T>();
            // 仅内置整数不会回调用户代码，其他类型保留枚举器的修改检测。
            if (typeof(T) == typeof(int) && plan.UsesBuiltin)
            {
                writer.WriteInt32Items(CollectionsMarshal.AsSpan((List<int>)(object)items));
                return;
            }
            // List<T> 的具体枚举器是值类型，无堆分配且能检测序列化期间的修改。
            foreach (var item in items) writer.WriteElement(plan, item);
        }
        finally { writer.ExitDepth(); }
    }

    internal static void Write(ref BinaryWriter writer, ReadOnlySpan<T> items)
    {
        writer.WriteArrayHeader(items.Length);
        if (items.IsEmpty) return;
        writer.EnterDepth();
        try
        {
            var plan = writer.Plan<T>();
            if (typeof(T) == typeof(int) && plan.UsesBuiltin)
            {
                // 类型相同，仅还原泛型 Span 的实际元素类型，不改变内存布局。
                ref int first = ref Unsafe.As<T, int>(ref MemoryMarshal.GetReference(items));
                writer.WriteInt32Items(MemoryMarshal.CreateReadOnlySpan(ref first, items.Length));
                return;
            }
            foreach (var item in items) writer.WriteElement(plan, item);
        }
        finally { writer.ExitDepth(); }
    }

    internal static void Read(ref BinaryReader reader, Span<T> items)
    {
        if (items.IsEmpty) return;
        reader.EnterDepth();
        try
        {
            var plan = reader.Plan<T>();
            if (typeof(T) == typeof(int) && plan.UsesBuiltin)
            {
                ref T first = ref MemoryMarshal.GetReference(items);
                ref int integers = ref Unsafe.As<T, int>(ref first);
                for (int i = 0; i < items.Length; i++) Unsafe.Add(ref integers, i) = reader.ReadInt32();
                return;
            }
            for (int i = 0; i < items.Length; i++) items[i] = reader.ReadElement(plan);
        }
        finally { reader.ExitDepth(); }
    }
}

internal sealed class SequenceCodec<T, TCollection> : IBinaryFormatter<TCollection>
    where TCollection : class, IEnumerable<T>
{
    public void Serialize(ref BinaryWriter writer, TCollection value)
    {
        if (value is null) { writer.WriteNil(); return; }
        if (value is T[] array)
        {
            SequenceItems<T>.Write(ref writer, array);
            return;
        }
        if (value is List<T> list && value.GetType() == typeof(List<T>))
        {
            SequenceItems<T>.Write(ref writer, list);
            return;
        }

        int count = value.Count();
        writer.WriteArrayHeader(count);
        if (count == 0) return;
        writer.EnterDepth();
        try
        {
            var plan = writer.Plan<T>();
            foreach (var item in value) writer.WriteElement(plan, item);
        }
        finally { writer.ExitDepth(); }
    }

    public TCollection Deserialize(ref BinaryReader reader)
    {
        if (reader.TryReadNil()) return null!;
        int count = reader.ReadArrayHeader();
        var type = typeof(TCollection);
        if (type == typeof(T[]) || type == typeof(Stack<T>))
        {
            var items = new T[count];
            SequenceItems<T>.Read(ref reader, items);
            if (type == typeof(T[])) return (TCollection)(object)items;
            // Stack 枚举从栈顶开始，构造时要从栈底压入。
            Array.Reverse(items);
            return (TCollection)(object)new Stack<T>(items);
        }
        if (type == typeof(List<T>))
        {
            var list = new List<T>(count);
            CollectionsMarshal.SetCount(list, count);
            SequenceItems<T>.Read(ref reader, CollectionsMarshal.AsSpan(list));
            return (TCollection)(object)list;
        }

        if (count != 0) reader.EnterDepth();
        try
        {
            var plan = count == 0 ? null : reader.Plan<T>();
            if (type == typeof(Queue<T>))
            {
                var queue = new Queue<T>(count);
                for (int i = 0; i < count; i++) queue.Enqueue(reader.ReadElement(plan!));
                return (TCollection)(object)queue;
            }
            ICollection<T> collection = type == typeof(LinkedList<T>) ? new LinkedList<T>()
                : type == typeof(HashSet<T>) ? new HashSet<T>(count)
                : type == typeof(SortedSet<T>) ? new SortedSet<T>()
                : new ValueOrList<T>(count);
            for (int i = 0; i < count; i++) collection.Add(reader.ReadElement(plan!));
            if (collection.Count != count)
                throw new InvalidDataException("Set elements are not distinct under the default comparer.");
            return (TCollection)collection;
        }
        finally { if (count != 0) reader.ExitDepth(); }
    }
}

internal sealed class MemoryCodec<T> : IBinaryFormatter<Memory<T>>, IBinaryFormatter<ReadOnlyMemory<T>>
{
    private static T[] Read(ref BinaryReader reader)
    {
        var items = new T[reader.ReadArrayHeader()];
        SequenceItems<T>.Read(ref reader, items);
        return items;
    }

    public void Serialize(ref BinaryWriter writer, Memory<T> value) => SequenceItems<T>.Write(ref writer, value.Span);
    public void Serialize(ref BinaryWriter writer, ReadOnlyMemory<T> value) => SequenceItems<T>.Write(ref writer, value.Span);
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
        if (count == 0) return;
        writer.EnterDepth();
        try
        {
            var keys = writer.Plan<TKey>();
            var values = writer.Plan<TValue>();
            if (value is Dictionary<TKey, TValue> dictionary && value.GetType() == typeof(Dictionary<TKey, TValue>))
            {
                foreach (var pair in dictionary) WritePair(ref writer, pair);
            }
            else
            {
                foreach (var pair in value) WritePair(ref writer, pair);
            }
            if (count != 0) throw new InvalidOperationException("序列化期间字典大小发生变化。");

            void WritePair(ref BinaryWriter output, KeyValuePair<TKey, TValue> pair)
            {
                output.WriteElement(keys, pair.Key);
                output.WriteElement(values, pair.Value);
                count--;
            }
        }
        finally { writer.ExitDepth(); }
    }

    public TMap Deserialize(ref BinaryReader reader)
    {
        if (reader.TryReadNil()) return null!;
        int count = reader.ReadMapHeader();
        var map = new TMap();
        if (count == 0) return map;
        reader.EnterDepth();
        try
        {
            var keys = reader.Plan<TKey>();
            var values = reader.Plan<TValue>();
            for (int i = 0; i < count; i++)
            {
                var key = reader.ReadElement(keys);
                if (key is null || !map.TryAdd(key, reader.ReadElement(values)))
                    throw new InvalidDataException("字典的键为空或重复。");
            }
            return map;
        }
        finally { reader.ExitDepth(); }
    }
}
