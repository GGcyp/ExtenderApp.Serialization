using System.Diagnostics;
using ExtenderApp.Serialization;

/// <summary>
/// 独立进程首调延迟和固定工作线程数的吞吐量测量。
/// </summary>
internal static class RuntimeMeasurements
{
    /// <summary>
    /// 选择首次调用的样本，进程启动和数据构造不计时。
    /// </summary>
    /// <param name="sample">样本名称。</param>
    /// <param name="phase">首次解析或首次写入。</param>
    /// <returns>操作成功时返回零。</returns>
    internal static int First(string sample, string phase) => sample switch
    {
        "Player" => MeasureFirst(sample, phase, new Player { Id = 1001, Name = "Beacon", Level = 7 }),
        "Ints1024" => MeasureFirst(sample, phase, Enumerable.Range(0, 1024).ToArray()),
        "Map1024" => MeasureFirst(sample, phase, Enumerable.Range(0, 1024).ToDictionary(i => i)),
        _ => throw new ArgumentException(nameof(sample))
    };

    /// <summary>
    /// 分别在新进程中测量首次解析或首次写入及其后的首次读取。
    /// </summary>
    /// <typeparam name="T">样本类型。</typeparam>
    /// <param name="sample">样本名称。</param>
    /// <param name="phase">测量阶段。</param>
    /// <param name="value">样本数据。</param>
    /// <returns>操作成功时返回零。</returns>
    private static int MeasureFirst<T>(string sample, string phase, T value)
    {
        if (phase == "Resolve")
        {
            var serializer = BinarySerialization.CreateDefault();
            long baseline = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            bool found = serializer.TryGetFormatter<T>(out var formatter);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
            GC.KeepAlive(formatter);
            Console.WriteLine(FormattableString.Invariant($"{sample},Resolve,{ms:F4},{allocated}"));
            return found ? 0 : 1;
        }
        if (phase != "Write") throw new ArgumentException(nameof(phase));
        long before = GC.GetAllocatedBytesForCurrentThread();
        long begin = Stopwatch.GetTimestamp();
        byte[] bytes = BinarySerializer.Serialize(value);
        double write = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        long middle = GC.GetAllocatedBytesForCurrentThread();
        long encoded = Stopwatch.GetTimestamp();
        T copy = BinarySerializer.Deserialize<T>(bytes);
        double read = Stopwatch.GetElapsedTime(encoded).TotalMilliseconds;
        long after = GC.GetAllocatedBytesForCurrentThread();
        if (!bytes.AsSpan().SequenceEqual(BinarySerializer.Serialize(copy))) return 1;
        Console.WriteLine(FormattableString.Invariant($"{sample},Write,{write:F4},{middle - before}"));
        Console.WriteLine(FormattableString.Invariant($"{sample},ReadAfterWrite,{read:F4},{after - middle}"));
        return 0;
    }

    /// <summary>
    /// 以独立线程共享序列化实例，预热后测量并发读写。
    /// </summary>
    /// <returns>正常完成时返回零。</returns>
    internal static int ParallelThroughput()
    {
        Console.WriteLine("Sample,Operation,Threads,Trial,OpsPerSecond,AllocatedB");
        MeasureThreads("Player", new Player { Id = 1001, Name = "Beacon", Level = 7 });
        MeasureThreads("Ints1024", Enumerable.Range(0, 1024).ToArray());
        return 0;
    }

    /// <summary>
    /// 使用同步起点和固定批量，按最后一个线程的结束时间计算总吞吐量。
    /// </summary>
    /// <typeparam name="T">共享只读样本类型。</typeparam>
    /// <param name="name">样本名称。</param>
    /// <param name="value">样本数据。</param>
    private static void MeasureThreads<T>(string name, T value)
    {
        var codec = BinarySerializer.Default;
        var frame = codec.Serialize(value);
        foreach (bool read in new[] { false, true })
        foreach (int count in new[] { 1, 2, 4, 8, 16 })
        {
            long start = 0;
            var totals = new (long Operations, long Bytes, long End)[count];
            using var gate = new Barrier(count, _ => start = Stopwatch.GetTimestamp());
            var threads = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                int index = i;
                threads[i] = new Thread(() =>
                {
                    var buffer = new byte[frame.Length];
                    for (int trial = 0; trial <= 5; trial++)
                    {
                        gate.SignalAndWait();
                        long baseline = GC.GetAllocatedBytesForCurrentThread();
                        long operations = 0;
                        long end;
                        do
                        {
                            if (read)
                            {
                                for (int j = 0; j < 64; j++) codec.Deserialize<T>(frame);
                            }
                            else
                            {
                                for (int j = 0; j < 64; j++)
                                    if (!codec.TrySerialize(buffer, value, out _)) throw new InvalidOperationException();
                            }
                            operations += 64;
                            end = Stopwatch.GetTimestamp();
                        } while (end - start < Stopwatch.Frequency / 4);
                        totals[index] = (operations, GC.GetAllocatedBytesForCurrentThread() - baseline, end);
                        // 汇总前保证各线程都已提交，第二道同步防止覆盖本轮数据。
                        long begin = start;
                        gate.SignalAndWait();
                        if (index == 0 && trial > 0)
                        {
                            long calls = totals.Sum(t => t.Operations);
                            double rate = calls / Stopwatch.GetElapsedTime(begin, totals.Max(t => t.End)).TotalSeconds;
                            double bytes = (double)totals.Sum(t => t.Bytes) / calls;
                            Console.WriteLine(FormattableString.Invariant(
                                $"{name},{(read ? "Read" : "Span")},{count},{trial},{rate:F1},{bytes:F2}"));
                        }
                    }
                });
                threads[i].Start();
            }
            foreach (var thread in threads) thread.Join();
        }
    }
}
