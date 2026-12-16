using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Tests;

public class OptimizedCodecTests
{
    private sealed class Model
    {
        [BinaryMember(1, IsRequired = true)] public int Id { get; set; }
        [BinaryMember(2)] public string? Name { get; set; } = "default";
    }

    [BinaryObject]
    private sealed class Empty { }

    [Fact]
    public void TaggedReadsAcceptReorderingAndSkipUnknownFieldsButRejectDuplicates()
    {
        // 字段 2、未知数组 3、必填字段 1。
        var data = Convert.FromHexString("4541532102000000000E0B03020701410309010304010354");
        var item = BinarySerializer.Deserialize<Model>(data);
        Assert.Equal((42, "A"), (item.Id, item.Name));
        Assert.NotNull(BinarySerializer.Deserialize<Empty>(data));
        Assert.NotNull(BinarySerializer.Deserialize<Empty>(BinarySerializer.Serialize(new Empty())));
        var duplicate = Convert.FromHexString("454153210200000000080B02010302010304");
        Assert.Throws<InvalidDataException>(() => BinarySerializer.Deserialize<Model>(duplicate));
    }

    [Fact]
    public void FastPathsEnforceDepthAndSizeAndDoNotResolveEmptyContainers()
    {
        var shallow = BinarySerializer.CreateBuilder().WithOptions(new() { MaxDepth = 1 }).Build();
        void CheckDepth<T>(T value)
        {
            Assert.Throws<InvalidDataException>(() => shallow.Serialize(value));
            Assert.Throws<InvalidDataException>(() => shallow.GetLength(value));
            var frame = BinarySerializer.Serialize(value);
            Assert.Throws<InvalidDataException>(() => shallow.Deserialize<T>(frame));
        }
        CheckDepth(new Model { Id = 1 });
        CheckDepth(new int[] { 42 });
        CheckDepth(new List<int> { 42 });
        CheckDepth(new Dictionary<string, int> { ["x"] = 1 });
        Assert.Empty(shallow.Deserialize<object[]>(shallow.Serialize(Array.Empty<object>())));
        Assert.Empty(shallow.Deserialize<Dictionary<object, object>>(shallow.Serialize(new Dictionary<object, object>())));

        var small = BinarySerializer.CreateBuilder().WithOptions(new() { MaxPayloadBytes = 4 }).Build();
        Assert.Equal(14, small.Serialize(new int[] { 63 }).Length);
        Assert.Equal(14, small.Serialize(new byte[] { 1, 2 }).Length);
        Assert.Throws<InvalidDataException>(() => small.Serialize(new int[] { 64 }));
        Assert.Throws<InvalidDataException>(() => small.GetLength(new int[] { 64 }));
        Assert.Throws<InvalidDataException>(() => small.Serialize(new byte[] { 1, 2, 3 }));
        Assert.Throws<UnsupportedVersionException>(() => small.Serialize(Array.Empty<byte>(), 1));
    }

    private sealed class IntVersion : IVersionFormatter<int>
    {
        public int Version => 2;
        public void Serialize(ref BinaryWriter writer, int value) => writer.WriteInt32(value + writer.Version);
        public int Deserialize(ref BinaryReader reader) => reader.ReadInt32() - reader.Version;
    }

