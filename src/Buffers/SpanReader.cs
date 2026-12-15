using System.Runtime.CompilerServices;

namespace ExtenderApp.Serialization;

/// <summary>基于 <see cref="ReadOnlySpan{T}"/> 的轻量只向前读取器（ref struct），支持回退与重置。</summary>
public ref struct SpanReader<T>
{
    private readonly ReadOnlySpan<T> _span;
    private int _consumed;

    public SpanReader(ReadOnlySpan<T> span)
    {
        _span = span;
        _consumed = 0;
    }

    /// <summary>已消费元素数。</summary>
    public int Consumed => _consumed;

    /// <summary>剩余可读元素数。</summary>
    public int Remaining => _span.Length - _consumed;

    /// <summary>是否已读尽。</summary>
    public bool IsCompleted => Remaining == 0;

    /// <summary>未读部分的视图（不推进位置）。</summary>
    public ReadOnlySpan<T> UnreadSpan => _span.Slice(_consumed);

    /// <summary>预览下一个元素但不推进位置。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPeek(out T value)
    {
        if (Remaining <= 0)
        {
            value = default!;
            return false;
        }
        value = _span[_consumed];
        return true;
    }

    /// <summary>读取下一个元素；无数据返回 false 且不推进。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead(out T value)
    {
        if (!TryPeek(out value)) return false;
        Advance(1);
        return true;
    }

    /// <summary>复制指定长度数据到目标跨度；剩余不足返回 false 且不推进。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead(scoped Span<T> destination)
    {
        if (destination.Length == 0) return true;
        if (Remaining < destination.Length) return false;
        _span.Slice(_consumed, destination.Length).CopyTo(destination);
        Advance(destination.Length);
        return true;
    }

    /// <summary>读取下一个元素；无数据抛出异常。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Read()
    {
        if (Remaining <= 0) throw new InvalidOperationException("没有可读数据。");
        T value = _span[_consumed];
        Advance(1);
        return value;
    }

    /// <summary>复制尽可能多的数据到目标跨度并推进，返回实际复制数。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Read(scoped Span<T> destination)
    {
        if (destination.Length == 0) return 0;
        int count = Math.Min(Remaining, destination.Length);
        if (count == 0) return 0;
        _span.Slice(_consumed, count).CopyTo(destination);
        Advance(count);
        return count;
    }

    /// <summary>推进读取位置。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        if (count < 0 || _consumed + count > _span.Length)
            throw new ArgumentOutOfRangeException(nameof(count));
        _consumed += count;
    }

    /// <summary>回退读取位置。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Rewind(int count)
    {
        if (count < 0 || _consumed - count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        _consumed -= count;
    }

    /// <summary>重置已消费位置为 0。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reset() => _consumed = 0;

    public static implicit operator ReadOnlySpan<T>(SpanReader<T> reader) => reader.UnreadSpan;

    public static implicit operator SpanReader<T>(ReadOnlySpan<T> span) => new(span);

    public static implicit operator SpanReader<T>(Span<T> span) => new(span);

    public override string ToString() => $"SpanReader(Consumed={_consumed}, Remaining={Remaining}, IsCompleted={IsCompleted})";
}
