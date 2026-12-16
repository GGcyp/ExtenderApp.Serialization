using System.Buffers;
using System.Net;

namespace ExtenderApp.Serialization.Tests;

public class ProtocolTests
{
    private static T RoundTrip<T>(T value)
    {
        var data = BinarySerializer.Serialize(value);
        Assert.Equal(data.Length, BinarySerializer.GetLength(value));
        var exact = new byte[data.Length];
        Assert.True(BinarySerializer.TrySerialize(exact, value, out var written));
        Assert.Equal(data.Length, written);
        Assert.Equal(data, exact);
        Assert.False(BinarySerializer.TrySerialize(exact.AsSpan(1), value, out int shortWrite));
        Assert.Equal(0, shortWrite);

        var output = new ArrayBufferWriter<byte>();
        BinarySerializer.Serialize(output, value);
        Assert.Equal(data, output.WrittenSpan.ToArray());

        BinarySerializer.Serialize(value, out var leased);
        using (leased) Assert.Equal(data, leased.Memory.ToArray());
        return BinarySerializer.Deserialize<T>(data);
    }

    [Fact]
    public void ConcurrentOutputLeasesRemainIndependent()
    {
        Parallel.For(0, 5000, i =>
        {
            string original = i.ToString() + new string('中', i % 500);
            byte[] bytes = BinarySerializer.Serialize(original);
            Assert.Equal(original, BinarySerializer.Deserialize<string>(bytes));
            BinarySerializer.Serialize(original, out var lease);
            using (lease) Assert.Equal(bytes, lease.Memory.ToArray());
        });
    }

    [Fact]
    public void StableWireExamples()
    {
        Assert.Equal("454153210200000000020354", Convert.ToHexString(RoundTripBytes(42)));
        Assert.Equal("4541532102000000000100", Convert.ToHexString(RoundTripBytes<string?>(null)));
        Assert.Equal("454153210200000000020700", Convert.ToHexString(RoundTripBytes("")));
        Assert.Equal("45415321020000000009063FF8000000000000", Convert.ToHexString(RoundTripBytes(1.5d)));

        static byte[] RoundTripBytes<T>(T value)
        {
            Assert.Equal(value, RoundTrip(value));
            return BinarySerializer.Serialize(value);
        }
    }

