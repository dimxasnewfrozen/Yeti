namespace Yeti.Backend.Vulkan;

/// <summary>
/// The bookkeeping of one frame slot's ring (M23 A3): the transient vertex and index slices, the uniform blocks and the
/// in-frame upload staging all bump-allocate from mapped buffers ("chunks") the GPU reads directly, with no copy pass
/// (design D4, Resources). When a chunk is full the ring moves on to the next, adding one at least twice as big; slices
/// handed out stay valid until the slot's frame completes. <see cref="Reset"/> starts the slot over (the chunks stay,
/// so a steady frame allocates nothing, rule 7). Pure: the device owns the buffers.
/// </summary>
internal sealed class RingAllocator(long firstChunk)
{
    private readonly List<long> _sizes = [];
    private readonly List<long> _used = [];
    private int _chunk;
    private long _head;

    /// <summary>Chunks so far.</summary>
    public int ChunkCount => _sizes.Count;

    /// <summary>The size of chunk <paramref name="index"/>.</summary>
    public long ChunkSize(int index) => _sizes[index];

    /// <summary>The bytes of chunk <paramref name="index"/> used this frame (to flush them).</summary>
    public long Used(int index) => _used[index];

    /// <summary>
    /// Allocates <paramref name="bytes"/> aligned to <paramref name="alignment"/> (a power of two), with at least
    /// <paramref name="tail"/> bytes of the chunk after the slice's start (a uniform descriptor's fixed range). Returns the
    /// chunk and offset; <paramref name="added"/> is true when this call added the chunk (the device then creates its
    /// buffer, of <see cref="ChunkSize"/> bytes).
    /// </summary>
    public (int Chunk, long Offset) Allocate(long bytes, long alignment, long tail, out bool added)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        added = false;
        var need = Math.Max(bytes, tail);
        if (_sizes.Count == 0)
        {
            Add(Math.Max(firstChunk, Round(need)));
            added = true;
        }
        var offset = Align(_head, alignment);
        while (offset + need > _sizes[_chunk])
        {
            _chunk++;
            if (_chunk == _sizes.Count)
            {
                Add(Math.Max(_sizes[_chunk - 1] * 2, Round(need)));
                added = true;
            }
            offset = 0;
            _head = 0;
        }
        _head = offset + bytes;
        _used[_chunk] = Math.Max(_used[_chunk], _head);
        return (_chunk, offset);
    }

    /// <summary>Starts the slot's next frame at the first chunk.</summary>
    public void Reset()
    {
        _chunk = 0;
        _head = 0;
        for (var i = 0; i < _used.Count; i++) _used[i] = 0;
    }

    private void Add(long size)
    {
        _sizes.Add(size);
        _used.Add(0);
    }

    /// <summary><paramref name="value"/> rounded up to a multiple of <paramref name="alignment"/> (a power of two).</summary>
    public static long Align(long value, long alignment) => (value + alignment - 1) & ~(alignment - 1);

    private static long Round(long bytes) => (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(bytes, 256));
}
