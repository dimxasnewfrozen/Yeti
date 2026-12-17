using System.Globalization;
using Microsoft.Extensions.Logging;
using Yeti.Client;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>Options for <see cref="EditorPlugin"/>.</summary>
public sealed class EditorConfig
{
    /// <summary>Open in edit mode (paused, editor panels shown) instead of the game view. The <c>--editor</c> command-line flag does the same.</summary>
    public bool StartInEditMode { get; init; }

    /// <summary>The scene path the toolbar's Open/Save box starts with, relative to <see cref="Assets.AssetServer.Root"/>.</summary>
    public string ScenePath { get; init; } = "editor.scene.json";

    /// <summary>
    /// The 2D grid step and position snap, in world units (pixels). Default 8. Snapping is absolute (D-029): positions
    /// land on multiples of the step. The toolbar's Grid menu changes it at runtime.
    /// </summary>
    public float SnapMove2D { get; init; } = 8f;

    /// <summary>The 3D grid step and position snap, in world units. Default 0.25.</summary>
    public float SnapMove3D { get; init; } = 0.25f;

    /// <summary>Rotation snap, in degrees: rotations land on multiples of it. Default 15.</summary>
    public float SnapAngleDegrees { get; init; } = 15f;

    /// <summary>Scale snap: scales land on multiples of it. Default 0.1.</summary>
    public float SnapScale { get; init; } = 0.1f;

    /// <summary>Whether the edit view starts with the grid shown (toolbar toggle). Default true.</summary>
    public bool ShowGrid { get; init; } = true;

    /// <summary>
    /// Whether snapping starts on (toolbar toggle). Default false. Holding Ctrl while dragging a gizmo or placing a
    /// prefab inverts it for that drag.
    /// </summary>
    public bool Snap { get; init; }
}

/// <summary>
/// The in-game editor (D-025): a hierarchy of entities, a component inspector, Play/Pause/Step/Stop and scene
/// Open/Save, drawn with Dear ImGui over the running game. Add it in Debug builds only, after <see cref="ClientPlugin"/>;
/// it includes <see cref="DebugOverlayPlugin"/> (whose stats become a panel in edit mode).
/// </summary>
/// <remarks>
/// <para>
/// <b>F2</b> switches between edit mode and the game view. Edit mode pauses the simulation (<see cref="Time.Paused"/>);
/// rendering and the editor keep running. In the game view only the F1 stats overlay shows. Start in edit mode with
/// <see cref="EditorConfig.StartInEditMode"/> or the <c>--editor</c> command-line flag. See <see cref="EditorState"/>
/// for Play/Stop.
/// </para>
/// <para>
/// While editing (edit mode, game not running), the scene is drawn through an editor camera, left-click selects the entity
/// under the cursor, and W/E/R switch the move/rotate/scale gizmo; game input actions don't fire at all. Level editing
/// (D-029): a grid with absolute snapping (toolbar toggles; Ctrl while dragging a gizmo inverts snapping), prefabs
/// dragged from the asset browser into the view, multi-select (Ctrl-click toggles, Shift-click adds, drag on empty
/// space for a box), Ctrl+C/X/V through the system clipboard, and align/distribute. The Scene Settings tab edits the effective
/// <see cref="SceneSettings"/>. Game UI canvases stay visible and editable in the edit view (click to select, drag to
/// move, handles to resize, anchor presets in the inspector), while the game's <c>Draw.Screen</c> drawing is hidden
/// (toolbar "Hide HUD"). 3D picking and prefab drops hit mesh triangles. Ctrl+Z and
/// Ctrl+Y (or Ctrl+Shift+Z) undo and redo edits; Play, Stop and opening a scene clear the history, and edits made while
/// playing aren't recorded (Stop discards them). The editor's shortcuts apply only in the edit view or while an editor
/// window has focus. In a networked app (a <c>NetClient</c> or <c>NetServer</c> resource) Play/Stop are off and
/// replicated entities are read-only. While playing
/// unpaused, the game's cameras and input are back, and only editor windows under the mouse or with keyboard focus
/// keep input from the game.
/// </para>
/// </remarks>
public sealed class EditorPlugin : IPlugin
{
    /// <summary>Creates the plugin with default options.</summary>
    public EditorPlugin() : this(new EditorConfig()) { }

