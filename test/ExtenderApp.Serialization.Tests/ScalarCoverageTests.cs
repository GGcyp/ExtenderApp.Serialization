using System.Net;
using System.Text;
using static ExtenderApp.Serialization.Tests.CodecAssertions;

namespace ExtenderApp.Serialization.Tests;

/// <summary>
/// 检查 V2 标量的表示范围、位模式和固定编码。
/// </summary>
public class ScalarCoverageTests
{
    #region 数值

    /// <summary>
    /// 验证布尔标记和整数的每个变长编码分界点。
    /// </summary>
    [Fact]
    public void IntegerBoundaries()
    {
        Check(false, hex: "4541532102000000000101");
        Check(true, hex: "4541532102000000000102");
        Check(sbyte.MinValue);
        Check(sbyte.MaxValue);
        Check(byte.MinValue);
        Check(byte.MaxValue);
        Check(short.MinValue);
        Check(short.MaxValue);
        Check(ushort.MinValue);
        Check(ushort.MaxValue);
        Check(int.MinValue);
        Check(int.MaxValue);
        Check(uint.MinValue);
        Check(uint.MaxValue);
        Check(long.MinValue);
        Check(long.MaxValue);
        Check(ulong.MinValue);
        Check(ulong.MaxValue);
        Check(char.MinValue);
        Check(char.MaxValue);
        Check('\uD800');
        Check(0L);
        Check(-1L);
        for (int bits = 7; bits <= 63; bits += 7)
        {
            ulong edge = 1UL << bits;
            long signed = 1L << (bits - 1);
            foreach (var n in new[] { edge - 1, edge })
            {
                Check(n);
                Assert.Equal(Frame.Size + 1 + bits / 7 + (n == edge ? 1 : 0), BinarySerializer.GetLength(n));
                if (n <= uint.MaxValue) Check((uint)n);
            }
            foreach (var n in new[] { -signed - 1, -signed, signed - 1, signed })
            {
                Check(n);
                if (n is >= int.MinValue and <= int.MaxValue) Check((int)n);
            }
        }
    }

    /// <summary>
    /// 校验浮点特殊值、十进制小数位数和负零。
    /// </summary>
    [Fact]
    public void NumericBits()
    {
        foreach (float n in new[] { float.NegativeInfinity, float.PositiveInfinity, float.MinValue,
                     BitConverter.Int32BitsToSingle(0x7fc00012) })
            Check(n, x => Assert.Equal(BitConverter.SingleToInt32Bits(n), BitConverter.SingleToInt32Bits(x)));
        foreach (double n in new[] { double.NegativeInfinity, double.MaxValue, BitConverter.Int64BitsToDouble(0x7ff8000000000012) })
            Check(n, x => Assert.Equal(BitConverter.DoubleToInt64Bits(n), BitConverter.DoubleToInt64Bits(x)));
        foreach (decimal n in new[] { decimal.MaxValue, 1.2300m, new decimal(0, 0, 0, true, 28), 1e-28m })
            Check(n, x => Assert.Equal(decimal.GetBits(n), decimal.GetBits(x)));
    }

    /// <summary>
    /// 使用 sbyte 存储的枚举样本。
    /// </summary>
    private enum Code0 : sbyte { First = 1, Second = 2 }

    /// <summary>
    /// 使用 byte 存储的枚举样本。
    /// </summary>
    [Flags]
    private enum Code1 : byte { First = 1, Second = 2 }

    /// <summary>
    /// 使用 short 存储的枚举样本。
    /// </summary>
    private enum Code2 : short { First = 1, Second = 2 }

    /// <summary>
    /// 使用 ushort 存储的枚举样本。
    /// </summary>
    private enum Code3 : ushort { First = 1, Second = 2 }

    /// <summary>
    /// 使用 int 存储的枚举样本。
    /// </summary>
    private enum Code4 : int { First = 1, Second = 2 }

    /// <summary>
    /// 使用 uint 存储的枚举样本。
    /// </summary>
    private enum Code5 : uint { First = 1, Second = 2 }

    /// <summary>
    /// 使用 long 存储的枚举样本。
    /// </summary>
    private enum Code6 : long { First = 1, Second = 2 }

