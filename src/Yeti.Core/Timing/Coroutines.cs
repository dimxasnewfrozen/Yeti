using System.Collections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Timing;

/// <summary>
/// What a coroutine waits for, yielded from its iterator: <c>yield return Wait.Seconds(0.5f);</c>. Immutable, so a
/// routine that yields the same wait often can cache it in a static field. Yielding <c>null</c> waits one frame and
/// allocates nothing; yielding another <see cref="IEnumerator"/> runs it to the end first (nesting).
/// </summary>
public sealed class Wait
{
    /// <summary>What a wait waits for.</summary>
    internal enum Kind : byte { Seconds, Frames, Until, Tween }

    private Wait(Kind kind, float seconds, int frames, Func<bool>? until, TweenHandle tween = default)
    {
        WaitKind = kind;
        Duration = seconds;
        FrameCount = frames;
        Condition = until;
        Tween = tween;
    }

    internal Kind WaitKind { get; }
    internal float Duration { get; }
    internal int FrameCount { get; }
    internal Func<bool>? Condition { get; }
    internal TweenHandle Tween { get; }

    /// <summary>Resumes once <paramref name="seconds"/> have passed (scaled or unscaled, as the coroutine runs); at least one frame.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seconds"/> is negative or not finite.</exception>
    public static Wait Seconds(float seconds) =>
        float.IsFinite(seconds) && seconds >= 0
            ? new Wait(Kind.Seconds, seconds, 0, null)
            : throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "Seconds must be finite and non-negative.");

    /// <summary>Resumes after <paramref name="frames"/> ticks (1 = next frame, like <c>yield return null</c>).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frames"/> is less than 1.</exception>
    public static Wait Frames(int frames) =>
        frames >= 1
            ? new Wait(Kind.Frames, 0, frames, null)
            : throw new ArgumentOutOfRangeException(nameof(frames), frames, "Wait at least one frame.");

    /// <summary>Resumes on the first tick (from the next frame on) where <paramref name="condition"/> returns true.</summary>
    public static Wait Until(Func<bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return new Wait(Kind.Until, 0, 0, condition);
    }

    /// <summary>
    /// Resumes on the first tick (from the next frame on) where <paramref name="tween"/> is no longer active: it
    /// completed (after its <see cref="TweenHandle.OnComplete"/> callback ran) or was cancelled. An invalid or
    /// finished handle resumes at the next tick. A tween that loops forever never finishes, so cancel it or use
    /// <see cref="Until"/> with your own condition. Allocates the <see cref="Wait"/>, but no closure.
    /// </summary>
    public static Wait ForTween(TweenHandle tween) => new(Kind.Tween, 0, 0, null, tween);
}

/// <summary>A coroutine started by <see cref="Coroutines.Start(IEnumerator, bool)"/>. <c>default</c> is invalid.</summary>
public readonly record struct CoroutineHandle
{
    internal CoroutineHandle(int index, int generation)
    {
        Index = index;
        Generation = generation;
    }

    internal int Index { get; }
    internal int Generation { get; }

    /// <summary>True for a handle returned by <see cref="Coroutines"/> (the coroutine may have finished since).</summary>
    public bool IsValid => Generation > 0;
}

/// <summary>
/// Runs C# iterators across frames: sequences, cutscenes, spawn waves.
/// <code>
/// IEnumerator Intro()
/// {
///     yield return Wait.Seconds(1);              // scaled seconds
///     yield return null;                         // next frame
///     yield return Wait.Until(() => door.IsOpen);
///     yield return Wait.ForTween(tweens.MoveTo(door, open, 0.5f));
///     yield return WalkIn();                     // a nested IEnumerator runs to its end first
/// }
/// coroutines.Start(Intro());
/// </code>
/// A resource added by <see cref="TimingPlugin"/>; headless.
/// </summary>
/// <remarks>
/// <para>
/// <b>When.</b> Coroutines step once per frame in <see cref="Phase.Update"/> at <see cref="TimingPlugin.Order"/>, on
/// the main thread. A new coroutine runs its first step at the next tick (this frame's, if started before the timing
/// system runs). Nested iterators resume their parent in the same tick they finish.
/// </para>
/// <para>
/// <b>Time.</b> Scaled by default: on paused frames scaled coroutines don't step at all (frame waits don't count
/// down either), and <see cref="Wait.Seconds"/> follows <see cref="Time.Scale"/>. Start with <c>unscaled: true</c> for
/// menus and UI.
/// </para>
/// <para>
/// <b>Entities.</b> <see cref="Start(Entity, IEnumerator, bool)"/> ties a coroutine to an entity: it stops when the
/// entity is deleted and with <see cref="StopAll(Entity)"/>.
/// </para>
/// <para>
/// <b>Errors and allocations.</b> A coroutine that throws is logged and stopped. Starting one may allocate (the
/// iterator, the pool growing); stepping does not, apart from what the iterator itself allocates (each
/// <see cref="Wait"/> it creates; cache them or yield <c>null</c> in hot routines).
/// </para>
/// </remarks>
public sealed class Coroutines
{
    /// <summary>A running coroutine: its stack of nested enumerators and what it waits for.</summary>
    private sealed class Routine
    {
        public readonly List<IEnumerator> Stack = new(4);
        public Entity Owner;
        public bool HasOwner, Unscaled;
        public Wait.Kind WaitKind = Wait.Kind.Frames;
        public double Seconds;
        public int Frames;
        public Func<bool>? Until;
        public TweenHandle Tween;
    }

    private readonly SlotPool<Routine?> _pool = new() { ClearOnFree = false };
    private readonly ILogger _log;

