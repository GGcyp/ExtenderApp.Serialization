using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Tests;

public class ContractTests
{
    private sealed class Model
    {
        [BinaryMember(1)] public string? Name { get; set; }
        [BinaryMember(2)] public int Score { get; set; }
        [BinaryIgnore] public string? Ignored { get; set; }
        [SerializationsMember(false)] public int Hidden;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("明")]
    public void ObjectIsDistinctFromItsFirstMember(string? name)
    {
        var original = new Model { Score = 42, Name = name, Ignored = "abc", Hidden = 1 };
        var data = BinarySerializer.Serialize(original);
        Assert.Equal(BinarySerializer.GetLength(original), data.Length);
        var decoded = BinarySerializer.Deserialize<Model>(data);
        Assert.Equal(name, decoded.Name);
        Assert.Equal(42, decoded.Score);
        Assert.Null(decoded.Ignored);
        Assert.Equal(0, decoded.Hidden);
        Assert.Null(BinarySerializer.Deserialize<Model>(BinarySerializer.Serialize<Model?>(null)));
    }

    private class Old
    {
        [BinaryMember(1)] public int Id { get; set; }
        [BinaryMember(2)] public int Level { get; set; }
    }

    /// <summary>
    /// 验证旧契约跳过新增的三种时间字段后仍能读取等级。
    /// </summary>
    [Fact]
    public void TaggedOldContractSkipsV2TemporalFields()
    {
        var frame = Convert.FromHexString(
            "454153210200000000170B05" +
            "010302" +             // Id = 1
            "030902030203B205" +   // DateTimeOffset
            "04038001" +           // DateOnly
            "050302" +             // TimeOnly
            "020354");             // Level = 42

        var item = BinarySerializer.Deserialize<Old>(frame);
        Assert.Equal((1, 42), (item.Id, item.Level));
    }

    private class New
    {
        [BinaryMember(2)] public int Rank { get; set; }
        [BinaryMember(5)] public List<Dictionary<string, Model>>? Extra { get; set; }
        [BinaryMember(1, IsRequired = true)] public int Id { get; set; }
        [BinaryMember(4)] public string Default { get; set; } = "new";
    }

    [Fact]
    public void WorksInBothDirectionsWithRenamedAndUnknownMembers()
    {
        var old = new Old { Id = 1, Level = 42 };
        var newer = BinarySerializer.Deserialize<New>(BinarySerializer.Serialize(old));
        Assert.Equal((1, 42, "new"), (newer.Id, newer.Rank, newer.Default));
        newer.Extra = [new() { ["嵌套"] = new Model() }];
        var restored = BinarySerializer.Deserialize<Old>(BinarySerializer.Serialize(newer));
        Assert.Equal((1, 42), (restored.Id, restored.Level));
    }

    [BinaryObject(Layout = BinaryLayout.Compact)]
    public struct Point
    {
        [BinaryMember(2)] public float Y;
        [BinaryMember(1)] public float X { get; set; }
    }

    [BinaryObject(Layout = BinaryLayout.Compact)]
    private class SinglePoint
    {
        [BinaryMember(1)] public float X { get; set; }
    }

    private class Duplicate
    {
        [BinaryMember(1)] public int X { get; set; }
        [BinaryMember(1)] public int Y { get; set; }
    }

    private class Missing
    {
        [BinaryMember(2)] public int Rank { get; set; }
    }

    [Fact]
    public void CompactLayoutAndInvalidContracts()
    {
        var bytes = BinarySerializer.Serialize(new Point { X = 3, Y = 4 });
        var point = BinarySerializer.Deserialize<Point>(bytes);
        Assert.Equal((3f, 4f), (point.X, point.Y));
        Assert.Throws<InvalidDataException>(() => BinarySerializer.Deserialize<SinglePoint>(bytes));
        Assert.Throws<InvalidOperationException>(() => BinarySerializer.Serialize(new Duplicate()));
        Assert.Throws<InvalidDataException>(() => BinarySerializer.Deserialize<New>(BinarySerializer.Serialize(new Missing())));
        Assert.Throws<NotSupportedException>(() => BinarySerializer.Serialize(new { Id = 3 }));
    }

    private class Node
    {
        public Node? Next { get; set; }
        public int Id { get; set; }
        public static int StaticMember { get; set; }
        public int this[int i] { get => Id; set => Id = value; }
    }

