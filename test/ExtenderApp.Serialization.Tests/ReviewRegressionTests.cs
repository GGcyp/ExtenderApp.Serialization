using System.Buffers;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization.Tests;

public class ReviewRegressionTests
{
    [Fact]
    public void SetsNeverSilentlyMergeEncodedItems()
    {
        var hashSet = new HashSet<string>(ReferenceEqualityComparer.Instance)
        {
            new string('x', 3), new string('x', 3)
        };
        Assert.Equal(2, hashSet.Count);
        var hashFrame = BinarySerializer.Serialize(hashSet);
        Assert.Equal(BinaryReadStatus.InvalidData,
            BinarySerializer.TryDeserialize<HashSet<string>>(hashFrame, out _, out var consumed));
        Assert.Equal(0, consumed);

        var sortedSet = new SortedSet<decimal>(DecimalBitsComparer.Instance) { 1m, 1.0m };
        Assert.Equal(2, sortedSet.Count);
        Assert.Throws<InvalidDataException>(() =>
            BinarySerializer.Deserialize<SortedSet<decimal>>(BinarySerializer.Serialize(sortedSet)));

        var normal = new SortedSet<int> { 3, 1 };
        Assert.Equal(normal.ToArray(), BinarySerializer.Deserialize<SortedSet<int>>(
            BinarySerializer.Serialize(normal)).ToArray());
        var list = new List<int> { 3, 3 };
        Assert.Equal(list.ToArray(), BinarySerializer.Deserialize<List<int>>(
            BinarySerializer.Serialize(list)).ToArray());
    }

    private sealed class DecimalBitsComparer : IComparer<decimal>
    {
        internal static readonly DecimalBitsComparer Instance = new();
        public int Compare(decimal x, decimal y) => decimal.GetBits(x)[3].CompareTo(decimal.GetBits(y)[3]);
    }

    [Fact]
    public void LegacyNullableGuidUsesOnlyAnExplicitValueBoundaryToResolveNil()
    {
        var legacy = BinarySerialization.CreateLegacy();
        var migrate = BinarySerializer.CreateBuilder().EnableLegacyRead().Build();
        var colliding = Guid.Parse("abcd01c0-1234-1234-1234-123456789012");
        var ordinary = Guid.Parse("abcd0101-1234-1234-1234-123456789012");
        var fixture = Convert.FromHexString("C001CDAB341234121234123456789012");
        Assert.Equal(fixture, legacy.Serialize<Guid?>(colliding));
        Assert.Equal(new byte[] { 0xC0 }, legacy.Serialize<Guid?>(null));
        Assert.Equal(colliding, legacy.Deserialize<Guid?>(fixture));
        Assert.Equal(colliding, migrate.DeserializeLegacy<Guid?>(fixture));
        Assert.Null(migrate.DeserializeLegacy<Guid?>(new byte[] { 0xC0 }));
        Assert.Throws<InvalidDataException>(() => migrate.DeserializeLegacy<Guid?>(fixture[..2]));
        Assert.Throws<InvalidDataException>(() =>
        {
            var sequence = new SequenceReader<byte>(new ReadOnlySequence<byte>(fixture));
            legacy.Deserialize<Guid?>(ref sequence);
        });

        Assert.Equal(BinaryReadStatus.InvalidData, legacy.TryDeserialize<Guid?>(fixture, out _, out var consumed));
        Assert.Equal(0, consumed);
        Assert.Equal(BinaryReadStatus.InvalidData,
            legacy.TryDeserialize<Guid?>(new byte[] { 0xC0 }, out _, out consumed));
        Assert.Equal(0, consumed);
        Assert.Equal(BinaryReadStatus.Success,
            legacy.TryDeserialize<Guid?>(legacy.Serialize<Guid?>(ordinary), out var value, out consumed));
        Assert.Equal(16, consumed);
        Assert.Equal(ordinary, value);
        Assert.Equal(colliding, BinarySerializer.Deserialize<Guid?>(BinarySerializer.Serialize<Guid?>(colliding)));
    }

    public sealed class OldRecord
    {
        [BinaryMember(1)] public int Id { get; set; }
    }

    public sealed class RecordWithDecimal
    {
        [BinaryMember(1)] public int Id { get; set; }
        [BinaryMember(2)] public decimal Amount { get; set; }
    }

    [BinaryObject(Version = 1, Independent = true)]
    public sealed class Segment
    {
        [BinaryMember(1)] public int Number { get; set; }
    }

    public sealed class RecordWithVersionedSegment
    {
        [BinaryMember(1)] public int Id { get; set; }
        [BinaryMember(2)] public Segment? Extra { get; set; }
    }

