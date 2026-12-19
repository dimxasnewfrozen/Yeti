using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Client;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// The in-game editor (D-025): a hierarchy of entities, a component inspector, Play/Pause/Step/Stop and scene
/// Open/Save, drawn with Dear ImGui over the running game. Add it in Debug builds only, after <see cref="ClientPlugin"/>;
/// it includes <see cref="DebugOverlayPlugin"/> (whose stats become a panel in edit mode).
/// </summary>
/// <remarks>
/// <para>
/// <b>F2</b> (<see cref="EditorKeys.ToggleEditMode"/>) switches between edit mode and the game view. Edit mode pauses the simulation (<see cref="Time.Paused"/>);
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
/// <para>
/// <b>Authoring (M12, D-043/D-044):</b> opening a scene marks its entities <see cref="Authored"/>, and Save writes only
/// authored entities, so what game code spawns at run time stays out of the file (the Hierarchy greys it). Scenes
/// dragged into the view are placed as linked instances (Alt: a flat copy); their content is read-only, with Make Local
/// and Open Source Scene. The inspector adds components, tags and scripts from searchable lists, edits scripts and data
/// assets, previews assets, and while playing can keep component values or a whole entity after Stop. Asset renames
/// rewrite references first. Unsaved changes are marked in the toolbar and asked about before another scene opens.
/// </para>
/// <para>
/// Every shortcut, colour, grid and snap default, and the scene path are options on <see cref="EditorConfig"/>. Games
/// extend the editor with their own panels, inspector drawers, menu items, toolbar buttons and viewport gizmos through
/// the <see cref="EditorExtensions"/> resource.
/// </para>
/// </remarks>
public sealed class EditorPlugin : IPlugin
{
    /// <summary>Creates the plugin with default options.</summary>
    public EditorPlugin() : this(new EditorConfig()) { }

    /// <summary>Creates the plugin.</summary>
    public EditorPlugin(EditorConfig config) => Config = config ?? throw new ArgumentNullException(nameof(config));

    /// <summary>The editor settings the plugin was created with.</summary>
    public EditorConfig Config { get; }

    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddPlugin(new DebugOverlayPlugin(Config.Overlay)); // ignored if already added; requires ClientPlugin
        var startInEditMode = Config.StartInEditMode || Array.IndexOf(Environment.GetCommandLineArgs(), "--editor") >= 0;

        var state = app.Resources.Insert(new EditorState(app, Config));
        var extensions = app.Resources.Insert(new EditorExtensions());
        Tiles.TileEditor.Install(app, extensions, Config.Tiles); // tile map painting, on the public extension API (D-046)
        TerrainTools.TerrainEditor.Install(app, extensions, Config.Terrain); // M18: sculpt and paint terrains, on the same extension API
        Scatter.ScatterTools.Install(app, extensions, Config.Scatter); // M18: the scatter brush (and the EditorSurfaces resource)
        var layers = app.Resources.Get<ImGuiLayers>();
        app.OnStartup(a =>
        {
            state.DetectNetwork(); // the net plugins insert their resources while building, before startup
            state.Joints = JointDebugDraw.TryCreate(a.Resources); // physics too, found by type name
            state.Controllers = ControllerDebugDraw.TryCreate(a); // character controllers (2D/3D physics)
            state.Navigation = NavigationTools.TryCreate(a, state); // Yeti.Navigation, if loaded and added
            var ui = new EditorUi(a, state, Config, extensions);
            state.Ui = ui;
            layers.List.Add(ui);
            if (startInEditMode) state.EditMode = true;
            state.UpdateScriptsRunning();
            // The window's close button (and Alt+F4) asks about unsaved changes, as Open does (EditorState.ConfirmClose).
            a.Resources.Get<Graphics.Window>().CloseRequested += request =>
            {
                if (!state.ConfirmClose()) request.Cancel = true; // never clear another handler's cancel
            };
        });
        // The 3D ground grid is depth-tested world drawing, which is recorded before the render (D-019).
        Graphics.Draw? draw = null;
        var colors = Config.Colors;
        var controllerColors = new ControllerColors(colors.Controller, colors.ControllerStep, colors.ControllerSnap, colors.ControllerGround, colors.ControllerHit);
        IReadOnlyList<Entity> none = [];
        app.AddSystem(Phase.Update, new Systems.ActionSystem(() =>
        {
            draw ??= app.Resources.Get<Graphics.Draw>();
            state.Grid.Record3D(draw);
            if (state.ShowJoints) state.Joints?.Record(draw, Config.Colors.Joint);
            // Selected controllers while the editor shows; every controller with View > Physics > Controllers.
            if (state.Controllers != null && (state.EditMode || state.ShowControllers))
                state.Controllers.Record(draw, state.EditMode ? state.Selection : none, state.ShowControllers, app.Time.RealElapsed, controllerColors);
            state.Navigation?.Record(draw);
        }), SystemOrder.Late);
    }
}

