using System.Buffers;

namespace ExtenderApp.Serialization;

/// <summary>每次编码独占一个租约。只在扩容或整个帧提交后归还，不共享可变写入器。</summary>
internal sealed class PooledWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer = Array.Empty<byte>();
    internal int Written { get; private set; }
    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, Written);

    public void Advance(int count)
    {
        if ((uint)count > _buffer.Length - Written) throw new ArgumentOutOfRangeException(nameof(count));
        Written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(Written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(Written);
    }

    private void EnsureCapacity(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        int required = checked(Written + Math.Max(1, sizeHint));
        if (required <= _buffer.Length) return;
        int capacity = (int)Math.Max(required, Math.Min(Array.MaxLength, Math.Max(256, 2L * _buffer.Length)));
        var larger = ArrayPool<byte>.Shared.Rent(capacity);
        WrittenSpan.CopyTo(larger);
        ReturnArray();
        _buffer = larger;
    }

    private void ReturnArray()
    {
        if (_buffer.Length != 0) ArrayPool<byte>.Shared.Return(_buffer);
    }

    public void Dispose()
    {
        ReturnArray();
        _buffer = Array.Empty<byte>();
        Written = 0;
    }
}
