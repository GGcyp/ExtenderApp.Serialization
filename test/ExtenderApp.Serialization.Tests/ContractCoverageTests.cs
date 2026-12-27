using ExtenderApp.Serialization.Contracts;
using static ExtenderApp.Serialization.Tests.CodecAssertions;

namespace ExtenderApp.Serialization.Tests;

/// <summary>
/// 检查对象布局、版本迁移和格式化器注册边界。
/// </summary>
public class ContractCoverageTests
{
    #region 对象布局

    /// <summary>
    /// 具有 128 个字段的基类，用于验证字段标记存储的分界点。
    /// </summary>
    private class Wide
    {
        public int F1 = 0, F2 = 0, F3 = 0, F4 = 0, F5 = 0, F6 = 0, F7 = 0, F8 = 0;
        public int F9 = 0, F10 = 0, F11 = 0, F12 = 0, F13 = 0, F14 = 0, F15 = 0, F16 = 0;
        public int F17 = 0, F18 = 0, F19 = 0, F20 = 0, F21 = 0, F22 = 0, F23 = 0, F24 = 0;
        public int F25 = 0, F26 = 0, F27 = 0, F28 = 0, F29 = 0, F30 = 0, F31 = 0, F32 = 0;
        public int F33 = 0, F34 = 0, F35 = 0, F36 = 0, F37 = 0, F38 = 0, F39 = 0, F40 = 0;
        public int F41 = 0, F42 = 0, F43 = 0, F44 = 0, F45 = 0, F46 = 0, F47 = 0, F48 = 0;
        public int F49 = 0, F50 = 0, F51 = 0, F52 = 0, F53 = 0, F54 = 0, F55 = 0, F56 = 0;
        public int F57 = 0, F58 = 0, F59 = 0, F60 = 0, F61 = 0, F62 = 0, F63 = 0, F64 = 0;
        public int F65 = 0, F66 = 0, F67 = 0, F68 = 0, F69 = 0, F70 = 0, F71 = 0, F72 = 0;
        public int F73 = 0, F74 = 0, F75 = 0, F76 = 0, F77 = 0, F78 = 0, F79 = 0, F80 = 0;
        public int F81 = 0, F82 = 0, F83 = 0, F84 = 0, F85 = 0, F86 = 0, F87 = 0, F88 = 0;
        public int F89 = 0, F90 = 0, F91 = 0, F92 = 0, F93 = 0, F94 = 0, F95 = 0, F96 = 0;
        public int F97 = 0, F98 = 0, F99 = 0, F100 = 0, F101 = 0, F102 = 0, F103 = 0, F104 = 0;
        public int F105 = 0, F106 = 0, F107 = 0, F108 = 0, F109 = 0, F110 = 0, F111 = 0, F112 = 0;
        public int F113 = 0, F114 = 0, F115 = 0, F116 = 0, F117 = 0, F118 = 0, F119 = 0, F120 = 0;
        public int F121 = 0, F122 = 0, F123 = 0, F124 = 0, F125 = 0, F126 = 0, F127 = 0, F128 = 0;
    }

    /// <summary>
    /// 通过继承增加一个必填字段。
    /// </summary>
    private sealed class Wider : Wide
    {
        [BinaryMember(int.MaxValue, IsRequired = true)] public int Last { get; set; }
    }

    /// <summary>
    /// 具有可空引用成员的紧凑对象。
    /// </summary>
    [BinaryObject(Layout = BinaryLayout.Compact)]
    private sealed class Row
    {
        [BinaryMember(1)] public string? Name { get; set; }
        [BinaryMember(2)] public int Id { get; set; }
    }

    /// <summary>
    /// 包含泛型值的结构体。
    /// </summary>
    /// <typeparam name="T">成员类型。</typeparam>
    private struct Box<T>
    {
        [BinaryMember(1)] public T Value { get; set; }
    }

    /// <summary>
    /// 可构成循环引用的对象。
    /// </summary>
    private sealed class Link
    {
        [BinaryMember(1)] public Link? Next { get; set; }
    }

    /// <summary>
    /// 验证跨越 128 个字段时继承、必填字段和未知字段的处理。
    /// </summary>
    [Fact]
    public void WideContracts()
    {
        var item = new Wider { F1 = 42, F128 = 7, Last = 99 };
        Check(item, x => Assert.Equal((42, 7, 99), (x.F1, x.F128, x.Last)));
        var old = BinarySerializer.Deserialize<Wide>(BinarySerializer.Serialize(item));
        Check(old, x => Assert.Equal((42, 7), (x.F1, x.F128)));
        Invalid<Wider>(BinarySerializer.Serialize(old));
    }

