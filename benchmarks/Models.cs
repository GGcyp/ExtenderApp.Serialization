using System.Buffers;
using ExtenderApp.Serialization;
using ExtenderApp.Serialization.Contracts;
using BinaryReader = ExtenderApp.Serialization.BinaryReader;
using BinaryWriter = ExtenderApp.Serialization.BinaryWriter;

/// <summary>
/// 创建对象布局、扩展和旧协议对照样本。
/// </summary>
public partial class Matrix
{
    /// <summary>
    /// 使用相同成员值对比不同对象表示。
    /// </summary>
    private static void AddModels()
    {
        var player = new Player { Id = 1001, Name = "Beacon", Level = 7 };
        Add("Player", player, interfaces: true);
        Add("Players", Enumerable.Range(0, 100).Select(i =>
            new Player { Id = 1001 + i, Name = $"Player{i}", Level = 1 + i % 50 }).ToArray());
        Add("Compact", new Compact { Id = 1001, Name = "Beacon", Level = 7 });
        Add("Struct", new Data { Id = 1001, Name = "Beacon", Level = 7 });
        Add("Custom", player, BinarySerializer.CreateBuilder().AddFormatter<Player, Manual>().Build());
        Add("Versioned", player, BinarySerializer.CreateBuilder().AddVersionFormatter<Player, Versioned>().Build());
        Add("Fields1", new Fields1());
        Add("Fields8", new Fields8());
        Add("Fields32", new Fields32());
        Add("Fields128", new Fields128());
        Add("Fields129", new Fields129());
        foreach (int depth in new[] { 1, 4, 16, 32 })
        {
            var node = new Node();
            for (int i = 1; i < depth; i++) node = new Node { Child = node };
            Add("Depth" + depth, node);
        }
        var legacy = BinarySerialization.CreateLegacy();
        var migration = BinarySerializer.CreateBuilder().EnableLegacyRead().Build();
        var old = legacy.Serialize(player);
        if (migration.DeserializeLegacy<Player>(old).Id != player.Id) throw new InvalidOperationException();
        Cases.Add("Legacy/Read", (() => migration.DeserializeLegacy<Player>(old), old.Length));
        Cases.Add("Legacy/Migrate", (() => migration.Serialize(migration.DeserializeLegacy<Player>(old)), old.Length));
        Cases.Add("Player/TryGetFormatter", (() => BinarySerializer.Default.TryGetFormatter<Player>(out _), 0));
        Cases.Add("Player/CachedVersion", (() => BinarySerializer.Default.GetCurrentVersion<Player>(), 0));
    }

