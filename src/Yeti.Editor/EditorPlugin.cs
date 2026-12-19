using Yeti.Client;
using Yeti.Scenes;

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
