using System.Buffers;
using System.Diagnostics.Tracing;

namespace ExtenderApp.Serialization.Tests.Stability;

/// <summary>
/// 检查数组租还、异常路径、重入以及输出所有权。
/// </summary>
public sealed class PoolRecoveryTests
{
    /// <summary>
    /// 仅记录当前同步测试线程的数组池事件，按缓冲区编号核对归还。
    /// </summary>
    private sealed class PoolEvents : EventListener
    {
        /// <summary>
        /// 当前观察线程，零表示暂停。
        /// </summary>
        private int _thread;

        /// <summary>
        /// 尚未归还的缓冲区编号。
        /// </summary>
        private readonly HashSet<int> _active = [];

        internal int Rents { get; private set; }
        internal int Returns { get; private set; }
        internal bool Unmatched { get; private set; }
        internal int Outstanding => _active.Count;

        /// <summary>
        /// 启用共享数组池的租还事件。
        /// </summary>
        /// <param name="source">运行时事件源。</param>
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource")
                EnableEvents(source, EventLevel.Verbose);
        }

        /// <summary>
        /// 开始记录当前线程的同步操作。
        /// </summary>
        internal void Start() => _thread = Environment.CurrentManagedThreadId;

        /// <summary>
        /// 停止记录，避免断言及测试框架影响统计。
        /// </summary>
        internal void Stop() => _thread = 0;

