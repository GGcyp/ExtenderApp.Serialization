# ExtenderApp.Serialization

支持 .NET 8 和 .NET 10 的二进制序列化库，使用 .NET 自带的 `System.Buffers`。默认入口可直接读写完整数据帧。需要独立的格式化器、版本兼容策略或资源限制时，创建专属实例。

**升级提示**　`BinarySerialization.CreateDefault()` 现在写入带 `EAS!` 帧头的 V2 数据，旧程序不能直接读取。已有存档请先阅读[兼容与迁移指南](序列化库设计文档/02-实现层/版本兼容与旧存档迁移.md)，保留旧数据副本和原始模型。旧版构造函数 `new BinarySerialization(BinaryFormatterResolver)` 仍然读写旧格式。

- [序列化库总体设计](序列化库设计文档/序列化库总体设计.md)
- [对象契约与集合](序列化库设计文档/02-实现层/对象契约与集合.md)
- [协议规范和固定字节样本](序列化库设计文档/02-实现层/V2二进制协议.md)
- [自定义格式化器、注册和运行环境](序列化库设计文档/02-实现层/格式化器与注册.md)
- [旧数据迁移、版本匹配和指定版本写入](序列化库设计文档/02-实现层/版本兼容与旧存档迁移.md)
- [性能数据、首次调用开销和复测方法](序列化库设计文档/02-实现层/性能与复测.md)

## 构建和引用

库和测试均以 `net8.0` 和 `net10.0` 为目标。构建两套产物请使用 .NET 10 或更新的 SDK，运行完整测试需要同时安装 .NET 8 和 .NET 10 运行时。下面的测试命令默认运行两套测试；如需只验证一个目标，可加 `-f net8.0` 或 `-f net10.0`。

```sh
dotnet restore test/ExtenderApp.Serialization.Tests/ExtenderApp.Serialization.Tests.csproj
dotnet build src/ExtenderApp.Serialization.csproj -c Release --no-restore
dotnet test test/ExtenderApp.Serialization.Tests/ExtenderApp.Serialization.Tests.csproj -c Release --no-restore
```

消费项目只需引用序列化项目，不需要另行引用 `ExtenderApp.Buffer.dll`。以下路径假设项目文件位于仓库根目录下的 `MyApp/`。

```xml
<ItemGroup>
  <ProjectReference Include="../src/ExtenderApp.Serialization.csproj" />
</ItemGroup>
```

## 快速开始

```csharp
using ExtenderApp.Serialization;
using ExtenderApp.Serialization.Contracts;

var source = new Player { Id = 42, Name = "明", Level = 7 };
byte[] bytes = BinarySerializer.Serialize(source);
Player restored = BinarySerializer.Deserialize<Player>(bytes);
Console.WriteLine($"{restored.Name} Lv.{restored.Level}");

[BinaryObject]
public sealed class Player
{
    [BinaryMember(1, IsRequired = true)] public int Id { get; set; }
    [BinaryMember(2)] public string? Name { get; set; }
    [BinaryMember(3)] public int Level { get; set; }
    [BinaryIgnore] public bool IsOnline { get; set; }
}
```

`BinarySerializer.Default` 是共享默认实例。`BinarySerialization.CreateDefault()` 返回使用相同不可变默认配置的实例。两者共用按泛型类型初始化的缓存。`BinarySerializer.CreateBuilder()` 和 `BinarySerialization.CreateBuilder()` 都会创建新的构建器，内置格式化器自动生效。`Build()` 后的实例有自己的注册快照和线程安全缓存，可作为应用单例使用。

## 选择读写入口

| 需求 | API | 约定 |
|---|---|---|
| 单条完整数据 | `Serialize(value)`、`Deserialize<T>(bytes)` | 读取时拒绝尾随字节 |
| 连续读取多帧 | `Deserialize<T>(ref SpanReader<byte>)` | 每次成功消费一帧 |
| 分段输入输出 | `Deserialize<T>(ref SequenceReader<byte>)`、`Serialize(IBufferWriter<byte>, value)` | 不要求数据帧位于同一段 |
| 固定目标空间 | `TrySerialize(span, value, out written)` | 空间不足返回 false 和 0，目标内容可能已被改写 |
| 异步接收缓冲区中的首帧 | `TryDeserialize<T>(span, out value, out consumed)` | 失败时 consumed 为 0 |
| 获取精确帧长 | `GetLength(value)` | V2 计数写入，包括帧头和版本标记 |
| 池化结果 | `Serialize(value, out var buffer)` | 返回的 `IMemoryOwner<byte>` 由调用方释放 |

