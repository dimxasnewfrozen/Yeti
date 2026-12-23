using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;

namespace Yeti.Scenes;

/// <summary>How <see cref="SceneManager.Load"/> combines the new scene with what is already in the world.</summary>
public enum SceneLoadMode
{
    /// <summary>
    /// Replaces the world: every root entity not tagged <see cref="Persistent"/> is deleted (with its subtree), every
    /// loaded scene instance is unloaded, then the new scene is spawned and becomes <see cref="SceneManager.Active"/>.
    /// </summary>
    Single,

    /// <summary>Spawns the scene next to what is already loaded, e.g. a HUD or a streamed level chunk.</summary>
    Additive,
}

/// <summary>
/// A fade around a scene switch. Headless data: <see cref="SceneManager"/> runs the timings and exposes
/// <see cref="SceneManager.TransitionAlpha"/> and <see cref="SceneManager.TransitionColor"/>; the client draws them as a
/// full-screen overlay. Timings are real (unscaled) seconds, so a fade also runs while the game is paused.
/// </summary>
/// <param name="FadeOut">Seconds to fade to <paramref name="Color"/> before the switch (0 = cut).</param>
/// <param name="FadeIn">Seconds to fade back from <paramref name="Color"/> after the switch (0 = cut).</param>
/// <param name="Color">The overlay colour, usually <see cref="Color.Black"/>. Its alpha is multiplied by the fade.</param>
public readonly record struct SceneTransition(float FadeOut, float FadeIn, Color Color)
{
    /// <summary>A fade through black, <paramref name="seconds"/> out and <paramref name="seconds"/> in.</summary>
    public static SceneTransition Fade(float seconds) => new(seconds, seconds, Color.Black);
}

/// <summary>
/// One spawned (or pending) scene load, returned by <see cref="SceneManager.Load"/>. Ids are never reused.
/// <c>default</c> is invalid.
/// </summary>
public readonly record struct SceneInstance
{
    internal SceneInstance(int id) => Id = id;

    /// <summary>The instance id: 1-based, 0 means none.</summary>
    public int Id { get; }

    /// <summary>True for an id returned by <see cref="SceneManager.Load"/> (the instance may be pending, failed or unloaded).</summary>
    public bool IsValid => Id > 0;
}

/// <summary>
/// Marks a root entity spawned by <see cref="SceneManager"/> with the instance it belongs to, so
/// <see cref="SceneManager.Unload"/> removes exactly that scene's entities. Only top-level spawned entities carry it;
/// their children go with them. Runtime-only: never saved.
/// </summary>
[Transient]
public struct SceneMember : IComponent
{
    /// <summary>The <see cref="SceneInstance.Id"/>.</summary>
    public int Instance;
}

/// <summary>
/// Keeps a root entity (and its subtree) alive across <see cref="SceneLoadMode.Single"/> loads: players carried between
/// levels, a music director, a camera. Only roots are checked; tag the top of the tree.
/// </summary>
/// <remarks>
/// A persistent entity that a scene spawned outlives that scene's instance, whose asset references are released when
/// it is unloaded. Keep the assets it shows loaded elsewhere.
/// </remarks>
public struct Persistent : ITag
{
}

/// <summary>What happened in a <see cref="SceneEvent"/>.</summary>
public enum SceneEventKind
{
    /// <summary>The instance was spawned into the world.</summary>
    Loaded,

    /// <summary>The instance's entities were deleted and its scene reference released.</summary>
    Unloaded,

    /// <summary>
    /// The load failed, was superseded by a later load, or was cancelled (<see cref="SceneManager.Unload"/> of a pending
    /// instance; <see cref="SceneEvent.Error"/> is <c>"Cancelled"</c>); <see cref="SceneEvent.Error"/> says why. Nothing
    /// changed in the world.
    /// </summary>
    Failed,
}

/// <summary>A scene load, unload or failure, read from <see cref="SceneManager.Events"/>.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Instance">The instance it happened to.</param>
/// <param name="Path">The scene path as passed to <see cref="SceneManager.Load"/>.</param>
/// <param name="Error">Why a <see cref="SceneEventKind.Failed"/> load failed; otherwise null.</param>
public readonly record struct SceneEvent(SceneEventKind Kind, SceneInstance Instance, string Path, string? Error = null);