    /// <summary>
    /// 等长划分输入，最后一段包含剩余字节。
    /// </summary>
    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        /// <summary>
        /// 按指定段数创建可重复读取的序列。
        /// </summary>
        /// <param name="bytes">帧字节。</param>
        /// <param name="count">分段数。</param>
        /// <returns>零复制的输入序列。</returns>
        internal static ReadOnlySequence<byte> Split(byte[] bytes, int count)
        {
            if (count == 1) return new(bytes);
            int width = bytes.Length / count;
            var first = new Segment { Memory = bytes.AsMemory(0, width) };
            var last = first;
            for (int offset = width; offset < width * count; offset += width)
            {
                int length = offset == width * (count - 1) ? bytes.Length - offset : width;
                var next = new Segment { Memory = bytes.AsMemory(offset, length), RunningIndex = offset };
                last.Next = next;
                last = next;
            }
            return new(first, 0, last, last.Memory.Length);
        }
    }

    /// <summary>
    /// 与玩家模型具有相同成员的紧凑类。
    /// </summary>
    [BinaryObject(Layout = BinaryLayout.Compact)]
    private sealed class Compact
    {
        [BinaryMember(1)] public int Id { get; set; }
        [BinaryMember(2)] public string Name { get; set; } = "";
        [BinaryMember(3)] public int Level { get; set; }
    }

    /// <summary>
    /// 与玩家模型具有相同成员的结构体。
    /// </summary>
    private struct Data
    {
        [BinaryMember(1)] public int Id { get; set; }
        [BinaryMember(2)] public string Name { get; set; }
        [BinaryMember(3)] public int Level { get; set; }
    }

    /// <summary>
    /// 单分支嵌套对象。
    /// </summary>
    private sealed class Node
    {
        [BinaryMember(1)] public Node? Child { get; set; }
    }

    /// <summary>
    /// 手工编码三个玩家成员。
    /// </summary>
    private class Manual : IBinaryFormatter<Player>
    {
        /// <summary>
        /// 写入固定顺序的成员。
        /// </summary>
        /// <param name="writer">载荷写入器。</param>
        /// <param name="value">玩家对象。</param>
        public void Serialize(ref BinaryWriter writer, Player value)
        {
            writer.WriteArrayHeader(3);
            writer.WriteInt32(value.Id);
            writer.WriteString(value.Name);
            writer.WriteInt32(value.Level);
        }

        /// <summary>
        /// 读取固定顺序的成员。
        /// </summary>
        /// <param name="reader">载荷读取器。</param>
        /// <returns>玩家对象。</returns>
        public Player Deserialize(ref BinaryReader reader)
        {
            if (reader.ReadArrayHeader() != 3) throw new InvalidDataException();
            return new Player { Id = reader.ReadInt32(), Name = reader.ReadString()!, Level = reader.ReadInt32() };
        }
    }

    /// <summary>
    /// 与手工编码共享相同载荷的版本化格式化器。
    /// </summary>
    private sealed class Versioned : Manual, IVersionFormatter<Player>
    {
        public int Version => 1;
    }

    /// <summary>
    /// 具有 1 个整数字段的对象。
    /// </summary>
    private class Fields1
    {
        [BinaryMember(1)] public int F1 = 1;
    }

    /// <summary>
    /// 具有 8 个整数字段的对象。
    /// </summary>
    private class Fields8 : Fields1
    {
        [BinaryMember(2)] public int F2 = 1;
        [BinaryMember(3)] public int F3 = 1;
        [BinaryMember(4)] public int F4 = 1;
        [BinaryMember(5)] public int F5 = 1;
        [BinaryMember(6)] public int F6 = 1;
        [BinaryMember(7)] public int F7 = 1;
        [BinaryMember(8)] public int F8 = 1;
    }

    /// <summary>
    /// 具有 32 个整数字段的对象。
    /// </summary>
    private class Fields32 : Fields8
    {
        [BinaryMember(9)] public int F9 = 1;
        [BinaryMember(10)] public int F10 = 1;
        [BinaryMember(11)] public int F11 = 1;
        [BinaryMember(12)] public int F12 = 1;
        [BinaryMember(13)] public int F13 = 1;
        [BinaryMember(14)] public int F14 = 1;
        [BinaryMember(15)] public int F15 = 1;
        [BinaryMember(16)] public int F16 = 1;
        [BinaryMember(17)] public int F17 = 1;
        [BinaryMember(18)] public int F18 = 1;
        [BinaryMember(19)] public int F19 = 1;
        [BinaryMember(20)] public int F20 = 1;
        [BinaryMember(21)] public int F21 = 1;
        [BinaryMember(22)] public int F22 = 1;
        [BinaryMember(23)] public int F23 = 1;
        [BinaryMember(24)] public int F24 = 1;
        [BinaryMember(25)] public int F25 = 1;
        [BinaryMember(26)] public int F26 = 1;
        [BinaryMember(27)] public int F27 = 1;
        [BinaryMember(28)] public int F28 = 1;
        [BinaryMember(29)] public int F29 = 1;
        [BinaryMember(30)] public int F30 = 1;
        [BinaryMember(31)] public int F31 = 1;
        [BinaryMember(32)] public int F32 = 1;
    }

    /// <summary>
    /// 具有 128 个整数字段的对象。
    /// </summary>
    private class Fields128 : Fields32
    {
        [BinaryMember(33)] public int F33 = 1;
        [BinaryMember(34)] public int F34 = 1;
        [BinaryMember(35)] public int F35 = 1;
        [BinaryMember(36)] public int F36 = 1;
        [BinaryMember(37)] public int F37 = 1;
        [BinaryMember(38)] public int F38 = 1;
        [BinaryMember(39)] public int F39 = 1;
        [BinaryMember(40)] public int F40 = 1;
        [BinaryMember(41)] public int F41 = 1;
        [BinaryMember(42)] public int F42 = 1;
        [BinaryMember(43)] public int F43 = 1;
        [BinaryMember(44)] public int F44 = 1;
        [BinaryMember(45)] public int F45 = 1;
        [BinaryMember(46)] public int F46 = 1;
        [BinaryMember(47)] public int F47 = 1;
        [BinaryMember(48)] public int F48 = 1;
        [BinaryMember(49)] public int F49 = 1;
        [BinaryMember(50)] public int F50 = 1;
        [BinaryMember(51)] public int F51 = 1;
        [BinaryMember(52)] public int F52 = 1;
        [BinaryMember(53)] public int F53 = 1;
        [BinaryMember(54)] public int F54 = 1;
        [BinaryMember(55)] public int F55 = 1;
        [BinaryMember(56)] public int F56 = 1;
        [BinaryMember(57)] public int F57 = 1;
        [BinaryMember(58)] public int F58 = 1;
        [BinaryMember(59)] public int F59 = 1;
        [BinaryMember(60)] public int F60 = 1;
        [BinaryMember(61)] public int F61 = 1;
        [BinaryMember(62)] public int F62 = 1;
        [BinaryMember(63)] public int F63 = 1;
        [BinaryMember(64)] public int F64 = 1;
        [BinaryMember(65)] public int F65 = 1;
        [BinaryMember(66)] public int F66 = 1;
        [BinaryMember(67)] public int F67 = 1;
        [BinaryMember(68)] public int F68 = 1;
        [BinaryMember(69)] public int F69 = 1;
        [BinaryMember(70)] public int F70 = 1;
        [BinaryMember(71)] public int F71 = 1;
        [BinaryMember(72)] public int F72 = 1;
        [BinaryMember(73)] public int F73 = 1;
        [BinaryMember(74)] public int F74 = 1;
        [BinaryMember(75)] public int F75 = 1;
        [BinaryMember(76)] public int F76 = 1;
        [BinaryMember(77)] public int F77 = 1;
        [BinaryMember(78)] public int F78 = 1;
        [BinaryMember(79)] public int F79 = 1;
        [BinaryMember(80)] public int F80 = 1;
        [BinaryMember(81)] public int F81 = 1;
        [BinaryMember(82)] public int F82 = 1;
        [BinaryMember(83)] public int F83 = 1;
        [BinaryMember(84)] public int F84 = 1;
        [BinaryMember(85)] public int F85 = 1;
        [BinaryMember(86)] public int F86 = 1;
        [BinaryMember(87)] public int F87 = 1;
        [BinaryMember(88)] public int F88 = 1;
        [BinaryMember(89)] public int F89 = 1;
        [BinaryMember(90)] public int F90 = 1;
        [BinaryMember(91)] public int F91 = 1;
        [BinaryMember(92)] public int F92 = 1;
        [BinaryMember(93)] public int F93 = 1;
        [BinaryMember(94)] public int F94 = 1;
        [BinaryMember(95)] public int F95 = 1;
        [BinaryMember(96)] public int F96 = 1;
        [BinaryMember(97)] public int F97 = 1;
        [BinaryMember(98)] public int F98 = 1;
        [BinaryMember(99)] public int F99 = 1;
        [BinaryMember(100)] public int F100 = 1;
        [BinaryMember(101)] public int F101 = 1;
        [BinaryMember(102)] public int F102 = 1;
        [BinaryMember(103)] public int F103 = 1;
        [BinaryMember(104)] public int F104 = 1;
        [BinaryMember(105)] public int F105 = 1;
        [BinaryMember(106)] public int F106 = 1;
        [BinaryMember(107)] public int F107 = 1;
        [BinaryMember(108)] public int F108 = 1;
        [BinaryMember(109)] public int F109 = 1;
        [BinaryMember(110)] public int F110 = 1;
        [BinaryMember(111)] public int F111 = 1;
        [BinaryMember(112)] public int F112 = 1;
        [BinaryMember(113)] public int F113 = 1;
        [BinaryMember(114)] public int F114 = 1;
        [BinaryMember(115)] public int F115 = 1;
        [BinaryMember(116)] public int F116 = 1;
        [BinaryMember(117)] public int F117 = 1;
        [BinaryMember(118)] public int F118 = 1;
        [BinaryMember(119)] public int F119 = 1;
        [BinaryMember(120)] public int F120 = 1;
        [BinaryMember(121)] public int F121 = 1;
        [BinaryMember(122)] public int F122 = 1;
        [BinaryMember(123)] public int F123 = 1;
        [BinaryMember(124)] public int F124 = 1;
        [BinaryMember(125)] public int F125 = 1;
        [BinaryMember(126)] public int F126 = 1;
        [BinaryMember(127)] public int F127 = 1;
        [BinaryMember(128)] public int F128 = 1;
    }

    /// <summary>
    /// 具有 129 个整数字段的对象。
    /// </summary>
    private class Fields129 : Fields128
    {
        [BinaryMember(129)] public int F129 = 1;
    }
}