    [Fact]
    public void RecursiveTypesAndLimits()
    {
        var serializer = BinarySerializer.CreateBuilder().WithOptions(new()
        {
            MaxDepth = 4, MaxCollectionCount = 2, MaxPayloadBytes = 128
        }).Build();
        var node = new Node { Id = 1, Next = new Node { Id = 2 } };
        var data = serializer.Serialize(node);
        Assert.Equal(2, serializer.Deserialize<Node>(data).Next!.Id);
        node.Next.Next = node;
        Assert.Throws<InvalidDataException>(() => serializer.Serialize(node));
        Assert.Throws<InvalidDataException>(() => serializer.Deserialize<int[]>(BinarySerializer.Serialize(new[] { 1, 2, 3 })));
        Assert.Throws<InvalidDataException>(() => serializer.Serialize(new byte[129]));
        Assert.Throws<InvalidDataException>(() => serializer.Serialize(new[] { 1, 2, 3 }));
    }

    private class Envelope<T>
    {
        public T Value { get; set; } = default!;
    }

    private class EnvelopeCodec<T> : IBinaryFormatter<Envelope<T>>
    {
        public void Serialize(ref BinaryWriter writer, Envelope<T> value) => writer.Write(value.Value);
        public Envelope<T> Deserialize(ref BinaryReader reader) => new() { Value = reader.Read<T>() };
    }

    [Fact]
    public void BuilderSnapshotsAreIndependentAndOpenGenericsAreResolved()
    {
        var builder = BinarySerializer.CreateBuilder();
        var original = builder.Build();
        var custom = builder.AddGenericFormatter(typeof(Envelope<>), typeof(EnvelopeCodec<>)).Build();
        var value = new Envelope<int> { Value = 7 };
        Assert.Equal(BinarySerializer.Serialize(7), custom.Serialize(value));
        Assert.Equal(7, custom.Deserialize<Envelope<int>>(custom.Serialize(value)).Value);
        Assert.Equal(BinarySerializer.Serialize(value), original.Serialize(value));
        Assert.NotEqual(original.Serialize(value), custom.Serialize(value));
    }

    private class OffsetCodec(int offset) : IBinaryFormatter<int>
    {
        public void Serialize(ref BinaryWriter writer, int value) => writer.WriteInt32(value + offset);
        public int Deserialize(ref BinaryReader reader) => reader.ReadInt32() - offset;
    }

    private sealed class EmptyCodec : IBinaryFormatter<int>
    {
        public void Serialize(ref BinaryWriter writer, int value) { }
        public int Deserialize(ref BinaryReader reader) => 0;
    }

    [Fact]
    public void EmptyNestedFormatterCannotSilentlyEraseData()
    {
        var serializer = BinarySerializer.CreateBuilder().AddFormatter<int, EmptyCodec>().Build();
        var items = new[] { 42 };
        Assert.Throws<InvalidOperationException>(() => serializer.Serialize(items));
        Assert.Throws<InvalidOperationException>(() => serializer.GetLength(items));
        Assert.Throws<InvalidOperationException>(() => serializer.Deserialize<int[]>(BinarySerializer.Serialize(items)));
        Assert.Equal(items, BinarySerializer.Deserialize<int[]>(BinarySerializer.Serialize(items)));
    }

    [Fact]
    public void TypeValuesUseOnlyExplicitKnownTypeIds()
    {
        var builder = BinarySerializer.CreateBuilder().AddKnownType<Node>(1);
        var s = builder.Build();
        var data = s.Serialize<Type>(typeof(Node));
        Assert.Same(typeof(Node), s.Deserialize<Type>(data));
        Assert.Throws<NotSupportedException>(() => s.Serialize<Type>(typeof(Point)));
        Assert.Throws<InvalidDataException>(() => s.Deserialize<Type>(BinarySerializer.Serialize(2)));
        Assert.Throws<NotSupportedException>(() => BinarySerializer.Serialize<Type>(typeof(Node)));
    }

    [Fact]
    public void ConcurrentFirstUseBuildsOneFormatterPerContext()
    {
        int created = 0;
        var custom = BinarySerialization.CreateBuilder().AddFormatter<int>(() =>
        {
            Interlocked.Increment(ref created);
            return new OffsetCodec(10);
        }).Build();
        Parallel.For(0, 200, i =>
        {
            var bytes = custom.Serialize(new Node { Id = i });
            Assert.Equal(i + 10, BinarySerializer.Deserialize<Node>(bytes).Id);
            Assert.Equal(i, custom.Deserialize<Node>(bytes).Id);
        });
        Assert.Equal(1, created);
    }
}
