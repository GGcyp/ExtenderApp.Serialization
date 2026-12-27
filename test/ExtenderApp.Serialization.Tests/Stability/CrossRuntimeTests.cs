using System.Buffers;
using System.Net;
using ExtenderApp.Serialization.Contracts;
using Xunit.Abstractions;

namespace ExtenderApp.Serialization.Tests.Stability;

/// <summary>
/// 使用固定样本验证本地往返或另一运行时实际写出的文件。
/// </summary>
public sealed class CrossRuntimeTests
{
    /// <summary>
    /// 记录实际读写方向和样本数。
    /// </summary>
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// 设置当前测试的日志通道。
    /// </summary>
    /// <param name="output">测试输出。</param>
    public CrossRuntimeTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// 具有独立版本和嵌套成员的对象。
    /// </summary>
    [BinaryObject(Version = 2, Independent = true)]
    private sealed class Record
    {
        [BinaryMember(1, IsRequired = true)] public int Id { get; set; }
        [BinaryMember(2)] public string? Name { get; set; }
        [BinaryMember(3)] public Point Location { get; set; }
    }

    /// <summary>
    /// 具有固定顺序的坐标结构。
    /// </summary>
    [BinaryObject(Layout = BinaryLayout.Compact)]
    private struct Point
    {
        [BinaryMember(1)] public int X { get; set; }
        [BinaryMember(2)] public int Y { get; set; }
    }

    /// <summary>
    /// 按脚本指定的阶段导出或校验字节，未指定目录时执行本地样本验证。
    /// </summary>
    [Fact]
    public void ExchangeCorpus()
    {
        string? root = Environment.GetEnvironmentVariable("EAS_EXCHANGE_DIR");
        string mode = root == null ? "local" : Environment.GetEnvironmentVariable("EAS_EXCHANGE_MODE")!;
        Assert.Contains(mode, new[] { "local", "export", "import" });
        int runtime = Environment.Version.Major;
        Assert.Contains(runtime, new[] { 8, 10 });
        int source = mode == "import" ? 18 - runtime : runtime;
        string? directory = root == null ? null : Path.Combine(root, $"net{source}");
        if (mode == "export") Directory.CreateDirectory(directory!);
        var codec = BinarySerializer.CreateBuilder().AddKnownType<Record>(7).EnableLegacyRead().Build();
        var legacy = BinarySerialization.CreateLegacy();
        int count = 0;

        byte[] Transfer(string name, byte[] bytes)
        {
            count++;
            if (mode == "local") return bytes;
            string file = Path.Combine(directory!, name + ".bin");
            if (mode == "import") return File.ReadAllBytes(file);
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            stream.Write(bytes);
            return bytes;
        }

        void V2<T>(string name, T value, Action<T>? verify = null)
        {
            byte[] expected = codec.Serialize(value);
            byte[] bytes = Transfer(name, expected);
            verify ??= x => Assert.Equal(value, x);
            verify(codec.Deserialize<T>(bytes));
            var reader = new SequenceReader<byte>(CodecAssertions.Split(bytes));
            verify(codec.Deserialize<T>(ref reader));
            Assert.True(reader.End);
            Assert.Equal(expected, bytes);
        }

        void Legacy<T>(string name, T value)
        {
            byte[] bytes = Transfer("legacy-" + name, legacy.Serialize(value));
            Assert.Equal(value, codec.DeserializeLegacy<T>(bytes));
        }

        V2("signed", new long[] { long.MinValue, -1, 0, 1, long.MaxValue });
        V2("unsigned", new ulong[] { 0, 127, 128, ulong.MaxValue });
        V2("decimal", -123.4500m, x => Assert.Equal(decimal.GetBits(-123.4500m), decimal.GetBits(x)));
        V2("double", BitConverter.Int64BitsToDouble(0x7ff8000000000042),
            x => Assert.Equal(0x7ff8000000000042, BitConverter.DoubleToInt64Bits(x)));
        V2("float", -0f, x => Assert.Equal(int.MinValue, BitConverter.SingleToInt32Bits(x)));
        V2("date", DateTime.UnixEpoch, x => Assert.Equal(DateTime.UnixEpoch.ToBinary(), x.ToBinary()));
        V2("duration", TimeSpan.MinValue);
        V2("guid", Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"));
        V2("version", new Version(1, 2, 3, 4));
        V2("endpoint", new IPEndPoint(IPAddress.IPv6Loopback, 65535));
        V2("uri", new Uri("../a%20b", UriKind.Relative), x => Assert.Equal("../a%20b", x.OriginalString));
        V2<Type>("type", typeof(Record));
        V2("nullable", new DayOfWeek?[] { null, DayOfWeek.Friday, (DayOfWeek)99 });
        V2("text", new string?[] { null, "", "\0中文🌏", new string('汉', 65536) });
        V2("blob", Enumerable.Range(0, 131072).Select(i => (byte)i).ToArray());
        V2("numbers", Enumerable.Range(0, 10000).Select(i => unchecked(i * 1664525 + 1013904223)).ToList());
        V2("map", new SortedDictionary<int, string?> { [42] = "中", [-5] = null },
            x => Assert.Equal(new[] { new KeyValuePair<int, string?>(-5, null), new(42, "中") }, x.ToArray()));
        var item = new Record { Id = 7, Name = "🌏", Location = new Point { X = -1, Y = 42 } };
        V2("record", item, x => Assert.Equal((7, "🌏", -1, 42), (x.Id, x.Name, x.Location.X, x.Location.Y)));
        V2("nested", new Record?[] { null, item }, x =>
        {
            Assert.Equal(2, x.Length);
            Assert.Null(x[0]);
            Assert.Equal((7, "🌏", -1, 42), (x[1]!.Id, x[1]!.Name, x[1]!.Location.X, x[1]!.Location.Y));
        });
        Legacy("signed", int.MinValue);
        Legacy("text", "兼容性🌏");
        Legacy("list", new List<int> { -1, 0, 42, int.MaxValue });
        Legacy("version", new Version(2, 3));
        Legacy("guid", Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"));
        Legacy<Type>("type", typeof(int));
        if (mode == "import") Assert.Equal(count, Directory.GetFiles(directory!, "*.bin").Length);
        _output.WriteLine($"模式 {mode}，来源 .NET {source}，当前 .NET {runtime}，样本 {count}");
    }
}
