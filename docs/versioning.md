# 版本兼容与旧存档迁移

[返回首页](../README.md) · [协议规范](protocol-v2.md) · [格式化器](formatters.md)

## 先确定需要兼容的内容

| 变化 | 处理方式 |
|---|---|
| 上一版仓库产生的无帧数据 | 通过 `DeserializeLegacy` 或旧版实例读取，校验后重新保存 |
| 接收方仍运行旧程序 | 使用旧版实例和旧数据模型写入，或先升级接收方 |
| V2 中增删可选字段、调整声明顺序、重命名成员 | 保持 Tagged 字段编号、含义和类型，通常不必更新结构版本 |
| V2 中相同业务类型存在多个读写布局 | 注册 `IVersionFormatter<T>`，分别声明可读和可写版本 |
| 字段语义变化，需要转换历史数据 | 注册 `AddMigration<TOld,T>`，先读旧结构再执行转换 |
| 无法识别的协议版本或不支持的结构版本 | 拒绝读取，保留原始字节，检查双方部署配置 |

协议版本是帧头中的 `02`。结构版本是值前面的 `0D` 和正整数。`targetVersion: 1` 仍然产生 V2 帧，不能用来生成旧版无帧字节。

## 读取已有的无帧存档

原来的 `BinarySerialization.CreateDefault()` 没有统一帧头。新默认入口要求 V2 帧。旧数据应来自已知来源，例如旧文件目录、表中已有的格式列或已确认的历史批次。不要在 V2 报错后自动尝试旧协议。

以下十六进制来自改造前的程序集，可以直接运行示例验证结果。

```csharp
using ExtenderApp.Serialization;

var serializer = BinarySerialization.CreateBuilder().EnableLegacyRead().Build();
byte[] historical = Convert.FromHexString("CC7BD906E4B8ADE69687DDCC03CC01CC02CEFFFFFFFF");
var save = serializer.DeserializeLegacy<LegacySave>(historical);
if (save.Id != 123 || save.Name != "中文" || save.Data?.Count != 3)
    throw new InvalidDataException("旧存档校验失败。");

var upgraded = serializer.Serialize(save);
var check = BinarySerializer.Deserialize<LegacySave>(upgraded);
Console.WriteLine($"{check.Id} {check.Name}");

public sealed class LegacySave
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public List<int>? Data { get; set; }
}
```

旧格式按历史成员顺序读写。请使用与存档生成时相同的类、成员顺序、类型和排除规则。若模型已经改变，先读入旧 DTO，再映射到当前模型。实际长期保存的目标模型建议显式指定字段编号。

`BinarySerialization.CreateLegacy()` 创建同时支持旧读写的实例。原来的 `new BinarySerialization(resolver)` 继续使用旧解析器。旧项目如果使用了自定义或版本格式化器，可在 `EnableLegacyRead(store => ...)` 或 `CreateLegacy(store => ...)` 的回调中使用 `store.AddFormatter(typeof(MyData), typeof(MyOldFormatter), true)` 还原注册。最后的 true 专用于旧版 `VersionDataFormatter<T>` 或 `AutoVersionDataFormatter<T>`，普通格式化器省略该参数。

旧协议中的 `Nullable<Guid>` 有歧义：null 是单字节 `C0`，非空 Guid 是 16 个原始字节，也可能以 `C0` 开头。迁移单个值时，必须按原始记录边界切出完整值，再使用 `DeserializeLegacy<Guid?>`，或在旧版实例上使用接收完整 span 的 `Deserialize<Guid?>`。对无边界读取（包括 `TryDeserialize`）或嵌套字段，不猜测 `C0` 的含义：请保留旧数据，并以可信的原记录边界或应用自定义的旧格式化器迁移。旧版写出的字节没有改变。

旧协议的 null 字节数组读回为空数组；V2 将 null 与空数组分别保存。迁移时若历史数据没有额外记录这一区别，就无法恢复原来的 null。

### 迁移步骤与限制

1. 保留原始备份及旧版本模型，用真实存档建立固定样本。先部署可以分别读取新旧格式的代码。
2. 按来源选择协议。读取后校验标识、枚举、数量和字段约束。旧协议只建议处理来源可信的历史数据，V2 的资源限制不适用于旧协议。
3. 把转换后的 V2 帧写到新文件或新列，重新读取并核对业务含义。校验通过后再切换读取位置。
4. 对不能确认的数据保留原件并报告。全部读写方升级后再停用旧入口。

旧版 `C0` 可能表示空对象、空字符串、空数组或首成员为空，无法从字节唯一还原。其他无法普遍修复的情况包括旧版 UTF-8 长度溢出、浮点标记缺失、旧枚举写入的多余字节，以及已经发生的同类型字段错位。旧格式修复了可识别的两段和三段 Version、堆栈顺序、Memory<byte> 标记、数值写入及部分截断检查。旧程序自身的读取缺陷仍需单独验证。新旧格式间没有自动回退或无损保证。

