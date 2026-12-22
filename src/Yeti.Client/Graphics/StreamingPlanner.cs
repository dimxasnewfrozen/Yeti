namespace Yeti.Graphics;

/// <summary>
/// The decisions of texture streaming (M21 CT4, M24 A7; docs/design/texture-streaming.md), with no GPU or files: which
/// streamed texture should hold which mips, given what renderers asked for, a memory budget and an upload budget per
/// frame. <see cref="TextureStreaming"/> carries the decisions out by re-creating textures. Main thread only;
/// allocation-free once its arrays have grown.
/// </summary>
/// <remarks>
/// <para>A texture's <b>top</b> is the file mip that is level 0 on the GPU; it holds that mip and every smaller one.
/// Its <b>floor</b> is the least detailed top it may have (the smallest mips that fit
/// <see cref="TextureStreaming.StartResidentBytes"/>).</para>
/// <para>What each texture <b>wants</b>, per <see cref="Plan"/>: the most detailed mip reported since the last plan
/// (rounded down, so never blurrier than asked); its floor when it has been reported or announced before but not since
/// (out of view); mip 0 when no renderer has ever claimed it (a texture only 2D, UI or custom drawing uses isn't
/// streamed).</para>
/// <para>Its <b>target</b> is its want plus the plan's <see cref="Bias"/>: the smallest number of mips, the same for every
/// texture in view, that makes the targets fit the memory budget. 0 when everything wanted fits. What is left of the
/// budget then lets some textures keep the mip the bias took. Textures nothing claims never raise the bias: they count
/// with their floor, and share what is left after the claimed ones.</para>
/// <para>Each plan, in order: (1) demotions, where a texture has held at least <c>hysteresis + 1</c> mips more than its
/// target for the hold time, most surplus first; (2) forced demotions while the resident total is over the budget,
/// ignoring hold and cooldown; (3) when the promotions need more memory than is left, mips above other textures' targets
/// are given up for them; (4) promotions towards the targets, most missing first, as far as the memory budget and the
/// frame's upload budget allow (the first change of a frame may exceed the upload budget, so a large texture can't
/// starve). A texture changes at most once per cooldown, apart from forced demotions. Ties break by index, so plans
/// are deterministic.</para>
/// <para>Memory is counted exactly: a texture holds the bytes of its resident mips; one with a change in flight counts
/// the larger of its old and new size until <see cref="Complete"/> (<see cref="ResidentBytes"/>). What to shed is decided
/// on the total once every change completes, so demotions still fading out aren't shed twice; a promotion starts only when
/// its memory is free now.</para>
/// </remarks>
internal sealed class StreamingPlanner
{
    /// <summary>The bias is chosen in steps of a quarter mip, up to 16 mips.</summary>
    private const int BiasSteps = 4, MaxBiasSteps = 16 * BiasSteps;

    /// <summary>Magnified textures (more than two pixels a texel) all count as this want: they are blurry already, but lose detail last.</summary>
    private const float FinestWant = -1f;

    private Entry[] _entries = new Entry[16];
    private int[] _order = new int[16];
    private readonly Stack<int> _free = new();
    private int _count;
    private double _now, _grace;
    private bool _whole;
    private readonly Comparison<int> _mostSurplus, _mostMissing; // cached: Span.Sort with a comparer allocates

    public StreamingPlanner()
    {
        _mostSurplus = (a, b) => Gap(a) != Gap(b) ? Gap(b).CompareTo(Gap(a)) : a.CompareTo(b);
        _mostMissing = (a, b) => Gap(a) != Gap(b) ? Gap(a).CompareTo(Gap(b)) : a.CompareTo(b);
    }

    /// <summary>One planned change: texture <paramref name="Index"/> should hold mips from <paramref name="Top"/> on.</summary>
    /// <param name="Index">The texture's index (from <see cref="Add"/>).</param>
    /// <param name="Top">Its new top mip.</param>
    /// <param name="Bytes">The bytes its new mips hold (what re-creating it uploads).</param>
    public readonly record struct Change(int Index, int Top, long Bytes);

