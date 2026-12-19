using System.Collections;
using Yeti.Timing;

namespace Yeti.Scripting;

/// <summary>
/// A C# script attached to an entity (D-037, Stride-style): override the callbacks you need. Scripts suit gameplay glue
/// (a door, a trigger, a level's intro); for anything numerous, ECS systems are faster.
/// </summary>
/// <remarks>
/// <para>
/// <b>Attaching.</b> Add one in the editor, or in code with <see cref="ScriptRunner.Add{T}(Entity)"/>. The entity's
/// <see cref="Scripts"/> component holds the data; the <see cref="ScriptRunner"/> resource holds this object.
/// </para>
/// <para>
/// <b>Fields.</b> Public fields, and non-public ones marked <see cref="Scenes.SerializeFieldAttribute"/>, are saved in
/// scenes and shown in the inspector, by the scene rules (see <see cref="Scenes.SerializedType"/>); mark runtime state
/// <see cref="Scenes.TransientAttribute"/> or keep it private. Field initializers are the defaults for a newly added
/// script. Scripts need a public parameterless constructor.
/// </para>
/// <para>
/// <b>Callbacks</b>, all on the main thread, for enabled scripts, in a deterministic order (entities by id, then each
/// entity's scripts in order):
/// <list type="bullet">
/// <item><see cref="OnStart"/> once, in <see cref="Phase.PreUpdate"/> of the first frame the script exists and is enabled.</item>
/// <item><see cref="OnFixedUpdate"/> every fixed step (<see cref="Delta"/> is the fixed step); put simulation that must
/// match between client and server here.</item>
/// <item><see cref="OnUpdate"/> every frame (<see cref="Delta"/> is the scaled frame delta).</item>
/// <item><see cref="OnDestroy"/> when the script is removed, its entity loses <see cref="Scripts"/> or is deleted (then
/// <see cref="Entity"/> is no longer alive), or the runner reloads. Only for scripts that started.</item>
/// <item>Events: implement <see cref="IScriptHandler{TEvent}"/> to receive what plugins raise with
/// <see cref="ScriptRunner.Raise{TEvent}"/> (collisions, triggers, game events).</item>
/// </list>
/// Scripts created during a frame start at the next <see cref="Phase.PreUpdate"/>. An exception from a callback is
/// logged and, by default, disables the script (<see cref="ScriptsConfig.DisableOnException"/>).
/// </para>
/// <para><b>Servers</b> run scripts too; scripts in shared code must not touch client-only types.</para>
/// </remarks>
public abstract class Script
{
    internal ScriptRunner? Runner;
    internal List<int>? AssetIds;
    internal ScriptField[]? Unknown;
    private List<CoroutineHandle>? _coroutines;

    /// <summary>The entity this script is attached to.</summary>
    public Entity Entity { get; internal set; }

    /// <summary>The app the script's entity belongs to.</summary>
    /// <exception cref="InvalidOperationException">The script isn't attached yet (in its constructor).</exception>
    public App App => Attached.App;

    /// <summary>The app's world.</summary>
    public World World => App.World;

    /// <summary>The app's resources.</summary>
    public Resources Resources => App.Resources;

    /// <summary>The app's time.</summary>
    public Time Time => App.Time;

    /// <summary>The resource of type <typeparamref name="T"/>.</summary>
    /// <exception cref="KeyNotFoundException">No such resource is registered.</exception>
    public T GetResource<T>() where T : class => App.Resources.Get<T>();

    /// <summary>The delta of the running callback: the fixed step in <see cref="OnFixedUpdate"/>, the scaled frame delta otherwise.</summary>
    public float Delta => Attached.CurrentDelta;

    /// <summary>Whether the callbacks run. Saved in scenes. A disabled script doesn't start until it is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>True once <see cref="OnStart"/> has run.</summary>
    public bool IsStarted { get; internal set; }

    /// <summary>True once the script was destroyed (removed, its entity deleted, or the runner reloaded).</summary>
    public bool IsDestroyed { get; internal set; }

    private ScriptRunner Attached => Runner ?? throw new InvalidOperationException("The script isn't attached to an entity yet; use OnStart instead of the constructor.");

    /// <summary>Called once before the script's first update.</summary>
    public virtual void OnStart() { }

    /// <summary>Called every frame in <see cref="Phase.Update"/>.</summary>
    public virtual void OnUpdate() { }

    /// <summary>Called every fixed step in <see cref="Phase.FixedUpdate"/>.</summary>
    public virtual void OnFixedUpdate() { }

    /// <summary>Called when the script goes away (see the remarks on <see cref="Script"/>).</summary>
    public virtual void OnDestroy() { }

    // ---------------------------------------------------------------- coroutines

    /// <summary>
    /// Starts a coroutine (an iterator yielding <see cref="Wait"/>s, <c>null</c> for the next frame, or nested
    /// iterators) on the <see cref="Coroutines"/> resource, tied to this script: it stops when the entity dies or the
    /// script is destroyed.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no <see cref="Coroutines"/> resource (<see cref="DefaultPlugins.Timing"/> left out).</exception>
    public CoroutineHandle StartCoroutine(IEnumerator routine, bool unscaled = false)
    {
        var coroutines = Attached.Coroutines
                         ?? throw new InvalidOperationException("Script coroutines need the Coroutines resource: keep DefaultPlugins.Timing, or add TimingPlugin.");
        var list = _coroutines ??= [];
        for (var i = list.Count - 1; i >= 0; i--)
            if (!coroutines.IsRunning(list[i])) list.RemoveAt(i);
        var handle = coroutines.Start(Entity, routine, unscaled);
        list.Add(handle);
        return handle;
    }

    /// <summary>Stops a coroutine. Returns false if it wasn't running.</summary>
    public bool StopCoroutine(CoroutineHandle coroutine) => Runner?.Coroutines?.Stop(coroutine) ?? false;

    /// <summary>Stops every coroutine this script started.</summary>
    public void StopAllCoroutines()
    {
        if (_coroutines == null || Runner?.Coroutines is not { } coroutines) return;
        foreach (var handle in _coroutines) coroutines.Stop(handle);
        _coroutines.Clear();
    }

    /// <inheritdoc />
    public override string ToString() => $"{GetType().Name} on {Entity}";
}

/// <summary>
/// Implemented by scripts that receive events of type <typeparamref name="TEvent"/>, raised on their entity with
/// <see cref="ScriptRunner.Raise{TEvent}"/> or to every script with <see cref="ScriptRunner.Broadcast{TEvent}"/>.
/// This is how plugins reach scripts without depending on them: physics raises collision and trigger events, a game
/// its own.
/// </summary>
/// <typeparam name="TEvent">The event type; a struct avoids allocation.</typeparam>
public interface IScriptHandler<TEvent>
{
    /// <summary>Handles one event.</summary>
    void OnEvent(in TEvent e);
}
