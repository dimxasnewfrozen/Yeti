using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Input;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// The editor's ImGui layer: F2, the toolbar, the dock space, the panels, and in the edit view the editor camera,
/// picking, gizmos and shortcuts.
/// </summary>
/// <remarks>
/// The edit view (editor camera, picking, gizmos, all game input captured) is on while edit mode shows and the game is
/// not running: before Play, or while paused. While playing unpaused, the game's cameras and input are back and only
/// the editor windows capture the mouse and keyboard when hovered or focused.
/// </remarks>
internal sealed partial class EditorUi : IImGuiLayer
{
    public const string HierarchyWindow = "Hierarchy", InspectorWindow = "Inspector", StatsWindow = "Stats";

    private readonly App _app;
    private readonly EditorState _state;
    private readonly InputDevices _devices;
    private readonly ImGuiLayers _layers;
    private readonly StatsView _stats;
    private readonly HierarchyPanel _hierarchy;
    private readonly InspectorPanel _inspector;
    private readonly SceneSettingsPanel _sceneSettings;
    private readonly EditorExtensions _extensions;
    private readonly EditorContext _context;
    private readonly EditorKeys _keys;
    private readonly EditorColors _colors;
    private readonly bool _showFileMenu;
    private int _panelsDocked; // extension panels already checked for a dock node
    private readonly string _moveTip, _rotateTip, _scaleTip, _cameraTip, _saveTip; // built once from the key settings
    private readonly string _zoomInKeys, _zoomOutKeys, _zoomResetKeys;
    private readonly EditorPreferences _prefs;
    private readonly float _uiScale;
    private string _zoomLabel = "";
    private float _zoomLabelScale = -1f; // the UiScaling.Current the label was built for
    private readonly UiLayoutTool _uiTool;
    private readonly Yeti.Graphics.Draw _draw;
    private bool _hideScreenDraw; // the game's Draw.Screen (HUD text) in the edit view
    private readonly AssetBrowser _assets;
    private readonly EditorCamera _camera;
    private readonly Picking _picking;
    private readonly Gizmo _gizmo;
    private readonly GridSettings _grid;
    private readonly Placement _placement;
    private readonly SceneClipboard _clipboard;
    private readonly Aligner _aligner;
    private readonly List<Entity> _rootMost = [];
    private readonly UndoStack _undo;
    private readonly EntityLabels _labels;
    private readonly ILogger _log;
    private bool _layoutChecked;
    private readonly List<(string Window, string Partner)> _toDock = [];

    // Box select: a left press on empty space in the view.
    private bool _boxPressed, _boxDragging;
    private Vector2 _boxStart;
    private bool _yDown = true; // 2D: whether world +y points down the screen (top = min y)

