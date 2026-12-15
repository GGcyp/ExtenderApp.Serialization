using System.Buffers;
using System.Net;
using ExtenderApp.Serialization.Contracts;
using ExtenderApp.Serialization.Formatters;

namespace ExtenderApp.Serialization.Tests;

/// <summary>来自改造前 fb084e8 生成的字节，不能用当前写入器动态生成期望值。</summary>
public class LegacyCompatibilityTests
{
    private readonly BinarySerialization _serializer = BinarySerializer.CreateBuilder().EnableLegacyRead().Build();

    public class Save
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public List<int>? Data { get; set; }
    }

    public sealed class OldLayout(BinaryFormatterResolver resolver) : AutoVersionDataFormatter<Save>(resolver)
    {
        public override Version FormatterVersion => new(1, 2);
        protected override void Init(AutoMemberDetailsStore store)
            => store.Add(x => x.Id).Add(x => x.Name);
    }

    [Fact]
    public void OldVersionRegistryIsOnlyUsedByExplicitLegacyReads()
    {
        static void Register(BinaryFormatterStore store)
            => store.AddFormatter(typeof(Save), typeof(OldLayout), true);

        var serializer = BinarySerializer.CreateBuilder().EnableLegacyRead(Register).Build();
        var bytes = Convert.FromHexString("CC01CC02CEFFFFFFFFCEFFFFFFFFCC7BD906E4B8ADE69687");
        var old = serializer.DeserializeLegacy<VersionData<Save>>(bytes);
        Assert.Equal(new Version(1, 2), old.DataVersion);
        Assert.Equal(123, old.Data.Id);
        Assert.Equal("中文", old.Data.Name);
        Assert.Equal(bytes, BinarySerialization.CreateLegacy(Register).Serialize(old));
        old.Data.Data = [1, 2, 3];
        Assert.Equal(old.Data.Data, BinarySerializer.Deserialize<Save>(serializer.Serialize(old.Data)).Data);
    }

    [Fact]
    public void ReadRealHistoricalObjectThenSaveAsV2()
    {
        var bytes = Convert.FromHexString("CC7BD906E4B8ADE69687DDCC03CC01CC02CEFFFFFFFF");
        var old = _serializer.DeserializeLegacy<Save>(bytes);
        Assert.Equal(123, old.Id);
        Assert.Equal("中文", old.Name);
        Assert.Equal(new[] { 1, 2, -1 }, old.Data);
        Assert.Equal(bytes, BinarySerialization.CreateLegacy().Serialize(old));
        var v2 = _serializer.Serialize(old);
        var result = BinarySerializer.Deserialize<Save>(v2);
        Assert.Equal(old.Data, result.Data);
        Assert.Equal(old.Name, result.Name);
        Assert.Equal(old.Id, result.Id);
        Assert.Throws<InvalidDataException>(() => _serializer.Deserialize<Save>(bytes));
    }

    [Theory]
    [InlineData("CC01CC02CEFFFFFFFFCEFFFFFFFF", "1.2")]
    [InlineData("CC01CC02CC03CEFFFFFFFF", "1.2.3")]
    [InlineData("CC01CC02CC03CC04", "1.2.3.4")]
    public void HistoricalVersionComponentCount(string hex, string version)
        => Assert.Equal(new Version(version), _serializer.DeserializeLegacy<Version>(Convert.FromHexString(hex)));

    [Fact]
    public void HistoricalBufferTypes()
    {
        Assert.Equal(new byte[] { 1, 2, 3 }, _serializer.DeserializeLegacy<Memory<byte>>(
            Convert.FromHexString("DECC03010203")).ToArray());
        Assert.Equal(IPAddress.Parse("10.0.0.1"), _serializer.DeserializeLegacy<IPAddress>(
            Convert.FromHexString("040A000001")));
        Assert.Equal(new[] { 3, 2, 1 }, _serializer.DeserializeLegacy<Stack<int>>(
            Convert.FromHexString("DDCC03CC03CC02CC01")).ToArray());
        Assert.Throws<EndOfStreamException>(() => _serializer.DeserializeLegacy<byte[]>(
            Convert.FromHexString("DDCC030102")));
        Assert.Throws<EndOfStreamException>(() => _serializer.DeserializeLegacy<Guid>(new byte[10]));
        var text = new string('a', 255);
        Assert.Equal(text, _serializer.DeserializeLegacy<string>(
            Convert.FromHexString("DA00FF").Concat(System.Text.Encoding.UTF8.GetBytes(text)).ToArray()));
    }

    [Fact]
    public void LegacyWritersUseCorrectLengths()
    {
        var serializer = BinarySerialization.CreateLegacy();
        void Check<T>(T value)
        {
            var data = serializer.Serialize(value);
            Assert.Equal(data.Length, serializer.GetLength(value));
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(data));
            Assert.Equal(value, serializer.Deserialize<T>(ref reader));
            Assert.True(reader.End);
            Assert.Equal(value, serializer.Deserialize<T>(data));
        }
        Check(1.5d);
        Check(Math.PI);
        Check(float.MaxValue);
        Check(long.MinValue);
        Check(ulong.MaxValue);
        Check((int?)42);
        Check(DayOfWeek.Friday);
        Check(new string('中', 86));
        Check(new string('中', 21846));
        Check(IPAddress.Loopback);
    }

    [Fact]
    public void LegacyStoreCanBeReused()
    {
        var store = BinaryFormatterStoreBootstrap.CreateStoreWithBuiltInFormatters();
        var first = new BinaryFormatterResolver(store);
        var second = new BinaryFormatterResolver(store);
        Assert.NotSame(first.GetFormatter<int>(), second.GetFormatter<int>());
    }
}