/// <summary>
/// The editor's state: edit mode, the selection, and Play/Stop. A resource added by <see cref="EditorPlugin"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Play</b> copies every root entity, with its subtree, into an in-memory snapshot and unpauses. <b>Stop</b> deletes
/// every root entity (with <see cref="Entity.DeleteTree"/>), recreates the snapshot and pauses, so changes made while
/// playing are thrown away (D-025), except the component values and entities marked "keep changes" while playing
/// (<see cref="KeepComponent"/>, <see cref="KeepEntity"/>), which are re-applied onto the restored authored entities
/// (matched by <see cref="Authored.Id"/>) as one undoable step. Scripts (<see cref="ScriptRunner"/>) run only while
/// playing or in the game view: in edit mode they exist (the inspector edits them) but get no callbacks. With a <see cref="SceneManager"/>, Play also saves its loaded instances and active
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
    private long _savedChange; // Undo.ChangeCount at the last save or open; -1: dirty whatever happens
    private bool _dirtyAtPlay;
    private bool _warnedNoAuthored;
    private readonly List<KeptItem> _kept = [];

    internal EditorState(App app, EditorConfig config)
    {
        _app = app;
        _log = app.CreateLogger<EditorState>();
        Config = config;
        ScenePath = config.ScenePath;
        Grid = new GridSettings(config);
        Undo.Limit = Math.Max(1, config.UndoLimit);
        Undo.Restored = app.NotifyWorldRestored; // undo may recreate entities: physics bodies follow at once
    }

    /// <summary>The editor's options.</summary>
    internal EditorConfig Config { get; }

    /// <summary>The in-game editor UI, once started (for test support through <c>InternalsVisibleTo</c>).</summary>
    internal EditorUi? Ui { get; set; }

    /// <summary>Grid display and snapping (toolbar toggles and steps).</summary>
    internal GridSettings Grid { get; }

    /// <summary>Joint debug drawing for the app's physics worlds; null without physics.</summary>
    internal JointDebugDraw? Joints { get; set; }

    /// <summary>View &gt; Physics &gt; Joints: draw every acting joint (off by default).</summary>
    internal bool ShowJoints { get; set; }

    /// <summary>Character controller gizmos for the app's physics; null without physics.</summary>
    internal ControllerDebugDraw? Controllers { get; set; }

    /// <summary>View &gt; Physics &gt; Controllers: draw every character controller, not only selected ones (off by default).</summary>
    internal bool ShowControllers { get; set; }

    /// <summary>The navigation tools (panel, view, click tool); null without <c>Yeti.Navigation</c>.</summary>
    internal NavigationTools? Navigation { get; set; }

    /// <summary>Window &gt; Animation Graph.</summary>
    internal AnimationGraphPanel? AnimationGraph { get; set; }

    /// <summary>Opens the panel titled <paramref name="title"/> (as the Window menu does) and brings it to the front.</summary>
    internal bool ShowPanel(string title)
    {
        foreach (var p in _app.Resources.Get<EditorExtensions>().Panels)
        {
            if (p.Panel.Title != title) continue;
            p.Open = true;
            ImGuiNET.ImGui.SetWindowFocus(title);
            return true;
        }
        return false;
    }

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

    /// <summary>
    /// Whether the editor must not change <paramref name="entity"/>: a replicated entity in a networked app, or linked
    /// scene content (it belongs to its source file: open that to edit it, or Make Local).
    /// </summary>
    internal bool IsReadOnly(Entity entity, EntityLabels labels) =>
        entity.IsAlive && ((NetworkRole != null && labels.Of(entity).Replicated) || entity.HasTag<SceneLinkContent>());

    /// <summary>Why <paramref name="entity"/> is read-only (see <see cref="IsReadOnly"/>), or null.</summary>
    internal string? ReadOnlyReason(Entity entity, EntityLabels labels)
    {
        if (!entity.IsAlive) return null;
        if (entity.HasTag<SceneLinkContent>())
        {
            var root = Authoring.LinkRootOf(entity);
            var source = Authoring.SourcePath(root, _app.Resources.Get<AssetServer>()) ?? "its source scene";
            return $"Part of a linked instance of {source}: read-only here. Open the source scene to edit it, or Make Local on the instance root.";
        }
        return NetworkRole != null && labels.Of(entity).Replicated ? $"Replicated by the {NetworkRole}: read-only." : null;
    }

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
            UpdateScriptsRunning();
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
            SelectedAsset = null;
            _selection.Add(value);
            _selected.Add(value);
        }
    }

    private Entity _active;
    private readonly List<Entity> _selection = [];
    private readonly HashSet<Entity> _selected = [];

    /// <summary>Every selected entity, in the order selected (the active one included).</summary>
    public IReadOnlyList<Entity> Selection => _selection;

    /// <summary>Whether <paramref name="entity"/> is selected.</summary>
    public bool IsSelected(Entity entity) => _selected.Contains(entity);

    /// <summary>Adds <paramref name="entity"/> to the selection and makes it active.</summary>
    public void AddToSelection(Entity entity)
    {
        if (!entity.IsAlive) return;
        if (_selected.Add(entity)) _selection.Add(entity);
        _active = entity;
        SelectedAsset = null;
    }

    /// <summary>Ctrl-click: removes a selected entity (the newest remaining one becomes active), or adds it.</summary>
    public void ToggleSelection(Entity entity)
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
    public void SetSelection(IReadOnlyList<Entity> entities, Entity active = default)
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

    /// <summary>
    /// The asset file the inspector shows (a data asset, or a file to preview), relative to the asset root; null when the
    /// inspector shows the selected entity. Selecting an entity clears it.
    /// </summary>
    internal string? SelectedAsset { get; set; }

    // ---------------------------------------------------------------- dirty tracking

    /// <summary>
    /// Whether the edited scene has changes that aren't saved: any edit, undo or redo since the last
    /// <see cref="SaveScene"/> or <see cref="OpenScene"/>. Changes made while playing don't count (Stop throws them away),
    /// but values kept after Stop do.
    /// </summary>
    public bool IsDirty => IsPlaying ? _dirtyAtPlay : Undo.ChangeCount != _savedChange;

    /// <summary>Marks the scene as saved (not dirty) as of now.</summary>
    internal void MarkSaved() => _savedChange = Undo.ChangeCount;

    /// <summary>Raised when the scene is about to be saved (<see cref="SaveScene"/>), for tools whose edits live in other files.</summary>
    internal event Action<string>? SceneSaving;

    /// <summary>Marks the scene as having unsaved changes (e.g. a reload carried unsaved changes across).</summary>
    internal void MarkDirty() => _savedChange = -1;

    /// <summary>What the unsaved-changes prompt is asking about ("open another scene"), while it is up; else null.</summary>
    internal string? PendingUnsavedAction { get; private set; }

    private Action? _pendingProceed;

    /// <summary>
    /// Runs <paramref name="proceed"/> now if the scene has no unsaved changes (or
    /// <see cref="EditorConfig.ConfirmUnsavedChanges"/> is off); otherwise the editor asks Save / Don't Save / Cancel
    /// first, and runs it after a save (if the save worked) or Don't Save. For anything that replaces the edited world:
    /// opening a scene, switching projects, reloading.
    /// </summary>
    /// <param name="action">What is about to happen, for the prompt ("open level2.scene.json").</param>
    /// <param name="proceed">The action.</param>
    public void ConfirmUnsaved(string action, Action proceed)
    {
        ArgumentNullException.ThrowIfNull(proceed);
        if (!IsDirty || !Config.ConfirmUnsavedChanges || Ui == null)
        {
            proceed();
            return;
        }
        PendingUnsavedAction = action;
        _pendingProceed = proceed;
    }

    /// <summary>
    /// A host (YetiEditor) that asks about closing itself (unsaved changes and its own work, such as a publish), so
    /// <see cref="ConfirmClose"/> leaves the window's close request alone.
    /// </summary>
    internal bool HostHandlesClose { get; set; }

    /// <summary>
    /// The window's close button was pressed: true to let it close now; false to keep it open while the unsaved-changes
    /// prompt asks first (Save or Don't Save then exits the app).
    /// </summary>
    internal bool ConfirmClose()
    {
        if (HostHandlesClose || !IsDirty || !Config.ConfirmUnsavedChanges || Ui == null) return true;
        ConfirmUnsaved("quit", _app.RequestExit);
        return false;
    }

    /// <summary>Answers the unsaved-changes prompt (the prompt's buttons; test support drives it directly).</summary>
    internal void ResolveUnsaved(UnsavedChoice choice)
    {
        var proceed = _pendingProceed;
        PendingUnsavedAction = null;
        _pendingProceed = null;
        if (proceed == null || choice == UnsavedChoice.Cancel) return;
        if (choice == UnsavedChoice.Save)
        {
            try { SaveScene(ScenePath); }
            catch (Exception e)
            {
                _log.LogError("Editor: not saved, so nothing else happened: {Message}", e.Message);
                if (Ui != null) Ui.Context.Status = "Save failed: " + e.Message;
                return;
            }
        }
        proceed();
    }

    // ---------------------------------------------------------------- scripts

    /// <summary>The script runner, if the app has scripts (<see cref="DefaultPlugins.Scripts"/>).</summary>
    internal ScriptRunner? Scripts => _app.Resources.TryGet<ScriptRunner>(out var runner) ? runner : null;

    /// <summary>
    /// Scripts get callbacks only while the game runs: while playing, in the game view, or in a networked app (whose
    /// edit mode doesn't pause). In edit mode they exist, so the inspector can edit them, but don't start or update.
    /// </summary>
    internal void UpdateScriptsRunning()
    {
        if (Scripts is { } runner) runner.Running = !_editMode || IsPlaying || NetworkRole != null;
    }

    // ---------------------------------------------------------------- keep changes (play mode)

    /// <summary>What Stop re-applies: one component of one entity, or a whole entity's state (<see cref="Component"/> null).</summary>
    internal sealed class KeptItem(Entity entity, int authoredId, ComponentInfo? component, string label)
    {
        public readonly Entity Entity = entity;
        public readonly int AuthoredId = authoredId;
        public readonly ComponentInfo? Component = component;
        public readonly string Label = label;
    }

    /// <summary>The values marked to survive Stop, in the order marked.</summary>
    internal IReadOnlyList<KeptItem> Kept => _kept;

    /// <summary>
    /// Why <paramref name="entity"/>'s changes can't be kept after Stop, or null if they can: only while playing, and only
    /// for authored entities that existed at Play (not linked content, which follows its source file).
    /// </summary>
    internal string? WhyCantKeep(Entity entity)
    {
        if (!IsPlaying) return "Only while playing.";
        if (!entity.IsAlive) return "The entity is gone.";
        if (Authoring.IsLinkedContent(entity)) return "Linked scene content follows its source file; edit the source scene instead.";
        if (!entity.TryGet<Authored>(out var a) || a.Id <= 0) return "Created by code while playing: it isn't part of the scene, so it has nothing to come back to.";
        return null;
    }

    /// <summary>
    /// While playing: re-applies <paramref name="componentType"/>'s value on <paramref name="entity"/> (as it is at Stop;
    /// removed if it was removed) onto the restored entity after Stop. Returns false if it can't be kept (see
    /// <see cref="WhyCantKeep"/>).
    /// </summary>
    public bool KeepComponent(Entity entity, Type componentType)
    {
        ArgumentNullException.ThrowIfNull(componentType);
        if (WhyCantKeep(entity) != null || ComponentInfo.For(componentType) is not { } info || info.ReadOnly && !info.IsTag) return false;
        if (IsKept(entity, info)) return true;
        _kept.Add(new KeptItem(entity, entity.Get<Authored>().Id, info, $"{EntityName(entity)}: {info.Name}"));
        return true;
    }

    /// <summary>
    /// While playing: re-applies every saved component and tag of <paramref name="entity"/> (as at Stop: values, added
    /// and removed ones) onto the restored entity after Stop. Children and the hierarchy aren't kept. Returns false if
    /// it can't be kept.
    /// </summary>
    public bool KeepEntity(Entity entity)
    {
        if (WhyCantKeep(entity) != null) return false;
        if (IsKept(entity, null)) return true;
        _kept.Add(new KeptItem(entity, entity.Get<Authored>().Id, null, $"{EntityName(entity)} (whole entity)"));
        return true;
    }

    /// <summary>Whether that component (or, with null, the whole entity) is marked to keep.</summary>
    internal bool IsKept(Entity entity, ComponentInfo? component)
    {
        foreach (var k in _kept)
            if (k.Entity == entity && k.Component == component) return true;
        return false;
    }

    /// <summary>Unmarks one kept item.</summary>
    internal void Unkeep(KeptItem item) => _kept.Remove(item);

    private static string EntityName(Entity e) => e.TryGet<Name>(out var n) && !string.IsNullOrEmpty(n.Value) ? n.Value : $"Entity #{e.Id}";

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
        _dirtyAtPlay = IsDirty;
        Authoring.AssignMissingIds(_app.World); // so "keep changes" can match entities created since the last save
        Scripts?.Flush(); // script fields edited in edit mode are in the snapshot
        _kept.Clear();
        var roots = CollectRoots(_app.World);
        _snapshot = WorldSnapshot.Capture(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(roots));
        // Scene instances live in the manager, not in components: save them too, holding their scenes' assets.
        _sceneState = _app.Resources.TryGet<SceneManager>(out var manager) ? manager.CaptureState() : null;
        Undo.ClearWorldCommands(); // asset edits (animation graphs) stay undoable across Play and Stop
        Undo.Recording = false; // world edits while playing are thrown away by Stop, so they aren't undoable either
        UpdateScriptsRunning();
        _log.LogInformation("Play: snapshot of {Entities} entities ({Roots} roots)", _snapshot.Count, _snapshot.RootCount);
        return true;
    }

    /// <summary>Restores the world saved by <see cref="Play"/> and pauses. Does nothing if not playing.</summary>
    public void Stop()
    {
        if (_snapshot is not { } snapshot) return;
        _snapshot = null;
        Undo.ClearWorldCommands();
        Undo.Recording = true;
        var selected = Selected.IsAlive ? snapshot.IndexOf(Selected) : -1;
        var others = new List<int>();
        foreach (var e in _selection)
            if (e.IsAlive && snapshot.IndexOf(e) is >= 0 and var index) others.Add(index);
        var kept = CaptureKept();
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
        UpdateScriptsRunning();
        if (_dirtyAtPlay) MarkDirty();
        else MarkSaved();
        _app.NotifyWorldRestored(); // physics bodies match the restored entities before anything queries them
        _log.LogInformation("Stop: restored {Entities} entities", created.Length);
        if (kept.Count > 0) ApplyKept(kept, snapshot, created);
    }

    /// <summary>A kept item's values as they are at Stop: (component, value or null when the entity no longer has it).</summary>
    private sealed record KeptValues(KeptItem Item, List<(ComponentInfo Info, object? Value)> Values);

    /// <summary>Reads what the kept items hold now, before Stop deletes the played world.</summary>
    private List<KeptValues> CaptureKept()
    {
        var result = new List<KeptValues>();
        if (_kept.Count == 0) return result;
        Scripts?.Flush(); // script field values live in the script objects until flushed into Scripts
        foreach (var item in _kept)
        {
            var e = item.Entity;
            var values = new List<(ComponentInfo, object?)>();
            if (item.Component is { } one)
                values.Add((one, !e.IsAlive || !one.Has(e) ? null : one.IsTag ? true : one.Get!(e)));
            else if (e.IsAlive)
            {
                var info = Ui?.Labels.Of(e);
                foreach (var c in info?.Components ?? [])
                    if (Keepable(c)) values.Add((c, c.Get!(e)));
                foreach (var t in info?.Tags ?? [])
                    if (t.Addable) values.Add((t, true));
            }
            result.Add(new KeptValues(item, values));
        }
        _kept.Clear();
        return result;
    }

    /// <summary>Components "keep entity state" carries: saved, editable ones; not the editor's and engine's bookkeeping.</summary>
    private static bool Keepable(ComponentInfo c) =>
        !c.ReadOnly && c.Type != typeof(Authored) && c.Type != typeof(SceneLink);

    /// <summary>
    /// Re-applies kept values onto the restored entities, matched by <see cref="Authored.Id"/>, as one undoable step.
    /// Entity references inside the values follow the restored entities.
    /// </summary>
    private void ApplyKept(List<KeptValues> kept, WorldSnapshot snapshot, Entity[] created)
    {
        var byId = Authoring.ById(_app.World);
        Entity Remap(Entity e) => e != default && snapshot.IndexOf(e) is >= 0 and var i ? created[i] : e;
        var commands = new List<EditorCommand>();
        var applied = 0;
        foreach (var (item, values) in kept)
        {
            if (!byId.TryGetValue(item.AuthoredId, out var target))
            {
                _log.LogWarning("Stop: can't keep {What}: no restored entity has authored id {Id}", item.Label, item.AuthoredId);
                continue;
            }
            var present = new HashSet<ComponentInfo>();
            foreach (var (info, value) in values)
            {
                if (value == null)
                {
                    if (info.Has(target)) commands.Add(new RemoveComponentCommand(target, info));
                    continue;
                }
                present.Add(info);
                if (info.IsTag)
                {
                    if (!info.Has(target)) commands.Add(new AddComponentCommand(target, info, null));
                    continue;
                }
                var after = info.Copy(value);
                if (EntityFields.Has(info.Type)) EntityFields.Remap(after, Remap);
                commands.Add(info.Has(target)
                    ? new SetComponentCommand(target, info, info.Get!(target), after, null)
                    : new AddComponentCommand(target, info, after));
            }
            if (item.Component == null && Ui != null) // whole entity: what it lost while playing goes too
            {
                var info = Ui.Labels.Of(target);
                foreach (var c in info.Components)
                    if (Keepable(c) && !present.Contains(c)) commands.Add(new RemoveComponentCommand(target, c));
                foreach (var t in info.Tags)
                    if (t.Addable && !present.Contains(t)) commands.Add(new RemoveComponentCommand(target, t));
            }
            applied++;
        }
        if (commands.Count == 0) return;
        Undo.Execute(new CompositeCommand(commands));
        _log.LogInformation("Stop: kept {Count} item(s) from play mode ({Changes} changes; undo reverts them)", applied, commands.Count);
    }

    /// <summary>
    /// Saves the edited scene: the authored entities (<see cref="SceneSaveOptions.Editor"/>), so entities game code
    /// created at run time stay out of the file. A world without any authored entity (a game's own scene, inspected with
    /// the in-game editor) is saved whole, as before, with a warning. With hot reload off, linked instances of the saved
    /// file in the world are refreshed. Not while playing.
    /// </summary>
    /// <param name="path">Relative paths resolve against <see cref="Assets.AssetServer.Root"/>.</param>
    /// <exception cref="InvalidOperationException">Playing: Stop first, or the played world would be saved.</exception>
    public void SaveScene(string path)
    {
        if (IsPlaying) throw new InvalidOperationException("Stop before saving: the played world isn't the edited scene.");
        SceneSaving?.Invoke(path); // M18: tools that edit other files (terrains) save them with the scene
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        var authored = _app.World.Query<Authored>().Count > 0;
        if (!authored && !_warnedNoAuthored)
        {
            _warnedNoAuthored = true;
            _log.LogWarning("Editor: no entity is marked authored (the scene wasn't opened in the editor), so the whole world is saved, including entities game code created");
        }
        scenes.Save(_app.World, path, authored ? SceneSaveOptions.Editor : SceneSaveOptions.Default);
        AfterFileSaved(path);
        if (string.Equals(path, ScenePath, StringComparison.OrdinalIgnoreCase)) MarkSaved();
    }

    /// <summary>
    /// Saves the edited scene under a new path (<see cref="SaveScene"/>), which becomes <see cref="ScenePath"/>: you go
    /// on editing the new file. An existing file there is replaced. Not while playing.
    /// </summary>
    /// <param name="path">Relative to <see cref="Assets.AssetServer.Root"/>, inside it; <c>.scene.json</c> is added when the
    /// name has no <c>.json</c> extension.</param>
    /// <returns>The path saved to, as normalized (forward slashes).</returns>
    /// <exception cref="ArgumentException">The path is empty, absolute or leaves the asset folder.</exception>
    /// <exception cref="InvalidOperationException">Playing: Stop first.</exception>
    public string SaveSceneAs(string path)
    {
        var file = AssetFilePath(path, ".scene.json");
        SaveScene(file);
        ScenePath = file;
        MarkSaved();
        return file;
    }

    /// <summary>
    /// Starts a new, empty scene at <paramref name="path"/>: writes the empty scene file, deletes every entity in the
    /// world (as opening a scene does), clears the undo history, and makes it the <see cref="ScenePath"/>. Doesn't ask
    /// about unsaved changes; wrap it in <see cref="ConfirmUnsaved"/> for that. Not while playing.
    /// </summary>
    /// <param name="path">Relative to <see cref="Assets.AssetServer.Root"/>, inside it; <c>.scene.json</c> is added when the
    /// name has no <c>.json</c> extension.</param>
    /// <returns>The new scene's path, as normalized (forward slashes).</returns>
    /// <exception cref="ArgumentException">The path is empty, absolute or leaves the asset folder.</exception>
    /// <exception cref="InvalidOperationException">Playing, or a file already exists at the path (open it instead).</exception>
    public string NewScene(string path)
    {
        if (IsPlaying) throw new InvalidOperationException("Stop before starting a new scene.");
        var file = AssetFilePath(path, ".scene.json");
        var assets = _app.Resources.Get<AssetServer>();
        if (File.Exists(Path.Combine(assets.Root, file))) throw new InvalidOperationException($"{file} already exists: open it instead, or pick another name.");
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        scenes.Save(_app.World, file, ReadOnlySpan<Entity>.Empty, SceneSaveOptions.Editor); // first: nothing changes if it fails
        ResetForOpen(scenes, keepPersistent: true);
        _openScene = default;
        ScenePath = file;
        MarkSaved();
        _app.NotifyWorldRestored();
        _log.LogInformation("Editor: new scene {Path}", file);
        return file;
    }

    /// <summary>
    /// Save as Prefab: writes <paramref name="root"/> and its subtree to <paramref name="path"/> as a prefab (an authored
    /// scene file, with the root at the origin), then replaces the subtree in the world with a linked instance of the new
    /// file in the same place (same parent and position among its siblings, local transform, name and id), selected.
    /// References from outside the subtree follow: to the root, they point at the instance; to an entity inside, at the
    /// matching entity of the instance's content. The replacement is one undoable step; the file stays when it is undone.
    /// A root entity's place among the other roots isn't kept (roots are ordered by id). An existing file at the path is replaced. Not while playing.
    /// </summary>
    /// <param name="root">The subtree's root. Not linked content (content belongs to its source scene).</param>
    /// <param name="path">Relative to <see cref="Assets.AssetServer.Root"/>, inside it; <c>.prefab.json</c> is added when the
    /// name has no <c>.json</c> extension.</param>
    /// <returns>The linked instance's root.</returns>
    /// <exception cref="ArgumentException">The path is empty, absolute, leaves the asset folder or is the open scene, or
    /// <paramref name="root"/> isn't alive.</exception>
    /// <exception cref="InvalidOperationException">Playing, networked, <paramref name="root"/> is linked content, or the
    /// prefab would contain a linked instance of itself.</exception>
    public Entity SaveAsPrefab(Entity root, string path)
    {
        if (IsPlaying) throw new InvalidOperationException("Stop before saving a prefab: the played world isn't the edited scene.");
        if (NetworkRole != null) throw new InvalidOperationException($"Save as Prefab is off in a networked {NetworkRole}.");
        if (!root.IsAlive) throw new ArgumentException("The entity no longer exists.", nameof(root));
        if (root.HasTag<SceneLinkContent>()) throw new InvalidOperationException("Part of a linked instance: open its source scene, or Make Local first.");
        var file = AssetFilePath(path, ".prefab.json");
        if (string.Equals(file, ScenePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{file} is the open scene; pick another name for the prefab.", nameof(path));
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        var assets = _app.Resources.Get<AssetServer>();

        // Write the subtree with its root at the origin (the instance root carries the placement), keeping the entities'
        // own ids: a save gives id-less ones prefab ids, which mean nothing in this scene.
        var parent = root.Parent;
        Transform2D? t2 = root.TryGet<Transform2D>(out var a) ? a : null;
        Transform3D? t3 = root.TryGet<Transform3D>(out var b) ? b : null;
        var ids = new List<(Entity Entity, int Id)>();
        CollectIds(root, ids);
        try
        {
            if (t2 != null) root.Get<Transform2D>() = Transform2D.Identity;
            if (t3 != null) root.Get<Transform3D>() = Transform3D.Identity;
            scenes.Save(_app.World, file, [root], root.Has<Authored>() ? SceneSaveOptions.Editor : SceneSaveOptions.Default);
        }
        finally
        {
            if (t2 is { } r2) root.Get<Transform2D>() = r2;
            if (t3 is { } r3) root.Get<Transform3D>() = r3;
            foreach (var (e, id) in ids)
                if (e.IsAlive && e.Has<Authored>()) e.Get<Authored>().Id = id;
        }
        AfterFileSaved(file);

        var handle = scenes.Load(file, fresh: true);
        _prefabHandles.Add(handle); // keeps the prefab (and its assets) loaded for the instance, as placement does
        var instance = scenes.Spawn(handle, _app.World, default, SpawnOptions.Linked | SpawnOptions.Authored);
        instance.Get<Authored>().Id = root.TryGet<Authored>(out var rootId) ? rootId.Id : 0;
        if (t2 is { } p2)
        {
            if (instance.Has<Transform2D>()) instance.Get<Transform2D>() = p2;
            else instance.Add(p2);
        }
        if (t3 is { } p3)
        {
            if (instance.Has<Transform3D>()) instance.Get<Transform3D>() = p3;
            else instance.Add(p3);
        }
        if (root.TryGet<Name>(out var name)) instance.Add(name);
        var index = parent.IsAlive ? SiblingIndexCommand.IndexOf(root) : -1;
        if (parent.IsAlive) parent.AddChild(instance);
        // References from outside the subtree: each entity of the old subtree maps to its counterpart in the instance.
        var map = new Dictionary<Entity, Entity>();
        MatchTrees(root, instance, map);
        var commands = new List<EditorCommand>();
        if (index >= 0) commands.Add(new SiblingIndexCommand(root, index, onDo: false)); // undo puts the original back in place
        commands.Add(SubtreeCommand.Delete(root));
        commands.Add(SubtreeCommand.Created(instance));
        commands.Add(new RetargetCommand(_app.World, map));
        if (index >= 0) commands.Add(new SiblingIndexCommand(instance, index, onDo: true));
        Undo.Execute(new CompositeCommand(commands));
        Selected = instance;
        _log.LogInformation("Editor: saved prefab {Path} and linked it in place", file);
        return instance;
    }

    private readonly List<SceneHandle> _prefabHandles = [];

    /// <summary>
    /// Pairs the entities of two trees by position (the root, then children in order, recursively): an instance of a
    /// prefab saved from a subtree has the subtree's shape. Branches whose child counts differ pair only their roots.
    /// </summary>
    internal static void MatchTrees(Entity from, Entity to, Dictionary<Entity, Entity> into)
    {
        into[from] = to;
        if (from.ChildCount == 0 || from.ChildCount != to.ChildCount) return;
        var a = from.Children;
        var b = to.Children;
        for (var i = 0; i < a.Count; i++) MatchTrees(a[i], b[i], into);
    }

    private static void CollectIds(Entity e, List<(Entity, int)> into)
    {
        if (e.TryGet<Authored>(out var authored)) into.Add((e, authored.Id));
        foreach (var child in e.Children) CollectIds(child, into);
    }

    /// <summary>
    /// <paramref name="path"/> as an asset path for a new file: relative to the asset root with forward slashes, no
    /// <c>.</c> or <c>..</c> segments, and <paramref name="extension"/> added when it doesn't end in <c>.json</c>.
    /// </summary>
    /// <exception cref="ArgumentException">Empty, absolute, or leaving the asset folder.</exception>
    internal static string AssetFilePath(string path, string extension)
    {
        var file = (path ?? "").Trim().Replace('\\', '/');
        if (file.Length == 0) throw new ArgumentException("Enter a file name.", nameof(path));
        if (Path.IsPathRooted(file) || file.StartsWith('/')) throw new ArgumentException("Use a path relative to the asset folder.", nameof(path));
        if (file.Split('/').Any(part => part is "" or "." or "..")) throw new ArgumentException("Stay inside the asset folder (no empty, . or .. parts).", nameof(path));
        if (file.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || file.Contains(':')) throw new ArgumentException("The name has characters a file name can't have.", nameof(path));
        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) file += extension;
        return file;
    }

    /// <summary>
    /// After the editor wrote a scene or data file: with hot reload off, reload it now so linked instances and handles
    /// follow (with hot reload on, the watcher does it).
    /// </summary>
    internal void AfterFileSaved(string path)
    {
        var assets = _app.Resources.Get<AssetServer>();
        if (!assets.HotReload) assets.ReloadFile(path);
    }

    /// <summary>
    /// Replaces the world with a scene file to edit: deletes every root entity except the game's
    /// <see cref="Persistent"/> roots (its camera, its UI; not persistent roots that came from a scene file, which are
    /// <see cref="Authored"/>), spawns the scene's top-level entities as roots, marked authored (<see cref="SpawnOptions.Authored"/>), and pauses.
    /// While playing, it first restores the edited world (as <see cref="Stop"/>), so nothing spawned in play is kept. The
    /// scene stays loaded until the next open (D-022). Doesn't ask about unsaved changes; wrap it in
    /// <see cref="ConfirmUnsaved"/> for that.
    /// </summary>
    /// <param name="path">Relative paths resolve against <see cref="Assets.AssetServer.Root"/>.</param>
    public void OpenScene(string path) => Open(path, SpawnOptions.Authored, keepPersistent: true);

    /// <summary>
    /// Restores a session snapshot (<see cref="SceneSaveOptions.Session"/>) written before a reload: like
    /// <see cref="OpenScene"/>, but spawned without <see cref="SpawnOptions.Authored"/>, so each entity comes back authored
    /// exactly when it was, with its id. <see cref="ScenePath"/> is left to the caller.
    /// </summary>
    internal void RestoreSession(string sessionScene, bool dirty)
    {
        Open(sessionScene, SpawnOptions.None, keepPersistent: false); // the session holds the persistent roots too
        SessionId = ReadSessionId(sessionScene);
        if (dirty) MarkDirty();
    }

    /// <summary>
    /// The id of the session world last restored (<see cref="RestoreSession"/>), or null: a new one is written beside
    /// each session snapshot and into its history file, so a history only ever comes back onto the world it was
    /// written with.
    /// </summary>
    internal string? SessionId { get; private set; }

    /// <summary>The side file holding a session snapshot's id.</summary>
    internal static string SessionIdPath(string sessionScene) => sessionScene + ".id";

    private static string? ReadSessionId(string sessionScene)
    {
        try { return File.Exists(SessionIdPath(sessionScene)) ? File.ReadAllText(SessionIdPath(sessionScene)).Trim() : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Writes a session snapshot of the whole world (<see cref="SceneSaveOptions.Session"/>) for <see cref="RestoreSession"/>,
    /// and, with <paramref name="historyPath"/>, the selection and undo history (<see cref="UndoHistoryFile"/>). Authored
    /// entities created since the last save get their ids first, so the history can name them.
    /// </summary>
    internal UndoHistoryFile.Result? SaveSession(string path, string? historyPath = null)
    {
        Authoring.AssignMissingIds(_app.World);
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        var idPath = SessionIdPath(path);
        if (File.Exists(idPath)) File.Delete(idPath); // a failed save leaves no id, so no older history can match
        scenes.Save(_app.World, path, SceneSaveOptions.Session);
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllText(idPath, id);
        if (historyPath == null) return null;
        try
        {
            return UndoHistoryFile.Save(this, _app.World, scenes, historyPath, id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            _log.LogWarning("Editor: the undo history and selection won't survive this reload: {Message}", e.Message);
            return null;
        }
    }

    /// <summary>
    /// Puts back the selection and undo history written by <see cref="SaveSession"/>, after <see cref="RestoreSession"/>,
    /// then deletes the file (it belongs to that one restore). Only a file written with the restored session world
    /// (<see cref="SessionId"/>) is read. Any failure keeps the restored world, drops the history and the selection, and
    /// logs a warning.
    /// </summary>
    internal UndoHistoryFile.Result? RestoreHistory(string historyPath)
    {
        if (!File.Exists(historyPath)) return null;
        try
        {
            return UndoHistoryFile.Restore(this, _app.World, _app.Resources.Get<Scenes.Scenes>(), historyPath, SessionId);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        {
            Undo.Clear();
            Selected = default;
            _log.LogWarning("Editor: the undo history from before the reload couldn't be restored and was dropped: {Message}", e.Message);
            return null;
        }
        finally
        {
            try { File.Delete(historyPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning("Editor: couldn't delete {Path}: {Message}", historyPath, e.Message); }
        }
    }

    private void Open(string path, SpawnOptions options, bool keepPersistent)
    {
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        // Fresh: a cached copy may predate the file (a save, a rename's rewrite, an outside edit). Throws before anything
        // is deleted if the file is bad.
        var handle = scenes.Load(path, fresh: true);
        // Playing: end play properly first, so the world is the edited one again. Otherwise the played world's
        // persistent roots (spawned or changed during play) would survive into the opened scene.
        Stop();
        ResetForOpen(scenes, keepPersistent);
        _openScene = handle;
        var roots = new Entity[scenes.Get(handle).RootCount];
        scenes.SpawnAll(handle, _app.World, roots, default, options);
        MarkSaved();
        _app.NotifyWorldRestored();
    }

    /// <summary>
    /// What opening a scene (or starting a new one) does before the new content (play mode has already ended):
    /// clears the undo history and the selection, deletes every entity (but the <see cref="Persistent"/> roots, with
    /// <paramref name="keepPersistent"/>), releases the previously open scene, and pauses.
    /// </summary>
    private void ResetForOpen(Scenes.Scenes scenes, bool keepPersistent)
    {
        _snapshot = null;
        _kept.Clear();
        if (_sceneState is { } sceneState && _app.Resources.TryGet<SceneManager>(out var manager)) manager.ReleaseState(sceneState);
        _sceneState = null;
        Undo.Clear();
        Undo.Recording = true;
        DeleteAll(_app.World, keepPersistent);
        if (_openScene.IsValid) scenes.Release(_openScene);
        _openScene = default;
        foreach (var prefab in _prefabHandles) scenes.Release(prefab);
        _prefabHandles.Clear();
        Selected = default;
        SelectedAsset = null;
        _app.Time.Paused = true;
        _pausedByEditor = true;
        UpdateScriptsRunning();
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

    /// <summary>
    /// Deletes every root entity with its subtree; with <paramref name="keepPersistent"/>, not the game's own
    /// <see cref="Persistent"/> roots: those that aren't <see cref="Authored"/>. An authored persistent root came from a
    /// scene file, so the next open (or the session) brings its own copy; keeping it would duplicate it.
    /// </summary>
    internal static void DeleteAll(World world, bool keepPersistent = false)
    {
        foreach (var root in CollectRoots(world))
            if (root.IsAlive && !(keepPersistent && IsGamePersistent(root))) root.DeleteTree();
    }

    /// <summary>A root the game spawned to outlive scene changes: <see cref="Persistent"/>, and not from a scene file.</summary>
    internal static bool IsGamePersistent(Entity root) => root.HasTag<Persistent>() && !root.Has<Authored>();
}

/// <summary>An answer to the editor's unsaved-changes prompt.</summary>
internal enum UnsavedChoice
{
    /// <summary>Save the scene, then go on.</summary>
    Save,
    /// <summary>Go on without saving.</summary>
    DontSave,
    /// <summary>Stay.</summary>
    Cancel,
}
