using System.Net;
using static ExtenderApp.Serialization.Tests.CodecAssertions;

namespace ExtenderApp.Serialization.Tests;

/// <summary>
/// 用按旧协议编码规则手工构造的固定样本检查迁移入口和无帧读写。
/// </summary>
public class LegacyFixtureTests
{
    /// <summary>
    /// 验证历史标量和容器字节，不使用当前写入器生成期望值。
    /// </summary>
    [Fact]
    public void FixedValues()
    {
        var reader = BinarySerializer.CreateBuilder().EnableLegacyRead().Build();
        var legacy = BinarySerialization.CreateLegacy();
        Check('A', codec: legacy, hex: "CC41");
        Check(new DateTime(42), codec: legacy, hex: "CC2A");
        Check(TimeSpan.FromTicks(42), codec: legacy, hex: "CC2A");
        Check(new IPEndPoint(IPAddress.Loopback, 80), codec: legacy, hex: "047F000001CC50");
        Assert.Equal(new DateTime(42), reader.DeserializeLegacy<DateTime>(Convert.FromHexString("CC2A")));
        Assert.Equal(TimeSpan.FromTicks(42), reader.DeserializeLegacy<TimeSpan>(Convert.FromHexString("CC2A")));
        var items = Convert.FromHexString("DDCC03CC03CC01CC02");
        int[] expected = [3, 1, 2];
        Assert.Equal(expected, reader.DeserializeLegacy<int[]>(items));
        Assert.Equal(expected, reader.DeserializeLegacy<Queue<int>>(items).ToArray());
        Assert.Equal(expected, reader.DeserializeLegacy<LinkedList<int>>(items).ToArray());
        Assert.Equal(expected, reader.DeserializeLegacy<Memory<int>>(items).ToArray());
        Assert.Equal(expected, reader.DeserializeLegacy<ReadOnlyMemory<int>>(items).ToArray());
        var map = Convert.FromHexString("DECC02CC02CC03CC01CC04");
        var old = reader.DeserializeLegacy<SortedDictionary<int, int>>(map);
        Assert.Equal(new[] { 1, 2 }, old.Keys.ToArray());
        Assert.Equal(4, old[1]);
        Assert.Equal(3, old[2]);
        Check(old, x => Assert.Equal(old.ToArray(), x.ToArray()));
    }

    /// <summary>
    /// 检查历史数值格式化器的极值。
    /// </summary>
    /// <param name="kind">数值的声明类型。</param>
    [Theory]
    [InlineData("sbyte")]
    [InlineData("byte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    public void LegacyNumbers(string kind)
    {
        var legacy = BinarySerialization.CreateLegacy();
        switch (kind)
        {
            case "sbyte":
                Check(sbyte.MinValue, codec: legacy);
                Check(sbyte.MaxValue, codec: legacy);
                break;
            case "byte":
                Check(byte.MinValue, codec: legacy);
                Check(byte.MaxValue, codec: legacy);
                break;
            case "short":
                Check(short.MinValue, codec: legacy);
                Check(short.MaxValue, codec: legacy);
                break;
            case "ushort":
                Check(ushort.MinValue, codec: legacy);
                Check(ushort.MaxValue, codec: legacy);
                break;
            case "int":
                Check(int.MinValue, codec: legacy);
                Check(int.MaxValue, codec: legacy);
                break;
            case "uint":
                Check(uint.MinValue, codec: legacy);
                Check(uint.MaxValue, codec: legacy);
                break;
            case "long":
                Check(long.MinValue, codec: legacy);
                Check(long.MaxValue, codec: legacy);
                break;
            case "ulong":
                Check(ulong.MinValue, codec: legacy);
                Check(ulong.MaxValue, codec: legacy);
                break;
            default: Assert.Fail(kind); break;
        }
    }

    /// <summary>
    /// 检查旧协议的类型名、绝对地址、时间和网络端点。
    /// </summary>
    [Fact]
    public void LegacySpecialValues()
    {
        var legacy = BinarySerialization.CreateLegacy();
        Check<Type>(typeof(int), codec: legacy);
        Check(new Uri("https://example.org/path"), codec: legacy);
        Check(new IPEndPoint(IPAddress.IPv6Loopback, 65535), codec: legacy);
        Check(DateTime.UnixEpoch, codec: legacy);
        Check(TimeSpan.MinValue, codec: legacy);
        Check('中', codec: legacy);
        Check(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), codec: legacy);
    }
}
