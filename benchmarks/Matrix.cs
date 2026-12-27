using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using ExtenderApp.Serialization;
using Perfolizer.Horology;

/// <summary>
/// 在同一进程中按样本和操作测量，数据生成及一致性校验均在计时外完成。
/// </summary>
public partial class Matrix
{
    /// <summary>
    /// 按样本和操作保存预先构造的调用及帧长。
    /// </summary>
    private static readonly Dictionary<string, (Action Invoke, int Bytes)> Cases = new();

    /// <summary>
    /// 当前测量的操作。
    /// </summary>
    private Action _invoke = null!;

    public IEnumerable<string> Names => Cases.Keys;

    [ParamsSource(nameof(Names))]
    public string Name { get; set; } = "";

    /// <summary>
    /// 在计时前完成查找。
    /// </summary>
    [GlobalSetup]
    public void Setup() => _invoke = Cases[Name].Invoke;

    /// <summary>
    /// 每次执行一次指定操作。
    /// </summary>
    [Benchmark]
    public void Execute() => _invoke();

    /// <summary>
    /// 运行全部基准并按每次调用输出耗时、吞吐量、分配及回收次数。
    /// </summary>
    /// <param name="focus">是否仅对关键样本增加采样时间复测。</param>
    /// <returns>全部样本成功时返回零。</returns>
    public static int Run(bool focus = false)
    {
        Populate();
        if (focus)
        {
            string[] selected = [
                "Ints1024/Span", "Ints1024/LengthSpan", "Ints1024/Writer", "Ints1024/Read",
                "Ints1024/Seq1", "Ints1024/Seq2", "Ints1024/Seq16", "Ints1024/Seq3021",
                "Random/Span", "Random/Read", "Extreme/Read", "List1024/Span",
                "Bytes65536/Array", "Bytes65536/Read", "Bytes65536/Span", "Bytes65536/LengthSpan"
            ];
            foreach (string key in Cases.Keys.Except(selected).ToArray()) Cases.Remove(key);
            if (Cases.Count != selected.Length) throw new InvalidOperationException("复测样本缺失");
        }
        var job = Job.Default.WithToolchain(InProcessEmitToolchain.Instance)
            .WithWarmupCount(focus ? 5 : 4).WithIterationCount(focus ? 11 : 9)
            .WithIterationTime(TimeInterval.FromMilliseconds(focus ? 100 : 40));
        var config = ManualConfig.Create(DefaultConfig.Instance).AddJob(job).AddDiagnoser(MemoryDiagnoser.Default);
        var summary = BenchmarkRunner.Run<Matrix>(config);
        Console.WriteLine("RESULT Sample,Operation,Bytes,MedianNs,MeanNs,StdDevNs,OpsPerSecond,AllocatedB,Gen0Per1k,Gen1Per1k,Gen2Per1k");
        int completed = 0;
        foreach (var report in summary.Reports)
        {
            if (!report.Success || report.ResultStatistics is not { } stats) continue;
            string key = (string)report.BenchmarkCase.Parameters[nameof(Name)];
            var gc = report.GcStats;
            double scale = 1000d / gc.TotalOperations;
            Console.WriteLine(FormattableString.Invariant(
                $"RESULT {key.Replace('/', ',')},{Cases[key].Bytes},{stats.Median:F3},{stats.Mean:F3},{stats.StandardDeviation:F3},{1e9 / stats.Median:F1},{gc.GetBytesAllocatedPerOperation(report.BenchmarkCase)},{gc.Gen0Collections * scale:F5},{gc.Gen1Collections * scale:F5},{gc.Gen2Collections * scale:F5}"));
            completed++;
        }
        return completed == Cases.Count ? 0 : 1;
    }

    /// <summary>
    /// 注册常用操作，选定样本额外比较各缓冲区入口。
    /// </summary>
    /// <typeparam name="T">输入类型。</typeparam>
    /// <param name="name">样本名称。</param>
    /// <param name="value">预先构造的值。</param>
    /// <param name="codec">独立序列化实例。</param>
    /// <param name="interfaces">是否测量全部缓冲区接口。</param>
    private static void Add<T>(string name, T value, BinarySerialization? codec = null, bool interfaces = false)
    {
        codec ??= BinarySerializer.Default;
        var bytes = codec.Serialize(value);
        var destination = new byte[bytes.Length];
        if (codec.GetLength(value) != bytes.Length || !codec.TrySerialize(destination, value, out int n) ||
            n != bytes.Length || !bytes.AsSpan().SequenceEqual(destination) ||
            !codec.Serialize(codec.Deserialize<T>(bytes)).AsSpan().SequenceEqual(bytes))
            throw new InvalidOperationException(name);

        Cases.Add(name + "/Array", (() => codec.Serialize(value), bytes.Length));
        Cases.Add(name + "/Span", (() =>
        {
            if (!codec.TrySerialize(destination, value, out _)) throw new InvalidOperationException();
        }, bytes.Length));
        Cases.Add(name + "/Read", (() => codec.Deserialize<T>(bytes), bytes.Length));
        Cases.Add(name + "/Length", (() => codec.GetLength(value), bytes.Length));
        if (!interfaces) return;
        var output = new ArrayBufferWriter<byte>(bytes.Length);
        Cases.Add(name + "/LengthSpan", (() =>
        {
            int size = checked((int)codec.GetLength(value));
            if (!codec.TrySerialize(destination.AsSpan(0, size), value, out _)) throw new InvalidOperationException();
        }, bytes.Length));
        Cases.Add(name + "/Writer", (() =>
        {
            var writer = new SpanWriter<byte>(destination);
            codec.Serialize(ref writer, value);
        }, bytes.Length));
        Cases.Add(name + "/BufferWriter", (() =>
        {
            output.ResetWrittenCount();
            codec.Serialize(output, value);
        }, bytes.Length));
        Cases.Add(name + "/Owner", (() =>
        {
            codec.Serialize(value, out var owner);
            owner.Dispose();
        }, bytes.Length));
        Cases.Add(name + "/Reader", (() =>
        {
            var reader = new SpanReader<byte>(bytes);
            codec.Deserialize<T>(ref reader);
        }, bytes.Length));
        Cases.Add(name + "/TryRead", (() =>
        {
            if (codec.TryDeserialize<T>(bytes, out _, out _) != BinaryReadStatus.Success)
                throw new InvalidOperationException();
        }, bytes.Length));
        foreach (int count in new[] { 1, 2, 16, bytes.Length })
        {
            var sequence = Segment.Split(bytes, count);
            Cases.Add(name + "/Seq" + count, (() =>
            {
                var reader = new SequenceReader<byte>(sequence);
                codec.Deserialize<T>(ref reader);
            }, bytes.Length));
        }
    }

