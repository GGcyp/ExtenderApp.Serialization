using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using ExtenderApp.Serialization;
using ExtenderApp.Serialization.Contracts;
using Perfolizer.Horology;

if (args is ["--matrix"]) return Matrix.Run();
if (args is ["--focus", var mask] && OperatingSystem.IsWindows())
{
    using var process = Process.GetCurrentProcess();
    process.ProcessorAffinity = (nint)Convert.ToInt64(mask, 16);
    return Matrix.Run(focus: true);
}
if (args is ["--first", var sample, var phase]) return RuntimeMeasurements.First(sample, phase);
if (args is ["--parallel"]) return RuntimeMeasurements.ParallelThroughput();

if (args is ["--cold"])
{
    var player = new Player { Id = 1001, Name = "Beacon", Level = 7 };
    long start = Stopwatch.GetTimestamp();
    var frame = BinarySerializer.Serialize(player);
    long encoded = Stopwatch.GetTimestamp();
    var copy = BinarySerializer.Deserialize<Player>(frame);
    long end = Stopwatch.GetTimestamp();
    Console.WriteLine($"Serialize {Stopwatch.GetElapsedTime(start, encoded).TotalMilliseconds:F3} ms " +
        $"Deserialize {Stopwatch.GetElapsedTime(encoded, end).TotalMilliseconds:F3} ms");
    return copy.Id == player.Id && copy.Name == player.Name && copy.Level == player.Level ? 0 : 1;
}

var job = Job.Default.WithToolchain(InProcessEmitToolchain.Instance)
    .WithWarmupCount(5).WithIterationCount(11).WithIterationTime(TimeInterval.FromMilliseconds(100));
var config = ManualConfig.Create(DefaultConfig.Instance).AddJob(job)
    .AddDiagnoser(MemoryDiagnoser.Default).AddColumn(StatisticColumn.Median);
Type[] cases = [typeof(Throughput<Player>), typeof(Throughput<Player[]>), typeof(Throughput<int[]>),
    typeof(Throughput<List<int>>), typeof(Throughput<byte[]>)];

foreach (var summary in BenchmarkRunner.Run(cases, config))
foreach (var report in summary.Reports)
{
    if (!report.Success) return 1;
    var test = report.BenchmarkCase;
    Console.WriteLine($"{test.Descriptor.Type.GenericTypeArguments[0]} {test.Descriptor.WorkloadMethod.Name} " +
        $"{report.ResultStatistics!.Median:F2} ns {report.GcStats.GetBytesAllocatedPerOperation(test)} B");
}
return 0;

[BinaryObject]
public sealed class Player
{
    [BinaryMember(1)] public int Id { get; set; }
    [BinaryMember(2)] public string Name { get; set; } = "";
    [BinaryMember(3)] public int Level { get; set; }
}

public class Throughput<T>
{
    private T _value = default!;
    private byte[] _frame = null!;
    private byte[] _destination = null!;

    [GlobalSetup]
    public void Setup()
    {
        _value = (T)(typeof(T) == typeof(Player) ? (object)new Player { Id = 1001, Name = "Beacon", Level = 7 }
            : typeof(T) == typeof(Player[]) ? Enumerable.Range(0, 100)
                .Select(i => new Player { Id = 1001 + i, Name = $"Player{i}", Level = 1 + i % 50 }).ToArray()
            : typeof(T) == typeof(int[]) ? Enumerable.Range(0, 1024).ToArray()
            : typeof(T) == typeof(List<int>) ? Enumerable.Range(0, 1024).ToList()
            : Enumerable.Range(0, 65536).Select(i => (byte)i).ToArray());

        _frame = Serialize();
        _destination = new byte[BinarySerializer.GetLength(_value)];
        if (WriteSpan() != _frame.Length || !_frame.AsSpan().SequenceEqual(_destination) ||
            JsonSerializer.Serialize(_value) != JsonSerializer.Serialize(Deserialize()))
            throw new InvalidOperationException($"Round-trip failed for {typeof(T)}");
        Console.WriteLine($"SHA256 {typeof(T)} {Convert.ToHexString(SHA256.HashData(_frame))}");
    }

    [Benchmark] public byte[] Serialize() => BinarySerializer.Serialize(_value);
    [Benchmark] public int WriteSpan() => BinarySerializer.TrySerialize(_destination, _value, out var written)
        ? written : throw new InvalidOperationException();
    [Benchmark] public T Deserialize() => BinarySerializer.Deserialize<T>(_frame);
}
