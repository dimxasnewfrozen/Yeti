using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Timing;

/// <summary>A timer started by <see cref="Timers.After"/> or <see cref="Timers.Every"/>. <c>default</c> is invalid.</summary>
public readonly record struct TimerHandle
{
    internal TimerHandle(int index, int generation)
    {
        Index = index;
        Generation = generation;
    }

    internal int Index { get; }
    internal int Generation { get; }

    /// <summary>True for a handle returned by <see cref="Timers"/> (the timer may have finished since).</summary>
    public bool IsValid => Generation > 0;
}

/// <summary>
/// Calls actions after a delay or repeatedly. A resource added by <see cref="TimingPlugin"/>; headless.
/// </summary>
/// <remarks>
/// <para>
/// <b>When.</b> Timers tick once per frame in <see cref="Phase.Update"/> at <see cref="TimingPlugin.Order"/>
/// (before default game systems). Callbacks run there, on the main thread, so they may change the world.
/// </para>
/// <para>
/// <b>Time.</b> By default timers use scaled time (<see cref="Time.Delta"/>): <see cref="Time.Scale"/> slows them and
/// they make no progress at all on paused frames. Pass <c>unscaled: true</c> for menus and UI; those use
/// <see cref="Time.RealDelta"/> and also run while paused.
/// </para>
/// <para>
/// <b>Catch-up.</b> A repeating timer whose interval is shorter than a frame fires several times in that frame, so
/// the number of calls matches the elapsed time, up to <see cref="MaxCatchUp"/> calls per frame. Beyond that (a long
/// hitch, a tiny interval) the missed calls are dropped and the timer keeps its phase, so a stall never turns into a
/// burst of hundreds of callbacks.
/// </para>
/// <para>
/// <b>Allocations.</b> Starting a timer may allocate (the callback, the pool growing); ticking does not.
/// A timer started from a callback first ticks on the next frame. A callback that throws is logged; a one-shot
/// timer is then done, a repeating one keeps running.
/// </para>
/// </remarks>
public sealed class Timers
{
    /// <summary>A scheduled callback.</summary>
    private struct Item
    {
        public Action Callback;
        public double Remaining;
        public double Interval;
        public bool Repeat;
        public bool Unscaled;
    }

    /// <summary>The most times one repeating timer fires in a single frame; further missed intervals are dropped.</summary>
    public const int MaxCatchUp = 4;

    private readonly SlotPool<Item> _pool = new();
    private readonly ILogger _log;

    internal Timers(ILogger? log) => _log = log ?? NullLogger.Instance;

    /// <summary>The number of running timers.</summary>
    public int Count => _pool.LiveCount;

    /// <summary>Calls <paramref name="callback"/> once, <paramref name="seconds"/> from now (0 = next tick).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seconds"/> is negative or not finite.</exception>
    public TimerHandle After(float seconds, Action callback, bool unscaled = false)
    {
        if (!float.IsFinite(seconds) || seconds < 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "The delay must be finite and non-negative.");
        return Add(callback, seconds, 0, repeat: false, unscaled);
    }

    /// <summary>Calls <paramref name="callback"/> every <paramref name="seconds"/>, first one interval from now, until cancelled.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seconds"/> is not positive and finite.</exception>
    public TimerHandle Every(float seconds, Action callback, bool unscaled = false)
    {
        if (!float.IsFinite(seconds) || seconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "The interval must be finite and positive.");
        return Add(callback, seconds, seconds, repeat: true, unscaled);
    }

    /// <summary>Stops a timer. Returns false if it already finished or was cancelled.</summary>
    public bool Cancel(TimerHandle timer)
    {
        if (!_pool.IsLive(timer.Index, timer.Generation)) return false;
        _pool.Kill(timer.Index);
        return true;
    }

    /// <summary>Whether the timer is still waiting to fire (one-shot) or running (repeating).</summary>
    public bool IsActive(TimerHandle timer) => _pool.IsLive(timer.Index, timer.Generation);

    /// <summary>Seconds until the timer next fires, or 0 if it isn't active.</summary>
    public float GetRemaining(TimerHandle timer) =>
        _pool.IsLive(timer.Index, timer.Generation) ? (float)Math.Max(0, _pool.Items[timer.Index].Remaining) : 0f;

    /// <summary>Cancels every timer.</summary>
    public void CancelAll()
    {
        for (var i = 0; i < _pool.ActiveCount; i++) _pool.Kill(_pool.ActiveAt(i));
    }

    private TimerHandle Add(Action callback, double seconds, double interval, bool repeat, bool unscaled)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var index = _pool.Add(out var generation);
        _pool.Items[index] = new Item { Callback = callback, Remaining = seconds, Interval = interval, Repeat = repeat, Unscaled = unscaled };
        return new TimerHandle(index, generation);
    }

    internal void Tick(double scaled, double real, bool paused)
    {
        var count = _pool.ActiveCount; // timers added by callbacks wait for the next frame
        for (var i = 0; i < count; i++)
        {
            var index = _pool.ActiveAt(i);
            if (!_pool.IsAlive(index)) continue;
            var unscaled = _pool.Items[index].Unscaled;
            if (paused && !unscaled) continue;
            _pool.Items[index].Remaining -= unscaled ? real : scaled;

            // Re-read through the array each time: a callback may add timers and grow it.
            var fired = 0;
            while (_pool.IsAlive(index) && _pool.Items[index].Remaining <= 0)
            {
                ref var item = ref _pool.Items[index];
                var callback = item.Callback;
                if (item.Repeat)
                {
                    item.Remaining += item.Interval;
                    // The last allowed call this frame: drop whole missed intervals, keeping the phase.
                    if (++fired == MaxCatchUp && item.Remaining <= 0)
                        item.Remaining += (Math.Floor(-item.Remaining / item.Interval) + 1) * item.Interval; // now in (0, Interval]
                }
                else _pool.Kill(index);
                try
                {
                    callback();
                }
                catch (Exception e)
                {
                    _log.LogError(e, "A timer callback threw");
                }
            }
        }
        _pool.Compact();
    }
}