    /// <summary>Creates the plugin.</summary>
    public EditorPlugin(EditorConfig config) => Config = config ?? throw new ArgumentNullException(nameof(config));

    /// <summary>The options.</summary>
    public EditorConfig Config { get; }

    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddPlugin<DebugOverlayPlugin>(); // ignored if already added; requires ClientPlugin
        var args = Environment.GetCommandLineArgs();
        var startInEditMode = Config.StartInEditMode || Array.IndexOf(args, "--editor") >= 0;
        // Hidden check: --editor-playtest <seconds> plays, waits, stops and logs what was restored, then exits.
        var playtestAt = Array.IndexOf(args, "--editor-playtest");
        double? playtest = playtestAt >= 0 && playtestAt + 1 < args.Length
            ? double.Parse(args[playtestAt + 1], CultureInfo.InvariantCulture)
            : null;

        // Hidden check: --editor-undotest moves the selection through the command stack, undoes, redoes, and exits.
        var undotest = Array.IndexOf(args, "--editor-undotest") >= 0;

        // Hidden check: --editor-leveltest places a prefab, multi-selects, moves with snapping, aligns, copies, pastes,
        // undoes and redoes (logging positions), saves editor-leveltest.png and exits.
        var leveltest = Array.IndexOf(args, "--editor-leveltest") >= 0;

        // Hidden check: --editor-m8test creates scene settings and undoes, resizes a UI button and undoes, picks a box
        // behind a bigger sphere's bounds (3D), and raycasts physics right after Stop; saves screenshots and exits.
        var m8test = Array.IndexOf(args, "--editor-m8test") >= 0;

        // Hidden check: --editor-reftest checks that references between roots survive paste, multi-delete and
        // duplicate with undo/redo, and that undoing the default camera's delete revives SceneSettings.DefaultCamera.
        var reftest = Array.IndexOf(args, "--editor-reftest") >= 0;

        var state = app.Resources.Insert(new EditorState(app, Config));
        var layers = app.Resources.Get<ImGuiLayers>();
        app.OnStartup(a =>
        {
            state.DetectNetwork(); // the net plugins insert their resources while building, before startup
            layers.List.Add(new EditorUi(a, state, Config, playtest, undotest, leveltest, m8test, reftest));
            if (startInEditMode || playtest != null || undotest || leveltest || m8test || reftest) state.EditMode = true;
        });
        // The 3D ground grid is depth-tested world drawing, which is recorded before the render (D-019).
        Graphics.Draw? draw = null;
        app.AddSystem(Phase.Update, new Systems.ActionSystem(() => state.Grid.Record3D(draw ??= app.Resources.Get<Graphics.Draw>())), SystemOrder.Late);
    }
}

/// <summary>
/// The editor's state: edit mode, the selection, and Play/Stop. A resource added by <see cref="EditorPlugin"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Play</b> copies every root entity, with its subtree, into an in-memory snapshot and unpauses. <b>Stop</b> deletes
/// every root entity (with <see cref="Entity.DeleteTree"/>), recreates the snapshot and pauses, so changes made while
/// playing are thrown away (D-025). With a <see cref="SceneManager"/>, Play also saves its loaded instances and active
/// scene (keeping their assets loaded), and Stop cancels any scene load or fade in flight and puts them back. Play waits
/// while a scene switch started in edit mode is still running.
/// </para>
/// <para>
/// The snapshot holds every component, including <c>[Transient]</c> ones, and every tag; entity references inside it are
/// remapped, and asset handles are kept as they are. Entities the engine made (tile-map layers, cameras, physics bodies)
/// are ordinary entities and are restored like the rest; Stop (and every undo or redo) calls
/// <see cref="App.NotifyWorldRestored"/>, so the physics plugins rebuild their bodies at once, before the next query.
/// <b>Not restored:</b> resources (scores, level data, handles a game stored to entities, which point at deleted
/// entities after Stop: look entities up with queries instead), and state outside components, such as physics
/// velocities and contacts, playing sounds and loaded assets. Restored entities get new ids.
/// </para>
/// </remarks>
public sealed class EditorState
{
    private readonly App _app;
    private readonly ILogger _log;
    private WorldSnapshot? _snapshot;
    private SceneManager.SavedState? _sceneState; // the scene manager's instances at Play, put back by Stop
    private SceneHandle _openScene;
    private bool _editMode;
    private bool _pausedByEditor;

