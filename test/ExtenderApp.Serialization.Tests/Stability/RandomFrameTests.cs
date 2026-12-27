using System.Buffers;
using System.Buffers.Binary;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Tests.Stability;

/// <summary>
/// 使用固定种子复现随机往返、帧损坏和分段读取差异。
/// </summary>
public sealed class RandomFrameTests
{
    /// <summary>
    /// 组合不同长度及可空成员的测试对象。
    /// </summary>
    private sealed class Packet
    {
        [BinaryMember(1, IsRequired = true)] public int Id { get; set; }
        [BinaryMember(2)] public string? Text { get; set; }
        [BinaryMember(3)] public int[]? Values { get; set; }
        [BinaryMember(4)] public byte[]? Data { get; set; }
        [BinaryMember(5)] public Dictionary<int, List<int?>>? Groups { get; set; }
    }

    /// <summary>
    /// 比较原始字段，并对每次随机变异检查两种读取入口是否一致。
    /// </summary>
    /// <param name="seed">用于复现数据及破坏位置的种子。</param>
    [Theory]
    [InlineData(12345)]
    [InlineData(8675309)]
    [InlineData(20261226)]
    public void RoundTripAndMutations(int seed)
    {
        var rng = new Random(seed);
        for (int i = 0; i < 1000; i++)
        {
            byte[] bytes = new byte[rng.Next(257)];
            rng.NextBytes(bytes);
            var values = new int[rng.Next(129)];
            rng.NextBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
            var value = new Packet
            {
                Id = rng.Next(int.MinValue, int.MaxValue),
                Text = i % 5 == 0 ? null : new string((char)rng.Next(0, 0xD800), rng.Next(64)) + "🌏\0",
                Values = values,
                Data = bytes,
                Groups = new() { [i] = [null, 0, int.MinValue, rng.Next(), int.MaxValue] }
            };
            byte[] frame = BinarySerializer.Serialize(value);
            Assert.Equal(frame.Length, BinarySerializer.GetLength(value));
            var copy = BinarySerializer.Deserialize<Packet>(frame);
            Assert.Equal((value.Id, value.Text), (copy.Id, copy.Text));
            Assert.Equal(values, copy.Values);
            Assert.Equal(bytes, copy.Data);
            Assert.Equal(value.Groups[i], copy.Groups![i]);
            CompareInputs<Packet>(frame);
            CompareInputs<Packet>(frame[..rng.Next(frame.Length)]);
            int position = rng.Next(Frame.Size, frame.Length);
            frame[position] ^= (byte)(1 << rng.Next(8));
            CompareInputs<Packet>(frame);
            frame[rng.Next(Frame.Size)] ^= (byte)rng.Next(1, 256);
            CompareInputs<Packet>(frame);
        }
    }

    /// <summary>
    /// 随机生成带正确帧头的任意载荷，固定首标记以进入不同解码分支。
    /// </summary>
    [Fact]
    public void RandomPayloads()
    {
        var random = new Random(751);
        for (int i = 0; i < 4096; i++)
        {
            var bytes = new byte[Frame.Size + random.Next(1, 97)];
            "EAS!"u8.CopyTo(bytes);
            bytes[4] = 2;
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(6), bytes.Length - Frame.Size);
            random.NextBytes(bytes.AsSpan(Frame.Size));
            switch (i % 8)
            {
                case 0: bytes[10] = 3; CompareInputs<long>(bytes); break;
                case 1: bytes[10] = 4; CompareInputs<uint>(bytes); break;
                case 2: bytes[10] = 7; CompareInputs<string>(bytes); break;
                case 3: bytes[10] = 9; CompareInputs<int[]>(bytes); break;
                case 4: bytes[10] = 10; CompareInputs<Dictionary<string, int>>(bytes); break;
                case 5: bytes[10] = 11; CompareInputs<Packet>(bytes); break;
                case 6: bytes[10] = 9; CompareInputs<decimal>(bytes); break;
                case 7: bytes[10] = 8; CompareInputs<Guid>(bytes); break;
            }
        }
    }

    /// <summary>
    /// 损坏的帧可能仍是合法值，按解码状态比较内容、消费长度及失败时的位置。
    /// </summary>
    /// <typeparam name="T">目标类型。</typeparam>
    /// <param name="frame">待检查的输入。</param>
    private static void CompareInputs<T>(byte[] frame)
    {
        var status = BinarySerializer.TryDeserialize<T>(frame, out var value, out int consumed);
        var sequence = new SequenceReader<byte>(CodecAssertions.Split(frame));
        T result;
        try { result = BinarySerializer.Deserialize<T>(ref sequence); }
        catch (Exception error) when (error is EndOfStreamException or UnsupportedVersionException or InvalidDataException)
        {
            Assert.Equal(error switch
            {
                EndOfStreamException => BinaryReadStatus.NeedMoreData,
                UnsupportedVersionException => BinaryReadStatus.UnsupportedVersion,
                _ => BinaryReadStatus.InvalidData
            }, status);
            Assert.Equal(0, consumed);
            Assert.Equal(0, sequence.Consumed);
            return;
        }
        Assert.Equal(BinaryReadStatus.Success, status);
        Assert.Equal(consumed, sequence.Consumed);
        Assert.Equal(BinarySerializer.Serialize(value), BinarySerializer.Serialize(result));
    }
}
