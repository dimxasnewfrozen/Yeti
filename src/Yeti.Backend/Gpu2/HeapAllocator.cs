namespace Yeti.Backend;

/// <summary>
/// The slots of one array of the global bindless heap (D-077; docs/design/native-vulkan.md D4, Binding model; step A5):
/// a free list of 32-bit indices with deferred reuse. A freed index is not handed out again until the GPU has finished
/// every submission that may still read its descriptor: <see cref="Free"/> takes the timeline value of the last such
/// submission, and <see cref="Collect"/> releases the indices whose value the GPU has reached. Pure logic (the native
/// device keys it on its timeline semaphore; tests feed values by hand). Main thread only, like every device call.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Reserved slots:</b> the first <see cref="Reserved"/> indices are never allocated: the device fills them with
/// placeholders (slot 0: a white texture, a nearest sampler, a zeroed buffer), so an index left at zero reads something
/// defined.</item>
/// <item><b>Order:</b> the free list is last-in, first-out, so the most recently released index comes back first
/// (deterministic for tests and the self-test); fresh indices are handed out in increasing order.</item>
/// <item><b>Exhaustion:</b> <see cref="Allocate"/> returns <see cref="HeapIndex.None"/> when every slot is live or waiting
/// for the GPU; the caller reports it once (a texture without a heap slot still works through v1 bindings).</item>
/// </list>
/// </remarks>
internal sealed class HeapAllocator
{
    private readonly bool[] _live;
    private readonly Stack<uint> _free = new();
    private readonly Queue<(ulong Value, uint Index)> _pending = new();
    private uint _next;

    /// <summary>A heap array of <paramref name="capacity"/> slots whose first <paramref name="reserved"/> are the device's placeholders.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A capacity below 1, or reserved slots outside 0..capacity.</exception>
    public HeapAllocator(int capacity, int reserved = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(reserved);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(reserved, capacity);
        Capacity = capacity;
        Reserved = reserved;
        _live = new bool[capacity];
        _next = (uint)reserved;
    }

    /// <summary>The number of slots (the descriptor array's length).</summary>
    public int Capacity { get; }

    /// <summary>The placeholder slots at the start, never allocated.</summary>
    public int Reserved { get; }

    /// <summary>Indices allocated and not freed.</summary>
    public int LiveCount { get; private set; }

    /// <summary>Indices freed whose timeline value the GPU hasn't reached yet.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>Indices that can be allocated now (never used, or released by <see cref="Collect"/>).</summary>
    public int FreeCount => _free.Count + (Capacity - (int)_next);

    /// <summary>Whether <paramref name="index"/> is allocated now (placeholders count as live).</summary>
    public bool IsLive(HeapIndex index) => index.IsValid && index.Value < Capacity && (index.Value < Reserved || _live[index.Value]);

    /// <summary>A free index, or <see cref="HeapIndex.None"/> when the array is full (live or waiting for the GPU).</summary>
    public HeapIndex Allocate()
    {
        uint index;
        if (_free.Count > 0) index = _free.Pop();
        else if (_next < Capacity) index = _next++;
        else return HeapIndex.None;
        _live[index] = true;
        LiveCount++;
        return new HeapIndex(index);
    }

    /// <summary>
    /// Frees <paramref name="index"/>: no longer live at once, reusable once the GPU reaches <paramref name="releaseValue"/>
    /// (the timeline value of the last submission that may read it; 0 when nothing was submitted). False (and nothing
    /// happens) for <see cref="HeapIndex.None"/>, a placeholder, or an index that isn't live, so freeing twice is harmless.
    /// </summary>
    public bool Free(HeapIndex index, ulong releaseValue)
    {
        if (!index.IsValid || index.Value < Reserved || index.Value >= Capacity || !_live[index.Value]) return false;
        _live[index.Value] = false;
        LiveCount--;
        _pending.Enqueue((releaseValue, index.Value));
        return true;
    }

    /// <summary>
    /// Releases every freed index whose value is at most <paramref name="completedValue"/> (the GPU has finished those
    /// submissions) for reuse. Values are freed in increasing order, so this stops at the first one still pending.
    /// Returns how many it released.
    /// </summary>
    public int Collect(ulong completedValue)
    {
        var released = 0;
        while (_pending.Count > 0 && _pending.Peek().Value <= completedValue)
        {
            _free.Push(_pending.Dequeue().Index);
            released++;
        }
        return released;
    }
}