    public EditorUi(App app, EditorState state, EditorConfig config, EditorExtensions extensions)
    {
        _app = app;
        _state = state;
        _extensions = extensions;
        _keys = config.Keys;
        _colors = config.Colors;
        _showFileMenu = config.ShowFileMenu;
        _hideScreenDraw = config.HideScreenDrawWhileEditing;
        _moveTip = Tip("Move", _keys.MoveTool);
        _rotateTip = Tip("Rotate", _keys.RotateTool);
        _scaleTip = Tip("Scale", _keys.ScaleTool);
        _saveTip = Tip("Save the scene", _keys.SaveScene) + "\nIts authored entities, not those created by code; the path is relative to the asset root.";
        _editKeys = new EditKeys(_keys);
        _cameraTip = "Editor camera. 2D: middle/right-drag pans, wheel zooms. 3D: right-drag orbits, middle-drag pans, wheel zooms."
            + (_keys.FrameSelection.Key == Key.None ? "" : $" {_keys.FrameSelection} frames the selection.");
        _zoomInKeys = _keys.ZoomIn.ToString();
        _zoomOutKeys = _keys.ZoomOut.ToString();
        _zoomResetKeys = _keys.ZoomReset.ToString();
        _draw = app.Resources.Require<Yeti.Graphics.Draw>("The editor", "It comes from ClientPlugin: add ClientPlugin before EditorPlugin.");
        _grid = state.Grid;
        _undo = state.Undo;
        _devices = app.Resources.Require<InputDevices>("The editor",
            "It comes from Core's InputPlugin: keep DefaultPlugins.Input in AppConfig.DefaultPlugins, or add your own InputPlugin through AppConfig.EarlyPlugins.");
        _layers = app.Resources.Get<ImGuiLayers>();
        _uiScale = config.UiScale > 0 && float.IsFinite(config.UiScale) ? config.UiScale : 1f;
        _prefs = EditorPreferences.Load(config.PreferencesFile, app.CreateLogger<EditorState>());
        SetZoom(_prefs.UiZoom, save: false);
        _log = app.CreateLogger<EditorState>();
        _stats = new StatsView(app);
        var labels = _labels = new EntityLabels(extensions.EntityIcons);
        var assetServer = app.Resources.Require<AssetServer>("The editor",
            "It comes from Core's AssetsPlugin: keep DefaultPlugins.Assets in AppConfig.DefaultPlugins, or add your own AssetsPlugin through AppConfig.EarlyPlugins.");
        if (app.Resources.Contains<Yeti.Graphics.Materials>()) extensions.MaterialTools = new MaterialTools(app, state, _undo, labels);
        var gui = new EditorGui(assetServer, app.World, labels, extensions);
        _context = new EditorContext(app, state, config, gui, _undo, labels);
        _hierarchy = new HierarchyPanel(app, state, _undo, labels, OpenScene);
        _inspector = new InspectorPanel(app, state, _undo, labels, extensions, _context, _prefs, OpenScene, _hierarchy.MakeLocal);
        // Scene Settings is built on the public extension API, like a game's panel; built-in panels come first.
        _sceneSettings = new SceneSettingsPanel(app);
        extensions.Panels.Insert(0, new EditorExtensions.PanelEntry(_sceneSettings, EditorDock.Right) { Open = true });
        RenderingInspectors.Register(extensions, app, _sceneSettings); // MaterialUniforms drawer, surface shader fields, Lighting panel
        extensions.AddFieldDrawer<Surfaces.SurfaceMaterial>(static (EditorGui gui, string label, ref Surfaces.SurfaceMaterial surface) =>
        {
            var number = (int)surface.Id;
            if (!gui.IntField(label, ref number, 0.05f, 0, ushort.MaxValue)) return false;
            surface.Id = (ushort)number;
            return true;
        });
        AnimationParametersUi.Register(extensions); // AnimationParameters as a compact list
        extensions.AddPanel(new ProfilerPanel(app), EditorDock.Bottom, open: false); // Window > Profiler
        state.AnimationGraph = new AnimationGraphPanel(app);
        extensions.AddPanel(state.AnimationGraph, EditorDock.Floating, open: false);
        state.AnimationGraph.Changed = state.MarkDirty;
        extensions.AddSaveHook(state.AnimationGraph.SaveAll);
        extensions.AddSaveHook(_ => _inspector.SaveAssets());
        state.SceneSaving += _ =>
        {
            foreach (var save in extensions.SaveHooks) save(_context);
        };
        extensions.AddPanel(Controls = new InputPanel(app), EditorDock.Right, open: false); // Window > Input
        if (state.Navigation is { } nav)
        {
            extensions.AddPanel(nav, EditorDock.Right, open: false);
            extensions.AddUpdate(nav.Update);
        }
        _assets = new AssetBrowser(app, state, OpenScene, _prefs);
        extensions.AddMenuItem("Edit/Drop to Ground", _ => DropToGround(), _keys.DropToGround, static c => c.Viewport.Is3D && c.State.Selected.IsAlive,
            "Puts each selected object on what is under it: terrain, a floor, a model. One that is under the ground comes up.");
        extensions.AddCreateItem("Empty Entity", static (c, at) => c.Viewport.Is3D ? c.App.World.CreateEntity(new Name("Entity"), new Transform3D(at))
            : c.App.World.CreateEntity(new Name("Entity"), new Transform2D(new Vector2(at.X, at.Y))),
            "An object with only a place: to put others under, or components on.");
        extensions.Importer = _importer = new AssetImporter(app, state, extensions) { Copied = _assets.MarkDirty };
        _hierarchy.PlaceAsset = PlaceAsset;
        _hierarchy.CreateItems = DrawCreateItems;
        _platform = app.Resources.TryGet<Yeti.Backend.IPlatform>(out var platform) ? platform : null;
        _camera = new EditorCamera(app, config);
        _picking = new Picking(app);
        _gizmo = new Gizmo(_grid, _undo, config);
        _placement = new Placement(app, state, _undo, _grid, _picking, _log);
        _uiTool = new UiLayoutTool(app, state, _undo, _grid, labels);
        // The game's UI keeps to what the panels leave free, or its corners would be under them.
        if (app.Resources.TryGet<Yeti.UI.UiFrame>(out var uiFrame))
            uiFrame.Area = () => _state.EditMode && DockBuilder.CentralRect(_dockSpace) is { } free ? new Rect(free.Min.X, free.Min.Y, free.Size.X, free.Size.Y) : null;
        _clipboard = new SceneClipboard(app, state, _undo, labels, _grid, _log);
        _aligner = new Aligner(state, labels, _gizmo, _picking);
    }

    /// <summary>The game's controls (Window &gt; Input).</summary>
    internal InputPanel Controls { get; }

    private readonly AssetImporter _importer;
    private readonly Yeti.Backend.IPlatform? _platform;

    /// <summary>Places a file dropped on the hierarchy: under <paramref name="parent"/>, or in the middle of the view.</summary>
    private void PlaceAsset(string path, Entity parent)
    {
        var is3D = parent.IsAlive && parent.Has<Transform2D>() ? false : parent.IsAlive && parent.Has<Transform3D>() || _camera.Is3D;
        _placement.PlaceAt(path, is3D, MiddleOfView(), parent);
        if (_placement.LastError is { } error) _context.Status = error;
    }

