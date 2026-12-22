using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Transforms;

namespace Yeti.Timing;

/// <summary>How a tween with more than one play repeats.</summary>
public enum LoopMode
{
    /// <summary>Every play runs from the start value to the end value.</summary>
    Restart,

    /// <summary>Plays alternate direction: there, back, there, ... (yoyo).</summary>
    PingPong,
}

/// <summary>
/// A running tween, returned by <see cref="Tweens"/>. Configure it fluently right after creating it, e.g.
/// <c>tweens.MoveTo(e, target, 0.5f, Ease.BackOut).Delay(0.2f).Loop(-1, LoopMode.PingPong)</c>.
/// Methods on a finished or cancelled tween do nothing. <c>default</c> is invalid.
/// </summary>
public readonly record struct TweenHandle
{
    private readonly Tweens? _owner;

    internal TweenHandle(Tweens owner, int index, int generation)
    {
        _owner = owner;
        Index = index;
        Generation = generation;
    }

    internal int Index { get; }
    internal int Generation { get; }

    /// <summary>True for a handle returned by <see cref="Tweens"/> (the tween may have finished since).</summary>
    public bool IsValid => _owner != null;

    /// <summary>Whether the tween is still running (or waiting out its delay).</summary>
    public bool IsActive => _owner != null && _owner.IsActive(this);

    /// <summary>Waits <paramref name="seconds"/> before starting. Entity tweens read their start value when the delay ends.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seconds"/> is negative or not finite.</exception>
    public TweenHandle Delay(float seconds)
    {
        if (!float.IsFinite(seconds) || seconds < 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "The delay must be finite and non-negative.");
        if (_owner != null && _owner.TryGet(this, out var index)) _owner.Pool.Items[index].Delay = seconds;
        return this;
    }

    /// <summary>
    /// Plays the tween <paramref name="plays"/> times in total (-1 = forever) instead of once. With
    /// <see cref="LoopMode.PingPong"/>, <c>Loop(2, LoopMode.PingPong)</c> goes there and back.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="plays"/> is 0 or below -1.</exception>
    public TweenHandle Loop(int plays = -1, LoopMode mode = LoopMode.Restart)
    {
        if (plays == 0 || plays < -1)
            throw new ArgumentOutOfRangeException(nameof(plays), plays, "Plays must be positive, or -1 for forever.");
        if (_owner != null && _owner.TryGet(this, out var index))
        {
            _owner.Pool.Items[index].Plays = plays;
            _owner.Pool.Items[index].Mode = mode;
        }
        return this;
    }

    /// <summary>Calls <paramref name="callback"/> when the last play ends (not when the tween is cancelled).</summary>
    public TweenHandle OnComplete(Action callback)
    {
        if (_owner != null && _owner.TryGet(this, out var index)) _owner.Pool.Items[index].Complete = callback;
        return this;
    }

    /// <summary>Runs on unscaled time (<see cref="Time.RealDelta"/>), also while paused. For UI and menus.</summary>
    public TweenHandle Unscaled(bool unscaled = true)
    {
        if (_owner != null && _owner.TryGet(this, out var index)) _owner.Pool.Items[index].Unscaled = unscaled;
        return this;
    }

    /// <summary>Stops the tween where it is, without calling its completion callback. Returns false if it wasn't running.</summary>
    public bool Cancel() => _owner != null && _owner.Cancel(this);
}

/// <summary>
/// Animates values over time with <see cref="Ease"/> curves: plain floats through a callback, and the position,
/// rotation and scale of entities with a <see cref="Transform2D"/> or <see cref="Transform3D"/>. A resource added by
/// <see cref="TimingPlugin"/>; headless.
/// </summary>
/// <remarks>
/// <para>
/// <b>When and time.</b> Tweens tick once per frame in <see cref="Phase.Update"/> at <see cref="TimingPlugin.Order"/>,
/// before default game systems, on scaled time; on paused frames they don't move unless made
/// <see cref="TweenHandle.Unscaled"/>. The final value is applied exactly when a tween ends.
/// </para>
/// <para>
/// <b>Entities.</b> <see cref="MoveTo(Entity, Vector2, float, Ease)"/> and friends read the start value when the tween
/// starts (after its delay) and write the component every frame. A tween whose entity is deleted, or lacks the
/// component, stops silently without completing. Several tweens on the same property fight; cancel the old ones with
/// <see cref="CancelAll(Entity)"/> first. Moving transforms in <see cref="Phase.Update"/> means interpolated entities
/// render up to one fixed step late; tween non-interpolated entities (UI, effects, cameras) or accept the lag.
/// </para>
/// <para>
/// <b>Allocations.</b> Creating a tween may allocate (callbacks, pool growth); ticking does not. A callback that
/// throws is logged and its tween stops.
/// </para>
/// </remarks>
public sealed class Tweens
{
    /// <summary>What a tween changes.</summary>
    internal enum Kind : byte { Float, Move2, Move3, Rotate2, Rotate3, Scale2, Scale3 }