    /// <summary>What <see cref="Plan"/> works within.</summary>
    /// <param name="BudgetBytes">The memory the textures may hold.</param>
    /// <param name="UploadBytesPerFrame">The bytes one plan's changes may upload.</param>
    /// <param name="Hysteresis">The surplus mips an ordinary demotion leaves alone.</param>
    /// <param name="CooldownSeconds">The least time between two changes of a texture.</param>
    /// <param name="HoldSeconds">How long a surplus lasts before an ordinary demotion.</param>
    /// <param name="GraceSeconds">How long a new texture waits to be claimed before it counts as unclaimed (and goes to full detail).</param>
    /// <param name="MaxPromotions">The most promotions in flight.</param>
    /// <param name="Whole">Every texture wants all its mips (streaming was turned off).</param>
    /// <param name="FreeDemotions">Demotions upload nothing (the device copies the mips that stay).</param>
    /// <param name="LingerSeconds">How long a want lasts without being reported again: a view drawn once (a reflection probe) still gets its mips.</param>
    public readonly record struct Limits(long BudgetBytes, long UploadBytesPerFrame, int Hysteresis = 1, double CooldownSeconds = 0,
        double HoldSeconds = 0, double GraceSeconds = 0, int MaxPromotions = int.MaxValue, bool Whole = false, bool FreeDemotions = false,
        double LingerSeconds = 0);

    private struct Entry
    {
        public bool Live;
        public long[] BytesFrom; // BytesFrom[t] = bytes of mips t..last as uploaded (BytesFrom[levels] = 0)
        public int Floor;
        public int Top;
        public int Pending; // the top of a change in flight, or -1
        public int Goal; // the top the current plan is working towards
        public float Want; // the most detailed mip reported since the last plan; +inf when none
        public bool Claimed; // a renderer has reported or announced it
        public bool Seen; // reported in the frame the last plan used
        public float LastWant; // the last want reported, and when
        public double LastSeen;
        public double Added, LastChange;
        public double SurplusSince; // NaN without a surplus
    }

    /// <summary>Live textures.</summary>
    public int Count { get; private set; }

    /// <summary>Live textures no renderer has claimed yet.</summary>
    public int UnclaimedCount { get; private set; }

    /// <summary>Bytes the live textures hold now (a change in flight counts its larger size).</summary>
    public long ResidentBytes { get; private set; }

    /// <summary>Bytes the live textures would hold with every mip.</summary>
    public long FullBytes { get; private set; }

    /// <summary>Bytes the mips wanted at the last plan take, before the budget's <see cref="Bias"/>.</summary>
    public long WantedBytes { get; private set; }

    /// <summary>The mips the last plan took off every want to fit the budget (0 when all fit).</summary>
    public float Bias { get; private set; }

    /// <summary>Changes in flight.</summary>
    public int PendingCount { get; private set; }

    private int _promotions; // changes in flight that add mips

