namespace Yeti.Backend.Vulkan;

/// <summary>
/// Frames in flight on one timeline semaphore (design D4, Synchronization): every submit (a frame, or a load-time batch)
/// signals the next timeline value, and each of the <see cref="FramesInFlight"/> frame slots remembers the value its last
/// frame signalled. Before a slot is reused, the CPU waits for that value, so its command pool, acquire semaphore and
/// query pool are free again. Pure bookkeeping, no Vulkan: the device does the waiting.
/// </summary>
internal sealed class FramePacing
{
    /// <summary>How many frames the CPU may record ahead of the GPU (D-077).</summary>
    public const int FramesInFlight = 2;

    private readonly ulong[] _slotValues = new ulong[FramesInFlight];

    /// <summary>Frames submitted so far; the next frame's number.</summary>
    public long Frame { get; private set; }

    /// <summary>The last timeline value a submit signals (0 before any).</summary>
    public ulong LastSignalled { get; private set; }

    /// <summary>The slot the next frame records into.</summary>
    public int Slot => (int)(Frame % FramesInFlight);

    /// <summary>The timeline value the next frame waits for before reusing its slot (0: the slot was never used).</summary>
    public ulong WaitValue => _slotValues[Slot];

    /// <summary>The value the next submit will signal: what work recorded now completes with.</summary>
    public ulong NextValue => LastSignalled + 1;

    /// <summary>Records the submit of the frame in <see cref="Slot"/>: returns its timeline value and moves to the next frame.</summary>
    public ulong SubmitFrame()
    {
        var value = ++LastSignalled;
        _slotValues[Slot] = value;
        Frame++;
        return value;
    }

    /// <summary>Records a submit outside the frame loop (a load-time batch): returns its timeline value; the frame is unchanged.</summary>
    public ulong SubmitBatch() => ++LastSignalled;

    /// <summary>The value the slot's last frame signalled (0 if never used).</summary>
    public ulong SlotValue(int slot) => _slotValues[slot];
}

/// <summary>
/// Objects destroyed while the GPU may still use them, each released once the timeline reaches the value it was queued
/// with (design D4: deferred destruction keyed on timeline values). First in, first out: values only grow, so the head
/// is always the next to release. A ring that grows by doubling, so a steady frame loop allocates nothing (rule 7).
/// </summary>
/// <typeparam name="T">What to release (plain handles).</typeparam>
internal sealed class DeferredQueue<T> where T : struct
{
    private (ulong Value, T Item)[] _ring = new (ulong, T)[64];
    private int _head;
    private ulong _lastValue;

    /// <summary>Objects waiting.</summary>
    public int Count { get; private set; }

    /// <summary>
    /// Queues <paramref name="item"/> until the timeline reaches <paramref name="value"/>. A value lower than one queued
    /// before is raised to it: releasing later is always safe, and the queue stays in order.
    /// </summary>
    public void Enqueue(ulong value, in T item)
    {
        if (value < _lastValue) value = _lastValue;
        _lastValue = value;
        if (Count == _ring.Length)
        {
            var bigger = new (ulong, T)[_ring.Length * 2];
            for (var i = 0; i < Count; i++) bigger[i] = _ring[(_head + i) % _ring.Length];
            _ring = bigger;
            _head = 0;
        }
        _ring[(_head + Count) % _ring.Length] = (value, item);
        Count++;
    }

    /// <summary>Takes the oldest object if the timeline has reached its value (<paramref name="completed"/>).</summary>
    public bool TryDequeue(ulong completed, out T item)
    {
        if (Count == 0 || _ring[_head].Value > completed)
        {
            item = default;
            return false;
        }
        item = _ring[_head].Item;
        _ring[_head] = default;
        _head = (_head + 1) % _ring.Length;
        Count--;
        return true;
    }

    /// <summary>The value the oldest object waits for, or null when empty.</summary>
    public ulong? NextValue => Count == 0 ? null : _ring[_head].Value;
}

/// <summary>GPU timestamp arithmetic (design D9): ticks to nanoseconds, with the queue's valid bits.</summary>
internal static class TimestampMath
{
    /// <summary>The mask of a queue's valid timestamp bits.</summary>
    public static ulong Mask(int validBits) => validBits >= 64 ? ulong.MaxValue : validBits <= 0 ? 0 : (1UL << validBits) - 1;

    /// <summary>A timestamp in nanoseconds: its valid bits times the period.</summary>
    public static ulong ToNanoseconds(ulong ticks, int validBits, float period) => (ulong)((ticks & Mask(validBits)) * (double)period);

    /// <summary>Nanoseconds from <paramref name="start"/> to <paramref name="end"/>, correct across one wrap of the valid bits.</summary>
    public static ulong Elapsed(ulong start, ulong end, int validBits, float period) =>
        (ulong)(((end - start) & Mask(validBits)) * (double)period);
}