    /// <summary>A running tween.</summary>
    internal struct Item
    {
        public Kind Kind;
        public Entity Entity;
        public Action<float>? Apply;
        public Action? Complete;
        public Ease Ease;
        public float Duration, Elapsed, Delay;
        public int Plays;
        public LoopMode Mode;
        public bool Unscaled, Started, Reversed;
        public Vector3 From, To;          // floats use X; 2D vectors use XY
        public Quaternion FromQ, ToQ;
    }

    internal readonly SlotPool<Item> Pool = new();
    private readonly ILogger _log;

    internal Tweens(ILogger? log) => _log = log ?? NullLogger.Instance;

    /// <summary>The number of running tweens.</summary>
    public int Count => Pool.LiveCount;

    /// <summary>
    /// Calls <paramref name="apply"/> every frame with a value going from <paramref name="from"/> to
    /// <paramref name="to"/> over <paramref name="duration"/> seconds along <paramref name="ease"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is negative or not finite.</exception>
    public TweenHandle Tween(float from, float to, float duration, Ease ease, Action<float> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        var handle = Add(Kind.Float, default, duration, ease, out var index);
        ref var item = ref Pool.Items[index];
        item.Apply = apply;
        item.From = new Vector3(from, 0, 0);
        item.To = new Vector3(to, 0, 0);
        item.Started = true;
        return handle;
    }

    /// <summary>Moves a <see cref="Transform2D"/> entity's local position to <paramref name="to"/>.</summary>
    public TweenHandle MoveTo(Entity entity, Vector2 to, float duration, Ease ease = Ease.Linear) =>
        Add(Kind.Move2, entity, duration, ease, new Vector3(to, 0));

    /// <summary>Moves a <see cref="Transform3D"/> entity's local position to <paramref name="to"/>.</summary>
    public TweenHandle MoveTo(Entity entity, Vector3 to, float duration, Ease ease = Ease.Linear) =>
        Add(Kind.Move3, entity, duration, ease, to);

    /// <summary>Turns a <see cref="Transform2D"/> entity's local rotation to <paramref name="radians"/> (no wrapping: 0 → 2π is a full turn).</summary>
    public TweenHandle RotateTo(Entity entity, float radians, float duration, Ease ease = Ease.Linear) =>
        Add(Kind.Rotate2, entity, duration, ease, new Vector3(radians, 0, 0));

    /// <summary>Turns a <see cref="Transform3D"/> entity's local rotation to <paramref name="to"/> along the shortest arc (slerp).</summary>
    public TweenHandle RotateTo(Entity entity, Quaternion to, float duration, Ease ease = Ease.Linear)
    {
        var handle = Add(Kind.Rotate3, entity, duration, ease, default);
        Pool.Items[handle.Index].ToQ = Quaternion.Normalize(to);
        return handle;
    }

    /// <summary>Scales a <see cref="Transform2D"/> entity's local scale to <paramref name="to"/>.</summary>
    public TweenHandle ScaleTo(Entity entity, Vector2 to, float duration, Ease ease = Ease.Linear) =>
        Add(Kind.Scale2, entity, duration, ease, new Vector3(to, 0));

    /// <summary>Scales a <see cref="Transform3D"/> entity's local scale to <paramref name="to"/>.</summary>
    public TweenHandle ScaleTo(Entity entity, Vector3 to, float duration, Ease ease = Ease.Linear) =>
        Add(Kind.Scale3, entity, duration, ease, to);

    /// <summary>Stops a tween where it is, without completing it. Returns false if it wasn't running.</summary>
    public bool Cancel(TweenHandle tween)
    {
        if (!TryGet(tween, out var index)) return false;
        Pool.Kill(index);
        return true;
    }

    /// <summary>Stops every tween on <paramref name="entity"/> without completing them; returns how many.</summary>
    public int CancelAll(Entity entity)
    {
        var n = 0;
        for (var i = 0; i < Pool.ActiveCount; i++)
        {
            var index = Pool.ActiveAt(i);
            if (!Pool.IsAlive(index) || Pool.Items[index].Kind == Kind.Float || Pool.Items[index].Entity != entity) continue;
            Pool.Kill(index);
            n++;
        }
        return n;
    }

    /// <summary>Stops every tween.</summary>
    public void CancelAll()
    {
        for (var i = 0; i < Pool.ActiveCount; i++) Pool.Kill(Pool.ActiveAt(i));
    }

    /// <summary>Whether the tween is still running.</summary>
    public bool IsActive(TweenHandle tween) => TryGet(tween, out _);