    [Fact]
    public void ElementAndMemberPlansKeepIndependentVersions()
    {
        var custom = BinarySerializer.CreateBuilder().AddVersionFormatter<int, IntVersion>().Build();
        var frame = custom.Serialize(new int[] { 1, 2 });
        Assert.Equal("09020D0203060D020308", Convert.ToHexString(frame.AsSpan(Frame.Size)));
        Assert.Equal(frame, custom.Serialize(new List<int> { 1, 2 }));
        Assert.Equal(frame, custom.Serialize(new Memory<int>([1, 2])));
        Assert.Equal(new[] { 1, 2 }, custom.Deserialize<int[]>(frame));
        Assert.Equal(new[] { 1, 2 }, custom.Deserialize<List<int>>(frame));
        var model = new Model { Id = 1 };
        var bytes = custom.Serialize(model);
        Assert.Equal((byte)Token.Versioned, bytes[Frame.Size + 3]);
        Assert.Equal(1, custom.Deserialize<Model>(bytes).Id);
        Assert.Equal((byte)Token.Signed, BinarySerializer.Serialize(model)[Frame.Size + 3]);
        var map = custom.Serialize(new Dictionary<int, int> { [1] = 2 });
        Assert.Equal("0A010D0203060D020308", Convert.ToHexString(map.AsSpan(Frame.Size)));
        Assert.Equal(2, custom.Deserialize<Dictionary<int, int>>(map)[1]);
    }

    private sealed class Offset : IBinaryFormatter<int>
    {
        public void Serialize(ref BinaryWriter writer, int value) => writer.WriteInt32(value + 10);
        public int Deserialize(ref BinaryReader reader) => reader.ReadInt32() - 10;
    }

    [Fact]
    public void CustomScalarOverridesRemainLocalToTheirSerializer()
    {
        var custom = BinarySerializer.CreateBuilder().AddFormatter<int, Offset>().Build();
        var model = new Model { Id = 2 };
        Assert.Equal(12, BinarySerializer.Deserialize<Model>(custom.Serialize(model)).Id);
        Assert.Equal(2, BinarySerializer.Deserialize<Model>(BinarySerializer.Serialize(model)).Id);
        Assert.Equal(new[] { 11, 12 }, BinarySerializer.Deserialize<int[]>(custom.Serialize(new int[] { 1, 2 })));
        Assert.Equal(new[] { 1, 2 }, custom.Deserialize<int[]>(BinarySerializer.Serialize(new int[] { 11, 12 })));
    }

    private sealed class Reentrant : IBinaryFormatter<byte[]>
    {
        public void Serialize(ref BinaryWriter writer, byte[] value)
        {
            writer.WriteArrayHeader(2);
            writer.WriteInt32(value.Length);
            if (value.Length == 0) throw new InvalidOperationException();
            writer.WriteBytes(BinarySerializer.Serialize((int)value[0]));
        }

        public byte[] Deserialize(ref BinaryReader reader)
        {
            Assert.Equal(2, reader.ReadArrayHeader());
            int length = reader.ReadInt32();
            var first = BinarySerializer.Deserialize<int>(reader.ReadBytes());
            return Enumerable.Repeat((byte)first, length).ToArray();
        }
    }

    private sealed class MutatingInt(List<int> source) : IBinaryFormatter<int>
    {
        public void Serialize(ref BinaryWriter writer, int value)
        {
            source.Clear();
            writer.WriteInt32(value);
        }

        public int Deserialize(ref BinaryReader reader) => reader.ReadInt32();
    }

    [Fact]
    public void CustomFormatterCannotSilentlyChangeTheListDuringEnumeration()
    {
        List<int> items = [1, 2, 3];
        var serializer = BinarySerializer.CreateBuilder().AddFormatter<int>(() => new MutatingInt(items)).Build();
        Assert.Throws<InvalidOperationException>(() => serializer.Serialize(items));
    }

    [Fact]
    public void NestedAndFailedCallsDoNotShareOrLeakPooledState()
    {
        var custom = BinarySerializer.CreateBuilder().AddFormatter<byte[], Reentrant>().Build();
        byte[] value = [42, 42];
        for (int i = 0; i < 3; i++)
        {
            Assert.Throws<InvalidOperationException>(() => custom.Serialize(Array.Empty<byte>()));
            var frame = custom.Serialize(value);
            Assert.Equal((byte)Token.Array, frame[Frame.Size]);
            Assert.Equal(value, custom.Deserialize<byte[]>(frame));
            Assert.Equal(frame.Length, custom.GetLength(value));
        }
    }
}
