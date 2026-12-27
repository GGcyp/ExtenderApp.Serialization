using System.Diagnostics;
using ExtenderApp.Serialization.Contracts;
using Xunit.Abstractions;

namespace ExtenderApp.Serialization.Tests.Stability;

/// <summary>
/// 验证并发首用、实例隔离及长时间混合读写。
/// </summary>
public sealed class ConcurrencyTests
{
    /// <summary>
    /// 当前测试的输出通道。
    /// </summary>
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// 初始化压力测试日志。
    /// </summary>
    /// <param name="output">测试输出通道。</param>
    public ConcurrencyTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// 包含共享元素类型的对象。
    /// </summary>
    private sealed class Message
    {
        [BinaryMember(1)] public int Id { get; set; }
        [BinaryMember(2)] public string? Text { get; set; }
        [BinaryMember(3)] public int[] Values { get; set; } = [];
    }

    /// <summary>
    /// 使用固定偏移量区分两个实例的整数编码。
    /// </summary>
    private sealed class Offset : IBinaryFormatter<int>
    {
        /// <summary>
        /// 编码时使用的偏移量。
        /// </summary>
        private readonly int _delta;

        /// <summary>
        /// 设置该实例独有的偏移量。
        /// </summary>
        /// <param name="delta">整数偏移量。</param>
        internal Offset(int delta) => _delta = delta;

        /// <summary>
        /// 写入偏移后的整数。
        /// </summary>
        /// <param name="writer">载荷写入器。</param>
        /// <param name="value">原始整数。</param>
        public void Serialize(ref BinaryWriter writer, int value) => writer.WriteInt32(value + _delta);

        /// <summary>
        /// 恢复原始整数。
        /// </summary>
        /// <param name="reader">载荷读取器。</param>
        /// <returns>去除偏移后的整数。</returns>
        public int Deserialize(ref BinaryReader reader) => reader.ReadInt32() - _delta;
    }

    /// <summary>
    /// 每个工作线程持有独立的目标内存，并交替访问共享实例。
    /// </summary>
    /// <returns>所有工作线程完成后的任务。</returns>
    [Fact]
    public async Task SharedContexts()
    {
        const int workers = 16;
        int plus = 0, minus = 0;
        var positive = BinarySerializer.CreateBuilder().AddFormatter<int>(() =>
        {
            Interlocked.Increment(ref plus);
            return new Offset(17);
        }).Build();
        var negative = BinarySerializer.CreateBuilder().AddFormatter<int>(() =>
        {
            Interlocked.Increment(ref minus);
            return new Offset(-17);
        }).Build();
        int seconds = int.Parse(Environment.GetEnvironmentVariable("EAS_STRESS_SECONDS") ?? "0");
        using var gate = new Barrier(workers);
        long total = 0;
        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Factory.StartNew(() =>
        {
            var target = new byte[4096];
            var random = new Random(worker + 7231);
            if (!gate.SignalAndWait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
            var start = Stopwatch.GetTimestamp();
            int i = 0;
            do
            {
                bool sign = ((worker + i) & 1) == 0;
                var codec = sign ? positive : negative;
                int delta = sign ? 17 : -17;
                int id = random.Next(1_000_000);
                int[] values = [worker, id, -id, 0, i];
                var item = new Message { Id = id, Values = values, Text = i % 3 == 0 ? null : $"线程🌏{worker}-{i}" };
                switch ((worker + i / 2) % 3)
                {
                    case 0:
                        Assert.True(codec.TrySerialize(target, item, out int size));
                        Assert.Equal(codec.GetLength(item), size);
                        var frame = target.AsSpan(0, size);
                        var copy = codec.Deserialize<Message>(frame);
                        Assert.Equal((id, item.Text), (copy.Id, copy.Text));
                        Assert.True(values.AsSpan().SequenceEqual(copy.Values));
                        Assert.Equal(id + delta, BinarySerializer.Deserialize<Message>(frame).Id);
                        break;
                    case 1:
                        codec.Serialize(values, out var owner);
                        using (owner)
                        {
                            Assert.True(values.AsSpan().SequenceEqual(codec.Deserialize<int[]>(owner.Memory.Span)));
                            Assert.Equal(worker + delta, BinarySerializer.Deserialize<int[]>(owner.Memory.Span)[0]);
                            Assert.Equal(BinaryReadStatus.NeedMoreData,
                                codec.TryDeserialize<int[]>(owner.Memory.Span[..^1], out _, out int consumed));
                            Assert.Equal(0, consumed);
                        }
                        break;
                    default:
                        var map = new Dictionary<int, List<int>> { [id] = values.ToList() };
                        var bytes = codec.Serialize(map);
                        var restored = codec.Deserialize<Dictionary<int, List<int>>>(bytes);
                        Assert.True(values.SequenceEqual(restored[id]));
                        Assert.True(BinarySerializer.Deserialize<Dictionary<int, List<int>>>(bytes).ContainsKey(id + delta));
                        break;
                }
                i++;
            } while (i < 512 || Stopwatch.GetElapsedTime(start).TotalSeconds < seconds);
            Interlocked.Add(ref total, i);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(1, plus);
        Assert.Equal(1, minus);
        _output.WriteLine($"线程数 {workers}，总循环 {total}，目标秒数 {seconds}");
    }

    /// <summary>
    /// 并发初始化失败时验证失败范围只限于对应类型及配置。
    /// </summary>
    [Fact]
    public void FailedFactoryIsolation()
    {
        int created = 0;
        var codec = BinarySerializer.CreateBuilder().AddFormatter<int>(() =>
        {
            Interlocked.Increment(ref created);
            throw new InvalidOperationException("工厂故障");
        }).Build();
        Parallel.For(0, 512, i =>
        {
            var error = Assert.Throws<InvalidOperationException>(() => codec.Serialize(i));
            Assert.Equal("工厂故障", error.Message);
            Assert.Equal(i, BinarySerializer.Deserialize<int>(BinarySerializer.Serialize(i)));
            Assert.Equal("ok", codec.Deserialize<string>(codec.Serialize("ok")));
        });
        Assert.Equal(1, created);
    }
}