    /// <summary>The Create menu's entries, for the Hierarchy's + button.</summary>
    private void DrawCreateItems() => DrawExtensionItems("Create");

    private const string MissingDialog = "Add Packages First?";
    private EditorExtensions.CreateEntry? _askCreate;
    private bool _openAskCreate;

    /// <summary>
    /// Creates a starting point in the middle of the view, on what is there; asks first when the project lacks packages it needs.
    /// </summary>
    internal void Create(EditorExtensions.CreateEntry entry)
    {
        if (entry.Packages?.Invoke(_camera.Is3D) is { } needed && _extensions.CreateHost?.Missing(needed) != null)
        {
            _askCreate = entry;
            _openAskCreate = true;
            return;
        }
        CreateAt(entry, MiddleOfView());
    }

    /// <summary>What is in the middle of the part of the view that no panel covers: where new objects go.</summary>
    internal Vector3 MiddleOfView()
    {
        var view = _camera.View;
        var middle = WindowMiddle(view) + FreeCentre(view);
        var at = _placement.PlacementPoint(in view, _camera.Is3D, middle, _grid.Snap);
        // Looking over the ground, the middle of the view is far away: then on the ground under what the view is about.
        if (!_camera.Is3D || Vector3.Distance(view.Position, at) < _camera.Distance3D * 3f) return at;
        var about = _camera.Pivot3D;
        return _picking.Surface(about + new Vector3(0, 0.5f, 0), -Vector3.UnitY, 1000f, default, out var ground)
            || _picking.Surface(about with { Y = about.Y + 1000f }, -Vector3.UnitY, 2000f, default, out ground) ? ground : at;
    }

    private static Vector2 WindowMiddle(in Yeti.Graphics.CameraView view) =>
        new Vector2(view.ViewportX, view.ViewportY) + new Vector2(view.ViewportWidth, view.ViewportHeight) * 0.5f;

    /// <summary>How far the middle of what no panel covers is from the window's.</summary>
    private Vector2 FreeCentre(in Yeti.Graphics.CameraView view) =>
        DockBuilder.CentralRect(_dockSpace) is { } free && view.ViewportWidth > 0 ? free.Min + free.Size * 0.5f - WindowMiddle(view) : Vector2.Zero;

    /// <summary>Creates a starting point at a place in the world, as one undo step, and selects it.</summary>
    internal Entity CreateAt(EditorExtensions.CreateEntry entry, Vector3 at)
    {
        Entity created = default;
        _undo.AsOne(() =>
        {
            _context.Status = "";
            created = entry.Create(_context, at);
            if (!created.IsAlive) return;
            Authoring.MarkNew(created);
            _undo.Execute(SubtreeCommand.Created(created));
        });
        if (!created.IsAlive) return default;
        _state.Selected = created;
        if (_context.Status.Length == 0) _context.Status = "Created " + _labels.Label(created);
        return created;
    }

