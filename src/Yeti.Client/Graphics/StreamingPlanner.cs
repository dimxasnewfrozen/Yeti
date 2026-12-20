namespace Yeti.Graphics;

/// <summary>
/// The decisions of texture streaming (M21 CT4; docs/design/shipping-essentials.md 3.6), with no GPU or files: which
/// streamed texture should hold which mips, given what renderers asked for, a memory budget and an upload budget per
/// frame. <see cref="TextureStreaming"/> carries the decisions out by re-creating textures. Main thread only;
/// allocation-free once its arrays have grown.
/// </summary>
/// <remarks>
/// <para>A texture's <b>top</b> is the file mip that is level 0 on the GPU; it holds that mip and every smaller one.
/// Its <b>floor</b> is the top it starts at (the smallest mips that fit <see cref="TextureStreaming.StartResidentBytes"/>);
/// it never goes below that.</para>
/// <para>What each texture <b>wants</b>, per <see cref="Plan"/>: the most detailed mip reported since the last plan
/// (rounded down, so never blurrier than asked); its floor when it has been reported before but not since (out of
/// view); mip 0 when no renderer has ever reported it (a texture only 2D, UI or custom drawing uses isn't streamed).</para>
/// <para>Each plan, in order: (1) demotions, where a texture holds at least <c>hysteresis + 1</c> mips more detail
/// than it wants, most surplus first; (2) forced demotions, one mip at a time, while the resident total is over the
/// budget, ignoring the cooldown; (3) promotions, most-wanted first, each as far as the memory budget and the frame's
/// upload budget allow (the first change of a frame may exceed the upload budget, so a large texture can't starve).
/// A texture changes at most once per cooldown, apart from forced demotions. Ties break by index, so plans are
/// deterministic.</para>
/// <para>Memory is counted exactly: a texture holds the bytes of its resident mips; one with a change in flight counts
/// the larger of its old and new size until <see cref="Complete"/> (<see cref="ResidentBytes"/>). Decisions use the
/// total once the planned changes complete, so one plan sheds just enough.</para>
/// </remarks>
internal sealed class StreamingPlanner
{
    private Entry[] _entries = new Entry[16];
    private int[] _order = new int[16];
    private readonly Stack<int> _free = new();
    private int _count;

    /// <summary>One planned change: texture <paramref name="Index"/> should hold mips from <paramref name="Top"/> on.</summary>
    /// <param name="Index">The texture's index (from <see cref="Add"/>).</param>
    /// <param name="Top">Its new top mip.</param>
    /// <param name="Bytes">The bytes its new mips hold (what re-creating it uploads).</param>
    public readonly record struct Change(int Index, int Top, long Bytes);

    private struct Entry
    {
        public bool Live;
        public long[] BytesFrom; // BytesFrom[t] = bytes of mips t..last as uploaded (BytesFrom[levels] = 0)
        public int Floor;
        public int Top;
        public int Pending; // the top of a change in flight, or -1
        public float Want; // the most detailed mip reported since the last plan; +inf when none
        public bool EverReported;
        public double LastChange;
    }

    /// <summary>Live textures.</summary>
    public int Count { get; private set; }

    /// <summary>Bytes the live textures hold now (a change in flight counts its larger size).</summary>
    public long ResidentBytes { get; private set; }

    /// <summary>Changes in flight.</summary>
    public int PendingCount { get; private set; }

    /// <summary>
    /// Adds a texture whose mips hold <paramref name="levelBytes"/> (largest first, as uploaded), resident from mip
    /// <paramref name="top"/> on, which is also its floor. Returns its index.
    /// </summary>
    public int Add(ReadOnlySpan<long> levelBytes, int top, double now)
    {
        ArgumentOutOfRangeException.ThrowIfZero(levelBytes.Length);
        ArgumentOutOfRangeException.ThrowIfNegative(top);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(top, levelBytes.Length);
        var from = new long[levelBytes.Length + 1];
        for (var i = levelBytes.Length - 1; i >= 0; i--) from[i] = from[i + 1] + levelBytes[i];
        int index;
        if (_free.Count > 0) index = _free.Pop();
        else
        {
            if (_count == _entries.Length)
            {
                Array.Resize(ref _entries, _count * 2);
                Array.Resize(ref _order, _count * 2);
            }
            index = _count++;
        }
        _entries[index] = new Entry
        {
            Live = true, BytesFrom = from, Floor = top, Top = top, Pending = -1, Want = float.PositiveInfinity, LastChange = now,
        };
        Count++;
        ResidentBytes += from[top];
        return index;
    }

    /// <summary>Removes a texture (unloaded); a change in flight for it is forgotten.</summary>
    public void Remove(int index)
    {
        ref var e = ref _entries[index];
        if (!e.Live) return;
        ResidentBytes -= Held(e);
        if (e.Pending >= 0) PendingCount--;
        e = default;
        _free.Push(index);
        Count--;
    }

    /// <summary>The texture's resident top mip.</summary>
    public int Top(int index) => _entries[index].Top;

    /// <summary>The texture's floor (the least detailed top it may have).</summary>
    public int Floor(int index) => _entries[index].Floor;

    /// <summary>The top of the texture's change in flight, or -1.</summary>
    public int Pending(int index) => _entries[index].Pending;

    /// <summary>Reports that a renderer drew the texture wanting mip <paramref name="mip"/> (fractional; 0 = full detail).</summary>
    public void Report(int index, float mip)
    {
        ref var e = ref _entries[index];
        if (!e.Live) return;
        e.EverReported = true;
        if (mip < e.Want) e.Want = mip;
    }

