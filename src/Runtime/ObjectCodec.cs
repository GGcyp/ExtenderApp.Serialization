using System.Linq.Expressions;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>编译访问器时不解析子类型，支持 Node.Next 等递归类型的有限实例。</summary>
internal sealed class ObjectCodec<T> : IBinaryFormatter<T>
{
    private delegate void WriteMember(ref BinaryWriter writer, T instance);
    private delegate void ReadMember(ref BinaryReader reader, ref T instance);
    private sealed record Accessor(int Id, bool Required, WriteMember Write, ReadMember Read);

    private readonly Func<T> _create;
    private readonly BinaryLayout _layout;
    private readonly Accessor[] _members;
    private readonly Dictionary<int, int> _indices = [];

    internal ObjectCodec()
    {
        var type = typeof(T);
        if (!type.IsValueType && type.GetConstructor(Type.EmptyTypes) is null)
            throw new NotSupportedException($"{type} 需要公开无参构造函数或注册格式化器。");

        var contract = new ObjectContract(type);
        _layout = contract.Layout;
        _create = Expression.Lambda<Func<T>>(Expression.New(type)).Compile();
        _members = contract.Members.Select(Compile).ToArray();
        for (int i = 0; i < _members.Length; i++) _indices.Add(_members[i].Id, i);
    }

    private static Accessor Compile(MemberContract member)
    {
        var writer = Expression.Parameter(typeof(BinaryWriter).MakeByRefType());
        var source = Expression.Parameter(typeof(T));
        var write = Expression.Call(writer, nameof(BinaryWriter.Write), [member.Type],
            Expression.MakeMemberAccess(source, member.Member));
        var reader = Expression.Parameter(typeof(BinaryReader).MakeByRefType());
        var destination = Expression.Parameter(typeof(T).MakeByRefType());
        var assign = Expression.Assign(Expression.MakeMemberAccess(destination, member.Member),
            Expression.Call(reader, nameof(BinaryReader.Read), [member.Type]));

        return new(member.Id, member.Required,
            Expression.Lambda<WriteMember>(write, writer, source).Compile(),
            Expression.Lambda<ReadMember>(assign, reader, destination).Compile());
    }

    public void Serialize(ref BinaryWriter writer, T value)
    {
        if (value is null) { writer.WriteNil(); return; }
        writer.WriteObjectHeader(_members.Length, _layout);
        foreach (var member in _members)
        {
            if (_layout == BinaryLayout.Tagged) writer.WriteFieldId(member.Id);
            member.Write(ref writer, value);
        }
    }

    public T Deserialize(ref BinaryReader reader)
    {
        if (!typeof(T).IsValueType && reader.TryReadNil()) return default!;
        int count = reader.ReadObjectHeader(_layout);
        var item = _create();
        if (_layout == BinaryLayout.Compact)
        {
            if (count != _members.Length) throw new InvalidDataException("紧凑布局成员数量不匹配。");
            foreach (var member in _members) member.Read(ref reader, ref item);
            return item;
        }

        Span<bool> seen = _members.Length <= 128 ? stackalloc bool[_members.Length] : new bool[_members.Length];
        seen.Clear();
        for (int i = 0; i < count; i++)
        {
            int id = reader.ReadFieldId();
            if (!_indices.TryGetValue(id, out int index)) { reader.Skip(); continue; }
            if (seen[index]) throw new InvalidDataException($"重复字段 {id}。");
            seen[index] = true;
            _members[index].Read(ref reader, ref item);
        }

        for (int i = 0; i < _members.Length; i++)
            if (_members[i].Required && !seen[i]) throw new InvalidDataException($"缺少必填字段 {_members[i].Id}。");
        return item;
    }
}