    [Fact]
    public void PrimitiveBoundaries()
    {
        Assert.Equal(long.MinValue, RoundTrip(long.MinValue));
        Assert.Equal(long.MaxValue, RoundTrip(long.MaxValue));
        Assert.Equal(int.MinValue, RoundTrip(int.MinValue));
        Assert.Equal(ulong.MaxValue, RoundTrip(ulong.MaxValue));
        Assert.Equal(uint.MaxValue, RoundTrip(uint.MaxValue));
        Assert.Equal(short.MinValue, RoundTrip(short.MinValue));
        Assert.Equal(sbyte.MinValue, RoundTrip(sbyte.MinValue));
        Assert.Equal(byte.MaxValue, RoundTrip(byte.MaxValue));
        Assert.Equal(ushort.MaxValue, RoundTrip(ushort.MaxValue));
        Assert.Equal('中', RoundTrip('中'));
        Assert.Equal(decimal.MinValue, RoundTrip(decimal.MinValue));
        Assert.Equal(DateTime.UnixEpoch, RoundTrip(DateTime.UnixEpoch));
        Assert.Equal(TimeSpan.MinValue, RoundTrip(TimeSpan.MinValue));
        Assert.Equal(42, RoundTrip<int?>(42));
        Assert.Null(RoundTrip<int?>(null));
        var guid = Guid.Parse("000000c0-0000-0000-0000-000000000000");
        Assert.Equal(guid, RoundTrip<Guid?>(guid));
        Assert.Equal(IPAddress.Parse("10.0.0.1"), RoundTrip(IPAddress.Parse("10.0.0.1")));
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 3000), RoundTrip(new IPEndPoint(IPAddress.IPv6Loopback, 3000)));
        foreach (var v in new[] { new Version(1, 2), new Version(1, 2, 3), new Version(1, 2, 3, 4) })
            Assert.Equal(v, RoundTrip(v));
    }

    [Fact]
    public void PreservesFloatingPointBits()
    {
        foreach (var number in new[] { -0d, double.MinValue, double.Epsilon, double.PositiveInfinity,
                     Math.PI, BitConverter.Int64BitsToDouble(0x7ff8_0000_0000_0001) })
            Assert.Equal(BitConverter.DoubleToInt64Bits(number), BitConverter.DoubleToInt64Bits(RoundTrip(number)));
        foreach (var number in new[] { -0f, float.MaxValue, float.NaN, float.Epsilon, 1.2345f })
            Assert.Equal(BitConverter.SingleToInt32Bits(number), BitConverter.SingleToInt32Bits(RoundTrip(number)));
    }

    [Fact]
    public void CollectionsKeepNullEmptyOrderAndEnums()
    {
        Assert.Null(RoundTrip<byte[]?>(null));
        Assert.Null(RoundTrip<int[]?>(null));
        Assert.Empty(RoundTrip(Array.Empty<int>()));
        Assert.Empty(RoundTrip(Array.Empty<byte>()));
        var bytes = new byte[] { 0, 1, 2, 255 };
        Assert.Equal(bytes, RoundTrip(bytes));
        Assert.Equal(bytes, RoundTrip(bytes.AsMemory()).ToArray());
        Assert.Equal(bytes, RoundTrip<ReadOnlyMemory<byte>>(bytes).ToArray());
        Assert.Equal(new[] { 1, 2 }, RoundTrip(new Memory<int>([1, 2])).ToArray());
        var stack = new Stack<int>([1, 2, 3]);
        Assert.Equal(stack.ToArray(), RoundTrip(stack).ToArray());
        var days = new[] { DayOfWeek.Friday, DayOfWeek.Saturday };
        Assert.Equal(days, RoundTrip(days));
        Assert.Equal(new int?[] { 1, null, -42 }, RoundTrip(new List<int?> { 1, null, -42 }));
        Assert.Equal(days, RoundTrip(new Dictionary<string, DayOfWeek[]> { ["日"] = days })["日"]);
    }

    [Theory]
    [InlineData(85)]
    [InlineData(86)]
    [InlineData(21846)]
    [InlineData(100000)]
    public void Utf8Length(int count)
    {
        var value = new string('中', count) + "🌏";
        Assert.Equal(value, RoundTrip(value));
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> bytes) => Memory = bytes;
        internal Segment Append(ReadOnlyMemory<byte> bytes)
        {
            var tail = new Segment(bytes) { RunningIndex = RunningIndex + Memory.Length };
            Next = tail;
            return tail;
        }
    }

    [Fact]
    public void IntegerSequencesMatchScalarEncodingAcrossEverySplit()
    {
        int[] values = [int.MinValue, -8193, -8192, -65, -64, -1, 0, 63, 64, 8191, 8192, int.MaxValue];
        var frame = BinarySerializer.Serialize(values);
        var scalarPayloads = values.SelectMany(i => BinarySerializer.Serialize(i).Skip(Frame.Size));
        Assert.Equal(scalarPayloads, frame.Skip(Frame.Size + 2));
        Assert.Equal(values, RoundTrip(values));
        Assert.Equal(frame, BinarySerializer.Serialize(values.ToList()));
        Assert.Equal(frame, BinarySerializer.Serialize(values.AsMemory()));
        Assert.Equal(frame, BinarySerializer.Serialize<ReadOnlyMemory<int>>(values));
        for (int i = 1; i < frame.Length; i++)
        {
            var head = new Segment(frame.AsMemory(0, i));
            var end = head.Append(frame.AsMemory(i));
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(head, 0, end, end.Memory.Length));
            Assert.Equal(values, BinarySerializer.Deserialize<int[]>(ref reader));
            Assert.True(reader.End);
        }
    }

    [Theory]
    [InlineData("454153210200000000050901038000")]
    [InlineData("4541532102000000000409010380")]
    [InlineData("454153210200000000080901038080808010")]
    public void InvalidArrayIntegersDoNotAdvanceTheReader(string hex)
    {
        var frame = Convert.FromHexString(hex);
        Assert.Equal(BinaryReadStatus.InvalidData, BinarySerializer.TryDeserialize<int[]>(frame, out _, out var n));
        Assert.Equal(0, n);
        var head = new Segment(frame.AsMemory(0, frame.Length - 1));
        var end = head.Append(frame.AsMemory(frame.Length - 1));
        var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(head, 0, end, 1));
        try { BinarySerializer.Deserialize<int[]>(ref reader); Assert.Fail("应拒绝非法整数"); }
        catch (InvalidDataException) { Assert.Equal(0, reader.Consumed); }
    }

    [Fact]
    public void AllSegmentBoundariesAndConcatenatedFrames()
    {
        var value = new Dictionary<string, double[]> { [new string('中', 86)] = [1.5d, 0, Math.PI] };
        var first = BinarySerializer.Serialize(value);
        var data = first.Concat(BinarySerializer.Serialize(123)).ToArray();
        for (int i = 1; i < data.Length; i++)
        {
            var head = new Segment(data.AsMemory(0, i));
            var end = head.Append(data.AsMemory(i));
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(head, 0, end, end.Memory.Length));
            var copy = BinarySerializer.Deserialize<Dictionary<string, double[]>>(ref reader);
            Assert.Equal(value.Single().Value, copy[value.Single().Key]);
            Assert.Equal(first.Length, reader.Consumed);
            Assert.Equal(123, BinarySerializer.Deserialize<int>(ref reader));
            Assert.True(reader.End);
        }
        Assert.Throws<InvalidDataException>(() => BinarySerializer.Deserialize<Dictionary<string, double[]>>(data));
        Assert.Equal(BinaryReadStatus.Success, BinarySerializer.TryDeserialize<Dictionary<string, double[]>>(data, out _, out var consumed));
        Assert.Equal(first.Length, consumed);
    }

    [Fact]
    public void InvalidOrIncompleteFramesDoNotConsumeInput()
    {
        var data = BinarySerializer.Serialize(new byte[] { 1, 2, 3 });
        for (int i = 0; i < data.Length; i++)
        {
            Assert.Equal(BinaryReadStatus.NeedMoreData, BinarySerializer.TryDeserialize<byte[]>(data.AsSpan(0, i), out _, out var n));
            Assert.Equal(0, n);
        }
        data[11] = 4;
        var reader = new SpanReader<byte>(data);
        var seqReader = new SequenceReader<byte>(new ReadOnlySequence<byte>(data));
        try { BinarySerializer.Deserialize<byte[]>(ref reader); Assert.Fail("应拒绝不完整的二进制值"); }
        catch (InvalidDataException) { Assert.Equal(0, reader.Consumed); }
        try { BinarySerializer.Deserialize<byte[]>(ref seqReader); Assert.Fail("应拒绝不完整的二进制值"); }
        catch (InvalidDataException) { Assert.Equal(0, seqReader.Consumed); }
        Assert.Equal(BinaryReadStatus.InvalidData, BinarySerializer.TryDeserialize<byte[]>(data, out _, out _));
        data[4]++;
        Assert.Equal(BinaryReadStatus.UnsupportedVersion, BinarySerializer.TryDeserialize<byte[]>(data, out _, out _));
    }

    [Theory]
    [InlineData("45415321020000000003038000")]
    [InlineData("454153210200000000020380")]
    [InlineData("45415321020000000002030000")]
    [InlineData("45415321020000000003030000")]
    [InlineData("454153210200FFFFFFFF")]
    public void RejectsInvalidIntegerOrFrame(string hex)
    {
        Assert.Throws<InvalidDataException>(() => BinarySerializer.Deserialize<int>(Convert.FromHexString(hex)));
    }
}