        /// <summary>
        /// 核对同一缓冲区是否重复租用或重复归还。
        /// </summary>
        /// <param name="data">缓冲区事件及其标识。</param>
        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            if (Environment.CurrentManagedThreadId != _thread || data.Payload?[0] is not int id) return;
            if (data.EventName == "BufferRented")
            {
                Rents++;
                if (!_active.Add(id)) Unmatched = true;
            }
            else if (data.EventName == "BufferReturned")
            {
                Returns++;
                if (!_active.Remove(id)) Unmatched = true;
            }
        }
    }

    /// <summary>
    /// 在写入器扩容和重入后按输入主动抛出异常。
    /// </summary>
    private sealed class Fault : IBinaryFormatter<byte[]>
    {
        /// <summary>
        /// 写入二进制值和嵌套帧，首字节为零时模拟异常。
        /// </summary>
        /// <param name="writer">目标写入器。</param>
        /// <param name="value">非空测试数据。</param>
        public void Serialize(ref BinaryWriter writer, byte[] value)
        {
            writer.WriteArrayHeader(2);
            writer.WriteBytes(value);
            writer.WriteBytes(BinarySerializer.Serialize(value.Length));
            if (value[0] == 0) throw new IOException("写入故障");
        }

        /// <summary>
        /// 读取部分载荷后按首字节模拟异常。
        /// </summary>
        /// <param name="reader">输入读取器。</param>
        /// <returns>已校验长度的字节数组。</returns>
        public byte[] Deserialize(ref BinaryReader reader)
        {
            if (reader.ReadArrayHeader() != 2) throw new InvalidDataException();
            var data = reader.ReadBytes()!;
            if (data[0] == 2) throw new IOException("读取故障");
            if (BinarySerializer.Deserialize<int>(reader.ReadBytes()) != data.Length) throw new InvalidDataException();
            return data;
        }
    }

    /// <summary>
    /// 模拟成功接收帧头后拒绝载荷的目标缓冲区。
    /// </summary>
    private sealed class RejectBody : IBufferWriter<byte>
    {
        /// <summary>
        /// 暂存已提交的帧头。
        /// </summary>
        private readonly byte[] _header = new byte[Frame.Size];

        internal int Committed { get; private set; }

        /// <summary>
        /// 记录已提交字节数。
        /// </summary>
        /// <param name="count">本次提交的长度。</param>
        public void Advance(int count) => Committed += count;

        /// <summary>
        /// 首次提供帧头位置，随后模拟外部写入故障。
        /// </summary>
        /// <param name="sizeHint">需要的最少字节数。</param>
        /// <returns>接收帧头的内存。</returns>
        public Memory<byte> GetMemory(int sizeHint = 0) =>
            Committed == 0 && sizeHint <= _header.Length ? _header : throw new IOException("目标不可写");

        /// <summary>
        /// 取得可写区域。
        /// </summary>
        /// <param name="sizeHint">需要的最少字节数。</param>
        /// <returns>可写字节范围。</returns>
        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }

    /// <summary>
    /// 在成功、扩容后异常以及跨段文本解码失败时核对每次租还。
    /// </summary>
    /// <param name="path">本轮要验证的调用路径。</param>
    [Theory]
    [InlineData("owner")]
    [InlineData("write")]
    [InlineData("utf8")]
    [InlineData("limit")]
    [InlineData("sink")]
    public void BalancedRentals(string path)
    {
        var codec = BinarySerializer.CreateBuilder().AddFormatter<byte[], Fault>().Build();
        var limited = BinarySerializer.CreateBuilder().WithOptions(new() { MaxPayloadBytes = 1024 }).Build();
        var block = new byte[131072];
        block[0] = 1;
        codec.Serialize(block, out var initial);
        initial.Dispose();
        var broken = BinarySerializer.Serialize(new string('a', 4096));
        broken[^1] = 0xFF;
        var sequence = CodecAssertions.Split(broken);
        var text = new string('b', 2048);
        var output = new ArrayBufferWriter<byte>();
        using var events = new PoolEvents();
        for (int i = 0; i < 32; i++)
        {
            block[0] = path == "write" ? (byte)0 : (byte)1;
            int previous = events.Rents;
            var sink = new RejectBody();
            Exception? failure = null;
            events.Start();
            try
            {
                switch (path)
                {
                    case "owner":
                        codec.Serialize(block, out var owner);
                        owner.Dispose();
                        owner.Dispose();
                        break;
                    case "write": codec.Serialize(output, block); break;
                    case "sink": codec.Serialize(sink, block); break;
                    case "limit": limited.Serialize(text); break;
                    case "utf8":
                        var reader = new SequenceReader<byte>(sequence);
                        BinarySerializer.Deserialize<string>(ref reader);
                        break;
                }
            }
            catch (Exception ex) { failure = ex; }
            finally { events.Stop(); }
            if (path == "owner") Assert.Null(failure);
            else if (path is "write" or "sink") Assert.IsType<IOException>(failure);
            else Assert.IsType<InvalidDataException>(failure);
            if (path == "sink") Assert.Equal(Frame.Size, sink.Committed);
            Assert.True(events.Rents > previous);
            Assert.False(events.Unmatched);
            Assert.Equal(events.Rents, events.Returns);
            Assert.Equal(0, events.Outstanding);
            Assert.Equal(0, output.WrittenCount);
            block[0] = 1;
            Assert.Equal(block, codec.Deserialize<byte[]>(codec.Serialize(block)));
        }
    }

    /// <summary>
    /// 已持有的租约不应被后续重入、异常或其他线程的租用覆盖。
    /// </summary>
    [Fact]
    public void OutstandingLeaseSurvivesReuse()
    {
        var value = new byte[65536];
        new Random(49).NextBytes(value);
        BinarySerializer.Serialize(value, out var held);
        using (held)
        {
            var expected = held.Memory.ToArray();
            Parallel.For(0, 1024, i =>
            {
                var bytes = new byte[65536];
                bytes[0] = (byte)i;
                BinarySerializer.Serialize(bytes, out var other);
                using (other)
                {
                    other.Memory.Span.Fill(0xFF);
                    Assert.True(held.Memory.Span.SequenceEqual(expected));
                }
            });
            Assert.Equal(value, BinarySerializer.Deserialize<byte[]>(held.Memory.Span));
        }
    }

    /// <summary>
    /// 用户格式化器抛出异常时不提交位置，跳过已知坏帧后继续读取。
    /// </summary>
    [Fact]
    public void RetryAfterFormatterFailure()
    {
        var codec = BinarySerializer.CreateBuilder().AddFormatter<byte[], Fault>().Build();
        var good = new byte[] { 1, 3, 5 };
        var bad = codec.Serialize(new byte[] { 2, 4 });
        byte[] input = [.. bad, .. codec.Serialize(good)];
        var span = new SpanReader<byte>(input);
        var sequence = new SequenceReader<byte>(CodecAssertions.Split(input));
        var writer = new SpanWriter<byte>(new byte[1024]);
        for (int i = 0; i < 64; i++)
        {
            try { codec.Deserialize<byte[]>(ref span); Assert.Fail("应触发读取故障"); }
            catch (IOException) { Assert.Equal(0, span.Consumed); }
            try { codec.Deserialize<byte[]>(ref sequence); Assert.Fail("应触发读取故障"); }
            catch (IOException) { Assert.Equal(0, sequence.Consumed); }
            try { codec.Serialize(ref writer, new byte[] { 0 }); Assert.Fail("应触发写入故障"); }
            catch (IOException) { Assert.Equal(0, writer.Consumed); }
        }
        span.Advance(bad.Length);
        sequence.Advance(bad.Length);
        Assert.Equal(good, codec.Deserialize<byte[]>(ref span));
        Assert.Equal(good, codec.Deserialize<byte[]>(ref sequence));
        codec.Serialize(ref writer, good);
        Assert.Equal(codec.GetLength(good), writer.Consumed);
    }
}