    private void DrawMissingPackages()
    {
        if (_openAskCreate)
        {
            _openAskCreate = false;
            ImGui.OpenPopup(MissingDialog);
        }
        if (_askCreate is not { } entry || !ImGui.BeginPopupModal(MissingDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;
        var needed = entry.Packages!(_camera.Is3D);
        var name = entry.Name[(entry.Name.LastIndexOf('/') + 1)..];
        ImGui.TextUnformatted($"{name} needs {_extensions.CreateHost?.Missing(needed) ?? "nothing more"}, which this project doesn't have yet.");
        Ui.Dim("Adding it changes the project's files, then builds and reloads the game. After that the object is created.");
        var width = new Vector2(UiScaling.Px(140), 0);
        if (ImGui.Button("Add and Create", width))
        {
            ImGui.CloseCurrentPopup();
            _askCreate = null;
            _extensions.CreateHost?.AddThenCreate(needed, entry.Name);
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", width) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            ImGui.CloseCurrentPopup();
            _askCreate = null;
        }
        ImGui.EndPopup();
    }

    /// <summary>Files dropped on the window from outside are copied into the folder the Assets panel shows.</summary>
    private void TakeDroppedFiles()
    {
        if (_platform is { DroppedFiles.Count: > 0 } platform) _assets.Import([.. platform.DroppedFiles.Select(static f => f.Path)]);
    }

    // For test support (InternalsVisibleTo: tests/Yeti.Editor.Checks), which drives the tools directly.
    internal EditorContext Context => _context;
    internal EditorCamera Camera => _camera;
    internal Placement PlacementTool => _placement;
    internal Gizmo GizmoTool => _gizmo;
    internal SceneClipboard Clipboard => _clipboard;
    internal Aligner Aligner => _aligner;
    internal HierarchyPanel Hierarchy => _hierarchy;
    internal UiLayoutTool UiTool => _uiTool;
    internal SceneSettingsPanel SceneSettings => _sceneSettings;
    internal Picking Picking => _picking;
    internal EntityLabels Labels => _labels;
    internal GridSettings Grid => _grid;
    internal UndoStack History => _undo;
    internal InspectorPanel Inspector => _inspector;
    internal AssetBrowser AssetBrowser => _assets;

    public void Draw()
    {
        var io = ImGui.GetIO();
        _state.ResolveSelection(_undo); // follows entities recreated by undo, drops deleted ones
        _grid.Visible3D = false;

        if (!io.WantTextInput && Pressed(_keys.ToggleEditMode, repeat: false))
            _state.EditMode = !_state.EditMode;
        _context.IsEditView = _state.ShowsEditView;
        _context.CaptureViewport = false; // a viewport tool claims it again in its update this frame
        var updates = _extensions.Updates;
        for (var i = 0; i < updates.Count; i++) updates[i](_context);

        _layers.HideOverlay = _state.EditMode;
        if (!_state.EditMode)
        {
            _draw.SuppressScreen = false;
            _layers.CaptureInput = false;
            _camera.Release();
            _drawnFrames = 0; // coming back keeps the front tabs, as opening does
            return;
        }

        DrawToolbar();
        // After the toolbar, so Play/Stop/Pause clicked this frame take effect this frame (no stale edit view).
        var editView = _state.ShowsEditView;
        _context.IsEditView = editView;
        if (_app.Resources.TryGet<Yeti.Graphics.Particles>(out var particles)) particles.MovesWhilePaused = !_state.IsPlaying && _playEffects;
        _layers.CaptureInput = editView; // clicks, keys and pads in the scene drive the editor, not the game
        // Client hook (internal): the game's immediate Draw.Screen isn't replayed in the edit view; UI canvases stay.
        _draw.SuppressScreen = editView && _hideScreenDraw;
        DrawDockSpace();
        Ui.KeepTabs = _drawnFrames < 3; // the first frames after the editor opens
        _drawnFrames++;
        Ui.Front = _drawnFrames == SettlesAt ? _front : null;
        _hierarchy.Draw();
        _inspector.Draw();
        _assets.Draw();
        if (Ui.BeginWindow(StatsWindow)) _stats.Draw();
        ImGui.End();
        DrawPanels();
        FocusDefaultTabs();
        KeepFrontTabs();
        DockNewWindows();
        DrawUnsavedPrompt();
        DrawSceneFileDialog();
        TakeDroppedFiles();
        _importer.Draw();
        DrawMissingPackages();
        if (_placement.LastError is { } placeError && placeError != _shownPlaceError) _context.Status = _shownPlaceError = placeError;

        // While the game runs, its keys are its own unless an editor window has focus.
        var keyboardFree = !io.WantTextInput;
        if (keyboardFree && (editView || ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow))) Shortcuts(io, editView);
        else _context.Viewport.Hovered = false;
        if (editView) UpdateScene(io, keyboardFree);
        else
        {
            _camera.Release();
            _placement.Cancel();
        }

        if (!ImGui.IsAnyItemActive() && !_gizmo.Dragging && !_uiTool.Dragging) _undo.CloseMerge();
    }

    /// <summary>The editor camera, grid, placement, gizmo, picking and box select over the scene.</summary>
    private void UpdateScene(ImGuiIOPtr io, bool keyboardFree)
    {
        var selected = _state.Selected;
        _camera.Follow(selected);
        _camera.FreeCentre = FreeCentre(_camera.View);
        _camera.Apply();
        var view = _camera.View;
        var is3D = _camera.Is3D;
        var hovered = !io.WantCaptureMouse; // over the scene, not over an editor window
        _camera.Control(hovered);
        if (keyboardFree && selected.IsAlive && Pressed(_keys.FrameSelection)) _camera.Frame(selected);
        _context.Viewport.View = view;
        _context.Viewport.Hovered = hovered;

        if (is3D)
        {
            _grid.Visible3D = true; // recorded next Update, depth-tested
            _grid.View3D = view;
            _grid.Target3D = _camera.Pivot3D;
            _grid.Distance3D = _camera.Distance3D;
        }
        else
        {
            _yDown = view.WorldToScreen(Vector2.UnitY).Y >= view.WorldToScreen(Vector2.Zero).Y;
            _grid.Draw2D(in view);
        }

        // An asset dragged from the browser: over the view means no editor window under the cursor (the mouse is held
        // by the drag, so WantCaptureMouse stays set).
        var overView = !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        if (_extensions.MaterialTools?.UpdateDrop(in view, is3D, overView, _picking) != true) _placement.Update(in view, is3D, overView);

        DrawSelection(in view, is3D);
        var gizmos = _extensions.Gizmos;
        for (var i = 0; i < gizmos.Count; i++) gizmos[i].Draw(_context);
        // A viewport tool (the tile painter) that captures the viewport owns the left mouse button this frame.
        if (_context.CaptureViewport) return;
        _state.RootMost(_rootMost, _labels);
        _gizmo.Update(in view, is3D, _rootMost, _state.Selected, hovered);
        // Game UI is screen space and drawn over the world: its rect gizmo and picking come before world picking.
        _uiTool.Update(io, hovered && !_gizmo.Busy);
        BoxSelect(in view, io, hovered && !_uiTool.Busy, is3D);
    }

    /// <summary>
    /// Left click: an entity under the cursor is selected (Ctrl toggles it, Shift adds it); a game UI element under the
    /// cursor wins over the world, and a plain click on one also starts moving it. A press on empty space
    /// starts a box: dragging selects every entity whose origin (or 2D bounds centre) is inside, adding with Ctrl or
    /// Shift; a plain click on empty space clears the selection.
    /// </summary>
    private void BoxSelect(in Yeti.Graphics.CameraView view, ImGuiIOPtr io, bool hovered, bool is3D)
    {
        if (hovered && !_gizmo.Busy && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            var ui = _uiTool.Pick(io.MousePos);
            var hit = ui.IsAlive ? ui : is3D ? _picking.Pick3D(in view, io.MousePos) : _picking.Pick2D(in view, io.MousePos);
            hit = Authoring.Selectable(hit, _state.Selected); // the whole prefab instance first, then the part clicked
            if (hit.IsAlive)
            {
                if (io.KeyCtrl) _state.ToggleSelection(hit);
                else if (io.KeyShift) _state.AddToSelection(hit);
                else if (!_state.IsSelected(hit) || _state.Selection.Count == 1) _state.Selected = hit;
                else _state.AddToSelection(hit); // clicking a member of a selection makes it active
                if (ui.IsAlive && !io.KeyCtrl && !io.KeyShift) _uiTool.BeginMove(ui, io.MousePos);
            }
            else
            {
                _boxPressed = true;
                _boxStart = io.MousePos;
            }
        }
        if (!_boxPressed) return;
        if (ImGui.IsMouseDragging(ImGuiMouseButton.Left, UiScaling.Px(4f))) _boxDragging = true;
        var lo = Vector2.Min(_boxStart, io.MousePos);
        var hi = Vector2.Max(_boxStart, io.MousePos);
        if (_boxDragging)
        {
            var dl = ImGui.GetForegroundDrawList();
            dl.AddRectFilled(lo, hi, EditorGui.ToU32(_colors.BoxSelectFill));
            dl.AddRect(lo, hi, EditorGui.ToU32(_colors.BoxSelectOutline), 0f, ImDrawFlags.None, UiScaling.Px(1f));
        }
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left)) return;
        var add = io.KeyCtrl || io.KeyShift;
        if (_boxDragging)
        {
            if (!add) _state.Selected = default;
            _picking.InBox(in view, lo, hi, is3D, _boxHits);
            foreach (var e in _boxHits)
                if (!_state.IsFixed(e, _labels)) _state.AddToSelection(e);
        }
        else if (!add) _state.Selected = default;
        _boxPressed = _boxDragging = false;
    }

    private readonly List<Entity> _boxHits = [];

    private bool _playEffects = true; // View > Moving Effects

    /// <summary>Outlines every selected entity (2D bounds; 3D origin markers), the active one brighter.</summary>
    private void DrawSelection(in Yeti.Graphics.CameraView view, bool is3D)
    {
        var dl = ImGui.GetBackgroundDrawList();
        foreach (var e in _state.Selection)
        {
            if (!e.IsAlive) continue;
            var col = EditorGui.ToU32(e == _state.Selected ? _colors.ActiveSelection : _colors.Selection);
            if (is3D)
            {
                if (e.TryGet<WorldMatrix>(out var m) && view.TryWorldToScreen(m.Value.Translation, out var s))
                    dl.AddCircle(s, UiScaling.Px(6f), col, 16, UiScaling.Px(2f));
                continue;
            }
            if (!_picking.Shape2D(e, out var shape))
            {
                if (e.TryGet<WorldMatrix>(out var m)) dl.AddCircle(view.WorldToScreen(new Vector2(m.Value.M41, m.Value.M42)), UiScaling.Px(5f), col, 12, UiScaling.Px(1.5f));
                continue;
            }
            if (shape.Radius > 0)
            {
                dl.AddCircle(view.WorldToScreen(shape.Center), shape.Radius * view.Zoom, col, 48, UiScaling.Px(1.5f));
                continue;
            }
            dl.AddQuad(view.WorldToScreen(shape.Corner(0)), view.WorldToScreen(shape.Corner(1)),
                view.WorldToScreen(shape.Corner(3)), view.WorldToScreen(shape.Corner(2)), col, UiScaling.Px(1.5f));
        }
    }

    /// <summary>The editor's shortcuts (<see cref="EditorConfig.Keys"/>) and the extension menu items' shortcuts.</summary>
    private void Shortcuts(ImGuiIOPtr io, bool editView)
    {
        if (Pressed(_keys.Undo)) Undo();
        else if (Pressed(_keys.Redo) || Pressed(_keys.RedoAlternate)) Redo();
        else if (Pressed(_keys.Duplicate)) _hierarchy.DuplicateSelected();
        else if (Pressed(_keys.Copy)) Copy();
        else if (Pressed(_keys.Cut)) Cut();
        else if (editView && !io.WantCaptureMouse && Pressed(_keys.PasteAtCursor)) Paste(atCursor: true);
        else if (Pressed(_keys.Paste) || Pressed(_keys.PasteAtCursor)) Paste(atCursor: false);
        else if (Pressed(_keys.Delete)) _hierarchy.DeleteSelected();
        else if (Pressed(_keys.ZoomIn)) SetZoom(_prefs.UiZoom + EditorPreferences.ZoomStep);
        else if (Pressed(_keys.ZoomOut)) SetZoom(_prefs.UiZoom - EditorPreferences.ZoomStep);
        else if (Pressed(_keys.ZoomReset, repeat: false)) SetZoom(1f);
        else if (_showFileMenu && Pressed(_keys.SaveScene, repeat: false)) Save(); // a host with its own File menu binds it itself

        var items = _extensions.MenuItems;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (Pressed(item.Shortcut, repeat: false) && (item.Enabled == null || item.Enabled(_context))) item.OnClick(_context);
        }

        if (!editView || _gizmo.Dragging || _context.CaptureViewport) return;
        if (Pressed(_keys.MoveTool)) _gizmo.Mode = GizmoMode.Move;
        if (Pressed(_keys.RotateTool)) _gizmo.Mode = GizmoMode.Rotate;
        if (Pressed(_keys.ScaleTool)) _gizmo.Mode = GizmoMode.Scale;
    }

    /// <summary>
    /// Whether <paramref name="shortcut"/> was pressed this frame with exactly its modifiers. Keys the UI library knows
    /// go through it (key repeat while held, if <paramref name="repeat"/>); others through <see cref="InputDevices"/>.
    /// </summary>
    private bool Pressed(EditorShortcut shortcut, bool repeat = true)
    {
        if (shortcut.Key == Key.None) return false;
        var io = ImGui.GetIO();
        if (io.KeyCtrl != shortcut.Ctrl || io.KeyShift != shortcut.Shift || io.KeyAlt != shortcut.Alt) return false;
        var key = ToImGuiKey(shortcut.Key);
        return key != ImGuiKey.None ? ImGui.IsKeyPressed(key, repeat) : _devices.WasKeyPressed(shortcut.Key);
    }

    /// <summary>Whether a host's shortcut (<see cref="EditorKeys.RebuildAndReload"/>, ...) was pressed this frame, without key repeat.</summary>
    internal bool ShortcutPressed(EditorShortcut shortcut) => Pressed(shortcut, repeat: false);

    private static ImGuiKey ToImGuiKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => ImGuiKey.A + (key - Key.A),
        >= Key.Zero and <= Key.Nine => ImGuiKey._0 + (key - Key.Zero),
        >= Key.F1 and <= Key.F12 => ImGuiKey.F1 + (key - Key.F1),
        >= Key.Keypad0 and <= Key.Keypad9 => ImGuiKey.Keypad0 + (key - Key.Keypad0),
        Key.Delete => ImGuiKey.Delete,
        Key.Minus => ImGuiKey.Minus,
        Key.Equal => ImGuiKey.Equal,
        Key.KeypadAdd => ImGuiKey.KeypadAdd,
        Key.KeypadSubtract => ImGuiKey.KeypadSubtract,
        Key.Backspace => ImGuiKey.Backspace,
        Key.Insert => ImGuiKey.Insert,
        Key.Space => ImGuiKey.Space,
        Key.Enter => ImGuiKey.Enter,
        Key.Escape => ImGuiKey.Escape,
        Key.Tab => ImGuiKey.Tab,
        Key.Home => ImGuiKey.Home,
        Key.End => ImGuiKey.End,
        Key.PageUp => ImGuiKey.PageUp,
        Key.PageDown => ImGuiKey.PageDown,
        Key.Left => ImGuiKey.LeftArrow,
        Key.Right => ImGuiKey.RightArrow,
        Key.Up => ImGuiKey.UpArrow,
        Key.Down => ImGuiKey.DownArrow,
        _ => ImGuiKey.None,
    };

    private void Copy()
    {
        var n = _clipboard.Copy();
        _context.Status = n > 0 ? $"Copied {n}" : "Nothing to copy";
    }

    private void Cut()
    {
        var n = _clipboard.Copy();
        if (n > 0) _hierarchy.DeleteSelected();
        _context.Status = n > 0 ? $"Cut {n}" : "Nothing to cut";
    }

    /// <summary>Ctrl+V: the originals' places offset by one grid step; Ctrl+Shift+V over the view: centred on the cursor.</summary>
    private void Paste(bool atCursor)
    {
        Vector3? at = null;
        if (atCursor)
            at = _placement.PlacementPoint(_camera.View, _camera.Is3D, ImGui.GetIO().MousePos, _grid.Snap);
        var pasted = _clipboard.Paste(at, _camera.Is3D);
        _context.Status = pasted != null ? $"Pasted {pasted.Count}" : "The clipboard holds no scene";
    }

    private void Undo() => _context.Status = _undo.Undo() ? "Undo" : "Nothing to undo";
    private void Redo() => _context.Status = _undo.Redo() ? "Redo" : "Nothing to redo";

    /// <summary>Sets the editor UI zoom (clamped, in steps), applies it from the next frame and saves it.</summary>
    private void SetZoom(float zoom, bool save = true)
    {
        zoom = EditorPreferences.ClampZoom(zoom);
        var changed = zoom != _prefs.UiZoom;
        _prefs.UiZoom = zoom;
        _layers.Scale = _uiScale * zoom; // the overlay rebuilds fonts and style before its next frame
        _zoomLabelScale = -1f;
        if (!save || !changed) return;
        _prefs.Save();
        _context.Status = $"Zoom {zoom * 100:0}%";
    }

    /// <summary>The extension panels that are open, each in its own window with a close button.</summary>
    private void DrawPanels()
    {
        var panels = _extensions.Panels;
        for (var i = 0; i < panels.Count; i++)
        {
            var p = panels[i];
            if (!p.Open) continue;
            if (p.Dock == EditorDock.Floating)
            {
                ImGui.SetNextWindowSize(new Vector2(960, 560) * UiScaling.Current, ImGuiCond.FirstUseEver);
                // Over the view: the hierarchy beside it stays in reach.
                ImGui.SetNextWindowPos(ImGui.GetMainViewport().WorkPos + ImGui.GetMainViewport().WorkSize * new Vector2(0.21f, 0.06f), ImGuiCond.FirstUseEver);
            }
            _context.Gui.LeftLabels = p.LeftLabels;
            if (Ui.BeginWindow(p.Panel.Title, ref p.Open)) p.Panel.Draw(_context);
            ImGui.End();
            _context.Gui.LeftLabels = false;
        }
    }

    /// <summary>Opens a scene to edit (callers ask about unsaved changes first, through <see cref="EditorState.ConfirmUnsaved"/>).</summary>
    private void OpenScene(string path)
    {
        _state.ScenePath = path;
        Try(() => { _state.OpenScene(path); return $"Opened {path}"; });
    }

    /// <summary>Saves the edited scene (toolbar Save).</summary>
    internal void Save()
    {
        Try(() => { _state.SaveScene(_state.ScenePath); return $"Saved {_state.ScenePath}"; });
        _assets.MarkDirty();
    }

    private string? _shownPlaceError;
    private bool _unsavedOpen;

    /// <summary>The Save / Don't Save / Cancel prompt while <see cref="EditorState.PendingUnsavedAction"/> is set.</summary>
    private void DrawUnsavedPrompt()
    {
        const string title = "Unsaved Changes";
        if (_state.PendingUnsavedAction is not { } action)
        {
            _unsavedOpen = false;
            return;
        }
        if (!_unsavedOpen)
        {
            _unsavedOpen = true;
            ImGui.OpenPopup(title);
        }
        if (!ImGui.BeginPopupModal(title, ImGuiWindowFlags.AlwaysAutoResize))
        {
            _state.ResolveUnsaved(UnsavedChoice.Cancel); // closed some other way
            return;
        }
        ImGui.TextUnformatted($"{_state.ScenePath} has unsaved changes.");
        ImGui.TextUnformatted($"Save them before you {action}?");
        var width = UiScaling.Px(110);
        if (ImGui.Button("Save", new Vector2(width, 0))) Resolve(UnsavedChoice.Save);
        ImGui.SameLine();
        if (ImGui.Button("Don't Save", new Vector2(width, 0))) Resolve(UnsavedChoice.DontSave);
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(width, 0)) || ImGui.IsKeyPressed(ImGuiKey.Escape)) Resolve(UnsavedChoice.Cancel);
        ImGui.EndPopup();

        void Resolve(UnsavedChoice choice)
        {
            ImGui.CloseCurrentPopup();
            _unsavedOpen = false;
            _state.ResolveUnsaved(choice);
            if (choice == UnsavedChoice.Save) _assets.MarkDirty();
        }
    }

    private void Try(Func<string> action)
    {
        try { _context.Status = action(); }
        catch (Exception e)
        {
            _context.Status = e.Message;
            _log.LogWarning("Editor: {Message}", e.Message);
        }
    }

    private uint _dockSpace;

    private void DrawDockSpace()
    {
        var viewport = ImGui.GetMainViewport();
        var id = _dockSpace = ImGui.GetID("YetiEditorDockSpace");
        if (!_layoutChecked)
        {
            _layoutChecked = true;
            if (DockBuilder.GetNode(id) == IntPtr.Zero)
            {
                BuildDefaultLayout(id, viewport.WorkSize);
                _panelsDocked = _extensions.Panels.Count;
            }
            else
            {
                // A stale imgui.ini (from before a window existed, or with it left floating): dock each editor window
                // without a saved dock node next to its default partner.
                foreach (var (window, partner) in DefaultPartners)
                    if (DockBuilder.SavedDockId(window) == 0) _toDock.Add((window, partner));
            }
        }
        // Extension panels the layout doesn't know yet (registered later, or missing from imgui.ini): dock them once.
        var panels = _extensions.Panels;
        for (; _panelsDocked < panels.Count; _panelsDocked++)
        {
            var p = panels[_panelsDocked];
            if (PartnerOf(p.Dock) is { } partner && DockBuilder.SavedDockId(p.Panel.Title) == 0) _toDock.Add((p.Panel.Title, partner));
        }
        ImGui.DockSpaceOverViewport(id, viewport, ImGuiDockNodeFlags.PassthruCentralNode);
    }

    /// <summary>The built-in window a panel docked at <paramref name="dock"/> shares a node with; null for floating.</summary>
    private static string? PartnerOf(EditorDock dock) => dock switch
    {
        EditorDock.Right => InspectorWindow,
        EditorDock.Left => HierarchyWindow,
        EditorDock.Bottom => AssetBrowser.Window,
        _ => null,
    };

    /// <summary>Each editor window with the window it shares a node with in the default layout.</summary>
    private static readonly (string Window, string Partner)[] DefaultPartners =
    [
        (HierarchyWindow, StatsWindow), (StatsWindow, HierarchyWindow),
        (InspectorWindow, AssetBrowser.Window), (AssetBrowser.Window, StatsWindow),
    ];

    /// <summary>Docks windows imgui.ini had no dock node for into their partner's node (they move on the next frame).</summary>
    private void DockNewWindows()
    {
        for (var i = _toDock.Count - 1; i >= 0; i--)
        {
            var (window, partner) = _toDock[i];
            ImGui.Begin(partner); // appends to the window drawn this frame, just to read its dock node
            var node = ImGui.GetWindowDockID();
            ImGui.End();
            if (node != 0) DockBuilder.DockWindow(window, node);
            _toDock.RemoveAt(i); // one try: a partner that is itself floating leaves the window as it is
        }
    }

    private const int SettlesAt = 8; // frames: a fresh layout has chosen its tabs by then
    private readonly List<string> _front = [];

    /// <summary>Whether the panels are in place. Dialogs that open by themselves wait for it.</summary>
    internal bool Settled => _drawnFrames > SettlesAt && _front.Count == 0;

    /// <summary>
    /// Once after opening, focuses the panels that show, one a frame. The UI library gives the focus back to the last focused window
    /// when a dialog or menu closes; without this it would be the last panel ever made, whose tab then covers the one in use.
    /// </summary>
    private void KeepFrontTabs()
    {
        if (_drawnFrames <= SettlesAt || _front.Count == 0) return;
        ImGui.SetWindowFocus(_front[^1]);
        _front.RemoveAt(_front.Count - 1);
        if (_front.Count == 0) ImGui.SetWindowFocus(null);
    }

    private int _focusDefaults;
    private long _drawnFrames;

    /// <summary>With a fresh layout: brings the Inspector and Assets tabs to the front of their nodes.</summary>
    private void FocusDefaultTabs()
    {
        if (_focusDefaults == 0) return;
        switch (--_focusDefaults) // one a frame: the tab bar takes the window that has the focus when it is drawn
        {
            case 2: ImGui.SetWindowFocus(AssetBrowser.Window); break;
            case 1: ImGui.SetWindowFocus(InspectorWindow); break;
            case 0: ImGui.SetWindowFocus(null); break;
        }
    }

    /// <summary>
    /// Hierarchy on the left and Inspector on the right, both as high as the window; Assets and Stats along the bottom;
    /// the scene in the middle. The layout file keeps later changes.
    /// </summary>
    private void BuildDefaultLayout(uint id, Vector2 size)
    {
        DockBuilder.RemoveNode(id);
        _ = DockBuilder.AddNode(id, DockBuilder.DockSpaceFlag | (int)ImGuiDockNodeFlags.PassthruCentralNode);
        DockBuilder.SetNodeSize(id, size);
        DockBuilder.SplitNode(id, DockBuilder.DirRight, 0.25f, out var right, out var rest);
        DockBuilder.SplitNode(rest, DockBuilder.DirDown, 0.27f, out var bottom, out var top);
        DockBuilder.SplitNode(top, DockBuilder.DirLeft, 0.27f, out var left, out _);
        DockBuilder.DockWindow(HierarchyWindow, left);
        DockBuilder.DockWindow(InspectorWindow, right);
        DockBuilder.DockWindow(AssetBrowser.Window, bottom);
        DockBuilder.DockWindow(StatsWindow, bottom);
        foreach (var p in _extensions.Panels) // Scene Settings and the game's panels: tabs next to their partner
        {
            var node = p.Dock switch { EditorDock.Right => right, EditorDock.Left => left, EditorDock.Bottom => bottom, _ => 0u };
            if (node != 0) DockBuilder.DockWindow(p.Panel.Title, node);
        }
        _focusDefaults = 5; // once the windows have joined their nodes
        DockBuilder.Finish(id);
    }
}