    /// <summary>
    /// 使用 ulong 存储的枚举样本。
    /// </summary>
    private enum Code7 : ulong { First = 1, Second = 2 }

    /// <summary>
    /// 校验全部枚举底层类型、未命名值、组合标记和可空值。
    /// </summary>
    [Fact]
    public void EnumAndNullable()
    {
        Check((Code0)sbyte.MinValue);
        Check((Code1)byte.MaxValue);
        Check((Code2)short.MinValue);
        Check((Code3)ushort.MaxValue);
        Check((Code4)int.MinValue);
        Check((Code5)uint.MaxValue);
        Check((Code6)long.MinValue);
        Check((Code7)ulong.MaxValue);
        Check<Code1?>(Code1.First | Code1.Second);
        Check<Code1?>(null);
        Check<decimal?>(0m);
        Check<Guid?>(null);
        Check<DateTime?>(DateTime.UnixEpoch);
        Check(new List<Guid?[]> { new Guid?[] { null, Guid.Empty } },
            x => Assert.Equal(new Guid?[] { null, Guid.Empty }, Assert.Single(x)));
    }

    #endregion

    #region 文本与特殊类型

    /// <summary>
    /// 验证 UTF-8 字节长度分界及无效代理字符。
    /// </summary>
    [Fact]
    public void TextBoundaries()
    {
        foreach (int size in new[] { 127, 128, 16383, 16384 })
            Check(new string('x', size - 8) + "\0中🌏");
        Assert.Throws<EncoderFallbackException>(() => BinarySerializer.Serialize("\uD800"));
        Assert.Throws<EncoderFallbackException>(() => BinarySerializer.GetLength("\uDC00"));
    }

    /// <summary>
    /// 检查大端标识符、日期种类和时间跨度。
    /// </summary>
    [Fact]
    public void TemporalAndGuid()
    {
        Check(Guid.Empty);
        Check(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),
            hex: "45415321020000000012081000112233445566778899AABBCCDDEEFF");
        foreach (var kind in Enum.GetValues<DateTimeKind>())
        foreach (var time in new[] { DateTime.MinValue, DateTime.MaxValue, new DateTime(2024, 2, 29, 12, 0, 0) })
        {
            var value = DateTime.SpecifyKind(time, kind);
            Check(value, x => Assert.Equal((value.Ticks, kind), (x.Ticks, x.Kind)));
        }
        foreach (long ticks in new[] { long.MinValue, -1L, 0, 1, long.MaxValue }) Check(TimeSpan.FromTicks(ticks));
    }

    /// <summary>
    /// 校验网络地址、端口、原始路径及引用空值。
    /// </summary>
    [Fact]
    public void NetworkAndVersion()
    {
        Check<Version?>(null);
        Check<Uri?>(null);
        Check<IPAddress?>(null);
        Check<IPEndPoint?>(null);
        foreach (var ip in new[] { IPAddress.Any, IPAddress.Broadcast, IPAddress.IPv6Loopback, IPAddress.Parse("fe80::1%3") })
        {
            Check(ip);
            Check(new IPEndPoint(ip, 0));
            Check(new IPEndPoint(ip, 65535));
        }
        foreach (var text in new[] { "../a%20b?x=中", "https://example.org/a%2Fb#part" })
            Check(new Uri(text, UriKind.RelativeOrAbsolute), uri => Assert.Equal(text, uri.OriginalString));
    }

    /// <summary>
    /// 校验类型编号的唯一性和实例隔离。
    /// </summary>
    [Fact]
    public void KnownTypes()
    {
        var builder = BinarySerializer.CreateBuilder().AddKnownType<int>(1);
        Assert.Throws<ArgumentException>(() => builder.AddKnownType<int>(2));
        Assert.Throws<ArgumentException>(() => builder.AddKnownType<string>(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddKnownType<string>(0));
        var first = builder.Build();
        var second = BinarySerializer.CreateBuilder().AddKnownType<string>(1).Build();
        Check<Type?>(null, codec: first);
        Check<Type>(typeof(int), codec: first);
        Assert.Same(typeof(string), second.Deserialize<Type>(first.Serialize<Type>(typeof(int))));
    }

    #endregion
}
