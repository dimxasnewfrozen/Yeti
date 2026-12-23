using Microsoft.Extensions.Logging;
using Yeti.Scripting;

namespace Yeti.Gameplay;

/// <summary>
/// Something a behaviour announces: <see cref="Died"/>, <see cref="PickedUp"/>, <see cref="DoorOpened"/> and the like. Your
/// own events can be one too: a struct with this interface, raised with <see cref="GameplayEvents.Raise"/>.
/// </summary>
public interface IGameplayEvent
{
    /// <summary>The object it happened to, or that did it: who died, who picked something up, the door that opened.</summary>
    Entity Subject { get; }

    /// <summary>The other object involved (the attacker, the pickup, who opened the door), or a null entity.</summary>
    Entity Other { get; }
}

/// <summary>
/// A button on the screen was pressed, by the mouse, a key or a gamepad: scripts on it get this. Raised on clients, for every
/// <c>UiButton</c>, so a script in the shared project can answer one without knowing the UI.
/// </summary>
/// <param name="Subject">The button.</param>
/// <param name="Other">The canvas it is on.</param>
public readonly record struct ButtonPressed(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>
/// What happened in the game: the behaviours raise their events here, and systems, screens and scripts read them. A
/// resource added by <see cref="GameplayPlugin"/>.
/// </summary>
/// <remarks>
/// <para><b>In a fixed system</b>, <see cref="Step{T}"/> has the events of this step so far. <b>In Update or later</b> (a HUD,
/// sounds), <see cref="Frame{T}"/> has those of every fixed step of this frame, so none is missed or seen twice.</para>
/// <para><b>In a script</b>, implement <see cref="IScriptHandler{T}"/> on either object: <see cref="IGameplayEvent.Subject"/>
/// and <see cref="IGameplayEvent.Other"/> both get it, at the end of the step it was raised in
/// (<see cref="GameplayOrder.Events"/>), when the world can be changed safely.</para>
/// <code>
/// public sealed class Coin : Script, IScriptHandler&lt;PickedUp&gt;
/// {
///     public void OnEvent(in PickedUp e) => App.Log.LogInformation("{Count} coins", e.Total);
/// }
/// </code>
/// </remarks>
public sealed class GameplayEvents
{
    private const int MaxDelivered = 100_000; // a handler that raises its own event would go on forever

    /// <summary>One event type's buffer.</summary>
    private interface IBuffer
    {
        void BeginFrame();
        void BeginStep();
        void Deliver(int index, ScriptRunner runner);
    }

    /// <summary>The events of one type in this frame.</summary>
    private sealed class Buffer<T> : IBuffer where T : struct, IGameplayEvent
    {
        public T[] Items = new T[8];
        public int Count, StepStart;

        public void BeginFrame()
        {
            Array.Clear(Items, 0, Count);
            Count = StepStart = 0;
        }

        public void BeginStep() => StepStart = Count;

        public void Deliver(int index, ScriptRunner runner)
        {
            var e = Items[index]; // a copy: a handler may raise more and grow the array
            if (e.Subject.IsAlive) runner.Raise(e.Subject, in e);
            if (e.Other.IsAlive && e.Other != e.Subject) runner.Raise(e.Other, in e);
        }
    }

    private readonly Dictionary<Type, IBuffer> _buffers = [];
    private readonly List<IBuffer> _all = [];
    private readonly List<(IBuffer Buffer, int Index)> _pending = [];
    private readonly Resources _resources;
    private readonly ILogger _log;

    internal GameplayEvents(Resources resources, ILogger log)
    {
        _resources = resources;
        _log = log;
    }

    /// <summary>Announces <paramref name="e"/>. Allocation-free once warm; safe while a query is running.</summary>
    public void Raise<T>(in T e) where T : struct, IGameplayEvent
    {
        var buffer = Of<T>();
        if (buffer.Count == buffer.Items.Length) Array.Resize(ref buffer.Items, buffer.Count * 2);
        _pending.Add((buffer, buffer.Count));
        buffer.Items[buffer.Count++] = e;
    }

    /// <summary>The events of type <typeparamref name="T"/> raised in the current fixed step so far. Copy what you keep.</summary>
    public ReadOnlySpan<T> Step<T>() where T : struct, IGameplayEvent
    {
        var buffer = Of<T>();
        return buffer.Items.AsSpan(buffer.StepStart, buffer.Count - buffer.StepStart);
    }

    /// <summary>The events of type <typeparamref name="T"/> raised in this frame, over all its fixed steps. Copy what you keep.</summary>
    public ReadOnlySpan<T> Frame<T>() where T : struct, IGameplayEvent
    {
        var buffer = Of<T>();
        return buffer.Items.AsSpan(0, buffer.Count);
    }

    private Buffer<T> Of<T>() where T : struct, IGameplayEvent
    {
        if (_buffers.TryGetValue(typeof(T), out var found)) return (Buffer<T>)found;
        var buffer = new Buffer<T>();
        _buffers.Add(typeof(T), buffer);
        _all.Add(buffer);
        return buffer;
    }

    internal void BeginFrame()
    {
        Deliver(); // raised after the last fixed step, by a script's OnUpdate
        foreach (var buffer in _all) buffer.BeginFrame();
    }

    internal void BeginStep()
    {
        foreach (var buffer in _all) buffer.BeginStep();
    }

    /// <summary>Hands the events raised since the last call to scripts, in the order they were raised.</summary>
    internal void Deliver()
    {
        if (_pending.Count == 0) return;
        if (_resources.TryGet<ScriptRunner>(out var runner) && runner is { Running: true, EntityCount: > 0 })
            for (var i = 0; i < _pending.Count; i++)
            {
                if (i == MaxDelivered)
                {
                    _log.LogError("Gameplay events: more than {Max} in one step; the rest are dropped. A script probably raises the event it handles.", MaxDelivered);
                    break;
                }
                var (buffer, index) = _pending[i];
                buffer.Deliver(index, runner);
            }
        _pending.Clear();
    }
}

/// <summary>Objects to delete at the end of the step, once scripts have had the events that name them.</summary>
internal sealed class Removals
{
    private readonly List<Entity> _list = [];

    public void Add(Entity entity) => _list.Add(entity);

    public void Apply()
    {
        if (_list.Count == 0) return;
        foreach (var entity in _list)
            if (entity.IsAlive) Placed.RootOf(entity).DeleteTree();
        _list.Clear();
    }
}

/// <summary>Clears the last frame's events.</summary>
internal sealed class EventsFrameSystem(GameplayEvents events) : GameSystem
{
    protected override void OnUpdate() => events.BeginFrame();
}

/// <summary>Starts a step's events.</summary>
internal sealed class EventsStepSystem(GameplayEvents events) : GameSystem
{
    protected override void OnUpdate() => events.BeginStep();
}

/// <summary>Hands the step's events to scripts, then deletes what the step removed.</summary>
internal sealed class DeliverSystem(GameplayEvents events, Removals removals) : GameSystem
{
    protected override void OnUpdate()
    {
        events.Deliver();
        removals.Apply();
    }
}
