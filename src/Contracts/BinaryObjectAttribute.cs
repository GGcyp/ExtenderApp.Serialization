namespace ExtenderApp.Serialization.Contracts;

public enum BinaryLayout { Tagged, Compact }

/// <summary>根对象或独立版本对象的结构声明。版本 0 表示不附带版本。</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class BinaryObjectAttribute : Attribute
{
    public BinaryLayout Layout { get; init; }
    public int Version { get; init; }
    public bool Independent { get; init; }
}

[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class BinaryMemberAttribute(int id) : Attribute
{
    public int Id { get; } = id;
    public bool IsRequired { get; init; }
}

[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class BinaryIgnoreAttribute : Attribute;