    internal bool TryGet(TweenHandle tween, out int index)
    {
        index = tween.Index;
        return Pool.IsLive(tween.Index, tween.Generation);
    }

    private TweenHandle Add(Kind kind, Entity entity, float duration, Ease ease, Vector3 to)
    {
        if (!entity.IsAlive) throw new ArgumentException("The entity is not alive.", nameof(entity));
        var handle = Add(kind, entity, duration, ease, out var index);
        Pool.Items[index].To = to;
        return handle;
    }

    private TweenHandle Add(Kind kind, Entity entity, float duration, Ease ease, out int index)
    {
        if (!float.IsFinite(duration) || duration < 0)
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "The duration must be finite and non-negative.");
        index = Pool.Add(out var generation);
        Pool.Items[index] = new Item { Kind = kind, Entity = entity, Duration = duration, Ease = ease, Plays = 1 };
        return new TweenHandle(this, index, generation);
    }

    internal void Tick(double scaled, double real, bool paused)
    {
        var count = Pool.ActiveCount; // tweens created by callbacks start next frame
        for (var i = 0; i < count; i++)
        {
            var index = Pool.ActiveAt(i);
            if (!Pool.IsAlive(index)) continue;
            try
            {
                Step(index, scaled, real, paused);
            }
            catch (Exception e)
            {
                Pool.Kill(index);
                _log.LogError(e, "A tween callback threw; the tween was stopped");
            }
        }
        Pool.Compact();
    }

    private void Step(int index, double scaled, double real, bool paused)
    {
        ref var item = ref Pool.Items[index];
        if (paused && !item.Unscaled) return;
        var dt = (float)(item.Unscaled ? real : scaled);

        if (item.Delay > 0)
        {
            item.Delay -= dt;
            if (item.Delay > 0) return;
            dt = -item.Delay;
            item.Delay = 0;
        }
        if (item.Kind != Kind.Float && !HasTarget(in item))
        {
            Pool.Kill(index); // the entity was deleted or lost its transform
            return;
        }
        if (!item.Started)
        {
            Capture(ref item);
            item.Started = true;
        }

        item.Elapsed += dt;
        while (item.Elapsed >= item.Duration)
        {
            Apply(ref item, item.Reversed ? 0f : 1f);
            // A float callback may have cancelled this tween or created tweens (growing the array): re-read.
            if (!Pool.IsAlive(index)) return;
            item = ref Pool.Items[index];
            if (item.Plays > 0) item.Plays--;
            if (item.Plays == 0 || item.Duration <= 0)
            {
                var complete = item.Complete;
                Pool.Kill(index);
                complete?.Invoke();
                return;
            }
            item.Elapsed -= item.Duration;
            if (item.Mode == LoopMode.PingPong) item.Reversed = !item.Reversed;
        }
        var t = item.Elapsed / item.Duration;
        Apply(ref item, item.Ease.Evaluate(item.Reversed ? 1f - t : t));
    }

    private static bool HasTarget(in Item item)
    {
        if (!item.Entity.IsAlive) return false;
        return item.Kind is Kind.Move2 or Kind.Rotate2 or Kind.Scale2
            ? item.Entity.Has<Transform2D>()
            : item.Entity.Has<Transform3D>();
    }

    private static void Capture(ref Item item)
    {
        switch (item.Kind)
        {
            case Kind.Move2: item.From = new Vector3(item.Entity.Get<Transform2D>().Position, 0); break;
            case Kind.Rotate2: item.From = new Vector3(item.Entity.Get<Transform2D>().Rotation, 0, 0); break;
            case Kind.Scale2: item.From = new Vector3(item.Entity.Get<Transform2D>().Scale, 0); break;
            case Kind.Move3: item.From = item.Entity.Get<Transform3D>().Position; break;
            case Kind.Rotate3: item.FromQ = item.Entity.Get<Transform3D>().Rotation; break;
            case Kind.Scale3: item.From = item.Entity.Get<Transform3D>().Scale; break;
        }
    }

    private static void Apply(ref Item item, float e)
    {
        var v = item.From + (item.To - item.From) * e;
        switch (item.Kind)
        {
            case Kind.Float: item.Apply!(v.X); break;
            case Kind.Move2: item.Entity.Get<Transform2D>().Position = new Vector2(v.X, v.Y); break;
            case Kind.Rotate2: item.Entity.Get<Transform2D>().Rotation = v.X; break;
            case Kind.Scale2: item.Entity.Get<Transform2D>().Scale = new Vector2(v.X, v.Y); break;
            case Kind.Move3: item.Entity.Get<Transform3D>().Position = v; break;
            case Kind.Rotate3: item.Entity.Get<Transform3D>().Rotation = Quaternion.Slerp(item.FromQ, item.ToQ, e); break;
            case Kind.Scale3: item.Entity.Get<Transform3D>().Scale = v; break;
        }
    }
}
