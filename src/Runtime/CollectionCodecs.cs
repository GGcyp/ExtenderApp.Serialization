using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>
/// 在同一深度读写连续集合，非空时只解析一次元素类型。
/// </summary>
/// <typeparam name="T">集合元素类型。</typeparam>
internal static class SequenceItems<T>
{
    /// <summary>
    /// 仅对使用内置编码的四种整数启用批量读写。
    /// </summary>
    /// <param name="plan">当前上下文的元素编码计划。</param>
    /// <returns>可以省去逐项格式化器调用时返回真。</returns>
    private static bool IsBuiltinInteger(VersionPlan<T> plan)
        => (typeof(T) == typeof(int) || typeof(T) == typeof(uint) ||
            typeof(T) == typeof(long) || typeof(T) == typeof(ulong)) && plan.UsesBuiltin;

    /// <summary>
    /// 写入列表，用户格式化器仍使用可检测列表变动的枚举器。
    /// </summary>
    /// <param name="writer">当前写入器。</param>
    /// <param name="items">待写入的列表。</param>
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
            if (IsBuiltinInteger(plan))
            {
                writer.WriteIntegerItems<T>(CollectionsMarshal.AsSpan(items));
                return;
            }
            // List<T> 的具体枚举器是值类型，无堆分配且能检测序列化期间的修改。
            foreach (var item in items) writer.WriteElement(plan, item);
        }
        finally { writer.ExitDepth(); }
    }

    /// <summary>
    /// 写入数组或内存片段中的元素。
    /// </summary>
    /// <param name="writer">当前写入器。</param>
    /// <param name="items">待写入的连续元素。</param>
    internal static void Write(ref BinaryWriter writer, ReadOnlySpan<T> items)
    {
        writer.WriteArrayHeader(items.Length);
        if (items.IsEmpty) return;
        writer.EnterDepth();
        try
        {
            var plan = writer.Plan<T>();
            if (IsBuiltinInteger(plan))
            {
                writer.WriteIntegerItems(items);
                return;
            }
            foreach (var item in items) writer.WriteElement(plan, item);
        }
        finally { writer.ExitDepth(); }
    }

    /// <summary>
    /// 将元素直接读入结果区，分段输入中的内置整数按段读取。
    /// </summary>
    /// <param name="reader">当前读取器。</param>
    /// <param name="items">接收元素的目标区。</param>
    internal static void Read(ref BinaryReader reader, Span<T> items)
    {
        if (items.IsEmpty) return;
        reader.EnterDepth();
        try
        {
            var plan = reader.Plan<T>();
            if (IsBuiltinInteger(plan))
            {
                if (reader.IsSegmented)
                {
                    reader.ReadSegmentedIntegerItems(items);
                    return;
                }
                // 类型判断在泛型实例化时可折叠，各分支只访问相同类型的目标元素。
                foreach (ref T item in items)
                {
                    if (typeof(T) == typeof(int)) Unsafe.As<T, int>(ref item) = reader.ReadInt32();
                    else if (typeof(T) == typeof(uint)) Unsafe.As<T, uint>(ref item) = reader.ReadUInt32();
                    else if (typeof(T) == typeof(long)) Unsafe.As<T, long>(ref item) = reader.ReadInt64();
                    else Unsafe.As<T, ulong>(ref item) = reader.ReadUInt64();
                }
                return;
            }
            for (int i = 0; i < items.Length; i++) items[i] = reader.ReadElement(plan);
        }
        finally { reader.ExitDepth(); }
    }
}

