using System.Buffers;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>
/// 按契约编译整组成员，不预先展开子类型，允许 Node.Next 等递归模型。
/// </summary>
/// <typeparam name="T">契约对应的对象类型。</typeparam>
internal sealed class ObjectCodec<T> : IBinaryFormatter<T>
{
    private delegate void WriteObject(ref BinaryWriter writer, T instance);

    /// <summary>
    /// 按编号读取一个带标记的成员，或依次读取全部紧凑布局成员。
    /// </summary>
    /// <param name="reader">对象读取器。</param>
    /// <param name="item">接收成员值的对象。</param>
    /// <param name="id">当前字段编号，紧凑布局忽略此值。</param>
    /// <param name="seen">按契约成员索引排列的已读位图，紧凑布局传入空跨度。</param>
    private delegate void ReadMembers(ref BinaryReader reader, ref T item, int id, scoped Span<uint> seen);

    private readonly BinaryLayout _layout;
    private readonly int _memberCount;
    private readonly (int Index, int Id)[] _required;
    private readonly WriteObject _write;
    private readonly Func<T> _create;
    private readonly ReadMembers _read;

    internal ObjectCodec(SerializationContext context)
    {
        var type = typeof(T);
        if (!type.IsValueType && type.GetConstructor(Type.EmptyTypes) is null)
            throw new NotSupportedException($"{type} 需要公开无参构造函数或注册格式化器。");

        var contract = new ObjectContract(type);
        _layout = contract.Layout;
        _create = Expression.Lambda<Func<T>>(Expression.New(type)).Compile();
        _memberCount = contract.Members.Length;
        _required = contract.Members.Select((m, i) => (Member: m, Index: i))
            .Where(x => x.Member.Required).Select(x => (x.Index, x.Member.Id)).ToArray();
        (_write, _read) = Compile(context, contract);
    }

