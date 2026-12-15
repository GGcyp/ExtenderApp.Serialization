namespace ExtenderApp.Serialization;

/// <summary>旧协议 ByteBlock 格式化器使用的极简字节块：定长数组加已写入计数。</summary>
internal struct ByteBlock
{
    private readonly byte[]? _buffer;
    private int _committed;

    public ByteBlock(int length)
    {
        _buffer = new byte[length];
        _committed = 0;
    }

    public bool IsEmpty => _buffer is null;

    public int Committed => _committed;

    public ReadOnlySpan<byte> CommittedSpan => _buffer.AsSpan(0, _committed);

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        if ((uint)sizeHint > _buffer!.Length - _committed)
            throw new ArgumentOutOfRangeException(nameof(sizeHint));
        return _buffer.AsSpan(_committed);
    }

    public void Advance(int count)
    {
        if ((uint)count > _buffer!.Length - _committed)
            throw new ArgumentOutOfRangeException(nameof(count));
        _committed += count;
    }

    public static implicit operator ReadOnlySpan<byte>(ByteBlock block) => block.CommittedSpan;
}