/// <summary>
/// Loads, switches and unloads scenes at runtime, with optional fade transitions. A resource added by
/// <see cref="ScenesPlugin"/>; headless, so servers switch levels the same way (and simply wait out the fades).
/// </summary>
/// <remarks>
/// <para>
/// <b>Loading.</b> <see cref="Load"/> starts loading the scene in the background through <see cref="Scenes"/> and returns
/// its <see cref="SceneInstance"/> at once. The switch happens at a frame boundary, in <see cref="Phase.First"/> right
/// after the asset server publishes finished loads, so the rest of that frame sees the new world.
/// </para>
/// <para>
/// <b>Transitions.</b> A load with a <see cref="SceneTransition"/> runs FadingOut → Loading → Switch → FadingIn on real
/// time: <see cref="TransitionAlpha"/> rises from 0 to 1 over <see cref="SceneTransition.FadeOut"/> while the scene loads
/// in parallel, stays at 1 until loading is done, the switch happens, then it falls back to 0 over
/// <see cref="SceneTransition.FadeIn"/>.
/// </para>
/// <para>
/// <b>Queueing.</b> <see cref="SceneLoadMode.Single"/> loads and loads with a transition go through one pipeline;
/// <see cref="IsTransitioning"/> is true while it is busy. A <see cref="Load"/> made while it is busy is queued: a queued
/// Single load supersedes everything queued before it (last wins; the superseded ones report
/// <see cref="SceneEventKind.Failed"/>), and additive loads queue behind it. Additive loads without a transition made
/// while the pipeline is idle load in the background and appear as soon as they are ready. A Single switch also
/// supersedes background loads that haven't finished.
/// </para>
/// <para>
/// <b>Failures.</b> A load that fails (missing file, bad JSON) is logged and reported as
/// <see cref="SceneEventKind.Failed"/> with the error; the world is left as it was and a fade comes back in.
/// </para>
/// <para>
/// <b>Lifetime (D-022).</b> Each instance holds one reference to its <see cref="Scene"/> for as long as it is loaded, so
/// the assets its entities show stay loaded. <see cref="Unload"/> and Single switches delete the instance's entities
/// and release that reference.
/// </para>
/// <para>
/// <b>Events.</b> <see cref="Events"/> holds what happened since the previous frame's <see cref="Phase.First"/>
/// update: switches made this frame, plus unloads requested by systems during the previous frame.
/// </para>
/// </remarks>
public sealed class SceneManager
{
    /// <summary>Where a scene change is.</summary>
    private enum Stage { FadingOut, Loading, FadingIn }

    /// <summary>A scene change that was asked for.</summary>
    private sealed class Request
    {
        public int Id;
        public string Path = "";
        public SceneLoadMode Mode;
        public SceneTransition? Transition;
        public SceneHandle Handle;
        public string? StartError;
        public bool Cancelled;
    }

    /// <summary>A scene instance in the world.</summary>
    private sealed class Loaded
    {
        public int Id;
        public string Path = "";
        public SceneHandle Handle;
        public Entity[] Created = []; // by place in the scene
        public int[] Ids = [];
        public Dictionary<Entity, int>? IdOf; // made when somebody asks
    }

    private readonly World _world;
    private readonly Scenes _scenes;
    private readonly AssetServer _assets;
    private readonly Time _time;
    private readonly ILogger _log;

    private readonly List<Request> _queue = [];
    private readonly List<Request> _background = [];
    private readonly List<Loaded> _loaded = [];
    private readonly List<Entity> _scratch = [];
    private Entity[] _roots = new Entity[16];
    private List<SceneEvent> _events = [];
    private List<SceneEvent> _nextEvents = [];
    private bool _inUpdate;
    private int _nextId = 1;

    private Request? _current;
    private Stage _stage;