    [Fact]
    public void UnknownFieldsSkipDecimalAndVersionWrappersAtDepthBoundary()
    {
        var decimalBudget = BinarySerializer.CreateBuilder().WithOptions(new() { MaxDepth = 2 }).Build();
        var decimalFrame = decimalBudget.Serialize(new RecordWithDecimal { Id = 7, Amount = 12.34m });
        Assert.Equal(12.34m, decimalBudget.Deserialize<RecordWithDecimal>(decimalFrame).Amount);
        Assert.Equal(7, decimalBudget.Deserialize<OldRecord>(decimalFrame).Id);

        var versionBudget = BinarySerializer.CreateBuilder().WithOptions(new() { MaxDepth = 3 }).Build();
        var versionFrame = versionBudget.Serialize(new RecordWithVersionedSegment
            { Id = 9, Extra = new Segment { Number = 42 } });
        Assert.Equal(42, versionBudget.Deserialize<RecordWithVersionedSegment>(versionFrame).Extra!.Number);
        Assert.Equal(9, versionBudget.Deserialize<OldRecord>(versionFrame).Id);
    }

    public sealed class RecordWithDeepCollection
    {
        [BinaryMember(2)] public int[][][]? Extra { get; set; }
    }

    [Fact]
    public void SkippingUnknownContainersStillEnforcesDepthLimit()
    {
        var bytes = BinarySerializer.Serialize(new RecordWithDeepCollection { Extra = [[[1]]] });
        var strict = BinarySerializer.CreateBuilder().WithOptions(new() { MaxDepth = 2 }).Build();
        Assert.Throws<InvalidDataException>(() => strict.Deserialize<OldRecord>(bytes));
    }

    [Fact]
    public void UriKeepsExistingStringEncodingButRejectsValuesThatWouldChangeKind()
    {
        var regular = new Uri("https://example.test/a?q=1", UriKind.Absolute);
        var relative = new Uri("folder/file", UriKind.Relative);
        Assert.Equal(BinarySerializer.Serialize(regular.OriginalString), BinarySerializer.Serialize(regular));
        Assert.Equal(regular, BinarySerializer.Deserialize<Uri>(BinarySerializer.Serialize(regular)));
        Assert.Equal(relative, BinarySerializer.Deserialize<Uri>(BinarySerializer.Serialize(relative)));
        Assert.Null(BinarySerializer.Deserialize<Uri?>(BinarySerializer.Serialize<Uri?>(null)));

        // A drive path is inferred as an absolute file URI, including when the original was explicitly relative.
        var ambiguous = new Uri("C:/tmp/abc", UriKind.Relative);
        Assert.True(BinarySerializer.Deserialize<Uri>(BinarySerializer.Serialize(ambiguous.OriginalString)).IsAbsoluteUri);
        Assert.Throws<NotSupportedException>(() => BinarySerializer.Serialize(ambiguous));
        Assert.Throws<NotSupportedException>(() => BinarySerializer.GetLength(ambiguous));
    }

    [Fact]
    public void LegacyByteArrayDistinguishesInvalidAndIncompleteInput()
    {
        var legacy = BinarySerialization.CreateLegacy();
        Assert.Equal(BinaryReadStatus.InvalidData,
            legacy.TryDeserialize<byte[]>(legacy.Serialize(45), out _, out int consumed));
        Assert.Equal(0, consumed);
        Assert.Equal(BinaryReadStatus.InvalidData,
            legacy.TryDeserialize<byte[]>(Convert.FromHexString("DDCEFFFFFFFF"), out _, out consumed));
        Assert.Equal(0, consumed);

        byte[] value = [1, 2, 3];
        var data = legacy.Serialize(value);
        for (int length = 0; length < data.Length; length++)
        {
            Assert.Equal(BinaryReadStatus.NeedMoreData,
                legacy.TryDeserialize<byte[]>(data.AsSpan(0, length), out _, out consumed));
            Assert.Equal(0, consumed);
        }
        Assert.Equal(BinaryReadStatus.Success, legacy.TryDeserialize<byte[]>(data, out var decoded, out consumed));
        Assert.Equal(data.Length, consumed);
        Assert.Equal(value, decoded);
        Assert.Empty(legacy.Deserialize<byte[]>(legacy.Serialize<byte[]>(null!)));
        Assert.Null(BinarySerializer.Deserialize<byte[]?>(BinarySerializer.Serialize<byte[]?>(null)));
    }

    [Fact]
    public void ReadmeStandardBufferExamples()
    {
        Span<byte> storage = stackalloc byte[256];
        var writer = new SpanWriter<byte>(storage);
        BinarySerializer.Serialize(ref writer, 42);
        BinarySerializer.Serialize(ref writer, "second");
        var reader = new SpanReader<byte>(storage[..writer.Consumed]);
        Assert.Equal(42, BinarySerializer.Deserialize<int>(ref reader));
        Assert.Equal("second", BinarySerializer.Deserialize<string>(ref reader));
        Assert.True(reader.IsCompleted);

        var target = new ArrayBufferWriter<byte>();
        BinarySerializer.Serialize(target, new[] { 1, 2, 3 });
        var sequence = new SequenceReader<byte>(new ReadOnlySequence<byte>(target.WrittenMemory));
        var items = BinarySerializer.Deserialize<int[]>(ref sequence);
        Assert.Equal(new[] { 1, 2, 3 }, items);
        BinarySerializer.Serialize(items, out var owner);
        using (owner) Assert.Equal(target.WrittenMemory.Length, owner.Memory.Length);
    }
}
