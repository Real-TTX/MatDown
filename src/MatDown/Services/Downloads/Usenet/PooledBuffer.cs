using System.Buffers;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>A growing byte buffer from the shared array pool (the body of one article at a time); reused for every article of a connection.</summary>
public sealed class PooledBuffer(int initialSize = 1024 * 1024) : IDisposable
{
    private byte[] _array = ArrayPool<byte>.Shared.Rent(initialSize);

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Span => _array.AsSpan(0, Length);

    public ReadOnlyMemory<byte> Memory => _array.AsMemory(0, Length);

    public void Clear() => Length = 0;

    public void Write(ReadOnlySpan<byte> data)
    {
        Ensure(data.Length);
        data.CopyTo(_array.AsSpan(Length));
        Length += data.Length;
    }

    public void WriteByte(byte value)
    {
        Ensure(1);
        _array[Length++] = value;
    }

    /// <summary>A free span of at least <paramref name="size"/> bytes at the end; <see cref="Advance"/> takes what was written into it.</summary>
    public Span<byte> GetSpan(int size)
    {
        Ensure(size);
        return _array.AsSpan(Length);
    }

    public Memory<byte> GetMemory(int size)
    {
        Ensure(size);
        return _array.AsMemory(Length);
    }

    public void Advance(int count) => Length += count;

    private void Ensure(int more)
    {
        if (Length + more <= _array.Length)
        {
            return;
        }

        var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(_array.Length * 2, Length + more));
        _array.AsSpan(0, Length).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_array);
        _array = bigger;
    }

    public void Dispose()
    {
        if (_array.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_array);
            _array = [];
            Length = 0;
        }
    }
}