/// <summary>
/// 按原有枚举顺序读写 V2 序列集合。
/// </summary>
/// <typeparam name="T">元素类型。</typeparam>
/// <typeparam name="TCollection">集合类型。</typeparam>
internal sealed class SequenceCodec<T, TCollection> : IBinaryFormatter<TCollection>
    where TCollection : class, IEnumerable<T>
{
    /// <summary>
    /// 写入集合头和元素，使用具体集合的值类型枚举器避免装箱。
    /// </summary>
    /// <param name="writer">载荷写入器。</param>
    /// <param name="value">待写入的集合。</param>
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
            // 派生类型可能重新实现接口枚举，只有确切的内置类型可以直接遍历。
            var type = value.GetType();
            if (type == typeof(Queue<T>))
            {
                WriteItems(ref writer, plan, ((Queue<T>)(object)value).GetEnumerator());
            }
            else if (type == typeof(Stack<T>))
            {
                WriteItems(ref writer, plan, ((Stack<T>)(object)value).GetEnumerator());
            }
            else if (type == typeof(LinkedList<T>))
            {
                WriteItems(ref writer, plan, ((LinkedList<T>)(object)value).GetEnumerator());
            }
            else if (type == typeof(HashSet<T>))
            {
                WriteItems(ref writer, plan, ((HashSet<T>)(object)value).GetEnumerator());
            }
            else if (type == typeof(SortedSet<T>))
            {
                WriteItems(ref writer, plan, ((SortedSet<T>)(object)value).GetEnumerator());
            }
            else if (type == typeof(ValueOrList<T>))
            {
                var items = (ValueOrList<T>)(object)value;
                // 与原迭代器一致，单值只写一次，列表按当前顺序读取。
                if (count == 1) writer.WriteElement(plan, items[0]);
                else
                {
                    for (int i = 0; i < items.Count; i++) writer.WriteElement(plan, items[i]);
                }
            }
            else
            {
                foreach (var item in value) writer.WriteElement(plan, item);
            }
        }
        finally { writer.ExitDepth(); }
    }

    /// <summary>
    /// 通过值类型枚举器保留集合的修改检测，每个集合只判断一次元素是否独立版本化。
    /// </summary>
    /// <typeparam name="TEnumerator">集合的具体枚举器类型。</typeparam>
    /// <param name="writer">载荷写入器。</param>
    /// <param name="plan">当前实例的元素编码计划。</param>
    /// <param name="items">尚未开始遍历的枚举器。</param>
    private static void WriteItems<TEnumerator>(ref BinaryWriter writer, VersionPlan<T> plan, TEnumerator items)
        where TEnumerator : struct, IEnumerator<T>
    {
        try
        {
            if (plan.Independent)
            {
                while (items.MoveNext()) plan.Write(ref writer, items.Current, null);
            }
            else
            {
                var body = plan.Body;
                while (items.MoveNext()) writer.WriteBody(body, items.Current);
            }
        }
        finally { items.Dispose(); }
    }

    /// <summary>
    /// 按集合类型还原元素，保留序列的枚举顺序。
    /// </summary>
    /// <param name="reader">当前集合的读取器。</param>
    /// <returns>按声明类型创建的集合或空引用。</returns>
    public TCollection Deserialize(ref BinaryReader reader)
    {
        if (reader.TryReadNil()) return null!;
        int count = reader.ReadArrayHeader();
        var type = typeof(TCollection);
        if (type == typeof(T[]))
        {
            var items = new T[count];
            SequenceItems<T>.Read(ref reader, items);
            return (TCollection)(object)items;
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
            if (type == typeof(Stack<T>))
            {
                if (count == 0) return (TCollection)(object)new Stack<T>();
                if (typeof(T) == typeof(int) && count < 16 && plan!.UsesBuiltin)
                    return (TCollection)(object)ReadSmallInt32Stack(ref reader, count);
                return (TCollection)(object)ReadStack(ref reader, count, plan!);
            }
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

    /// <summary>
    /// 在 64 字节栈空间内还原小型整数栈，避免租还数组。
    /// </summary>
    /// <param name="reader">内置整数读取器。</param>
    /// <param name="count">待还原的元素数量，范围为 1 至 15。</param>
    /// <returns>按帧内顺序弹出整数的栈。</returns>
    private static Stack<int> ReadSmallInt32Stack(ref BinaryReader reader, int count)
    {
        Span<int> buffer = stackalloc int[16];
        for (int i = count - 1; i >= 0; i--) buffer[i] = reader.ReadInt32();
        var stack = new Stack<int>(count);
        for (int i = 0; i < count; i++) stack.Push(buffer[i]);
        return stack;
    }

    /// <summary>
    /// 按栈顶到栈底的协议顺序读取非空栈，从缓冲区末端向前填充，省去整体反转。
    /// </summary>
    /// <param name="reader">栈元素读取器。</param>
    /// <param name="count">集合头中已校验的元素数量，至少为一。</param>
    /// <param name="plan">当前上下文的栈元素解码计划。</param>
    /// <returns>独立持有元素且弹出顺序与帧内顺序相同的栈。</returns>
    private static Stack<T> ReadStack(ref BinaryReader reader, int count, VersionPlan<T> plan)
    {
        if (count == 1)
        {
            var single = new Stack<T>(1);
            single.Push(reader.ReadElement(plan));
            return single;
        }

        var items = ArrayPool<T>.Shared.Rent(count);
        try
        {
            if (typeof(T) == typeof(int) && plan.UsesBuiltin)
            {
                var integers = ((int[])(object)items).AsSpan(0, count);
                for (int i = integers.Length - 1; i >= 0; i--) integers[i] = reader.ReadInt32();
            }
            else
            {
                var elements = items.AsSpan(0, count);
                for (int i = elements.Length - 1; i >= 0; i--) elements[i] = reader.ReadElement(plan);
            }

            if (count < 16)
            {
                // 短栈直接压入，避免为传递数组片段而装箱。
                var stack = new Stack<T>(count);
                for (int i = 0; i < count; i++) stack.Push(items[i]);
                return stack;
            }

            // 构造函数批量复制有效区间，返回的栈不持有池中数组。
            return items.Length == count
                ? new Stack<T>(items)
                : new Stack<T>(new ArraySegment<T>(items, 0, count));
        }
        finally { ArrayPool<T>.Shared.Return(items, RuntimeHelpers.IsReferenceOrContainsReferences<T>()); }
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

/// <summary>
/// 以键值对序列读写 V2 字典。
/// </summary>
/// <typeparam name="TKey">键类型。</typeparam>
/// <typeparam name="TValue">值类型。</typeparam>
/// <typeparam name="TMap">字典类型。</typeparam>
internal sealed class MapCodec<TKey, TValue, TMap> : IBinaryFormatter<TMap>
    where TKey : notnull where TMap : class, IDictionary<TKey, TValue>, new()
{
    /// <summary>
    /// 判断有序列表的键或值能否由内置标量编码直接写入，期间不会回调用户代码。
    /// </summary>
    /// <typeparam name="T">键或值的声明类型。</typeparam>
    /// <param name="plan">当前上下文中的编码计划。</param>
    /// <returns>可以安全省略枚举器的修改检测时返回真。</returns>
    private static bool CanWriteByIndex<T>(VersionPlan<T> plan)
        => plan.UsesBuiltin && (typeof(T).IsPrimitive || typeof(T).IsEnum ||
            typeof(T) == typeof(string) || typeof(T) == typeof(byte[]) || typeof(T) == typeof(decimal) ||
            typeof(T) == typeof(DateTime) || typeof(T) == typeof(TimeSpan) ||
            typeof(T) == typeof(Guid) || typeof(T) == typeof(Version));

    /// <summary>
    /// 按字典的枚举顺序写入键值对，并核对写入数量。
    /// </summary>
    /// <param name="writer">载荷写入器。</param>
    /// <param name="value">待写入的字典。</param>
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
            else if (value is SortedDictionary<TKey, TValue> sorted && value.GetType() == typeof(SortedDictionary<TKey, TValue>))
            {
                foreach (var pair in sorted) WritePair(ref writer, pair);
            }
            else if (value is SortedList<TKey, TValue> list && value.GetType() == typeof(SortedList<TKey, TValue>) &&
                CanWriteByIndex(keys) && CanWriteByIndex(values))
            {
                // SortedList 的枚举器会装箱。可能重入的编码仍走枚举器，以检测数量不变的修改。
                for (int i = 0; i < list.Count; i++)
                    WritePair(ref writer, new(list.GetKeyAtIndex(i), list.GetValueAtIndex(i)));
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

    /// <summary>
    /// 根据已校验的条目数初始化字典，通过插入操作检测重复键，避免有序字典预先查找。
    /// </summary>
    /// <param name="reader">载荷读取器。</param>
    /// <returns>按声明类型还原的字典，空引用标记对应空引用。</returns>
    public TMap Deserialize(ref BinaryReader reader)
    {
        if (reader.TryReadNil()) return null!;
        int count = reader.ReadMapHeader();
        if (count == 0)
        {
            // 空字典不解析元素计划，普通字典直接构造且不分配桶数组。
            return typeof(TMap) == typeof(Dictionary<TKey, TValue>)
                ? (TMap)(object)new Dictionary<TKey, TValue>()
                : new TMap();
        }
        reader.EnterDepth();
        try
        {
            var keys = reader.Plan<TKey>();
            var values = reader.Plan<TValue>();
            if (typeof(TMap) == typeof(Dictionary<TKey, TValue>))
            {
                var dictionary = new Dictionary<TKey, TValue>(count);
                for (int i = 0; i < count; i++)
                {
                    var key = reader.ReadElement(keys);
                    if (key is null || !dictionary.TryAdd(key, reader.ReadElement(values)))
                        throw new InvalidDataException("字典的键为空或重复。");
                }
                return (TMap)(object)dictionary;
            }
            if (typeof(TMap) == typeof(ConcurrentDictionary<TKey, TValue>))
            {
                var concurrent = new ConcurrentDictionary<TKey, TValue>(Environment.ProcessorCount, count);
                for (int i = 0; i < count; i++)
                {
                    var key = reader.ReadElement(keys);
                    if (key is null || !concurrent.TryAdd(key, reader.ReadElement(values)))
                        throw new InvalidDataException("字典的键为空或重复。");
                }
                return (TMap)(object)concurrent;
            }

            // SortedDictionary 按节点分配，没有初始容量参数。
            var map = typeof(TMap) == typeof(SortedList<TKey, TValue>)
                ? (TMap)(object)new SortedList<TKey, TValue>(count)
                : new TMap();
            for (int i = 0; i < count; i++)
            {
                var key = reader.ReadElement(keys);
                if (key is null) throw new InvalidDataException("字典的键为空或重复。");
                var value = reader.ReadElement(values);
                // 仅在插入失败时确认重复键，保留比较器自身抛出的其他异常。
                try { map.Add(key, value); }
                catch (ArgumentException) when (map.ContainsKey(key))
                {
                    throw new InvalidDataException("字典的键为空或重复。");
                }
            }
            return map;
        }
        finally { reader.ExitDepth(); }
    }
}
