using System.Collections.Concurrent;
using ExtenderApp.Serialization.Contracts;
using static ExtenderApp.Serialization.Tests.CodecAssertions;

namespace ExtenderApp.Serialization.Tests;

/// <summary>
/// 检查两种协议的集合、内存切片和历史编码。
/// </summary>
public class ContainerCoverageTests
{
    /// <summary>
    /// 依据各容器的枚举约定检查顺序、重复元素和默认值。
    /// </summary>
    /// <param name="legacy">是否使用旧协议。</param>
    /// <param name="kind">待检查的集合类型。</param>
    [Theory]
    [InlineData(true, "array")]
    [InlineData(false, "array")]
    [InlineData(true, "list")]
    [InlineData(false, "list")]
    [InlineData(true, "queue")]
    [InlineData(false, "queue")]
    [InlineData(true, "stack")]
    [InlineData(false, "stack")]
    [InlineData(true, "linked")]
    [InlineData(false, "linked")]
    [InlineData(true, "hash")]
    [InlineData(false, "hash")]
    [InlineData(true, "sorted")]
    [InlineData(false, "sorted")]
    [InlineData(true, "value")]
    [InlineData(false, "value")]
    public void Sequences(bool legacy, string kind)
    {
        var codec = legacy ? BinarySerialization.CreateLegacy() : BinarySerializer.Default;
        foreach (int[] items in new[] { Array.Empty<int>(), new[] { 0 }, new[] { 3, -1, 3, 0 } })
        {
            switch (kind)
            {
                case "array": Check(items, codec: codec); break;
                case "list": Check(items.ToList(), codec: codec); break;
                case "queue": Check(new Queue<int>(items), q => Assert.Equal(items, q.ToArray()), codec); break;
                case "stack": Check(new Stack<int>(items), s => Assert.Equal(items.Reverse(), s.ToArray()), codec); break;
                case "linked": Check(new LinkedList<int>(items), l => Assert.Equal(items, l.ToArray()), codec); break;
                case "hash": Check(items.ToHashSet(), s => Assert.True(s.SetEquals(items)), codec); break;
                case "sorted": Check(new SortedSet<int>(items), s => Assert.Equal(items.Distinct().Order(), s.ToArray()), codec); break;
                case "value":
                    var values = new ValueOrList<int>();
                    foreach (var item in items) values.Add(item);
                    Check(values, x => Assert.Equal(items, x.ToArray()), codec);
                    break;
                default: Assert.Fail(kind); break;
            }
        }
    }

    /// <summary>
    /// 检查字典键值映射、排序及两种协议中的空字典。
    /// </summary>
    /// <param name="legacy">是否使用旧协议。</param>
    /// <param name="kind">字典实现。</param>
    [Theory]
    [InlineData(true, "plain")]
    [InlineData(false, "plain")]
    [InlineData(true, "concurrent")]
    [InlineData(false, "concurrent")]
    [InlineData(true, "sorted")]
    [InlineData(false, "sorted")]
    [InlineData(true, "list")]
    [InlineData(false, "list")]
    public void Maps(bool legacy, string kind)
    {
        var codec = legacy ? BinarySerialization.CreateLegacy() : BinarySerializer.Default;
        switch (kind)
        {
            case "plain": VerifyMap<Dictionary<int, int>>(codec, false); break;
            case "concurrent": VerifyMap<ConcurrentDictionary<int, int>>(codec, false); break;
            case "sorted": VerifyMap<SortedDictionary<int, int>>(codec, true); break;
            case "list": VerifyMap<SortedList<int, int>>(codec, true); break;
            default: Assert.Fail(kind); break;
        }
    }

    /// <summary>
    /// 分别检查空字典和乱序插入后的键值。
    /// </summary>
    /// <typeparam name="T">具体字典类型。</typeparam>
    /// <param name="codec">目标序列化实例。</param>
    /// <param name="sorted">是否要求键有序。</param>
    private static void VerifyMap<T>(BinarySerialization codec, bool sorted) where T : class, IDictionary<int, int>, new()
    {
        Check(new T(), x => Assert.Empty(x), codec);
        var map = new T { [42] = -1, [0] = 17 };
        Check(map, copy =>
        {
            Assert.Equal(2, copy.Count);
            Assert.Equal(-1, copy[42]);
            Assert.Equal(17, copy[0]);
            if (sorted) Assert.Equal(new[] { 0, 42 }, copy.Keys.ToArray());
        }, codec);
    }

    /// <summary>
    /// 验证内存片段只包含所选范围，默认值和空片段均为空。
    /// </summary>
    /// <param name="legacy">是否使用旧协议。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Slices(bool legacy)
    {
        var codec = legacy ? BinarySerialization.CreateLegacy() : BinarySerializer.Default;
        byte[] bytes = [99, 0, 255, 99];
        int[] numbers = [100, -7, 42, 200];
        Check(bytes.AsMemory(1, 2), m => Assert.Equal(bytes[1..3], m.ToArray()), codec);
        Check<ReadOnlyMemory<byte>>(bytes.AsMemory(1, 2), m => Assert.Equal(bytes[1..3], m.ToArray()), codec);
        Check(numbers.AsMemory(1, 2), m => Assert.Equal(numbers[1..3], m.ToArray()), codec);
        Check<ReadOnlyMemory<int>>(numbers.AsMemory(1, 2), m => Assert.Equal(numbers[1..3], m.ToArray()), codec);
        Check<Memory<byte>>(default, m => Assert.True(m.IsEmpty), codec);
        Check<ReadOnlyMemory<int>>(default, m => Assert.True(m.IsEmpty), codec);
    }

    /// <summary>
    /// 验证 V2 引用空值与空集合的区分及嵌套值。
    /// </summary>
    [Fact]
    public void NullsAndNesting()
    {
        Check<Queue<int>?>(null);
        Check<Stack<int>?>(null);
        Check<LinkedList<int>?>(null);
        Check<List<int>?>(null);
        Check<SortedSet<int>?>(null);
        Check<HashSet<int>?>(null);
        Check<ValueOrList<int>?>(null);
        Check<Dictionary<int, int>?>(null);
        Check<SortedDictionary<int, int>?>(null);
        Check<ConcurrentDictionary<int, int>?>(null);
        Check<SortedList<int, int>?>(null);
        Check(new Dictionary<Guid, string?> { [Guid.Empty] = null }, x => Assert.Null(x[Guid.Empty]));
        Check(new string?[][] { [null, ""], [] }, x =>
        {
            Assert.Equal(new string?[] { null, "" }, x[0]);
            Assert.Empty(x[1]);
        });
        string?[] data = ["skip", null, "中", "skip"];
        Check<ReadOnlyMemory<string?>>(data.AsMemory(1, 2), m => Assert.Equal(data[1..3], m.ToArray()));
        Check(data.AsMemory(1, 2), m => Assert.Equal(data[1..3], m.ToArray()));
        Check(new byte[131072]);
    }
}
