using System.Runtime.CompilerServices;

namespace ExtenderApp.Serialization;

/// <summary>基于 <see cref="Span{T}"/> 的轻量写入器（ref struct），写满即抛，支持回退与重置。</summary>
public ref struct SpanWriter<T>
{
    private Span<T> _span;
    private int _position;

    public SpanWriter(Span<T> span)
    {
        _span = span;
        _position = 0;
    }

    /// <summary>已写入元素数。</summary>
    public int Consumed => _position;

    /// <summary>剩余可写元素数。</summary>
    public int Remaining => _span.Length - _position;

    /// <summary>是否已写满。</summary>
    public bool IsCompleted => Remaining == 0;

    /// <summary>未写入部分的视图（不推进位置）。</summary>
    public Span<T> UnwrittenSpan => _span.Slice(_position);

    /// <summary>尝试写入单个元素；空间不足返回 false 且不推进。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWrite(T value)
    {
        if (Remaining < 1) return false;
        _span[_position] = value;
        Advance(1);
        return true;
    }

    /// <summary>写入单个元素；空间不足抛出异常。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(T value)
    {
        if (!TryWrite(value)) throw new InvalidOperationException("目标跨度空间不足，无法写入字节。");
    }

    /// <summary>尝试写入一段数据；空间不足返回 false 且不推进。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWrite(ReadOnlySpan<T> source)
    {
        if (source.Length == 0) return true;
        if (Remaining < source.Length) return false;
        source.CopyTo(_span.Slice(_position, source.Length));
        Advance(source.Length);
        return true;
    }

    /// <summary>写入一段数据；空间不足抛出异常。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ReadOnlySpan<T> source)
    {
        if (!TryWrite(source)) throw new InvalidOperationException("目标跨度空间不足，无法写入数据。");
    }

    /// <summary>推进写入位置。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        if (count < 0 || _position + count > _span.Length)
            throw new ArgumentOutOfRangeException(nameof(count));
        _position += count;
    }

    /// <summary>回退写入位置。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Rewind(int count)
    {
        if (count < 0 || _position - count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        _position -= count;
    }

    /// <summary>重置写入位置为起点。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reset() => _position = 0;

    public static implicit operator SpanWriter<T>(Span<T> span) => new(span);

    public static implicit operator Span<T>(SpanWriter<T> writer) => writer.UnwrittenSpan;

    public override string ToString() => $"SpanWriter(Consumed={_position}, Remaining={Remaining}, IsCompleted={IsCompleted})";
}
