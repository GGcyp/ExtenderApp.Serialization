using System.Buffers;
using System.Net;
using static ExtenderApp.Serialization.Tests.CodecAssertions;

namespace ExtenderApp.Serialization.Tests;

/// <summary>
/// 检查损坏数据、输入边界及失败后的读写位置。
/// </summary>
public class InvalidInputTests
{
    /// <summary>
    /// 使用独立的帧头和载荷构造非法输入。
    /// </summary>
    /// <param name="body">十六进制载荷。</param>
    /// <returns>完整帧。</returns>
    private static byte[] Packet(string body) => Convert.FromHexString($"454153210200{body.Length / 2:X8}{body}");

    /// <summary>
    /// 验证类型不匹配、溢出和错误的标量表示。
    /// </summary>
    [Fact]
    public void MalformedScalars()
    {
        Invalid<bool>(Packet("FF"));
        Invalid<bool>(Packet("00"));
        Invalid<int>(Packet("0400"));
        Invalid<uint>(Packet("0300"));
        Invalid<byte>(BinarySerializer.Serialize(256u));
        Invalid<ushort>(BinarySerializer.Serialize(65536u));
        Invalid<char>(BinarySerializer.Serialize(65536u));
        Invalid<sbyte>(BinarySerializer.Serialize(-129));
        Invalid<short>(BinarySerializer.Serialize(32768));
        Invalid<int>(BinarySerializer.Serialize(long.MaxValue));
        Invalid<uint>(BinarySerializer.Serialize(ulong.MaxValue));
        Invalid<ulong>(Packet("04FFFFFFFFFFFFFFFFFF02"));
        Invalid<long>(Packet("038080808080808080808000"));
        Invalid<DayOfWeek>(BinarySerializer.Serialize(long.MaxValue));
        Invalid<int?>(Packet("02"));
        Invalid<float>(Packet("05000000"));
        Invalid<double>(Packet("0600000000000000"));
        Invalid<Guid>(Packet("080100"));
        Invalid<Guid>(Packet("08110000000000000000000000000000000000"));
        Invalid<DateTime>(BinarySerializer.Serialize(3155378976000000000L));
        Invalid<decimal>(Packet("0900"));
        Invalid<decimal>(Packet("09040300030003000302"));
        Invalid<Version>(BinarySerializer.Serialize("1.-2"));
        Invalid<Uri>(BinarySerializer.Serialize("http://["));
        Invalid<IPAddress>(BinarySerializer.Serialize("300.0.0.0"));
        Invalid<IPEndPoint>(BinarySerializer.Serialize("127.0.0.1:65536"));
    }

    /// <summary>
    /// 校验非法 UTF-8、不规范长度、伪造容器和空内存标记。
    /// </summary>
    [Fact]
    public void MalformedLengths()
    {
        Invalid<string>(Packet("0702C080"));
        Invalid<string>(Packet("0703EDA080"));
        Invalid<string>(Packet("0702F09F"));
        Invalid<string>(Packet("078000"));
        Invalid<string>(Packet("07FFFFFFFF07"));
        Invalid<byte[]>(Packet("08FFFFFFFF0F"));
        Invalid<Memory<byte>>(Packet("00"));
        Invalid<ReadOnlyMemory<int>>(Packet("00"));
        Invalid<List<int>>(Packet("09FFFFFFFF07"));
        Invalid<Queue<int>>(Packet("09020300"));
        Invalid<Dictionary<int, int>>(Packet("0A0203000300"));
        Invalid<int[]>(Packet("090103000300"));
    }

    /// <summary>
    /// 四种字典都应拒绝空键和重复键。
    /// </summary>
    [Fact]
    public void MapKeys()
    {
        foreach (var body in new[] { "0A01000300", "0A0207016103000701610302" })
        {
            var bytes = Packet(body);
            Invalid<Dictionary<string, int>>(bytes);
            Invalid<SortedList<string, int>>(bytes);
            Invalid<SortedDictionary<string, int>>(bytes);
            Invalid<System.Collections.Concurrent.ConcurrentDictionary<string, int>>(bytes);
        }
    }

    /// <summary>
    /// 检查帧头、每个截断位置、追加数据后的恢复和不足的写入空间。
    /// </summary>
    [Fact]
    public void FramingAndOffsets()
    {
        Invalid<int>(Convert.FromHexString("45415321020000000000"));
        Invalid<int>(Convert.FromHexString("004153210200000000020300"));
        var flags = Packet("0300");
        flags[5] = 1;
        Assert.Equal(BinaryReadStatus.UnsupportedVersion, BinarySerializer.TryDeserialize<int>(flags, out _, out int used));
        Assert.Equal(0, used);
        var value = new List<string?> { "🌏", null, "end" };
        var bytes = BinarySerializer.Serialize(value);
        for (int i = 0; i < bytes.Length; i++)
        {
            Assert.Equal(BinaryReadStatus.NeedMoreData,
                BinarySerializer.TryDeserialize<List<string?>>(bytes.AsSpan(0, i), out _, out used));
            Assert.Equal(0, used);
            var input = new SequenceReader<byte>(Split(bytes[..i]));
            try { BinarySerializer.Deserialize<List<string?>>(ref input); Assert.Fail("截断帧应等待数据"); }
            catch (EndOfStreamException) { Assert.Equal(0, input.Consumed); }
            var output = new SpanWriter<byte>(new byte[i + 1]);
            output.Advance(1);
            try { BinarySerializer.Serialize(ref output, value); Assert.Fail("目标空间不足"); }
            catch (DestinationTooSmallException) { Assert.Equal(1, output.Consumed); }
        }
        Assert.Equal(value, BinarySerializer.Deserialize<List<string?>>(bytes));
    }

    /// <summary>
    /// 对比刚好达到和超过各项限制时的读写结果。
    /// </summary>
    [Fact]
    public void ConfiguredLimits()
    {
        var codec = BinarySerializer.CreateBuilder().WithOptions(new()
            { MaxDepth = 2, MaxCollectionCount = 2, MaxPayloadBytes = 6 }).Build();
        Check(new[] { 1, 2 }, codec: codec);
        Check(new byte[4], codec: codec);
        Check("abcd", codec: codec);
        Invalid<byte[]>(BinarySerializer.Serialize(new byte[5]), codec);
        Assert.Throws<InvalidDataException>(() => codec.GetLength("abcde"));
        Assert.Throws<InvalidDataException>(() => codec.Serialize("abcde"));
        var count = BinarySerializer.CreateBuilder().WithOptions(new() { MaxCollectionCount = 2 }).Build();
        var three = new Dictionary<int, int> { [0] = 1, [1] = 2, [2] = 3 };
        Invalid<Dictionary<int, int>>(BinarySerializer.Serialize(three), count);
        Assert.Throws<InvalidDataException>(() => count.Serialize(three));
        Assert.Throws<InvalidDataException>(() => count.GetLength(three));
        var depth = BinarySerializer.CreateBuilder().WithOptions(new() { MaxDepth = 2 }).Build();
        int[][] nested = [[1]];
        Invalid<int[][]>(BinarySerializer.Serialize(nested), depth);
        Assert.Throws<InvalidDataException>(() => depth.Serialize(nested));
        Assert.Throws<InvalidDataException>(() => depth.GetLength(nested));
    }
}