    /// <summary>The change of texture <paramref name="index"/> to <paramref name="top"/> has happened (it is resident from <paramref name="top"/> now).</summary>
    public void Complete(int index, int top, double now)
    {
        ref var e = ref _entries[index];
        if (!e.Live || e.Pending < 0) return;
        ResidentBytes -= Held(e);
        e.Top = top;
        e.Pending = -1;
        e.LastChange = now;
        ResidentBytes += e.BytesFrom[top];
        PendingCount--;
    }

    /// <summary>The change in flight failed (a read error): the texture keeps its mips.</summary>
    public void Cancel(int index)
    {
        ref var e = ref _entries[index];
        if (!e.Live || e.Pending < 0) return;
        ResidentBytes -= Held(e);
        e.Pending = -1;
        ResidentBytes += e.BytesFrom[e.Top];
        PendingCount--;
    }

    private static long Held(in Entry e) => e.Pending >= 0 ? Math.Max(e.BytesFrom[e.Top], e.BytesFrom[e.Pending]) : e.BytesFrom[e.Top];

    /// <summary>The top texture <paramref name="index"/> wants now (see the remarks).</summary>
    public int Wanted(int index)
    {
        ref readonly var e = ref _entries[index];
        if (!e.EverReported) return 0;
        if (float.IsPositiveInfinity(e.Want)) return e.Floor;
        return Math.Clamp((int)MathF.Floor(e.Want), 0, e.Floor);
    }

    /// <summary>
    /// Decides this frame's changes into <paramref name="changes"/> (cleared first) and marks them in flight; then
    /// forgets the reports, so the next plan uses the next frame's. See the remarks for the rules.
    /// </summary>
    public void Plan(double now, long budgetBytes, long uploadBytesPerFrame, int hysteresis, double cooldownSeconds, List<Change> changes)
    {
        changes.Clear();
        long uploaded = 0;
        var projected = ResidentBytes; // what is held once the planned changes complete: decisions use it
        hysteresis = Math.Max(0, hysteresis);

        // (1) Demotions: textures holding more detail than they want (plus the hysteresis), most surplus first.
        var n = Candidates(now, cooldownSeconds, demote: true, hysteresis);
        for (var k = 0; k < n; k++)
        {
            var i = _order[k];
            var want = Wanted(i);
            var bytes = _entries[i].BytesFrom[want];
            if (uploaded > 0 && uploaded + bytes > uploadBytesPerFrame) break;
            projected -= _entries[i].BytesFrom[_entries[i].Top] - bytes;
            Start(i, want, changes);
            uploaded += bytes;
        }

        // (2) Over budget: shed one mip at a time from the texture with the most surplus detail, then the largest.
        while (projected > budgetBytes)
        {
            var best = -1;
            for (var i = 0; i < _count; i++)
            {
                ref readonly var e = ref _entries[i];
                if (!e.Live || e.Pending >= 0 || e.Top >= e.Floor) continue;
                if (best < 0 || Shed(i) > Shed(best)) best = i;
            }
            if (best < 0) break; // everything is at its floor or changing
            var top = _entries[best].Top + 1;
            projected -= _entries[best].BytesFrom[_entries[best].Top] - _entries[best].BytesFrom[top];
            Start(best, top, changes);
            uploaded += _entries[best].BytesFrom[top];
        }

        // (3) Promotions: most wanted first, each as far as the budgets allow.
        n = Candidates(now, cooldownSeconds, demote: false, hysteresis);
        for (var k = 0; k < n; k++)
        {
            var i = _order[k];
            ref readonly var e = ref _entries[i];
            var top = Wanted(i);
            while (top < e.Top)
            {
                var bytes = e.BytesFrom[top];
                var extra = bytes - e.BytesFrom[e.Top];
                if (projected + extra <= budgetBytes && (uploaded == 0 || uploaded + bytes <= uploadBytesPerFrame)) break;
                top++;
            }
            if (top >= e.Top) continue;
            uploaded += e.BytesFrom[top];
            projected += e.BytesFrom[top] - e.BytesFrom[e.Top];
            Start(i, top, changes);
        }

        for (var i = 0; i < _count; i++) _entries[i].Want = float.PositiveInfinity;
    }

    /// <summary>Fills <see cref="_order"/> with the textures to demote (or promote), best first; returns how many.</summary>
    private int Candidates(double now, double cooldownSeconds, bool demote, int hysteresis)
    {
        var n = 0;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var e = ref _entries[i];
            if (!e.Live || e.Pending >= 0 || now - e.LastChange < cooldownSeconds) continue;
            var want = Wanted(i);
            if (demote ? want > e.Top + hysteresis : want < e.Top) _order[n++] = i;
        }
        _order.AsSpan(0, n).Sort(new ByGap(this, demote));
        return n;
    }

    private int Shed(int i) => (Wanted(i) - _entries[i].Top) * 64 + (int)Math.Min(63, _entries[i].BytesFrom[_entries[i].Top] >> 20);

    private readonly struct ByGap(StreamingPlanner planner, bool demote) : IComparer<int>
    {
        public int Compare(int a, int b)
        {
            int gapA = planner.Wanted(a) - planner._entries[a].Top, gapB = planner.Wanted(b) - planner._entries[b].Top;
            var c = demote ? gapB.CompareTo(gapA) : gapA.CompareTo(gapB); // demote: most surplus; promote: most missing (most negative)
            return c != 0 ? c : a.CompareTo(b);
        }
    }

    private void Start(int index, int top, List<Change> changes)
    {
        ref var e = ref _entries[index];
        ResidentBytes -= e.BytesFrom[e.Top];
        e.Pending = top;
        ResidentBytes += Held(e);
        PendingCount++;
        changes.Add(new Change(index, top, e.BytesFrom[top]));
    }
}