    /// <summary>
    /// Adds a texture whose mips hold <paramref name="levelBytes"/> (largest first, as uploaded), resident from mip
    /// <paramref name="top"/> on; its floor is <paramref name="floor"/>, or <paramref name="top"/> when negative. Returns its index.
    /// </summary>
    public int Add(ReadOnlySpan<long> levelBytes, int top, double now, int floor = -1)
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
            Live = true, BytesFrom = from, Floor = floor < 0 ? top : Math.Clamp(floor, top, levelBytes.Length - 1), Top = top, Pending = -1,
            Want = float.PositiveInfinity, Added = now, LastSeen = double.NegativeInfinity, LastChange = double.NegativeInfinity, SurplusSince = double.NaN,
        };
        Count++;
        UnclaimedCount++;
        ResidentBytes += from[top];
        FullBytes += from[0];
        return index;
    }

    /// <summary>Removes a texture (unloaded); a change in flight for it is forgotten.</summary>
    public void Remove(int index)
    {
        ref var e = ref _entries[index];
        if (!e.Live) return;
        ResidentBytes -= Held(e);
        FullBytes -= e.BytesFrom[0];
        if (e.Pending >= 0) Finished(e);
        if (!e.Claimed) UnclaimedCount--;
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

    /// <summary>Whether a renderer drew the texture in the frame the last plan used.</summary>
    public bool Seen(int index) => _entries[index].Seen;

    /// <summary>Reports that a renderer drew the texture wanting mip <paramref name="mip"/> (fractional; 0 = full detail).</summary>
    public void Report(int index, float mip)
    {
        Claim(index);
        ref var e = ref _entries[index];
        if (e.Live && mip < e.Want) e.Want = mip;
    }

    /// <summary>Says that a renderer reports this texture when it draws it, though it isn't in view now: it isn't loaded whole.</summary>
    public void Claim(int index)
    {
        ref var e = ref _entries[index];
        if (!e.Live || e.Claimed) return;
        e.Claimed = true;
        UnclaimedCount--;
    }

    /// <summary>Unclaimed textures wait their grace again from <paramref name="now"/> (renderers only start claiming now).</summary>
    public void RestartGrace(double now)
    {
        for (var i = 0; i < _count; i++)
            if (!_entries[i].Claimed) _entries[i].Added = now;
    }

    /// <summary>The change of texture <paramref name="index"/> to <paramref name="top"/> has happened (it is resident from <paramref name="top"/> now).</summary>
    public void Complete(int index, int top, double now)
    {
        ref var e = ref _entries[index];
        if (!e.Live || e.Pending < 0) return;
        ResidentBytes -= Held(e);
        Finished(e);
        e.Top = top;
        e.Pending = -1;
        e.LastChange = now;
        e.SurplusSince = double.NaN;
        ResidentBytes += e.BytesFrom[top];
    }

    /// <summary>
    /// The change in flight failed (a read error): the texture keeps its mips. With <paramref name="retryAt"/>, it isn't
    /// tried again before that time.
    /// </summary>
    public void Cancel(int index, double retryAt = double.NegativeInfinity)
    {
        ref var e = ref _entries[index];
        if (!e.Live || e.Pending < 0) return;
        ResidentBytes -= Held(e);
        Finished(e);
        e.Pending = -1;
        if (retryAt > e.LastChange) e.LastChange = retryAt;
        ResidentBytes += e.BytesFrom[e.Top];
    }

    private void Finished(in Entry e)
    {
        PendingCount--;
        if (e.Pending < e.Top) _promotions--;
    }

    private static long Held(in Entry e) => e.Pending >= 0 ? Math.Max(e.BytesFrom[e.Top], e.BytesFrom[e.Pending]) : e.BytesFrom[e.Top];

    /// <summary>The top texture <paramref name="index"/> wants now, before the budget (see the remarks).</summary>
    public int Wanted(int index) => Target(_entries[index], 0f);

    private int Target(in Entry e, float bias)
    {
        if (_whole) return 0;
        if (!e.Claimed) return _now - e.Added >= _grace ? 0 : e.Top;
        if (float.IsPositiveInfinity(e.Want)) return e.Floor;
        return Math.Clamp((int)MathF.Floor(Math.Clamp(e.Want, FinestWant, 64f) + bias), 0, e.Floor);
    }

    /// <summary>
    /// Decides this frame's changes into <paramref name="changes"/> (cleared first) and marks them in flight; then
    /// forgets the reports, so the next plan uses the next frame's. See the remarks for the rules.
    /// </summary>
    public void Plan(double now, in Limits limits, List<Change> changes)
    {
        changes.Clear();
        (_now, _grace, _whole) = (now, limits.GraceSeconds, limits.Whole);
        long uploaded = 0;
        long projected = 0; // what is held once every change, in flight or planned here, completes: decisions use it
        var hysteresis = Math.Max(0, limits.Hysteresis);
        for (var i = 0; i < _count; i++)
        {
            ref var e = ref _entries[i];
            e.Seen = !float.IsPositiveInfinity(e.Want);
            if (e.Seen) (e.LastWant, e.LastSeen) = (e.Want, now);
            else if (now - e.LastSeen < limits.LingerSeconds) e.Want = e.LastWant;
            if (e.Live) projected += e.BytesFrom[e.Pending >= 0 ? e.Pending : e.Top];
        }
        SetGoals(limits.BudgetBytes);

        // (1) Demotions: textures that have held more than they need (plus the hysteresis) for long enough, most surplus first.
        for (var i = 0; i < _count; i++)
        {
            ref var e = ref _entries[i];
            if (!e.Live) continue;
            if (e.Goal <= e.Top) e.SurplusSince = double.NaN;
            else if (double.IsNaN(e.SurplusSince)) e.SurplusSince = now;
        }
        var n = 0;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var e = ref _entries[i];
            if (Ready(e, now, limits) && e.Goal > e.Top + hysteresis && (limits.HoldSeconds <= 0 || now - e.SurplusSince >= limits.HoldSeconds)) _order[n++] = i;
        }
        _order.AsSpan(0, n).Sort(_mostSurplus);
        for (var k = 0; k < n; k++)
        {
            var i = _order[k];
            ref readonly var e = ref _entries[i];
            var target = e.Goal;
            var bytes = limits.FreeDemotions ? 0 : e.BytesFrom[target];
            if (uploaded > 0 && uploaded + bytes > limits.UploadBytesPerFrame) break;
            projected -= e.BytesFrom[e.Top] - e.BytesFrom[target];
            Start(i, target, changes);
            uploaded += bytes;
        }

        // (2) Over budget: shed from the texture with the most surplus detail, then the largest; at least one mip each.
        while (projected > limits.BudgetBytes)
        {
            var best = -1;
            for (var i = 0; i < _count; i++)
            {
                ref readonly var e = ref _entries[i];
                if (!e.Live || e.Pending >= 0 || e.Top >= e.Floor) continue;
                if (best < 0 || Shed(i) > Shed(best)) best = i;
            }
            if (best < 0) break; // everything is at its floor or changing
            ref readonly var s = ref _entries[best];
            var top = Math.Max(s.Top + 1, s.Goal);
            projected -= s.BytesFrom[s.Top] - s.BytesFrom[top];
            if (!limits.FreeDemotions) uploaded += s.BytesFrom[top];
            Start(best, top, changes);
        }

        // (3) Room for the promotions: when they need more than is left, others give up mips above their targets.
        n = 0;
        long needed = 0;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var e = ref _entries[i];
            if (!Ready(e, now, limits) || e.Goal >= e.Top) continue;
            _order[n++] = i;
            needed += e.BytesFrom[e.Goal] - e.BytesFrom[e.Top];
        }
        while (projected + needed > limits.BudgetBytes && _promotions < limits.MaxPromotions)
        {
            var best = -1;
            for (var i = 0; i < _count; i++)
            {
                ref readonly var e = ref _entries[i];
                if (!Ready(e, now, limits) || e.Goal <= e.Top) continue;
                if (best < 0 || Shed(i) > Shed(best)) best = i;
            }
            if (best < 0) break;
            ref readonly var s = ref _entries[best];
            var top = s.Goal;
            projected -= s.BytesFrom[s.Top] - s.BytesFrom[top];
            if (!limits.FreeDemotions) uploaded += s.BytesFrom[top];
            Start(best, top, changes);
        }

        // (4) Promotions: most wanted first, each as far as the budgets allow.
        _order.AsSpan(0, n).Sort(_mostMissing);
        for (var k = 0; k < n && _promotions < limits.MaxPromotions; k++)
        {
            var i = _order[k];
            ref readonly var e = ref _entries[i];
            var top = e.Goal;
            var extra = e.BytesFrom[top] - e.BytesFrom[e.Top];
            if (projected + extra <= limits.BudgetBytes && ResidentBytes + extra > limits.BudgetBytes) continue; // its room is still being freed
            while (top < e.Top)
            {
                var bytes = e.BytesFrom[top];
                if (Math.Max(projected, ResidentBytes) + bytes - e.BytesFrom[e.Top] <= limits.BudgetBytes && (uploaded == 0 || uploaded + bytes <= limits.UploadBytesPerFrame)) break;
                top++;
            }
            if (top >= e.Top) continue;
            uploaded += e.BytesFrom[top];
            projected += e.BytesFrom[top] - e.BytesFrom[e.Top];
            Start(i, top, changes);
        }

        for (var i = 0; i < _count; i++) _entries[i].Want = float.PositiveInfinity;
    }

    private static bool Ready(in Entry e, double now, in Limits limits) => e.Live && e.Pending < 0 && now - e.LastChange >= limits.CooldownSeconds;

    /// <summary>
    /// Finds the smallest <see cref="Bias"/> whose targets fit <paramref name="budget"/> (the largest when none does), with
    /// unclaimed textures at their floors, and sets
    /// every texture's goal. The next smaller step didn't fit for all, but does for some: what is left of the budget goes to
    /// those, the ones that hold the mips already first, so the goals stay put while the camera moves. Unclaimed textures get what is left after that.
    /// </summary>
    private void SetGoals(long budget)
    {
        WantedBytes = TargetBytes(0f, unclaimedAtFloor: false);
        Bias = 0f;
        if (WantedBytes > budget && TargetBytes(0f, unclaimedAtFloor: true) > budget)
        {
            int low = 0, high = MaxBiasSteps; // low doesn't fit; high is taken to
            while (high - low > 1)
            {
                var mid = (low + high) / 2;
                if (TargetBytes((float)mid / BiasSteps, unclaimedAtFloor: true) <= budget) high = mid;
                else low = mid;
            }
            Bias = (float)high / BiasSteps;
        }
        var left = budget;
        for (var i = 0; i < _count; i++)
        {
            ref var e = ref _entries[i];
            if (!e.Live) continue;
            e.Goal = e.Claimed ? Target(e, Bias) : e.Floor;
            left -= e.BytesFrom[e.Goal];
        }
        for (var pass = 0; pass < 2 && left > 0 && Bias > 0f; pass++)
            for (var i = 0; i < _count; i++)
            {
                ref var e = ref _entries[i];
                if (!e.Live || !e.Claimed) continue;
                var finer = Target(e, Bias - 1f / BiasSteps);
                var extra = e.BytesFrom[finer] - e.BytesFrom[e.Goal];
                if (finer >= e.Goal || extra > left || (pass == 0 && Math.Min(e.Top, e.Pending < 0 ? e.Top : e.Pending) > finer)) continue;
                e.Goal = finer;
                left -= extra;
            }
        for (var i = 0; i < _count && left > 0; i++)
        {
            ref var e = ref _entries[i];
            if (!e.Live || e.Claimed) continue;
            var goal = Target(e, 0f);
            while (goal < e.Floor && e.BytesFrom[goal] - e.BytesFrom[e.Floor] > left) goal++;
            e.Goal = goal;
            left -= e.BytesFrom[goal] - e.BytesFrom[e.Floor];
        }
    }

    private long TargetBytes(float bias, bool unclaimedAtFloor)
    {
        long total = 0;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var e = ref _entries[i];
            if (e.Live) total += e.BytesFrom[unclaimedAtFloor && !e.Claimed ? e.Floor : Target(e, bias)];
        }
        return total;
    }

    /// <summary>What to shed first: surplus mips, then size.</summary>
    private int Shed(int i)
    {
        ref readonly var e = ref _entries[i];
        return (e.Goal - e.Top) * 64 + (int)Math.Min(63, e.BytesFrom[e.Top] >> 20);
    }

    /// <summary>The mips a texture holds beyond its goal; negative when it lacks some.</summary>
    private int Gap(int i) => _entries[i].Goal - _entries[i].Top;

    private void Start(int index, int top, List<Change> changes)
    {
        ref var e = ref _entries[index];
        ResidentBytes -= e.BytesFrom[e.Top];
        e.Pending = top;
        ResidentBytes += Held(e);
        PendingCount++;
        if (top < e.Top) _promotions++;
        changes.Add(new Change(index, top, e.BytesFrom[top]));
    }
}