    /// <summary>
    /// 创建固定数据分布，便于在不同运行时复测。
    /// </summary>
    private static void Populate()
    {
        var random = new Random(2026);
        Add("Int32", int.MaxValue);
        Add("UInt32", uint.MaxValue);
        Add("Int64", long.MinValue);
        Add("UInt64", ulong.MaxValue);
        Add("Decimal", 12345.6789m);
        Add("Guid", Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        Add("DateTime", DateTime.UnixEpoch);
        Add("TimeSpan", TimeSpan.FromDays(1));
        Add("Enum", DayOfWeek.Friday);
        Add<int?>("Nullable", 42);
        Add("Version", new Version(1, 2, 3, 4));
        Add("Uri", new Uri("https://example.org/a?q=42"));
        Add("IP", IPAddress.IPv6Loopback);
        Add("Endpoint", new IPEndPoint(IPAddress.Loopback, 80));
        Add<Type>("Type", typeof(Player), BinarySerializer.CreateBuilder().AddKnownType<Player>(1).Build());
        foreach (int size in new[] { 0, 16, 128, 1024, 65536 })
        {
            Add("Ascii" + size, new string('a', size));
            if (size == 0) continue;
            Add("Chinese" + size, new string('中', size));
            Add("Emoji" + size, string.Concat(Enumerable.Repeat("🌏", size / 2)));
            Add("Mixed" + size, string.Concat(Enumerable.Repeat("a中🌏", size / 4)));
        }
        foreach (int size in new[] { 16, 1024, 65536, 131072, 1048576 })
            Add("Bytes" + size, new byte[size], interfaces: size == 65536);
        Add("ByteMemory", new Memory<byte>(new byte[65536]));
        Add<ReadOnlyMemory<byte>>("ByteROM", new byte[65536]);
        foreach (int size in new[] { 0, 1, 10, 100, 1000, 10000 })
        {
            var data = Enumerable.Range(0, size).ToArray();
            Add("Ints" + size, data);
            Add("List" + size, data.ToList());
            Add("Map" + size, data.ToDictionary(i => i));
        }
        var ints = Enumerable.Range(0, 1024).ToArray();
        Add("Ints1024", ints, interfaces: true);
        Add("List1024", ints.ToList());
        Add("Small", ints.Select(i => i % 64).ToArray());
        Add("Negative", ints.Select(i => -i).ToArray());
        Add("Extreme", ints.Select(i => i % 2 == 0 ? int.MaxValue : int.MinValue).ToArray());
        Add("Random", ints.Select(_ => (int)random.NextInt64(int.MinValue, 1L + int.MaxValue)).ToArray());
        Add("Longs", ints.Select(i => (long)i).ToArray());
        Add("UInts", ints.Select(i => (uint)i).ToArray());
        Add("ULongs", ints.Select(i => (ulong)i).ToArray());
        Add("Floats", ints.Select(i => (float)i).ToArray());
        Add("Doubles", ints.Select(i => (double)i).ToArray());
        Add("Strings", ints.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray());
        Add("IntMemory", ints.AsMemory());
        Add<ReadOnlyMemory<int>>("IntROM", ints);
        Add("Queue", new Queue<int>(ints));
        Add("Stack", new Stack<int>(ints));
        Add("Linked", new LinkedList<int>(ints));
        Add("HashSet", ints.ToHashSet());
        Add("SortedSet", new SortedSet<int>(ints));
        var map = ints.ToDictionary(i => i);
        Add("Map1024", map);
        Add("Concurrent", new ConcurrentDictionary<int, int>(map));
        Add("SortedMap", new SortedDictionary<int, int>(map));
        Add("SortedList", new SortedList<int, int>(map));
        Add("StringMap", ints.ToDictionary(i => "Key" + i));
        var internalType = typeof(BinarySerializer).Assembly.GetType("ExtenderApp.Serialization.Contracts.ValueOrList`1", true)!
            .MakeGenericType(typeof(int));
        var list = (IList<int>)Activator.CreateInstance(internalType)!;
        foreach (int i in ints) list.Add(i);
        typeof(Matrix).GetMethod(nameof(Add), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(internalType).Invoke(null, ["ValueOrList", list, null, false]);
        AddModels();
    }
}
