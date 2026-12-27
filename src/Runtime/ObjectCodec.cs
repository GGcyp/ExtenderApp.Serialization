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
    /// 读取对象的全部成员，优先按契约顺序读取。
    /// </summary>
    /// <param name="reader">对象读取器。</param>
    /// <param name="item">接收成员值的对象。</param>
    /// <param name="count">帧中声明的成员数量。</param>
    /// <param name="seen">按契约成员索引排列的已读位图，紧凑布局传入空跨度。</param>
    /// <returns>是否已按契约顺序读完全部成员，无需再核对必填项。</returns>
    private delegate bool ReadMembers(ref BinaryReader reader, ref T item, int count, scoped Span<uint> seen);

    private readonly BinaryLayout _layout;
    private readonly int _memberCount;
    /// <summary>
    /// 带标记布局按编号分派后需要核对的必填成员。
    /// </summary>
    private readonly (int Index, int Id)[] _required;
    private readonly WriteObject _write;
    private readonly Func<T> _create;
    /// <summary>
    /// 根据对象布局编译的整组成员读取委托。
    /// </summary>
    private readonly ReadMembers _read;

    /// <summary>
    /// 解析对象契约，编译读写委托并提取带标记布局的必填项。
    /// </summary>
    /// <param name="context">当前序列化上下文。</param>
    internal ObjectCodec(SerializationContext context)
    {
        var type = typeof(T);
        if (!type.IsValueType && type.GetConstructor(Type.EmptyTypes) is null)
            throw new NotSupportedException($"{type} 需要公开无参构造函数或注册格式化器。");

        var contract = new ObjectContract(type);
        _layout = contract.Layout;
        _create = Expression.Lambda<Func<T>>(Expression.New(type)).Compile();
        _memberCount = contract.Members.Length;
        _required = _layout == BinaryLayout.Tagged
            ? contract.Members.Select((m, i) => (Member: m, Index: i))
                .Where(x => x.Member.Required).Select(x => (x.Index, x.Member.Id)).ToArray()
            : [];
        (_write, _read) = Compile(context, contract);
    }

    #region 契约编译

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
        var count = Expression.Parameter(typeof(int));
        var field = Expression.Variable(typeof(int));
        var index = Expression.Variable(typeof(int));
        var dispatch = Expression.Label();
        var done = Expression.Label(typeof(bool));
        var readId = Expression.Call(reader, nameof(BinaryReader.ReadFieldId), null);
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
            if (tagged)
            {
                // 已消费编号，尚未读取值。转入分派后从该值继续，不重复调用已完成的 setter。
                reads.Add(Expression.IfThen(Expression.NotEqual(Expression.Assign(field, readId), id),
                    Expression.Block(Expression.Assign(index, Expression.Constant(i)), Expression.Goto(dispatch))));
                var mark = Expression.Call(typeof(ObjectCodec<T>), nameof(MarkSeen), null, seen, Expression.Constant(i), id);
                cases.Add(Expression.SwitchCase(Expression.Block(mark, assign, Expression.Empty()), id));
            }
            reads.Add(assign);
        }

        Expression body;
        if (tagged)
        {
            reads.Add(Expression.Return(done, Expression.Constant(true)));
            var zero = Expression.Constant(0);
            var byId = Expression.Switch(field, Expression.Call(reader, nameof(BinaryReader.Skip), null), cases.ToArray());
            // 数量不等时从首字段开始分派。数量相等但顺序不同时，直接使用已读出的编号和索引。
            body = Expression.Block(new[] { field, index },
                Expression.IfThen(Expression.Equal(count, Expression.Constant(contract.Members.Length)), Expression.Block(reads)),
                Expression.Assign(index, zero),
                Expression.IfThen(Expression.GreaterThan(count, zero), Expression.Assign(field, readId)),
                Expression.Label(dispatch),
                Expression.Call(typeof(ObjectCodec<T>), nameof(InitializeSeen), null, seen, index),
                Expression.IfThen(Expression.GreaterThan(count, zero),
                    Expression.Loop(Expression.Block(
                        byId,
                        Expression.IfThen(Expression.Equal(Expression.PreIncrementAssign(index), count),
                            Expression.Return(done, Expression.Constant(false))),
                        Expression.Assign(field, readId)))),
                Expression.Label(done, Expression.Constant(false)));
        }
        else
        {
            reads.Add(Expression.Constant(true));
            body = Expression.Block(reads);
        }
        return (Expression.Lambda<WriteObject>(Expression.Block(writes), writer, source).Compile(),
            Expression.Lambda<ReadMembers>(body, reader, item, count, seen).Compile());
    }

    #endregion

    #region 字段校验

    /// <summary>
    /// 转入编号分派时，将顺序读完的成员标为已见，其余位置清零。
    /// </summary>
    /// <param name="seen">按契约成员索引排列的已读位图。</param>
    /// <param name="prefix">已按顺序读完的成员数量。</param>
    private static void InitializeSeen(Span<uint> seen, int prefix)
    {
        int words = prefix >> 5;
        seen[..words].Fill(uint.MaxValue);
        seen[words..].Clear();
        int bits = prefix & 31;
        if (bits != 0) seen[words] = (1u << bits) - 1;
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

    #endregion

    #region 对象读写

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
        if (_layout == BinaryLayout.Compact)
        {
            if (count != _memberCount) throw new InvalidDataException("紧凑布局成员数量不匹配。");
            var compact = _create();
            _read(ref reader, ref compact, count, default);
            return compact;
        }

        var item = _create();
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
    /// 读取带标记的字段，仅在按编号分派后核对必填成员。
    /// </summary>
    /// <param name="reader">对象读取器。</param>
    /// <param name="item">接收字段值的对象。</param>
    /// <param name="count">帧中声明的字段数量。</param>
    /// <param name="seen">由调用方提供的当前对象的位图空间。</param>
    private void ReadTagged(ref BinaryReader reader, ref T item, int count, scoped Span<uint> seen)
    {
        if (_read(ref reader, ref item, count, seen)) return;
        foreach (var (index, id) in _required)
            if ((seen[index >> 5] & (1u << (index & 31))) == 0)
                throw new InvalidDataException($"缺少必填字段 {id}。");
    }

    #endregion
}
