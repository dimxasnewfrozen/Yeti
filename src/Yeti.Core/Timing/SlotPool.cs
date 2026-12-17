namespace Yeti.Timing;

/// <summary>
/// Pooled storage for timers, tweens and coroutines: items live in slots addressed by (index, generation), so a stale
/// handle never reaches a reused slot. Adding may grow the arrays; ticking, killing and compacting allocate nothing.
/// </summary>
internal sealed class SlotPool<T>
{
    public T[] Items = new T[16];
    private int[] _generations = new int[16];
    private bool[] _alive = new bool[16];
    private int[] _free = new int[16];
    private int _freeCount;
    private int _used; // slots ever handed out
    private int[] _active = new int[16];
    private int _activeCount;

    /// <summary>Runs on a slot as it is freed (before the item may be reused). Set once.</summary>
    public Action<int>? OnFree;

    /// <summary>Whether freeing a slot resets its item to <c>default</c> (drops delegate references).</summary>
    public bool ClearOnFree = true;

    /// <summary>Live and dead-but-not-yet-compacted items, in creation order.</summary>
    public int ActiveCount => _activeCount;

    /// <summary>The number of live items.</summary>
    public int LiveCount { get; private set; }

    public int ActiveAt(int i) => _active[i];

    public bool IsAlive(int index) => _alive[index];

    /// <summary>Takes a slot and returns its index; <paramref name="generation"/> identifies this use of it.</summary>
    public int Add(out int generation)
    {
        int index;
        if (_freeCount > 0)
        {
            index = _free[--_freeCount];
        }
        else
        {
            index = _used++;
            if (index == Items.Length)
            {
                var size = Items.Length * 2;
                Array.Resize(ref Items, size);
                Array.Resize(ref _generations, size);
                Array.Resize(ref _alive, size);
            }
        }
        if (_activeCount == _active.Length) Array.Resize(ref _active, _active.Length * 2);
        _active[_activeCount++] = index;
        _alive[index] = true;
        generation = ++_generations[index];
        LiveCount++;
        return index;
    }

    /// <summary>Whether a handle's (index, generation) still names a live item.</summary>
    public bool IsLive(int index, int generation) =>
        generation > 0 && (uint)index < (uint)_used && _alive[index] && _generations[index] == generation;

    /// <summary>Marks the slot dead. It is freed by the next <see cref="Compact"/>.</summary>
    public void Kill(int index)
    {
        if (!_alive[index]) return;
        _alive[index] = false;
        LiveCount--;
    }

    /// <summary>Removes dead slots from the active list (keeping order) and frees them.</summary>
    public void Compact()
    {
        var write = 0;
        for (var read = 0; read < _activeCount; read++)
        {
            var index = _active[read];
            if (_alive[index])
            {
                _active[write++] = index;
                continue;
            }
            OnFree?.Invoke(index);
            if (ClearOnFree) Items[index] = default!;
            if (_freeCount == _free.Length) Array.Resize(ref _free, _free.Length * 2);
            _free[_freeCount++] = index;
        }
        _activeCount = write;
    }
}