    internal EditorState(App app, EditorConfig config)
    {
        _app = app;
        _log = app.CreateLogger<EditorState>();
        ScenePath = config.ScenePath;
        Grid = new GridSettings(config);
        Undo.Restored = app.NotifyWorldRestored; // undo may recreate entities: physics bodies follow at once
    }

    /// <summary>Grid display and snapping (toolbar toggles and steps).</summary>
    internal GridSettings Grid { get; }

    /// <summary>The undo history. Cleared by Play, Stop and opening a scene; nothing is recorded while playing.</summary>
    internal UndoStack Undo { get; } = new();

    /// <summary>
    /// "client" or "server" when the app has a <c>NetClient</c> or <c>NetServer</c> resource, else null. Networked, Play
    /// and Stop are off (a snapshot restore would orphan the replicator's NetId map), edit mode doesn't pause (the
    /// connection and replication must keep running), and replicated entities are read-only.
    /// </summary>
    internal string? NetworkRole { get; private set; }

    /// <summary>Why Play/Stop are unavailable, or null if they are.</summary>
    internal string? PlayBlockedReason => NetworkRole == null ? null
        : $"Play/Stop are off in a networked {NetworkRole}: restoring a snapshot would give replicated entities new ids the replicator can't follow. Inspection only.";

    /// <summary>
    /// Why Play can't start right now, or null: a <see cref="SceneManager"/> switch is in flight in edit mode, and a
    /// snapshot taken mid-switch would capture a half-changed world.
    /// </summary>
    internal string? PlayWaitReason =>
        !IsPlaying && _app.Resources.TryGet<SceneManager>(out var scenes) && scenes.IsTransitioning
            ? "A scene switch is in progress; Play is available once it finishes."
            : null;

    internal void DetectNetwork()
    {
        // Found by type name: the editor doesn't reference Yeti.Net.
        if (HasResource("Yeti.Net.NetClient, Yeti.Net")) NetworkRole = "client";
        else if (HasResource("Yeti.Net.NetServer, Yeti.Net")) NetworkRole = "server";
        if (NetworkRole != null)
            _log.LogInformation("Editor: networked {Role} detected. Play/Stop are off and replicated entities are read-only (inspection only).", NetworkRole);
    }

    private bool HasResource(string typeName)
    {
        if (Type.GetType(typeName, throwOnError: false) is not { } type) return false;
        var contains = typeof(Resources).GetMethod(nameof(Resources.Contains))!.MakeGenericMethod(type);
        return (bool)contains.Invoke(_app.Resources, null)!;
    }

    /// <summary>Whether the editor must not change <paramref name="entity"/>: a replicated entity in a networked app.</summary>
    internal bool IsReadOnly(Entity entity, EntityLabels labels) =>
        NetworkRole != null && entity.IsAlive && labels.Of(entity).Replicated;

    /// <summary>
    /// Whether the editor panels show. Entering edit mode pauses the simulation (unless networked). Leaving it starts
    /// <see cref="Play"/> if nothing is playing yet, so the game view always runs and <see cref="Stop"/> can return to the
    /// edited world; otherwise it unpauses only if the editor paused the game (a pause the game set itself stays).
    /// </summary>
    public bool EditMode
    {
        get => _editMode;
        set
        {
            if (value == _editMode) return;
            _editMode = value;
            if (value)
            {
                _pausedByEditor = NetworkRole == null && !_app.Time.Paused;
                if (_pausedByEditor) _app.Time.Paused = true;
            }
            else if (IsPlaying || NetworkRole != null || PlayWaitReason != null) // mid-switch: just resume, no snapshot
            {
                if (_pausedByEditor) _app.Time.Paused = false;
                _pausedByEditor = false;
            }
            else Play();
        }
    }

