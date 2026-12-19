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
    private readonly string _moveTip, _rotateTip, _scaleTip, _cameraTip, _gameViewHint; // built once from the key settings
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
        _moveTip = _keys.MoveTool.ToString();
        _rotateTip = _keys.RotateTool.ToString();
        _scaleTip = _keys.ScaleTool.ToString();
        _cameraTip = "Editor camera. 2D: middle/right-drag pans, wheel zooms. 3D: right-drag orbits, middle-drag pans, wheel zooms."
            + (_keys.FrameSelection.Key == Key.None ? "" : $" {_keys.FrameSelection} frames the selection.");
        _gameViewHint = _keys.ToggleEditMode.Key == Key.None ? "" : $"{_keys.ToggleEditMode}: game view";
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
        var labels = _labels = new EntityLabels();
        var assetServer = app.Resources.Require<AssetServer>("The editor",
            "It comes from Core's AssetsPlugin: keep DefaultPlugins.Assets in AppConfig.DefaultPlugins, or add your own AssetsPlugin through AppConfig.EarlyPlugins.");
        var gui = new EditorGui(assetServer, app.World, labels, extensions);
        _context = new EditorContext(app, state, config, gui, _undo, labels);
        _hierarchy = new HierarchyPanel(app, state, _undo, labels, OpenScene);
        _inspector = new InspectorPanel(app, state, _undo, labels, extensions, _context, _prefs, OpenScene, _hierarchy.MakeLocal);
        // Scene Settings is built on the public extension API, like a game's panel; built-in panels come first.
        _sceneSettings = new SceneSettingsPanel(app);
        extensions.Panels.Insert(0, new EditorExtensions.PanelEntry(_sceneSettings, EditorDock.Right) { Open = true });
        RenderingInspectors.Register(extensions); // MaterialUniforms drawer, surface shader fields, Lighting panel
        AnimationParametersUi.Register(extensions); // AnimationParameters as a compact list
        extensions.AddPanel(new ProfilerPanel(app), EditorDock.Bottom, open: false); // M18 phase B: Window > Profiler
        state.AnimationGraph = new AnimationGraphPanel(app);
        extensions.AddPanel(state.AnimationGraph, EditorDock.Floating, open: false);
        if (state.Navigation is { } nav)
        {
            extensions.AddPanel(nav, EditorDock.Right, open: false);
            extensions.AddUpdate(nav.Update);
        }
        _assets = new AssetBrowser(app, state, OpenScene, _prefs);
        _camera = new EditorCamera(app, config);
        _picking = new Picking(app);
        _gizmo = new Gizmo(_grid, _undo, config);
        _placement = new Placement(app, state, _undo, _grid, _picking, _log);
        _uiTool = new UiLayoutTool(app, state, _undo, _grid, labels);
        _clipboard = new SceneClipboard(app, state, _undo, labels, _grid, _log);
        _aligner = new Aligner(state, labels, _gizmo, _picking);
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
        _context.IsEditView = _state.EditMode && (!_state.IsPlaying || _app.Time.Paused);
        _context.CaptureViewport = false; // a viewport tool claims it again in its update this frame
        var updates = _extensions.Updates;
        for (var i = 0; i < updates.Count; i++) updates[i](_context);

        _layers.HideOverlay = _state.EditMode;
        if (!_state.EditMode)
        {
            _draw.SuppressScreen = false;
            _layers.CaptureInput = false;
            _camera.Release();
            return;
        }

        DrawToolbar();
        // After the toolbar, so Play/Stop/Pause clicked this frame take effect this frame (no stale edit view).
        var editView = _state.EditMode && (!_state.IsPlaying || _app.Time.Paused);
        _context.IsEditView = editView;
        _layers.CaptureInput = editView; // clicks, keys and pads in the scene drive the editor, not the game
        // Client hook (internal): the game's immediate Draw.Screen isn't replayed in the edit view; UI canvases stay.
        _draw.SuppressScreen = editView && _hideScreenDraw;
        DrawDockSpace();
        _hierarchy.Draw();
        _inspector.Draw();
        _assets.Draw();
        if (ImGui.Begin(StatsWindow)) _stats.Draw();
        ImGui.End();
        DrawPanels();
        DockNewWindows();
        DrawUnsavedPrompt();
        DrawSceneFileDialog();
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
        _placement.Update(in view, is3D, overView);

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
            hit = Authoring.Selectable(hit); // linked content is read-only: a click selects its instance root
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
                if (!_state.IsReadOnly(e, _labels)) _state.AddToSelection(e);
        }
        else if (!add) _state.Selected = default;
        _boxPressed = _boxDragging = false;
    }

    private readonly List<Entity> _boxHits = [];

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

    private void DrawToolbar()
    {
        if (!ImGui.BeginMainMenuBar()) return;
        if (_showFileMenu) DrawFileMenu();
        var time = _app.Time;
        var blocked = _state.PlayBlockedReason;
        var why = blocked ?? _state.PlayWaitReason; // networked, or a scene switch in flight in edit mode
        ImGui.BeginDisabled(why != null);
        if (!_state.IsPlaying)
        {
            if (ImGui.Button("Play")) _state.Play();
        }
        else
        {
            if (ImGui.Button(_state.Kept.Count > 0 ? "Stop (keep)" : "Stop")) _state.Stop();
            if (_state.Kept.Count > 0 && ImGui.IsItemHovered())
                ImGui.SetTooltip($"Stop restores the edited world, then re-applies {_state.Kept.Count} kept item(s) as one undoable step (listed in the Inspector).");
        }
        ImGui.EndDisabled();
        if (why != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(why);
        // Before Play there is nothing to pause or resume: Play is the way to run (and the only way Stop can return).
        if (_state.IsPlaying || blocked != null)
        {
            if (ImGui.Button(time.Paused ? "Resume" : "Pause")) _state.SetPausedByEditor(!time.Paused);
        }
        ImGui.BeginDisabled(!time.Paused);
        if (ImGui.Button("Step"))
        {
            _state.TakeSnapshot(); // Step before Play snapshots first, so Stop can still restore the edited world
            time.StepOnce();
        }
        ImGui.EndDisabled();
        Ui.Dim(blocked != null ? $"networked {_state.NetworkRole} (inspect only)"
            : _state.IsPlaying ? (time.Paused ? "playing (paused)" : "playing") : "editing");

        ImGui.Separator();
        ImGui.BeginDisabled(!_undo.CanUndo);
        if (ImGui.Button("Undo")) Undo();
        ImGui.EndDisabled();
        ImGui.BeginDisabled(!_undo.CanRedo);
        if (ImGui.Button("Redo")) Redo();
        ImGui.EndDisabled();

        ImGui.Separator();
        ModeButton("Move", GizmoMode.Move, _moveTip);
        ModeButton("Rotate", GizmoMode.Rotate, _rotateTip);
        ModeButton("Scale", GizmoMode.Scale, _scaleTip);
        if (ImGui.Button(_gizmo.Local ? "Local" : "World")) _gizmo.Local = !_gizmo.Local;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Gizmo axes: the active entity's own (Local) or the world's.");
        if (ImGui.Button(_grid.PivotCenter ? "Centre" : "Active")) _grid.PivotCenter = !_grid.PivotCenter;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Gizmo pivot: the selection's centre, or the active entity's origin.");
        Toggle("Grid", ref _grid.Show, "Show the grid in the edit view.");
        Toggle("Hide HUD", ref _hideScreenDraw, "Hide the game's Draw.Screen drawing in the edit view.\nGame UI canvases stay visible: click them to select, drag to move, handles to resize.");
        Toggle("Snap", ref _grid.Snap, "Absolute snapping: positions, rotations and scales land on multiples of their steps.\nHold Ctrl while dragging a gizmo (or placing) to invert it.");
        if (ImGui.BeginMenu("Steps"))
        {
            ImGui.SetNextItemWidth(UiScaling.Px(90));
            ImGui.DragFloat("2D step (px)", ref _grid.Step2D, 0.5f, 0.5f, 1024f, "%.1f");
            ImGui.SetNextItemWidth(UiScaling.Px(90));
            ImGui.DragFloat("3D step (m)", ref _grid.Step3D, 0.01f, 0.01f, 100f, "%.2f");
            ImGui.SetNextItemWidth(UiScaling.Px(90));
            ImGui.DragFloat("Angle (deg)", ref _grid.AngleDegrees, 0.5f, 0.5f, 180f, "%.1f");
            ImGui.SetNextItemWidth(UiScaling.Px(90));
            ImGui.DragFloat("Scale step", ref _grid.ScaleStep, 0.01f, 0.01f, 10f, "%.2f");
            ImGui.EndMenu();
        }
        DrawAlignMenu();
        if (ImGui.Button(_camera.Is3D ? "3D" : "2D")) _camera.Toggle();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(_cameraTip);
        DrawViewMenu();
        DrawWindowMenu();
        DrawExtensionMenus();
        DrawExtensionButtons();

        ImGui.Separator();
        var dirty = _state.IsDirty;
        ImGui.TextUnformatted(dirty ? "Scene*" : "Scene");
        if (dirty && ImGui.IsItemHovered()) ImGui.SetTooltip("Unsaved changes");
        ImGui.SetNextItemWidth(UiScaling.Px(200));
        var path = _state.ScenePath;
        if (ImGui.InputText("##scene", ref path, 260)) _state.ScenePath = path;
        if (ImGui.Button("Open"))
        {
            var target = _state.ScenePath;
            _state.ConfirmUnsaved("open " + target, () => OpenScene(target));
        }
        if (ImGui.Button(dirty ? "Save*" : "Save")) Save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Saves the scene's authored entities (not those created by code); relative to the asset root");
        if (_context.Status.Length > 0) Ui.Dim(_context.Status);
        ImGui.Separator();
        if (_gameViewHint.Length > 0) Ui.Dim(_gameViewHint);
        ImGui.EndMainMenuBar();
    }


    /// <summary>The toolbar's View menu: the editor UI zoom.</summary>
    private void DrawViewMenu()
    {
        if (!ImGui.BeginMenu("View")) return;
        var zoom = _prefs.UiZoom;
        if (ImGui.MenuItem("Zoom In", _zoomInKeys, false, zoom < EditorPreferences.MaxZoom)) SetZoom(zoom + EditorPreferences.ZoomStep);
        if (ImGui.MenuItem("Zoom Out", _zoomOutKeys, false, zoom > EditorPreferences.MinZoom)) SetZoom(zoom - EditorPreferences.ZoomStep);
        if (ImGui.MenuItem("Reset Zoom", _zoomResetKeys, false, zoom != 1f)) SetZoom(1f);
        ImGui.Separator();
        if ((_state.Joints != null || _state.Controllers != null) && ImGui.BeginMenu("Physics"))
        {
            var joints = _state.ShowJoints;
            if (_state.Joints != null && ImGui.MenuItem("Joints", "", ref joints)) _state.ShowJoints = joints;
            var controllers = _state.ShowControllers;
            if (_state.Controllers != null && ImGui.MenuItem("Controllers", "", ref controllers)) _state.ShowControllers = controllers;
            ImGui.EndMenu();
        }
        if (_state.Navigation is { } nav)
        {
            var show = nav.Show;
            if (ImGui.MenuItem("Navigation", "", ref show)) nav.Show = show;
        }
        if (_zoomLabelScale != UiScaling.Current) // rebuilt only when the scale changes
        {
            _zoomLabelScale = UiScaling.Current;
            _zoomLabel = $"Zoom {zoom * 100:0}%  (UI scale {UiScaling.Current * 100:0}%)";
        }
        Ui.Dim(_zoomLabel);
        ImGui.EndMenu();
    }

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

    /// <summary>The toolbar's Window menu: shows and hides the extension panels (Scene Settings included).</summary>
    private void DrawWindowMenu()
    {
        if (!ImGui.BeginMenu("Window")) return;
        var panels = _extensions.Panels;
        for (var i = 0; i < panels.Count; i++)
        {
            var p = panels[i];
            if (ImGui.MenuItem(p.Panel.Title, "", p.Open)) p.Open = !p.Open;
        }
        ImGui.EndMenu();
    }

    /// <summary>The extension panels that are open, each in its own window with a close button.</summary>
    private void DrawPanels()
    {
        var panels = _extensions.Panels;
        for (var i = 0; i < panels.Count; i++)
        {
            var p = panels[i];
            if (!p.Open) continue;
            if (p.Dock == EditorDock.Floating) ImGui.SetNextWindowSize(new Vector2(960, 560) * UiScaling.Current, ImGuiCond.FirstUseEver);
            if (ImGui.Begin(p.Panel.Title, ref p.Open)) p.Panel.Draw(_context);
            ImGui.End();
        }
    }

    /// <summary>The menus named by <see cref="EditorExtensions.AddMenuItem"/>, each opened once with all its items.</summary>
    private void DrawExtensionMenus() => DrawMenuLevel(null, 0);

    /// <summary>The items and submenus whose path starts with <paramref name="owner"/>'s first <paramref name="depth"/> parts.</summary>
    private void DrawMenuLevel(EditorExtensions.MenuEntry? owner, int depth)
    {
        var items = _extensions.MenuItems;
        for (var i = 0; i < items.Count; i++)
        {
            var e = items[i];
            if (owner != null && !SamePrefix(e, owner, depth)) continue;
            if (e.Path.Length == depth + 1)
            {
                var enabled = e.Enabled == null || e.Enabled(_context);
                if (ImGui.MenuItem(e.Path[depth], e.ShortcutText, false, enabled)) e.OnClick(_context);
                continue;
            }
            // A (sub)menu opens once, at its first item, and holds every item that shares its path.
            var first = true;
            for (var j = 0; j < i && first; j++)
                if (items[j].Path.Length > depth + 1 && SamePrefix(items[j], e, depth + 1)) first = false;
            if (!first || !ImGui.BeginMenu(e.Path[depth])) continue;
            DrawMenuLevel(e, depth + 1);
            ImGui.EndMenu();
        }
    }

    /// <summary>Whether the first <paramref name="count"/> path parts of <paramref name="a"/> and <paramref name="b"/> match.</summary>
    private static bool SamePrefix(EditorExtensions.MenuEntry a, EditorExtensions.MenuEntry b, int count)
    {
        if (a.Path.Length < count || b.Path.Length < count) return false;
        for (var k = 0; k < count; k++)
            if (a.Path[k] != b.Path[k]) return false;
        return true;
    }

    /// <summary>The buttons added with <see cref="EditorExtensions.AddToolbarButton"/>.</summary>
    private void DrawExtensionButtons()
    {
        var buttons = _extensions.ToolbarButtons;
        for (var i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            var on = b.IsOn != null && b.IsOn(_context);
            if (on) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive]);
            if (ImGui.Button(b.Label)) b.OnClick(_context);
            if (on) ImGui.PopStyleColor();
            if (b.Tooltip != null && ImGui.IsItemHovered()) ImGui.SetTooltip(b.Tooltip);
        }
    }

    private static void Toggle(string label, ref bool value, string tooltip)
    {
        var on = value;
        if (on) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive]);
        if (ImGui.Button(label)) value = !value;
        if (on) ImGui.PopStyleColor();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
    }

    /// <summary>Align and distribute for a multi-selection, each one undo step.</summary>
    private void DrawAlignMenu()
    {
        if (!ImGui.BeginMenu("Align", _state.Selection.Count >= 2)) return;
        var is3D = _camera.Is3D;
        if (!is3D)
        {
            // "Top" is the smaller y when +y points down the screen.
            AlignItem("Left", 0, AlignTo.Min);
            AlignItem("Centre", 0, AlignTo.Center);
            AlignItem("Right", 0, AlignTo.Max);
            ImGui.Separator();
            AlignItem("Top", 1, _yDown ? AlignTo.Min : AlignTo.Max);
            AlignItem("Middle", 1, AlignTo.Center);
            AlignItem("Bottom", 1, _yDown ? AlignTo.Max : AlignTo.Min);
            ImGui.Separator();
            DistributeItem("Distribute horizontally", 0);
            DistributeItem("Distribute vertically", 1);
        }
        else
        {
            for (var axis = 0; axis < 3; axis++)
            {
                var name = AxisNames[axis];
                AlignItem($"{name} min", axis, AlignTo.Min);
                AlignItem($"{name} centre", axis, AlignTo.Center);
                AlignItem($"{name} max", axis, AlignTo.Max);
                ImGui.Separator();
            }
            for (var axis = 0; axis < 3; axis++) DistributeItem($"Distribute along {AxisNames[axis]}", axis);
        }
        ImGui.EndMenu();

        void AlignItem(string label, int axis, AlignTo edge)
        {
            if (ImGui.MenuItem(label)) _context.Status = _aligner.Align(axis, edge, is3D) ? $"Aligned {label}" : "Select 2 or more entities with transforms";
        }

        void DistributeItem(string label, int axis)
        {
            if (ImGui.MenuItem(label, "", false, _state.Selection.Count >= 3))
                _context.Status = _aligner.Distribute(axis, is3D) ? "Distributed" : "Select 3 or more entities with transforms";
        }
    }

    private static readonly string[] AxisNames = ["X", "Y", "Z"];

    private void ModeButton(string label, GizmoMode mode, string key)
    {
        var on = _gizmo.Mode == mode;
        if (on) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive]);
        if (ImGui.Button(label)) _gizmo.Mode = mode;
        if (on) ImGui.PopStyleColor();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(key);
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

    private void DrawDockSpace()
    {
        var viewport = ImGui.GetMainViewport();
        var id = ImGui.GetID("YetiEditorDockSpace");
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
        (InspectorWindow, AssetBrowser.Window), (AssetBrowser.Window, InspectorWindow),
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

    /// <summary>Hierarchy over Stats on the left, Inspector over Assets on the right, the scene in the middle. imgui.ini keeps later changes.</summary>
    private void BuildDefaultLayout(uint id, Vector2 size)
    {
        DockBuilder.RemoveNode(id);
        _ = DockBuilder.AddNode(id, DockBuilder.DockSpaceFlag | (int)ImGuiDockNodeFlags.PassthruCentralNode);
        DockBuilder.SetNodeSize(id, size);
        DockBuilder.SplitNode(id, DockBuilder.DirLeft, 0.22f, out var left, out var rest);
        DockBuilder.SplitNode(rest, DockBuilder.DirRight, 0.32f, out var right, out _);
        DockBuilder.SplitNode(left, DockBuilder.DirDown, 0.25f, out var leftBottom, out var leftTop);
        DockBuilder.SplitNode(right, DockBuilder.DirDown, 0.32f, out var rightBottom, out var rightTop);
        DockBuilder.DockWindow(HierarchyWindow, leftTop);
        DockBuilder.DockWindow(StatsWindow, leftBottom);
        DockBuilder.DockWindow(InspectorWindow, rightTop);
        DockBuilder.DockWindow(AssetBrowser.Window, rightBottom);
        foreach (var p in _extensions.Panels) // Scene Settings and the game's panels: tabs next to their partner
        {
            var node = p.Dock switch { EditorDock.Right => rightTop, EditorDock.Left => leftTop, EditorDock.Bottom => rightBottom, _ => 0u };
            if (node != 0) DockBuilder.DockWindow(p.Panel.Title, node);
        }
        DockBuilder.Finish(id);
    }
}
