using System.Linq.Expressions;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>按契约编译整组成员，不预先展开子类型，允许 Node.Next 等递归模型。</summary>
internal sealed class ObjectCodec<T> : IBinaryFormatter<T>
{
    private delegate void WriteObject(ref BinaryWriter writer, T instance);
    private delegate void ReadMembers(ref BinaryReader reader, ref T item, int id, scoped Span<bool> seen);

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

    private static (WriteObject, ReadMembers) Compile(SerializationContext context, ObjectContract contract)
    {
        var writer = Expression.Parameter(typeof(BinaryWriter).MakeByRefType());
        var reader = Expression.Parameter(typeof(BinaryReader).MakeByRefType());
        var source = Expression.Parameter(typeof(T));
        var item = Expression.Parameter(typeof(T).MakeByRefType());
        var field = Expression.Parameter(typeof(int));
        var seen = Expression.Parameter(typeof(Span<bool>));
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

    private static void MarkSeen(Span<bool> seen, int index, int id)
    {
        if (seen[index]) throw new InvalidDataException($"重复字段 {id}。");
        seen[index] = true;
    }

    public void Serialize(ref BinaryWriter writer, T value)
    {
        if (value is null) { writer.WriteNil(); return; }
        writer.WriteObjectHeader(_memberCount, _layout);
        if (_memberCount != 0) writer.CheckDepth();
        _write(ref writer, value);
    }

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

        Span<bool> seen = _memberCount <= 128 ? stackalloc bool[_memberCount] : new bool[_memberCount];
        seen.Clear();
        for (int i = 0; i < count; i++)
            _read(ref reader, ref item, reader.ReadFieldId(), seen);
        foreach (var (index, id) in _required)
            if (!seen[index]) throw new InvalidDataException($"缺少必填字段 {id}。");
        return item;
    }
}