    /// <summary>
    /// Sets the pause from the editor's own Pause/Resume button, so leaving edit mode knows the pause is the editor's.
    /// </summary>
    internal void SetPausedByEditor(bool paused)
    {
        _app.Time.Paused = paused;
        _pausedByEditor = paused;
    }

    /// <summary>True between <see cref="Play"/> and <see cref="Stop"/>: a snapshot of the edited world exists.</summary>
    public bool IsPlaying => _snapshot != null;

    /// <summary>
    /// The active entity: the one the inspector shows and the gizmo's pivot in Active mode, or the null entity. Setting
    /// it selects only that entity (the null entity clears the selection).
    /// </summary>
    public Entity Selected
    {
        get => _active;
        set
        {
            _selection.Clear();
            _selected.Clear();
            _active = value;
            if (value == default) return;
            _selection.Add(value);
            _selected.Add(value);
        }
    }

    private Entity _active;
    private readonly List<Entity> _selection = [];
    private readonly HashSet<Entity> _selected = [];

    /// <summary>Every selected entity, in the order selected (the active one included).</summary>
    internal IReadOnlyList<Entity> Selection => _selection;

    internal bool IsSelected(Entity entity) => _selected.Contains(entity);

    /// <summary>Adds <paramref name="entity"/> to the selection and makes it active.</summary>
    internal void AddToSelection(Entity entity)
    {
        if (!entity.IsAlive) return;
        if (_selected.Add(entity)) _selection.Add(entity);
        _active = entity;
    }

    /// <summary>Ctrl-click: removes a selected entity (the newest remaining one becomes active), or adds it.</summary>
    internal void ToggleSelection(Entity entity)
    {
        if (!_selected.Remove(entity))
        {
            AddToSelection(entity);
            return;
        }
        _selection.Remove(entity);
        if (_active == entity) _active = _selection.Count > 0 ? _selection[^1] : default;
    }

    /// <summary>Replaces the selection; <paramref name="active"/> (if alive) becomes active, else the last one.</summary>
    internal void SetSelection(IReadOnlyList<Entity> entities, Entity active = default)
    {
        Selected = default;
        foreach (var e in entities) AddToSelection(e);
        if (active.IsAlive && _selected.Contains(active)) _active = active;
    }

    /// <summary>Follows entities recreated by undo/redo and drops dead ones. Once per frame; allocates nothing.</summary>
    internal void ResolveSelection(UndoStack undo)
    {
        var changed = false;
        for (var i = _selection.Count - 1; i >= 0; i--)
        {
            var now = undo.Resolve(_selection[i]);
            if (now == _selection[i] && now.IsAlive) continue;
            changed = true;
            if (now.IsAlive && !_selected.Contains(now)) _selection[i] = now;
            else _selection.RemoveAt(i);
        }
        var active = undo.Resolve(_active);
        if (!changed && active == _active && (active == default || active.IsAlive)) return;
        _selected.Clear();
        foreach (var e in _selection) _selected.Add(e);
        _active = active.IsAlive && _selected.Contains(active) ? active : _selection.Count > 0 ? _selection[^1] : default;
    }

    /// <summary>
    /// The selected entities that no other selected entity contains, so an edit moves each subtree once; optionally only
    /// those the editor may change. Fills <paramref name="into"/> (cleared first).
    /// </summary>
    internal void RootMost(List<Entity> into, EntityLabels? editableOnly = null)
    {
        into.Clear();
        foreach (var e in _selection)
        {
            if (!e.IsAlive || (editableOnly != null && IsReadOnly(e, editableOnly))) continue;
            var nested = false;
            for (var p = e.Parent; p.IsAlive && !nested; p = p.Parent) nested = _selected.Contains(p);
            if (!nested) into.Add(e);
        }
    }

    /// <summary>The path in the toolbar's Open/Save box, relative to <see cref="Assets.AssetServer.Root"/>.</summary>
    public string ScenePath { get; set; }

    /// <summary>Snapshots the world (if not already playing) and unpauses. Does nothing in a networked app.</summary>
    public void Play()
    {
        if (!TakeSnapshot()) return;
        _app.Time.Paused = false;
        _pausedByEditor = false;
    }