## 版本作用域

| 配置 | 行为 |
|---|---|
| 默认或 `Version = 0` | 不写结构版本 |
| `[BinaryObject(Version = 2)]` | 独立作为根值时带版本，作为其他类型的成员或集合元素时由外层契约管理 |
| `[BinaryObject(Version = 2, Independent = true)]` | 作为成员或集合元素时也写入自己的版本 |
| 注册 `IVersionFormatter<T>` | 该类型总是独立版本化，默认写入最高注册版本 |

普通自动对象声明了正版本后，只接受相同版本或明确的迁移来源。从无版本模型改成带版本模型时，应先用原无版本 DTO 读取，再写成新模型。`targetVersion` 只指定根对象的版本，不会递归降级独立版本的成员。

## 指定可读、可写范围

```csharp
using ExtenderApp.Serialization;
using Reader = ExtenderApp.Serialization.BinaryReader;
using Writer = ExtenderApp.Serialization.BinaryWriter;

var serializer = BinarySerializer.CreateBuilder()
    .AddVersionFormatter<Score, ScoreFormatter>()
    .Build();

int[] peerReads = [1, 2];
int target = peerReads.Where(serializer.CanWriteVersion<Score>).DefaultIfEmpty(0).Max();
if (target == 0) throw new NotSupportedException("没有共同支持的写入版本。");
byte[] bytes = serializer.Serialize(new Score(42, 0), targetVersion: target);
Console.WriteLine(serializer.Deserialize<Score>(bytes));

public record Score(int Points, int Bonus);

public sealed class ScoreFormatter : IVersionFormatter<Score>
{
    public int Version => 3;
    public bool CanRead(int version) => version is 1 or 2 or 3;
    public bool CanWrite(int version) => version is 2 or 3;

    public void Serialize(ref Writer writer, Score value)
    {
        if (writer.Version < 3 && value.Bonus != 0)
            throw new InvalidOperationException("降级会丢失奖励分。");
        writer.WriteArrayHeader(writer.Version == 3 ? 2 : 1);
        writer.WriteInt32(value.Points);
        if (writer.Version == 3) writer.WriteInt32(value.Bonus);
    }

    public Score Deserialize(ref Reader reader)
    {
        int expected = reader.Version == 3 ? 2 : 1;
        if (reader.ReadArrayHeader() != expected) throw new InvalidDataException();
        return new Score(reader.ReadInt32(), expected == 2 ? reader.ReadInt32() : 0);
    }
}
```

`GetCurrentVersion<T>()` 获取默认结构版本。`CanReadVersion<T>(v)` 包括可用的迁移路径，`CanWriteVersion<T>(v)` 只检查写入策略。业务值能否无损降级由格式化器检查。双方协商共同支持的版本属于上层通信协议。

解析顺序如下。

1. 优先使用自身版本等于请求版本，且允许该方向的格式化器。
2. 再尝试显式兼容的格式化器。多个候选同时匹配时报告配置冲突。
3. 读取时还可以使用历史 DTO 迁移。写入不自动反向执行迁移。
4. 找不到可用规则时抛出 `UnsupportedVersionException`，不按版本差值猜测。

未重写 `CanRead` 或 `CanWrite` 时默认只匹配自身版本。重复版本、重复迁移来源等问题在 `Build()` 时检查。范围由用户函数决定，重叠范围在查询该版本时检测。版本号应保持不变，判定函数应无副作用。

## 业务数据迁移

```csharp
using ExtenderApp.Serialization;
using ExtenderApp.Serialization.Contracts;

var serializer = BinarySerializer.CreateBuilder()
    .AddMigration<PlayerV1, Player>(1, old => new Player
    {
        Experience = old.Level * 100L
    })
    .Build();

var oldFrame = BinarySerializer.Serialize(new PlayerV1 { Level = 7 });
var current = serializer.Deserialize<Player>(oldFrame);
byte[] newFrame = serializer.Serialize(current);
Console.WriteLine(BinarySerializer.Deserialize<Player>(newFrame).Experience);

[BinaryObject(Version = 1)]
public sealed class PlayerV1
{
    [BinaryMember(1)] public int Level { get; set; }
}

[BinaryObject(Version = 2)]
public sealed class Player
{
    [BinaryMember(2)] public long Experience { get; set; }
}
```

迁移注册针对一个历史版本到当前类型。读取器已消费版本包装，旧 DTO 从剩余的值主体开始读取。历史类型需要与保存时的主体编码一致。若需连续经过多个业务版本，可在迁移委托内组合转换函数，并为每个支持的来源分别注册。框架不会自动推断多步迁移路径。