    /// <summary>
    /// 检查引用重复、紧凑布局的首成员为空以及循环深度限制。
    /// </summary>
    [Fact]
    public void NestedLayouts()
    {
        var row = new Row { Id = 9 };
        Check(new Box<Row?[]> { Value = [row, null, row] }, box =>
        {
            Assert.Null(box.Value[0]!.Name);
            Assert.Null(box.Value[1]);
            Assert.Equal(9, box.Value[2]!.Id);
            Assert.NotSame(box.Value[0], box.Value[2]);
        });
        var loop = new Link();
        loop.Next = loop;
        var codec = BinarySerializer.CreateBuilder().WithOptions(new() { MaxDepth = 4 }).Build();
        Assert.Throws<InvalidDataException>(() => codec.Serialize(loop));
        Assert.Throws<InvalidDataException>(() => codec.GetLength(loop));
        Invalid<Link>(Convert.FromHexString("454153210200000000040B010000"));
        Invalid<Link>(Convert.FromHexString("454153210200000000040B0102FF"));
        Invalid<Link>(Convert.FromHexString("454153210200000000050B01020D00"));
    }

    #endregion

    #region 版本与注册

    /// <summary>
    /// 可作为嵌套独立版本读取的当前模型。
    /// </summary>
    [BinaryObject(Version = 3, Independent = true)]
    private sealed class Current
    {
        [BinaryMember(1)] public int Id { get; set; }
    }

    /// <summary>
    /// 校验多个历史入口、独立嵌套版本、无效版本和迁移失败。
    /// </summary>
    [Fact]
    public void VersionedObjects()
    {
        var codec = BinarySerializer.CreateBuilder()
            .AddMigration<int, Current>(1, n => new Current { Id = n })
            .AddMigration<int, Current>(2, n => new Current { Id = checked(n * 2) }).Build();
        Assert.Equal(7, codec.Deserialize<Current>(Convert.FromHexString("454153210200000000040D01030E")).Id);
        Assert.Equal(14, codec.Deserialize<Current>(Convert.FromHexString("454153210200000000040D02030E")).Id);
        Check(new List<Current[]> { new[] { new Current { Id = 9 } } },
            x => Assert.Equal(9, Assert.Single(Assert.Single(x)).Id), codec);
        Invalid<Current>(Convert.FromHexString("454153210200000000040D000300"), codec);
        Invalid<Current>(Convert.FromHexString("454153210200000000080D0203FEFFFFFF0F"), codec);
        Assert.Throws<InvalidOperationException>(() => BinarySerializer.CreateBuilder()
            .AddMigration<int, Current>(3, n => new Current { Id = n }).Build());
    }

    /// <summary>
    /// 定义双泛型参数的测试值。
    /// </summary>
    /// <typeparam name="T">第一个成员类型。</typeparam>
    /// <typeparam name="U">第二个成员类型。</typeparam>
    private readonly record struct Pair<T, U>(T First, U Second);

    /// <summary>
    /// 按固定长度数组编码两个泛型成员。
    /// </summary>
    /// <typeparam name="T">第一个成员类型。</typeparam>
    /// <typeparam name="U">第二个成员类型。</typeparam>
    private sealed class PairCodec<T, U> : IBinaryFormatter<Pair<T, U>>
    {
        /// <summary>
        /// 写入两个成员。
        /// </summary>
        /// <param name="writer">载荷写入器。</param>
        /// <param name="value">待写入的值。</param>
        public void Serialize(ref BinaryWriter writer, Pair<T, U> value)
        {
            writer.WriteArrayHeader(2);
            writer.Write(value.First);
            writer.Write(value.Second);
        }

        /// <summary>
        /// 验证数组长度并依次读取成员。
        /// </summary>
        /// <param name="reader">载荷读取器。</param>
        /// <returns>解码后的成员对。</returns>
        public Pair<T, U> Deserialize(ref BinaryReader reader)
        {
            if (reader.ReadArrayHeader() != 2) throw new InvalidDataException();
            return new(reader.Read<T>(), reader.Read<U>());
        }
    }

    /// <summary>
    /// 检查泛型注册冲突、非法载荷与未支持的默认类型。
    /// </summary>
    [Fact]
    public void GenericRegistrations()
    {
        var builder = BinarySerializer.CreateBuilder().AddGenericFormatter(typeof(Pair<,>), typeof(PairCodec<,>));
        Assert.Throws<ArgumentException>(() => builder.AddGenericFormatter(typeof(Pair<,>), typeof(PairCodec<,>)));
        Assert.Throws<ArgumentException>(() => builder.AddGenericFormatter(typeof(Box<>), typeof(PairCodec<,>)));
        var codec = builder.Build();
        Check(new Pair<int, string>(42, "中"), codec: codec);
        Invalid<Pair<int, string>>(BinarySerializer.Serialize(new[] { 1 }), codec);
        Assert.False(codec.TryGetFormatter<object>(out _));
        Assert.False(codec.TryGetFormatter<int[,]>(out _));
        Assert.False(codec.TryGetFormatter<IList<int>>(out _));
        Assert.False(codec.TryGetFormatter<Action>(out _));
        Assert.True(codec.TryGetFormatter<Pair<int, string>>(out _));
    }

    #endregion
}