    /// <summary>
    /// Snapshots the world if not already playing, without unpausing (Step before Play uses it, so Stop can return).
    /// False in a networked app, where nothing is snapshotted.
    /// </summary>
    internal bool TakeSnapshot()
    {
        if (PlayBlockedReason != null) return false;
        if (_snapshot != null) return true;
        if (PlayWaitReason != null) return false;
        var roots = CollectRoots(_app.World);
        _snapshot = WorldSnapshot.Capture(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(roots));
        // Scene instances live in the manager, not in components: save them too, holding their scenes' assets.
        _sceneState = _app.Resources.TryGet<SceneManager>(out var manager) ? manager.CaptureState() : null;
        Undo.Clear();
        Undo.Recording = false; // edits while playing are thrown away by Stop, so they aren't undoable either
        _log.LogInformation("Play: snapshot of {Entities} entities ({Roots} roots)", _snapshot.Count, _snapshot.RootCount);
        return true;
    }

    /// <summary>Restores the world saved by <see cref="Play"/> and pauses. Does nothing if not playing.</summary>
    public void Stop()
    {
        if (_snapshot is not { } snapshot) return;
        _snapshot = null;
        Undo.Clear();
        Undo.Recording = true;
        var selected = Selected.IsAlive ? snapshot.IndexOf(Selected) : -1;
        var others = new List<int>();
        foreach (var e in _selection)
            if (e.IsAlive && snapshot.IndexOf(e) is >= 0 and var index) others.Add(index);
        DeleteAll(_app.World);
        var created = snapshot.Restore(_app.World);
        // Cancel loads and fades started during play and put the instances (whose SceneMember entities just came
        // back) and the active scene back as they were at Play.
        if (_sceneState is { } sceneState && _app.Resources.TryGet<SceneManager>(out var manager)) manager.RestoreState(sceneState);
        _sceneState = null;
        Selected = default;
        foreach (var index in others) AddToSelection(created[index]);
        if (selected >= 0) AddToSelection(created[selected]);
        _app.Time.Paused = true;
        _pausedByEditor = true;
        _app.NotifyWorldRestored(); // physics bodies match the restored entities before anything queries them
        _log.LogInformation("Stop: restored {Entities} entities", created.Length);
    }

    /// <summary>Saves every root entity of the world to a scene file (see <see cref="Scenes.Scenes.Save(World, string)"/>).</summary>
    /// <param name="path">Relative paths resolve against <see cref="Assets.AssetServer.Root"/>.</param>
    public void SaveScene(string path) => _app.Resources.Get<Scenes.Scenes>().Save(_app.World, path);

    /// <summary>
    /// Replaces the world with a scene file: deletes every root entity, spawns the scene's top-level entities as roots
    /// and pauses. Ends play mode without restoring. The scene stays loaded until the next open (D-022).
    /// </summary>
    /// <param name="path">Relative paths resolve against <see cref="Assets.AssetServer.Root"/>.</param>
    public void OpenScene(string path)
    {
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        var handle = scenes.Load(path); // throws before anything is deleted if the file is bad
        _snapshot = null;
        if (_sceneState is { } sceneState && _app.Resources.TryGet<SceneManager>(out var manager)) manager.ReleaseState(sceneState);
        _sceneState = null;
        Undo.Clear();
        Undo.Recording = true;
        DeleteAll(_app.World);
        if (_openScene.IsValid) scenes.Release(_openScene);
        _openScene = handle;
        var roots = new Entity[scenes.Get(handle).RootCount];
        scenes.SpawnAll(handle, _app.World, roots);
        Selected = default;
        _app.Time.Paused = true;
        _pausedByEditor = true;
        _app.NotifyWorldRestored();
    }

    internal static List<Entity> CollectRoots(World world)
    {
        var roots = new List<Entity>();
        foreach (var handle in world.Store.Entities)
        {
            var entity = new Entity(handle);
            if (!entity.Parent.IsAlive) roots.Add(entity);
        }
        roots.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return roots;
    }

    private static void DeleteAll(World world)
    {
        foreach (var root in CollectRoots(world))
            if (root.IsAlive) root.DeleteTree();
    }
}