    internal Coroutines(ILogger? log)
    {
        _log = log ?? NullLogger.Instance;
        _pool.OnFree = Free;
    }

    /// <summary>The number of running coroutines.</summary>
    public int Count => _pool.LiveCount;

    /// <summary>Starts running <paramref name="routine"/>.</summary>
    public CoroutineHandle Start(IEnumerator routine, bool unscaled = false) => Start(default, false, routine, unscaled);

    /// <summary>Starts running <paramref name="routine"/> for as long as <paramref name="owner"/> is alive.</summary>
    /// <exception cref="ArgumentException"><paramref name="owner"/> is not alive.</exception>
    public CoroutineHandle Start(Entity owner, IEnumerator routine, bool unscaled = false)
    {
        if (!owner.IsAlive) throw new ArgumentException("The owner entity is not alive.", nameof(owner));
        return Start(owner, true, routine, unscaled);
    }

    /// <summary>Stops a coroutine; its iterators are disposed (running their <c>finally</c> blocks). Returns false if it wasn't running.</summary>
    public bool Stop(CoroutineHandle coroutine)
    {
        if (!_pool.IsLive(coroutine.Index, coroutine.Generation)) return false;
        _pool.Kill(coroutine.Index);
        return true;
    }

    /// <summary>Stops every coroutine started for <paramref name="owner"/>; returns how many.</summary>
    public int StopAll(Entity owner)
    {
        var n = 0;
        for (var i = 0; i < _pool.ActiveCount; i++)
        {
            var index = _pool.ActiveAt(i);
            var routine = _pool.Items[index]!;
            if (!_pool.IsAlive(index) || !routine.HasOwner || routine.Owner != owner) continue;
            _pool.Kill(index);
            n++;
        }
        return n;
    }

    /// <summary>Stops every coroutine.</summary>
    public void StopAll()
    {
        for (var i = 0; i < _pool.ActiveCount; i++) _pool.Kill(_pool.ActiveAt(i));
    }

    /// <summary>Whether the coroutine is still running.</summary>
    public bool IsRunning(CoroutineHandle coroutine) => _pool.IsLive(coroutine.Index, coroutine.Generation);

    private CoroutineHandle Start(Entity owner, bool hasOwner, IEnumerator routine, bool unscaled)
    {
        ArgumentNullException.ThrowIfNull(routine);
        var index = _pool.Add(out var generation);
        var r = _pool.Items[index] ??= new Routine();
        r.Stack.Add(routine);
        r.Owner = owner;
        r.HasOwner = hasOwner;
        r.Unscaled = unscaled;
        r.WaitKind = Wait.Kind.Frames;
        r.Frames = 0; // the first step runs at the first tick
        return new CoroutineHandle(index, generation);
    }

    private void Free(int index)
    {
        var routine = _pool.Items[index];
        if (routine == null) return;
        for (var i = routine.Stack.Count - 1; i >= 0; i--)
        {
            try
            {
                (routine.Stack[i] as IDisposable)?.Dispose();
            }
            catch (Exception e)
            {
                _log.LogError(e, "A coroutine threw while being disposed");
            }
        }
        routine.Stack.Clear();
        routine.Until = null;
        routine.Tween = default;
        routine.Owner = default;
    }

    internal void Tick(double scaled, double real, bool paused)
    {
        var count = _pool.ActiveCount; // coroutines started during the tick run next frame
        for (var i = 0; i < count; i++)
        {
            var index = _pool.ActiveAt(i);
            if (!_pool.IsAlive(index)) continue;
            var routine = _pool.Items[index]!;
            if (paused && !routine.Unscaled) continue;
            if (routine.HasOwner && !routine.Owner.IsAlive)
            {
                _pool.Kill(index);
                continue;
            }
            try
            {
                if (IsWaiting(routine, routine.Unscaled ? real : scaled)) continue;
                Step(index, routine);
            }
            catch (Exception e)
            {
                _pool.Kill(index);
                _log.LogError(e, "A coroutine threw; it was stopped");
            }
        }
        _pool.Compact();
    }

    private static bool IsWaiting(Routine routine, double dt)
    {
        switch (routine.WaitKind)
        {
            case Wait.Kind.Seconds:
                routine.Seconds -= dt;
                return routine.Seconds > 0;
            case Wait.Kind.Frames:
                return --routine.Frames > 0;
            case Wait.Kind.Tween:
                return routine.Tween.IsActive;
            default:
                return !routine.Until!();
        }
    }

    private void Step(int index, Routine routine)
    {
        var stack = routine.Stack;
        while (true)
        {
            var top = stack[^1];
            var moved = top.MoveNext();
            if (!_pool.IsAlive(index)) return; // stopped itself
            if (!moved)
            {
                (top as IDisposable)?.Dispose();
                stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0)
                {
                    _pool.Kill(index);
                    return;
                }
                continue; // resume the parent now
            }

            switch (top.Current)
            {
                case null:
                    SetFrames(routine, 1);
                    return;
                case Wait wait:
                    routine.WaitKind = wait.WaitKind;
                    routine.Seconds = wait.Duration;
                    routine.Frames = wait.FrameCount;
                    routine.Until = wait.Condition;
                    routine.Tween = wait.Tween;
                    return;
                case IEnumerator nested:
                    stack.Add(nested);
                    continue;
                default:
                    SetFrames(routine, 1); // anything else: next frame
                    return;
            }
        }
    }

    private static void SetFrames(Routine routine, int frames)
    {
        routine.WaitKind = Wait.Kind.Frames;
        routine.Frames = frames;
        routine.Until = null;
        routine.Tween = default;
    }
}
