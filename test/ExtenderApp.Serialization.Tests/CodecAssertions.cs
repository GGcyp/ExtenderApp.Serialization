using System.Buffers;

namespace ExtenderApp.Serialization.Tests;

/// <summary>
/// 对同一组数据交叉检查长度、各写入入口和逐帧读取结果。
/// </summary>
internal static class CodecAssertions
{
    /// <summary>
    /// 表示带有明确起始位置的输入分段。
    /// </summary>
    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        /// <summary>
        /// 将当前片段接到前一个片段之后。
        /// </summary>
        /// <param name="bytes">当前片段。</param>
        /// <param name="previous">前一个片段。</param>
        internal Segment(ReadOnlyMemory<byte> bytes, Segment? previous = null)
        {
            Memory = bytes;
            if (previous is null) return;
            RunningIndex = previous.RunningIndex + previous.Memory.Length;
            previous.Next = this;
        }
    }

    /// <summary>
    /// 构造包含空段、跨段帧头和跨段载荷的输入。
    /// </summary>
    /// <param name="bytes">原始输入。</param>
    /// <returns>保持原字节顺序的分段序列。</returns>
    internal static ReadOnlySequence<byte> Split(byte[] bytes)
    {
        var first = new Segment(default);
        var last = first;
        int step = Math.Max(1, bytes.Length / 512);
        for (int i = 0; i < bytes.Length; i += step)
        {
            last = new Segment(bytes.AsMemory(i, Math.Min(step, bytes.Length - i)), last);
            last = new Segment(default, last);
        }
        return new ReadOnlySequence<byte>(first, 0, last, 0);
    }

    /// <summary>
    /// 校验各接口对同一个值的编码、消费位置及解码结果。
    /// </summary>
    /// <typeparam name="T">声明的数据类型。</typeparam>
    /// <param name="value">待编码的值。</param>
    /// <param name="verify">检查解码结果的断言。</param>
    /// <param name="codec">可选的独立序列化实例。</param>
    /// <param name="hex">按协议预先确定的完整字节。</param>
    internal static void Check<T>(T value, Action<T>? verify = null, BinarySerialization? codec = null, string? hex = null)
    {
        codec ??= BinarySerializer.Default;
        verify ??= copy => Assert.Equal(value, copy);
        var bytes = codec.Serialize(value);
        if (hex != null) Assert.Equal(Convert.FromHexString(hex), bytes);
        Assert.Equal(bytes.Length, codec.GetLength(value));

        var buffer = new ArrayBufferWriter<byte>(1);
        codec.Serialize(buffer, value);
        Assert.Equal(bytes, buffer.WrittenSpan.ToArray());
        codec.Serialize(value, out var owner);
        using (owner) Assert.Equal(bytes, owner.Memory.ToArray());
        owner.Dispose();

        var exact = new byte[bytes.Length];
        Assert.True(codec.TrySerialize(exact, value, out int written));
        Assert.Equal(bytes.Length, written);
        Assert.Equal(bytes, exact);
        Assert.False(codec.TrySerialize(exact.AsSpan(1), value, out written));
        Assert.Equal(0, written);

        var storage = new byte[bytes.Length + 2];
        storage[0] = storage[^1] = 0xAB;
        var writer = new SpanWriter<byte>(storage.AsSpan(0, bytes.Length + 1));
        writer.Advance(1);
        codec.Serialize(ref writer, value);
        Assert.Equal(bytes.Length + 1, writer.Consumed);
        Assert.Equal(bytes, storage[1..^1]);
        Assert.Equal(0xAB, storage[0]);
        Assert.Equal(0xAB, storage[^1]);

        verify(codec.Deserialize<T>(bytes));
        Assert.Equal(BinaryReadStatus.Success, codec.TryDeserialize<T>(bytes, out var decoded, out int consumed));
        Assert.Equal(bytes.Length, consumed);
        verify(decoded);
        var span = new SpanReader<byte>(storage);
        span.Advance(1);
        verify(codec.Deserialize<T>(ref span));
        Assert.Equal(bytes.Length + 1, span.Consumed);
        var sequence = new SequenceReader<byte>(Split(storage));
        sequence.Advance(1);
        verify(codec.Deserialize<T>(ref sequence));
        Assert.Equal(bytes.Length + 1, sequence.Consumed);
    }

    /// <summary>
    /// 验证非法帧在连续及分段输入中均被拒绝，且不移动读取位置。
    /// </summary>
    /// <typeparam name="T">预期的读取类型。</typeparam>
    /// <param name="bytes">完整的非法帧。</param>
    /// <param name="codec">使用指定限制的序列化实例。</param>
    internal static void Invalid<T>(byte[] bytes, BinarySerialization? codec = null)
    {
        codec ??= BinarySerializer.Default;
        Assert.Equal(BinaryReadStatus.InvalidData, codec.TryDeserialize<T>(bytes, out _, out int consumed));
        Assert.Equal(0, consumed);
        byte[] input = [0xFF, .. bytes];
        var span = new SpanReader<byte>(input);
        span.Advance(1);
        try { codec.Deserialize<T>(ref span); Assert.Fail("连续输入应拒绝非法帧"); }
        catch (InvalidDataException) { Assert.Equal(1, span.Consumed); }
        var sequence = new SequenceReader<byte>(Split(input));
        sequence.Advance(1);
        try { codec.Deserialize<T>(ref sequence); Assert.Fail("分段输入应拒绝非法帧"); }
        catch (InvalidDataException) { Assert.Equal(1, sequence.Consumed); }
    }
}
