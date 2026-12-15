using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Tests;

public class VersionTests
{
    private record Score(int Value);
    private class V1 : IVersionFormatter<Score>
    {
        public int Version => 1;
        public void Serialize(ref BinaryWriter writer, Score value) => writer.WriteInt32(value.Value + 1);
        public Score Deserialize(ref BinaryReader reader) => new(reader.ReadInt32() - 1);
    }

    private class V3 : IVersionFormatter<Score>
    {
        public int Version => 3;
        public bool CanRead(int version) => version is >= 1 and <= 3;
        public bool CanWrite(int version) => version == 3 || version == 2;
        public void Serialize(ref BinaryWriter writer, Score value)
            => writer.WriteInt32(value.Value + 10 * writer.Version);
        public Score Deserialize(ref BinaryReader reader) => new(reader.ReadInt32() - 10 * reader.Version);
    }

    private class V4 : IVersionFormatter<Score>
    {
        public int Version => 4;
        public bool CanRead(int version) => version is 2 or 4;
        public void Serialize(ref BinaryWriter writer, Score value) => writer.WriteInt32(value.Value);
        public Score Deserialize(ref BinaryReader reader) => new(reader.ReadInt32());
    }

    [Fact]
    public void ExactMatchWinsThenDeclaredRangesThenFailure()
    {
        var builder = BinarySerializer.CreateBuilder().AddVersionFormatter<Score, V3>().AddVersionFormatter<Score, V1>();
        var serializer = builder.Build();
        var score = new Score(42);
        Assert.Equal(3, serializer.GetCurrentVersion<Score>());
        Assert.True(serializer.CanWriteVersion<Score>(2));
        Assert.False(serializer.CanReadVersion<Score>(4));
        var old = serializer.Serialize(score, targetVersion: 1);
        var historical = BinarySerializer.CreateBuilder().AddVersionFormatter<Score, V1>().Build();
        Assert.Equal(historical.Serialize(score), old);
        Assert.Equal(score, historical.Deserialize<Score>(old));
        Assert.Equal(score, serializer.Deserialize<Score>(old));
        var v2 = serializer.Serialize(score, 2);
        Assert.Equal(score, serializer.Deserialize<Score>(v2));
        Assert.Equal(serializer.GetLength(score, 2), v2.Length);
        Assert.Equal(serializer.Serialize(score, 3), serializer.Serialize(score));
        Assert.Throws<UnsupportedVersionException>(() => serializer.Serialize(score, 4));
        Assert.Throws<UnsupportedVersionException>(() => historical.Deserialize<Score>(v2));
        Assert.Equal(BinaryReadStatus.UnsupportedVersion, historical.TryDeserialize<Score>(v2, out _, out _));
        var ambiguous = builder.AddVersionFormatter<Score, V4>().Build();
        Assert.Throws<InvalidOperationException>(() => ambiguous.Deserialize<Score>(v2));
        Assert.Throws<InvalidOperationException>(() => builder.AddVersionFormatter<Score, V1>().Build());
    }

    [BinaryObject(Version = 1)]
    private class OldPlayer
    {
        [BinaryMember(1)] public int Level { get; set; }
    }

    [BinaryObject(Version = 2)]
    private class Player
    {
        [BinaryMember(1)] public long Experience { get; set; }
    }

    [Fact]
    public void MigrationReadsOldBodyAndRewritesCurrentSchema()
    {
        var serializer = BinarySerialization.CreateBuilder()
            .AddMigration<OldPlayer, Player>(1, old => new Player { Experience = old.Level * 100L })
            .Build();
        var old = BinarySerializer.Serialize(new OldPlayer { Level = 7 });
        Assert.True(serializer.CanReadVersion<Player>(1));
        Assert.False(serializer.CanWriteVersion<Player>(1));
        Assert.Throws<UnsupportedVersionException>(() => BinarySerializer.Deserialize<Player>(old));
        var current = serializer.Deserialize<Player>(old);
        Assert.Equal(700, current.Experience);
        Assert.Equal(700, BinarySerializer.Deserialize<Player>(serializer.Serialize(current)).Experience);
        Assert.Throws<UnsupportedVersionException>(() => serializer.Serialize(current, 1));
    }

    [BinaryObject(Version = 1, Independent = true)]
    private class Part
    {
        public string? Text { get; set; }
    }

    [Fact]
    public void RootOnlyAndIndependentNestedVersions()
    {
        var rootOnly = BinarySerializer.Serialize(new[] { new Player { Experience = 42 } });
        var independent = BinarySerializer.Serialize(new[] { new Part { Text = "test" } });
        Assert.Equal((byte)Token.Tagged, rootOnly[Frame.Size + 2]);
        Assert.Equal((byte)Token.Versioned, independent[Frame.Size + 2]);
        Assert.Equal("test", BinarySerializer.Deserialize<Part[]>(independent)[0].Text);
    }

    [Fact]
    public void LegacyMustBeRequestedExplicitly()
    {
        byte[] historical = Convert.FromHexString("CC2A");
        var serializer = BinarySerializer.CreateBuilder().EnableLegacyRead().Build();
        Assert.Equal(42, serializer.DeserializeLegacy<int>(historical));
        Assert.Throws<InvalidOperationException>(() => BinarySerializer.Default.DeserializeLegacy<int>(historical));
        Assert.Throws<EndOfStreamException>(() => serializer.Deserialize<int>(historical));
        Assert.Equal(42, BinarySerializer.Deserialize<int>(serializer.Serialize(42)));
        Assert.Equal(historical, BinarySerialization.CreateLegacy().Serialize(42));
    }
}