    // 这些标量的读写方法以 CLR 类型名结尾，且不会继续递归。用户注册始终优先。
    private static bool IsDirectScalar(SerializationContext context, Type type)
        => (type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) ||
            type == typeof(bool) || type == typeof(float) || type == typeof(double) || type == typeof(string))
           && !context.HasOverride(type);

    /// <summary>
    /// 编译契约的读写委托，并将每个带标记成员的连续索引固化到读取分支。
    /// </summary>
    /// <param name="context">用于判断自定义格式化器的序列化上下文。</param>
    /// <param name="contract">目标对象的成员契约。</param>
    /// <returns>对象写入委托和成员读取委托。</returns>
    private static (WriteObject, ReadMembers) Compile(SerializationContext context, ObjectContract contract)
    {
        var writer = Expression.Parameter(typeof(BinaryWriter).MakeByRefType());
        var reader = Expression.Parameter(typeof(BinaryReader).MakeByRefType());
        var source = Expression.Parameter(typeof(T));
        var item = Expression.Parameter(typeof(T).MakeByRefType());
        var field = Expression.Parameter(typeof(int));
        var seen = Expression.Parameter(typeof(Span<uint>));
        var writes = new List<Expression>();
        var reads = new List<Expression>();
        var cases = new List<SwitchCase>();
        bool tagged = contract.Layout == BinaryLayout.Tagged;

        for (int i = 0; i < contract.Members.Length; i++)
        {
            var member = contract.Members[i];
            var id = Expression.Constant(member.Id);
            if (tagged) writes.Add(Expression.Call(writer, nameof(BinaryWriter.WriteFieldId), null, id));

            var value = Expression.MakeMemberAccess(source, member.Member);
            Expression read;
            if (IsDirectScalar(context, member.Type))
            {
                writes.Add(Expression.Call(writer, "Write" + member.Type.Name, null, value));
                read = Expression.Block(Expression.Call(reader, nameof(BinaryReader.CheckDepth), null),
                    Expression.Call(reader, "Read" + member.Type.Name, null));
            }
            else
            {
                writes.Add(Expression.Call(writer, nameof(BinaryWriter.Write), [member.Type], value));
                read = Expression.Call(reader, nameof(BinaryReader.Read), [member.Type]);
            }

            var assign = Expression.Assign(Expression.MakeMemberAccess(item, member.Member), read);
            if (!tagged) reads.Add(assign);
            else
            {
                var mark = Expression.Call(typeof(ObjectCodec<T>), nameof(MarkSeen), null, seen, Expression.Constant(i), id);
                cases.Add(Expression.SwitchCase(Expression.Block(mark, assign, Expression.Empty()), id));
            }
        }

        if (tagged)
        {
            // 按实际字段编号分派，允许乱序、缺省和未知字段。
            reads.Add(Expression.Switch(field, Expression.Call(reader, nameof(BinaryReader.Skip), null), cases.ToArray()));
        }
        return (Expression.Lambda<WriteObject>(Expression.Block(writes), writer, source).Compile(),
            Expression.Lambda<ReadMembers>(Expression.Block(reads), reader, item, field, seen).Compile());
    }

    /// <summary>
    /// 标记当前成员，拒绝同一对象中的重复字段。
    /// </summary>
    /// <param name="seen">当前对象的已读位图。</param>
    /// <param name="index">成员在契约中的连续索引。</param>
    /// <param name="id">报告重复错误时使用的协议字段编号。</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkSeen(Span<uint> seen, int index, int id)
    {
        ref uint bits = ref seen[index >> 5];
        uint mask = 1u << (index & 31);
        if ((bits & mask) != 0) ThrowDuplicate(id);
        bits |= mask;
    }

    /// <summary>
    /// 报告重复字段，将异常消息构造留在错误路径上。
    /// </summary>
    /// <param name="id">重复的协议字段编号。</param>
    private static void ThrowDuplicate(int id) => throw new InvalidDataException($"重复字段 {id}。");

    public void Serialize(ref BinaryWriter writer, T value)
    {
        if (value is null) { writer.WriteNil(); return; }
        writer.WriteObjectHeader(_memberCount, _layout);
        if (_memberCount != 0) writer.CheckDepth();
        _write(ref writer, value);
    }

    /// <summary>
    /// 按契约布局读取对象，并检查带标记布局的重复字段及必填成员。
    /// </summary>
    /// <param name="reader">对象读取器。</param>
    /// <returns>读取的对象或空值。</returns>
    public T Deserialize(ref BinaryReader reader)
    {
        if (!typeof(T).IsValueType && reader.TryReadNil()) return default!;
        int count = reader.ReadObjectHeader(_layout);
        var item = _create();
        if (_layout == BinaryLayout.Compact)
        {
            if (count != _memberCount) throw new InvalidDataException("紧凑布局成员数量不匹配。");
            _read(ref reader, ref item, 0, default);
            return item;
        }

        // 保持每层最多 128 字节的栈空间，位图大小只取决于本地契约。
        int words = (_memberCount + 31) >> 5;
        if (words <= 32)
        {
            ReadTagged(ref reader, ref item, count, stackalloc uint[words]);
        }
        else
        {
            var rented = ArrayPool<uint>.Shared.Rent(words);
            try { ReadTagged(ref reader, ref item, count, rented.AsSpan(0, words)); }
            finally { ArrayPool<uint>.Shared.Return(rented); }
        }
        return item;
    }

    /// <summary>
    /// 初始化当前对象的位图，读取带标记的字段并验证必填成员。
    /// </summary>
    /// <param name="reader">对象读取器。</param>
    /// <param name="item">接收字段值的对象。</param>
    /// <param name="count">帧中声明的字段数量。</param>
    /// <param name="seen">由调用方提供的当前对象的位图空间。</param>
    private void ReadTagged(ref BinaryReader reader, ref T item, int count, scoped Span<uint> seen)
    {
        seen.Clear();
        for (int i = 0; i < count; i++)
            _read(ref reader, ref item, reader.ReadFieldId(), seen);
        foreach (var (index, id) in _required)
            if ((seen[index >> 5] & (1u << (index & 31))) == 0)
                throw new InvalidDataException($"缺少必填字段 {id}。");
    }
}
