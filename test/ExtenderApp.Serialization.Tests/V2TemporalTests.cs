using static ExtenderApp.Serialization.Tests.CodecAssertions;

namespace ExtenderApp.Serialization.Tests;

/// <summary>
/// 验证 V2 日期、日内时间和带偏移日期时间的编码。
/// </summary>
public class V2TemporalTests
{
    #region 有效输入

    /// <summary>
    /// 固定第 64 天号、一个刻度及带正 345 分钟偏移的 UTC 一个刻度的完整帧。
    /// </summary>
    [Fact]
    public void FixedFrames()
    {
        Check(new DateOnly(1, 3, 6), hex: "45415321020000000003038001");
        Check(new TimeOnly(1), hex: "454153210200000000020302");
        var value = DateTimeOffset.MinValue.AddTicks(1).ToOffset(TimeSpan.FromMinutes(345));
        Check(value, copy => Assert.True(value.EqualsExact(copy)),
            hex: "454153210200000000070902030203B205");
    }

    /// <summary>
    /// 验证闰日、午夜及一天中最后一个刻度。
    /// </summary>
    [Fact]
    public void CalendarAndClockLimits()
    {
        Check(DateOnly.MinValue);
        Check(new DateOnly(2000, 2, 29));
        Check(DateOnly.MaxValue);
        Check(TimeOnly.MinValue);
        Check(TimeOnly.MaxValue);
    }

    /// <summary>
    /// 验证 UTC 和本地时间的上下界及正负十四小时偏移。
    /// </summary>
    [Fact]
    public void OffsetLimits()
    {
        var limit = TimeSpan.FromHours(14);
        foreach (var value in new[]
        {
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue,
            DateTimeOffset.MinValue.ToOffset(limit), DateTimeOffset.MaxValue.ToOffset(-limit),
            new DateTimeOffset(DateTime.MinValue, -limit), new DateTimeOffset(DateTime.MaxValue, limit)
        })
            Check(value, copy => Assert.True(value.EqualsExact(copy)));
    }

    /// <summary>
    /// 验证可空数组内的零值、空值和同一时刻的不同偏移。
    /// </summary>
    [Fact]
    public void NullableArrayElements()
    {
        Check(new DateOnly?[] { DateOnly.MinValue, null, DateOnly.MaxValue });
        Check(new TimeOnly?[] { TimeOnly.MinValue, null, TimeOnly.MaxValue });
        var instant = DateTimeOffset.UnixEpoch.AddTicks(1234567);
        var shifted = instant.ToOffset(TimeSpan.FromMinutes(-210));
        Check(new DateTimeOffset?[] { instant, null, shifted }, copy =>
        {
            Assert.Equal(3, copy.Length);
            Assert.True(instant.EqualsExact(copy[0]!.Value));
            Assert.Null(copy[1]);
            Assert.True(shifted.EqualsExact(copy[2]!.Value));
        });
    }

    #endregion

    #region 非法输入

    /// <summary>
    /// 拒绝越界的天数和日内刻度。
    /// </summary>
    [Fact]
    public void InvalidDayAndTime()
    {
        Invalid<DateOnly>(BinarySerializer.Serialize(-1));
        Invalid<DateOnly>(BinarySerializer.Serialize(DateOnly.MaxValue.DayNumber + 1));
        Invalid<TimeOnly>(BinarySerializer.Serialize(-1L));
        Invalid<TimeOnly>(BinarySerializer.Serialize(TimeSpan.TicksPerDay));
    }

    /// <summary>
    /// 拒绝元素数量错误、偏移越界、UTC 越界或换算后本地时间越界的帧。
    /// </summary>
    [Fact]
    public void InvalidOffsetFrames()
    {
        long max = DateTime.MaxValue.Ticks;
        foreach (long[] fields in new long[][]
        {
            [0], [0, 0, 0], [TimeSpan.TicksPerDay, -841], [0, 841],
            [-1, 0], [max + 1, 0], [0, -1], [max, 1]
        })
            Invalid<DateTimeOffset>(BinarySerializer.Serialize(fields));
    }

    #endregion
}
