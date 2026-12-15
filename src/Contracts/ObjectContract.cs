using System.Reflection;
using System.Text;

namespace ExtenderApp.Serialization.Contracts;

internal readonly record struct MemberContract(int Id, MemberInfo Member, Type Type, bool Required);

internal sealed class ObjectContract
{
    internal BinaryLayout Layout { get; }
    internal MemberContract[] Members { get; }

    internal ObjectContract(Type type)
    {
        var attribute = type.GetCustomAttribute<BinaryObjectAttribute>();
        Layout = attribute?.Layout ?? BinaryLayout.Tagged;
        if (!Enum.IsDefined(Layout)) throw new InvalidOperationException($"无效对象布局 {Layout}。");
        var members = new SortedDictionary<int, MemberContract>();
        foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.Instance))
        {
            if (member is not (FieldInfo or PropertyInfo)) continue;
            var field = member.GetCustomAttribute<BinaryMemberAttribute>();
            if (member.IsDefined(typeof(BinaryIgnoreAttribute)) ||
                member.GetCustomAttribute<SerializationsMemberAttribute>()?.Include == false) continue;
            var memberType = member switch
            {
                FieldInfo { IsInitOnly: false } f => f.FieldType,
                PropertyInfo { GetMethod.IsPublic: true, SetMethod.IsPublic: true } p
                    when p.GetIndexParameters().Length == 0 => p.PropertyType,
                _ => null
            };
            if (memberType is null)
            {
                if (field is not null) throw new InvalidOperationException($"{member} 需要公开的读写访问器。");
                continue;
            }
            if (field is null && Layout == BinaryLayout.Compact)
                throw new InvalidOperationException($"紧凑布局的成员 {member} 需要固定编号。");

            int id = field?.Id ?? NameId(member.Name);
            if (id <= 0 || !members.TryAdd(id, new(id, member, memberType, field?.IsRequired == true)))
                throw new InvalidOperationException($"{type} 中的编号 {id} 非法或冲突，请显式指定唯一正整数。");
        }
        if (members.Count == 0 && attribute is null)
            throw new NotSupportedException($"{type} 没有可序列化成员，请注册格式化器。");
        Members = members.Values.ToArray();
    }

    // 采用固定的 FNV-1a，禁止使用随进程随机化的 string.GetHashCode。
    private static int NameId(string name)
    {
        uint hash = 2166136261;
        foreach (var b in Encoding.UTF8.GetBytes(name)) hash = unchecked((hash ^ b) * 16777619);
        return (int)(hash & int.MaxValue);
    }
}
