# 对象契约和扩展

[返回首页](../README.md) · [V2 协议](protocol-v2.md) · [版本指南](versioning.md)

## 选择对象布局

默认的 Tagged 布局用于可能增删字段的模型。公开实例字段和具有公开 getter、setter 的非索引属性参与序列化。静态成员、只读字段、索引器、`[BinaryIgnore]` 和 `[SerializationsMember(false)]` 会被忽略。自动构造的类需要公开无参构造函数。不可变类型可以注册自定义格式化器。

| 场景 | 建议 |
|---|---|
| 持久化或跨服务模型 | 用 `[BinaryMember(1)]` 等正整数编号，删除成员后保留其编号 |
| 必须出现的字段 | 使用 `[BinaryMember(1, IsRequired = true)]`。只检查字段是否存在，null 检查由业务层负责 |
| 未显式指定编号 | 使用成员名 UTF-8 字节的 FNV-1a 32 位哈希，取低 31 位。改名会改变编号，冲突或零编号需改为显式编号 |
| 声明顺序变化 | 序列化始终按编号升序。Tagged 读取按编号匹配 |
| 新增字段 | 老读取器跳过未知字段，新读取器保留缺失字段的构造默认值 |
| 紧凑布局 | 所有参与成员必须显式编号。双方必须同时更新布局或使用独立的版本策略 |

每个序列化环境按类型缓存自动契约。首次使用时编译整组成员的写入逻辑，Tagged 读取按字段编号分派，Compact 读取按顺序赋值。没有自定义注册的常用标量成员直接调用对应的基础读写方法，仍检查嵌套深度。其他成员在实际读写时解析，因此可以定义 `Node.Next` 等递归模型。没有可用成员的类型默认会报错，如果确实需要空对象，可显式添加 `[BinaryObject]`。

非空集合在一次读写中复用元素类型的格式化器和版本规则。注册了自定义或独立版本格式化器的 `int` 仍逐项调用该格式化器。空集合不会要求元素类型已注册。序列化期间应保持输入稳定，包括成员返回的集合和底层内存。有关首次调用和集合读写的测量结果，请参阅[性能说明](performance.md)。

```csharp
using ExtenderApp.Serialization;
using ExtenderApp.Serialization.Contracts;

var data = BinarySerializer.Serialize(new Position { X = 2, Y = 4 });
var position = BinarySerializer.Deserialize<Position>(data);
Console.WriteLine(position.X + position.Y);

[BinaryObject(Layout = BinaryLayout.Compact)]
public struct Position
{
    [BinaryMember(1)] public float X { get; set; }
    [BinaryMember(2)] public float Y { get; set; }
}
```

## 编写格式化器

每个 `IBinaryFormatter<T>` 必须恰好读写一个完整值。多个分量可使用数组、对象或映射头组合。这样模型增加字段后，旧读取器仍可跳过整个字段。使用别名可避免与 `System.IO.BinaryReader`、`System.IO.BinaryWriter` 重名。

```csharp
using ExtenderApp.Serialization;
using Reader = ExtenderApp.Serialization.BinaryReader;
using Writer = ExtenderApp.Serialization.BinaryWriter;

var serializer = BinarySerializer.CreateBuilder()
    .AddFormatter<Coordinate, CoordinateFormatter>()
    .Build();
var data = serializer.Serialize(new Coordinate(10, 20));
Console.WriteLine(serializer.Deserialize<Coordinate>(data));

public readonly record struct Coordinate(int X, int Y);

public sealed class CoordinateFormatter : IBinaryFormatter<Coordinate>
{
    public void Serialize(ref Writer writer, Coordinate value)
    {
        writer.WriteArrayHeader(2);
        writer.WriteInt32(value.X);
        writer.WriteInt32(value.Y);
    }

    public Coordinate Deserialize(ref Reader reader)
    {
        if (reader.ReadArrayHeader() != 2) throw new InvalidDataException("坐标需要两个分量。");
        return new Coordinate(reader.ReadInt32(), reader.ReadInt32());
    }
}
```

- `writer.Write<T>(value)` 和 `reader.Read<T>()` 在同一上下文递归解析子类型。不能在处理 T 时重新把整个 T 交给自己。
- 字符串可用 `WriteString` 和 `ReadString`。自定义引用对象需要自己处理 `WriteNil` 和 `TryReadNil`。
- 数组头记录元素数量，映射头记录键值对数量。使用 Tagged 对象头时，每个成员先写 `WriteFieldId`，再写一个值。
- 格式化器可以被多个线程同时调用。将每次调用的状态放在参数或局部变量里。读写方法应避免副作用，`GetLength` 也会走一次写入逻辑。
- 自定义格式化器需要自行验证分量个数和业务约束。委托内的数据格式错误建议使用 `InvalidDataException`。

## 注册和隔离

`Build()` 冻结注册快照。构建器后续变化不会影响已建实例。不要在多个线程中同时修改同一个构建器。默认缓存使用泛型静态字段，独立实例使用按类型缓存的 `Lazy`。工厂返回的对象若被调用方主动共享，仍由调用方保证线程安全。

1. 通过 `AddFormatter<T, TFormatter>()` 或 `AddFormatter<T>(() => new MyFormatter(...))` 注册精确类型。
2. 可以通过 `AddGenericFormatter(typeof(Box<>), typeof(BoxFormatter<>))` 注册开放泛型。格式化器须公开无参构造，泛型参数的数量和次序须与目标一致。
3. 找不到显式注册时，使用内置基础类型、容器和特殊类型的实现。
4. 最后尝试自动对象契约。无法创建的类型会报告异常，接口、抽象类、委托、任意 object 和多维数组需要明确的自定义方案。

版本格式化器具有自己的版本表。不可同时为同一类型显式注册普通格式化器和版本格式化器。详情见[版本指南](versioning.md)。

## 指定资源限制和可传递的类型

```csharp
using ExtenderApp.Serialization;

var serializer = BinarySerializer.CreateBuilder()
    .WithOptions(new SerializationOptions
    {
        MaxDepth = 32,
        MaxCollectionCount = 10_000,
        MaxPayloadBytes = 4 * 1024 * 1024
    })
    .AddKnownType<int>(1)
    .AddKnownType<string>(2)
    .Build();

byte[] data = serializer.Serialize<Type>(typeof(string));
Console.WriteLine(serializer.Deserialize<Type>(data));
```

默认最大嵌套深度为 64，最大集合元素数为 1,000,000，单帧载荷上限为 64 MiB。`MaxCollectionCount` 也限制对象成员数，原始字节和字符串大小受帧上限约束。对自定义格式化器内部手动分配的资源，应再检查其业务上限。

`AddKnownType<T>(id)` 仅允许读写预先注册的 `System.Type` 值。类型编号需要在双方保持一致。这不会自动为基类成员启用多态序列化。多态消息建议使用固定的业务类型编号和显式分派格式化器。

## 实现边界

自动契约依赖反射和表达式树编译。当前没有源生成器，也未验证 Native AOT 或裁剪发布。旧的 `BinaryFormatter<T>` 和 V2 的 `IBinaryFormatter<T>` 使用不同的协议接口。迁移旧扩展时，可把两套 Span 与 Adapter 方法整理成上文所示的一套读写方法。