`GetLength` 和实际写入是两次独立遍历。普通 `Serialize` 无需先计算长度。自定义格式化器、属性访问器和集合在两次遍历间应保持稳定。旧拼写 `GetDefaulLength<T>()` 仅提供长度提示，在 V2 中返回最小帧长 11，不可用于精确分配。

### 固定缓冲区和连续帧

```csharp
using ExtenderApp.Serialization;

Span<byte> storage = stackalloc byte[256];
var writer = new SpanWriter<byte>(storage);
BinarySerializer.Serialize(ref writer, 42);
BinarySerializer.Serialize(ref writer, "第二条");

var reader = new SpanReader<byte>(storage[..writer.Consumed]);
int id = BinarySerializer.Deserialize<int>(ref reader);
string name = BinarySerializer.Deserialize<string>(ref reader);
Console.WriteLine($"{id} {name} {reader.IsCompleted}");
```

### 分段输入和池化输出

```csharp
using System.Buffers;
using ExtenderApp.Serialization;

var target = new ArrayBufferWriter<byte>();
BinarySerializer.Serialize(target, new[] { 1, 2, 3 });
var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(target.WrittenMemory));
var items = BinarySerializer.Deserialize<int[]>(ref reader);

BinarySerializer.Serialize(items, out var buffer);
using (buffer)
{
    Console.WriteLine(buffer.Memory.Length);
}
```

固定空间写入直接在目标 Span 内完成。使用内置格式序列化非空引用的根 `byte[]` 并返回数组时，写入器根据已知长度一次分配并填充结果。其余返回数组、池化结果或写入 `IBufferWriter<byte>` 的 V2 调用会先在独占的池化临时数组中生成载荷，再提交长度和内容。分段读取不需要合并整帧，跨段的 UTF-8 字符串临时租用数组。

### 失败处理

V2 的 ref 读取器只在整帧成功时推进。`TryDeserialize` 适合接收缓冲区中尚未收齐的帧。

| BinaryReadStatus | 含义 | 建议动作 |
|---|---|---|
| Success | 首帧解码成功 | 消费 `consumed` 个字节，保留后续帧 |
| NeedMoreData | 已有数据不足以组成完整帧 | 继续接收。若输入已结束则视为截断 |
| InvalidData | 标记、长度、字段或值非法 | 报告数据错误 |
| UnsupportedVersion | 不支持的协议、标志或结构版本 | 检查版本配置和对端能力 |

直接读取分别会抛出 `EndOfStreamException`、`InvalidDataException` 或 `UnsupportedVersionException`。不支持的类型、契约冲突和业务代码异常仍会抛出。`TrySerialize` 仅将目标空间不足转换为 false。不要在失败后把默认值当作成功结果持久化。

## 代码导航

| 目录或入口 | 内容 |
|---|---|
| `src/BinarySerializer.cs`、`src/BinarySerialization.cs` | 静态入口、独立实例、帧边界和缓冲区生命周期 |
| `src/Protocol/` | V2 帧头、基础值编码、计数写入、跨段读取和跳过未知值 |
| `src/Runtime/` | 注册快照、内置类型、容器和表达式树访问器 |
| `src/Contracts/`、`src/Versioning/` | 字段契约、版本匹配和迁移 |
| `src/Resolvers/`、`src/Formatters/` | 旧协议实现，供历史数据和旧调用方使用 |
| `test/ExtenderApp.Serialization.Tests/` | 协议样本、边界、并发、版本和旧存档回归测试 |
| `benchmarks/` | 独立的 BenchmarkDotNet 基准和首次调用测量 |

## 许可证

[MIT](LICENSE)
