namespace Yeti.Backend;

/// <summary>
/// The per-frame transient ring's bookkeeping (<see cref="ICommandList.Transient"/>): CPU memory in chunks, each
/// mirrored by one GPU buffer the device owns. Allocations are bump-allocated with alignment; when a chunk is full the
/// ring moves on to the next one (adding one at least twice as big), so slices already handed out stay valid. At the
/// end of the frame <see cref="Reset"/> starts over, merging the chunks into one that held the whole frame, so a
/// steady workload settles on a single buffer and no allocation.
/// </summary>
internal sealed class TransientRing
{
    private readonly List<byte[]> _chunks = [];
    private int _chunk;
    private int _head;
    private int _frameBytes;

    /// <summary>Creates a ring with one chunk of <paramref name="capacity"/> bytes.</summary>
    public TransientRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 256);
        _chunks.Add(new byte[capacity]);
    }

    /// <summary>Chunks in use (1 in a steady state).</summary>
    public int ChunkCount => _chunks.Count;

    /// <summary>The CPU memory of chunk <paramref name="index"/>; its GPU buffer has the same size.</summary>
    public byte[] Chunk(int index) => _chunks[index];

    /// <summary>The chunk being allocated from.</summary>
    public int CurrentChunk => _chunk;

    /// <summary>Bytes allocated this frame, padding included.</summary>
    public int FrameBytes => _frameBytes;

    /// <summary>The largest frame so far, in bytes.</summary>
    public int PeakBytes { get; private set; }

    /// <summary>
    /// Allocates <paramref name="bytes"/> aligned to <paramref name="alignment"/> (a power of two) and returns the chunk
    /// and offset. Raises <see cref="ChunkAdded"/> when it had to add a chunk.
    /// </summary>
    public (int Chunk, int Offset) Allocate(int bytes, int alignment = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        var offset = UniformLayout.Align(_head, alignment);
        if (offset + bytes > _chunks[_chunk].Length)
        {
            _chunk++;
            if (_chunk == _chunks.Count)
            {
                var size = Math.Max(_chunks[_chunk - 1].Length * 2, UniformLayout.Align(bytes, 256));
                _chunks.Add(new byte[size]);
                ChunkAdded?.Invoke(_chunk, size);
            }
            offset = 0;
            _head = 0;
        }
        _frameBytes += offset + bytes - _head;
        _head = offset + bytes;
        PeakBytes = Math.Max(PeakBytes, _frameBytes);
        return (_chunk, offset);
    }

    /// <summary>Raised with (chunk index, size) when a frame outgrows the ring; the device creates the chunk's GPU buffer.</summary>
    public event Action<int, int>? ChunkAdded;

    /// <summary>
    /// Starts the next frame. When the frame needed more than one chunk, they are replaced by a single chunk big enough
    /// for the whole frame (a power of two) and this returns true: the device then recreates its GPU buffers.
    /// </summary>
    public bool Reset()
    {
        _chunk = 0;
        _head = 0;
        _frameBytes = 0;
        if (_chunks.Count == 1) return false;
        var total = 0;
        foreach (var c in _chunks) total += c.Length;
        _chunks.Clear();
        _chunks.Add(new byte[(int)Math.Min(1L << 30, (long)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)total))]);
        return true;
    }
}