    internal SceneManager(World world, Scenes scenes, AssetServer assets, Time time, ILogger? log)
    {
        _world = world;
        _scenes = scenes;
        _assets = assets;
        _time = time;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>The instance of the last <see cref="SceneLoadMode.Single"/> load that switched in, or <c>default</c>.</summary>
    public SceneInstance Active { get; private set; }

    /// <summary>
    /// The path of the scene the game is in: <see cref="Active"/>'s, or in the editor the one being edited until the game loads
    /// another. Null when there is none.
    /// </summary>
    public string? ActivePath
    {
        get
        {
            foreach (var loaded in _loaded)
                if (loaded.Id == Active.Id) return loaded.Path;
            return EditedPath;
        }
    }

    /// <summary>The scene open in the editor, which it spawned itself.</summary>
    internal string? EditedPath { get; set; }

    /// <summary>
    /// The number <paramref name="entity"/> has in its scene file, which stays the same from one run to the next: what a save can
    /// call it by. 0 for one made by code, and for the content of a linked prefab.
    /// </summary>
    public int IdOf(Entity entity)
    {
        if (!entity.IsAlive) return 0;
        if (entity.TryGet<Authored>(out var authored) && authored.Id > 0) return authored.Id;
        foreach (var loaded in _loaded)
        {
            if (loaded.IdOf == null)
            {
                loaded.IdOf = new Dictionary<Entity, int>(loaded.Created.Length);
                for (var i = 0; i < loaded.Created.Length; i++) loaded.IdOf[loaded.Created[i]] = loaded.Ids[i];
                (loaded.Created, loaded.Ids) = ([], []);
            }
            if (loaded.IdOf.TryGetValue(entity, out var id)) return id;
        }
        return 0;
    }

    /// <summary>True while a Single load or a load with a transition is fading, loading or switching.</summary>
    public bool IsTransitioning => _current != null;

    /// <summary>The fade overlay's opacity, 0 (clear) to 1 (fully covered). The client draws it above game UI.</summary>
    public float TransitionAlpha { get; private set; }

    /// <summary>The fade overlay's colour (from the running or last <see cref="SceneTransition"/>).</summary>
    public Color TransitionColor { get; private set; } = Color.Black;

    /// <summary>Loads, unloads and failures since the previous frame (see the remarks on <see cref="SceneManager"/>).</summary>
    public ReadOnlySpan<SceneEvent> Events => CollectionsMarshal.AsSpan(_events);

    /// <summary>The number of loaded (spawned) instances.</summary>
    public int LoadedCount => _loaded.Count;

    /// <summary>The paths of the loaded scenes, oldest first (crash reports). Allocates; not for per-frame use.</summary>
    internal string[] LoadedPaths()
    {
        var paths = new string[_loaded.Count];
        for (var i = 0; i < paths.Length; i++) paths[i] = _loaded[i].Path;
        return paths;
    }

    /// <summary>
    /// Starts loading the scene at <paramref name="path"/> (relative to <see cref="AssetServer.Root"/>) and returns its
    /// instance. It is spawned at a later frame boundary; watch <see cref="Events"/> or <see cref="IsLoaded"/>.
    /// </summary>
    /// <param name="path">The scene file.</param>
    /// <param name="mode">Replace the world (<see cref="SceneLoadMode.Single"/>) or add to it.</param>
    /// <param name="transition">An optional fade; <c>null</c> switches with a cut.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty, or a fade time is negative or not finite.</exception>
    public SceneInstance Load(string path, SceneLoadMode mode = SceneLoadMode.Single, SceneTransition? transition = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (transition is { } t && (!float.IsFinite(t.FadeOut) || !float.IsFinite(t.FadeIn) || t.FadeOut < 0 || t.FadeIn < 0))
            throw new ArgumentException("Fade times must be finite and non-negative.", nameof(transition));

        var request = new Request { Id = _nextId++, Path = path, Mode = mode, Transition = transition };
        var instance = new SceneInstance(request.Id);

        if (_current != null)
        {
            if (mode == SceneLoadMode.Single)
            {
                foreach (var queued in _queue) Supersede(queued);
                _queue.Clear();
            }
            _queue.Add(request);
        }
        else if (mode == SceneLoadMode.Additive && transition == null)
        {
            StartLoading(request);
            _background.Add(request);
        }
        else
        {
            Begin(request);
        }
        return instance;
    }

    /// <summary>
    /// Unloads an instance: deletes its spawned entities (with their subtrees) and releases its scene reference. A pending
    /// load is cancelled instead. Returns false if the instance is unknown or already gone.
    /// </summary>
    /// <remarks>A structural change: don't call it while iterating a query.</remarks>
    public bool Unload(SceneInstance instance)
    {
        if (!instance.IsValid) return false;
        for (var i = 0; i < _loaded.Count; i++)
        {
            if (_loaded[i].Id != instance.Id) continue;
            var loaded = _loaded[i];
            _loaded.RemoveAt(i);
            DeleteMembers(loaded.Id);
            ReleaseHandle(loaded.Handle);
            if (Active.Id == loaded.Id) Active = default;
            Raise(new SceneEvent(SceneEventKind.Unloaded, instance, loaded.Path));
            return true;
        }
        if (_current != null && _current.Id == instance.Id && !_current.Cancelled)
        {
            Cancel(_current);
            return true;
        }
        if (RemoveRequest(_queue, instance.Id)) return true;
        return RemoveRequest(_background, instance.Id);
    }

    // ---------------------------------------------------------------- editor Play/Stop

    /// <summary>What <see cref="CaptureState"/> saved: the loaded instances and <see cref="Active"/>.</summary>
    internal sealed class SavedState
    {
        internal readonly List<(int Id, string Path, SceneHandle Handle)> Loaded = [];
        internal SceneInstance Active;
        internal bool Released;
    }

    /// <summary>
    /// Saves the loaded instances and <see cref="Active"/> for the editor's Play, adding a reference to each instance's
    /// scene so its assets survive level changes during play. Hand it back to <see cref="RestoreState"/> (Stop) or
    /// <see cref="ReleaseState"/> (play ended without a restore).
    /// </summary>
    internal SavedState CaptureState()
    {
        var state = new SavedState { Active = Active };
        foreach (var loaded in _loaded)
        {
            if (loaded.Handle.IsValid && _assets.GetRefCount(loaded.Handle.Id) > 0) _assets.AddRef(loaded.Handle.Id);
            else continue; // nothing to keep alive
            state.Loaded.Add((loaded.Id, loaded.Path, loaded.Handle));
        }
        return state;
    }

    /// <summary>
    /// Returns to a <see cref="CaptureState"/> state for the editor's Stop, after the world's entities were restored:
    /// cancels the running, queued and background loads, clears the fade, drops the instances loaded during play, and
    /// makes the saved instances loaded again (their <see cref="SceneMember"/> entities came back with the world). The
    /// references the capture added become those instances' own, so nothing extra stays held. No Loaded/Unloaded events
    /// are raised: the world is put back, not changed.
    /// </summary>
    internal void RestoreState(SavedState state)
    {
        if (state.Released) throw new InvalidOperationException("The saved scene state was already restored or released.");
        state.Released = true;
        CancelAll();
        foreach (var loaded in _loaded) ReleaseHandle(loaded.Handle);
        _loaded.Clear();
        foreach (var (id, path, handle) in state.Loaded)
            _loaded.Add(new Loaded { Id = id, Path = path, Handle = handle });
        Active = state.Active;
    }

    /// <summary>Drops the references a <see cref="CaptureState"/> added, when play ends without a restore.</summary>
    internal void ReleaseState(SavedState state)
    {
        if (state.Released) return;
        state.Released = true;
        foreach (var (_, _, handle) in state.Loaded) ReleaseHandle(handle);
    }

    /// <summary>Cancels the running, queued and background loads and clears the fade.</summary>
    private void CancelAll()
    {
        if (_current is { Cancelled: false } current) Cancel(current);
        _current = null; // no fade back in: Stop shows the restored world at once
        _stage = Stage.FadingOut;
        TransitionAlpha = 0f;
        foreach (var queued in _queue)
            if (!queued.Cancelled) Cancel(queued);
        _queue.Clear();
        foreach (var pending in _background)
            if (!pending.Cancelled) Cancel(pending);
        _background.Clear();
    }

    /// <summary>Whether the instance is spawned in the world.</summary>
    public bool IsLoaded(SceneInstance instance)
    {
        foreach (var loaded in _loaded)
            if (loaded.Id == instance.Id) return true;
        return false;
    }

    /// <summary>The scene handle behind a loaded instance, e.g. to spawn more copies with <see cref="Scenes.Spawn(SceneHandle, World, Entity)"/>.</summary>
    public bool TryGetScene(SceneInstance instance, out SceneHandle scene)
    {
        foreach (var loaded in _loaded)
        {
            if (loaded.Id != instance.Id) continue;
            scene = loaded.Handle;
            return true;
        }
        scene = default;
        return false;
    }

    // ---------------------------------------------------------------- per frame

    /// <summary>Advances fades and background loads and performs switches. Run by <see cref="ScenesPlugin"/> in First.</summary>
    internal void Update()
    {
        (_events, _nextEvents) = (_nextEvents, _events);
        _nextEvents.Clear();
        _inUpdate = true;
        try
        {
            UpdateBackground();
            UpdatePipeline((float)_time.RealDelta);
        }
        finally
        {
            _inUpdate = false;
        }
    }

    private void UpdateBackground()
    {
        for (var i = 0; i < _background.Count; i++)
        {
            var request = _background[i];
            if (!IsReady(request, out var failed)) continue;
            _background.RemoveAt(i--);
            if (failed) Fail(request);
            else Switch(request);
        }
    }

    private void UpdatePipeline(float dt)
    {
        var request = _current;
        if (request == null) return;
        var transition = request.Transition ?? default;

        if (_stage == Stage.FadingOut)
        {
            TransitionAlpha = transition.FadeOut > 0 ? Math.Min(1f, TransitionAlpha + dt / transition.FadeOut) : 1f;
            if (request.Transition == null) TransitionAlpha = 0; // a cut: nothing to draw
            if (request.Transition == null || TransitionAlpha >= 1f) _stage = Stage.Loading;
        }

        if (_stage == Stage.Loading)
        {
            if (request.Cancelled)
            {
                _stage = Stage.FadingIn;
            }
            else if (IsReady(request, out var failed))
            {
                if (failed) Fail(request);
                else Switch(request);
                _stage = Stage.FadingIn;
                // With a fade, the switch frame shows the covered screen and fading in starts next frame.
                if (request.Transition is { FadeIn: > 0 }) return;
            }
            else
            {
                return;
            }
        }

        if (_stage == Stage.FadingIn)
        {
            TransitionAlpha = request.Transition != null && transition.FadeIn > 0
                ? Math.Max(0f, TransitionAlpha - dt / transition.FadeIn)
                : 0f;
            if (TransitionAlpha <= 0f) Finish();
        }
    }

    /// <summary>Ends the running pipeline load and starts what was queued behind it.</summary>
    private void Finish()
    {
        _current = null;
        // Queued background loads start together; the first queued pipeline load begins after them.
        while (_queue.Count > 0)
        {
            var next = _queue[0];
            _queue.RemoveAt(0);
            if (next.Mode == SceneLoadMode.Additive && next.Transition == null)
            {
                StartLoading(next);
                _background.Add(next);
            }
            else
            {
                Begin(next);
                break;
            }
        }
    }

    private void Begin(Request request)
    {
        _current = request;
        _stage = Stage.FadingOut;
        if (request.Transition is { } t) TransitionColor = t.Color;
        StartLoading(request);
    }

    private void StartLoading(Request request)
    {
        try
        {
            request.Handle = _scenes.LoadAsync(request.Path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or InvalidOperationException)
        {
            request.StartError = e.Message;
        }
    }

    private bool IsReady(Request request, out bool failed)
    {
        failed = false;
        if (request.StartError != null) { failed = true; return true; }
        switch (_scenes.GetState(request.Handle))
        {
            case LoadState.Loaded:
                // Also wait for the assets the scene's components refer to (a level's map, say), which its loader only
                // started loading, so systems reacting to the switch can use them.
                return !_scenes.TryGet(request.Handle, out var scene) || !scene.HasPendingAssets(_assets);
            case LoadState.Failed:
            case LoadState.NotLoaded:
                failed = true;
                return true;
            default:
                return false;
        }
    }

    private void Switch(Request request)
    {
        // Check that the scene can be spawned before a Single switch tears the world down: a failed load leaves the
        // world as it was.
        Scene scene;
        try
        {
            scene = _scenes.Get(request.Handle);
            SceneLinks.CheckCycles(_assets, scene);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            request.StartError = e.Message;
            Fail(request);
            return;
        }

        if (request.Mode == SceneLoadMode.Single)
        {
            // Background loads were requested before this Single load; it replaces them.
            foreach (var pending in _background) Supersede(pending);
            _background.Clear();
            DeleteNonPersistentRoots();
            for (var i = _loaded.Count - 1; i >= 0; i--)
            {
                var old = _loaded[i];
                ReleaseHandle(old.Handle);
                Raise(new SceneEvent(SceneEventKind.Unloaded, new SceneInstance(old.Id), old.Path));
            }
            _loaded.Clear();
            Active = default;
        }

        if (_roots.Length < scene.RootCount) _roots = new Entity[Math.Max(scene.RootCount, _roots.Length * 2)];
        int count;
        Entity[] created;
        try
        {
            count = Scenes.SpawnAll(scene, _world, _roots, default, SpawnOptions.None, out created);
        }
        catch (InvalidOperationException e) // a scene that contains itself through linked scenes
        {
            request.StartError = e.Message;
            Fail(request);
            return;
        }
        for (var i = 0; i < count; i++)
        {
            _roots[i].Add(new SceneMember { Instance = request.Id });
            _roots[i] = default;
        }

        _loaded.Add(new Loaded { Id = request.Id, Path = request.Path, Handle = request.Handle, Created = created, Ids = [.. scene.Entities.Select(static e => e.LocalId)] });
        if (request.Mode == SceneLoadMode.Single) Active = new SceneInstance(request.Id);
        Raise(new SceneEvent(SceneEventKind.Loaded, new SceneInstance(request.Id), request.Path));
    }

    private void Fail(Request request)
    {
        var error = request.StartError ?? (request.Handle.IsValid ? _assets.GetError(request.Handle.Id) : null) ?? "The scene could not be loaded.";
        _log.LogError("Scene load of {Path} failed: {Error}", request.Path, error);
        ReleaseRequest(request);
        Raise(new SceneEvent(SceneEventKind.Failed, new SceneInstance(request.Id), request.Path, error));
    }

    private void Supersede(Request request)
    {
        _log.LogInformation("Scene load of {Path} was superseded by a later load", request.Path);
        ReleaseRequest(request);
        Raise(new SceneEvent(SceneEventKind.Failed, new SceneInstance(request.Id), request.Path, "Superseded by a later Single load."));
    }

    private void ReleaseRequest(Request request)
    {
        if (request.Handle.IsValid) ReleaseHandle(request.Handle);
        request.Handle = default;
    }

    private void ReleaseHandle(SceneHandle handle)
    {
        if (handle.IsValid && _assets.GetRefCount(handle.Id) > 0) _scenes.Release(handle);
    }

    private bool RemoveRequest(List<Request> list, int id)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id != id) continue;
            var request = list[i];
            list.RemoveAt(i);
            Cancel(request);
            return true;
        }
        return false;
    }

    /// <summary>Marks a pending load cancelled, releases what it started loading and reports it as Failed ("Cancelled").</summary>
    private void Cancel(Request request)
    {
        request.Cancelled = true;
        ReleaseRequest(request);
        Raise(new SceneEvent(SceneEventKind.Failed, new SceneInstance(request.Id), request.Path, CancelledError));
    }

    /// <summary>The <see cref="SceneEvent.Error"/> of a load cancelled by <see cref="Unload"/> (or by the editor's Stop).</summary>
    internal const string CancelledError = "Cancelled";

    private void DeleteNonPersistentRoots()
    {
        _scratch.Clear();
        foreach (var handle in _world.Store.Entities)
        {
            var entity = new Entity(handle);
            if (!entity.Parent.IsAlive && !entity.HasTag<Persistent>()) _scratch.Add(entity);
        }
        foreach (var entity in _scratch)
            if (entity.IsAlive) entity.DeleteTree();
        _scratch.Clear();
    }

    private void DeleteMembers(int instance)
    {
        _scratch.Clear();
        foreach (var chunk in _world.Query<SceneMember>().Chunks)
        {
            var members = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < members.Length; i++)
                if (members[i].Instance == instance) _scratch.Add(entities[i]);
        }
        foreach (var entity in _scratch)
            if (entity.IsAlive) entity.DeleteTree();
        _scratch.Clear();
    }

    private void Raise(SceneEvent e) => (_inUpdate ? _events : _nextEvents).Add(e);
}
