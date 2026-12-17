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
    private readonly UiLayoutTool _uiTool;
    private readonly Yeti.Graphics.Draw _draw;
    private bool _hideScreenDraw = true; // the game's Draw.Screen (HUD text) in the edit view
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
    private string _status = "";
    private bool _layoutChecked;
    private readonly List<(string Window, string Partner)> _toDock = [];

    // Box select: a left press on empty space in the view.
    private bool _boxPressed, _boxDragging;
    private Vector2 _boxStart;
    private bool _yDown = true; // 2D: whether world +y points down the screen (top = min y)

    // Hidden checks: --editor-playtest <seconds>, --editor-undotest, --editor-leveltest, --editor-m8test, --editor-reftest.
    private readonly double? _playtest;
    private readonly bool _undotest, _leveltest, _m8test, _reftest;
    private int _testPhase;
    private double _testStart;

    public EditorUi(App app, EditorState state, EditorConfig config, double? playtest, bool undotest, bool leveltest, bool m8test, bool reftest)
    {
        _app = app;
        _state = state;
        _playtest = playtest;
        _undotest = undotest;
        _leveltest = leveltest;
        _m8test = m8test;
        _reftest = reftest;
        _draw = app.Resources.Get<Yeti.Graphics.Draw>();
        _grid = state.Grid;
        _undo = state.Undo;
        _devices = app.Resources.Get<InputDevices>();
        _layers = app.Resources.Get<ImGuiLayers>();
        _log = app.CreateLogger<EditorState>();
        _stats = new StatsView(app);
        var labels = _labels = new EntityLabels();
        _hierarchy = new HierarchyPanel(app.World, state, _undo, labels);
        _inspector = new InspectorPanel(app, state, _undo, labels);
        _sceneSettings = new SceneSettingsPanel(app, state, _undo, labels);
        _assets = new AssetBrowser(app.Resources.Get<AssetServer>(), OpenScene);
        _camera = new EditorCamera(app);
        _picking = new Picking(app);
        _gizmo = new Gizmo(_grid, _undo);
        _placement = new Placement(app, state, _undo, _grid, _picking, _log);
        _uiTool = new UiLayoutTool(app, state, _undo, _grid, labels);
        _clipboard = new SceneClipboard(app, state, _undo, labels, _grid, _log);
        _aligner = new Aligner(state, labels, _gizmo, _picking);
    }

    public void Draw()
    {
        var io = ImGui.GetIO();
        _state.ResolveSelection(_undo); // follows entities recreated by undo, drops deleted ones
        _grid.Visible3D = false;

        if (_devices.WasKeyPressed(Key.F2) && !io.WantTextInput)
            _state.EditMode = !_state.EditMode;
        if (_playtest is { } seconds) RunPlaytest(seconds);
        if (_undotest) RunUndoTest();
        if (_leveltest) RunLevelTest();
        if (_m8test) RunM8Test();
        if (_reftest) RunRefTest();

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
        _layers.CaptureInput = editView; // clicks, keys and pads in the scene drive the editor, not the game
        // Client hook (internal): the game's immediate Draw.Screen isn't replayed in the edit view; UI canvases stay.
        _draw.SuppressScreen = editView && _hideScreenDraw;
        DrawDockSpace();
        _hierarchy.Draw();
        _inspector.Draw();
        _sceneSettings.Draw();
        _assets.Draw();
        if (ImGui.Begin(StatsWindow)) _stats.Draw();
        ImGui.End();
        DockNewWindows();

        // While the game runs, its keys are its own unless an editor window has focus.
        var keyboardFree = !io.WantTextInput;
        if (keyboardFree && (editView || ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow))) Shortcuts(io, editView);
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
        _camera.Control(hovered, keyboardFree, selected);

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
        if (ImGui.IsMouseDragging(ImGuiMouseButton.Left, 4f)) _boxDragging = true;
        var lo = Vector2.Min(_boxStart, io.MousePos);
        var hi = Vector2.Max(_boxStart, io.MousePos);
        if (_boxDragging)
        {
            var dl = ImGui.GetForegroundDrawList();
            dl.AddRectFilled(lo, hi, ImGui.GetColorU32(new Vector4(0.35f, 0.6f, 1f, 0.12f)));
            dl.AddRect(lo, hi, ImGui.GetColorU32(new Vector4(0.35f, 0.6f, 1f, 0.8f)));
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
            var col = ImGui.GetColorU32(e == _state.Selected ? new Vector4(1f, 0.85f, 0.2f, 0.95f) : new Vector4(1f, 0.6f, 0.15f, 0.75f));
            if (is3D)
            {
                if (e.TryGet<WorldMatrix>(out var m) && view.TryWorldToScreen(m.Value.Translation, out var s))
                    dl.AddCircle(s, 6f, col, 16, 2f);
                continue;
            }
            if (!_picking.Shape2D(e, out var shape))
            {
                if (e.TryGet<WorldMatrix>(out var m)) dl.AddCircle(view.WorldToScreen(new Vector2(m.Value.M41, m.Value.M42)), 5f, col, 12, 1.5f);
                continue;
            }
            if (shape.Radius > 0)
            {
                dl.AddCircle(view.WorldToScreen(shape.Center), shape.Radius * view.Zoom, col, 48, 1.5f);
                continue;
            }
            dl.AddQuad(view.WorldToScreen(shape.Corner(0)), view.WorldToScreen(shape.Corner(1)),
                view.WorldToScreen(shape.Corner(3)), view.WorldToScreen(shape.Corner(2)), col, 1.5f);
        }
    }

    private void Shortcuts(ImGuiIOPtr io, bool editView)
    {
        if (io.KeyCtrl)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Z)) { if (io.KeyShift) Redo(); else Undo(); }
            else if (ImGui.IsKeyPressed(ImGuiKey.Y)) Redo();
            else if (ImGui.IsKeyPressed(ImGuiKey.D)) _hierarchy.DuplicateSelected();
            else if (ImGui.IsKeyPressed(ImGuiKey.C)) Copy();
            else if (ImGui.IsKeyPressed(ImGuiKey.X)) Cut();
            else if (ImGui.IsKeyPressed(ImGuiKey.V)) Paste(io.KeyShift && editView && !io.WantCaptureMouse);
            return;
        }
        if (ImGui.IsKeyPressed(ImGuiKey.Delete)) _hierarchy.DeleteSelected();
        if (!editView || _gizmo.Dragging) return;
        if (ImGui.IsKeyPressed(ImGuiKey.W)) _gizmo.Mode = GizmoMode.Move;
        if (ImGui.IsKeyPressed(ImGuiKey.E)) _gizmo.Mode = GizmoMode.Rotate;
        if (ImGui.IsKeyPressed(ImGuiKey.R)) _gizmo.Mode = GizmoMode.Scale;
    }

    private void Copy()
    {
        var n = _clipboard.Copy();
        _status = n > 0 ? $"Copied {n}" : "Nothing to copy";
    }

    private void Cut()
    {
        var n = _clipboard.Copy();
        if (n > 0) _hierarchy.DeleteSelected();
        _status = n > 0 ? $"Cut {n}" : "Nothing to cut";
    }

    /// <summary>Ctrl+V: the originals' places offset by one grid step; Ctrl+Shift+V over the view: centred on the cursor.</summary>
    private void Paste(bool atCursor)
    {
        Vector3? at = null;
        if (atCursor)
            at = _placement.PlacementPoint(_camera.View, _camera.Is3D, ImGui.GetIO().MousePos, _grid.Snap);
        var pasted = _clipboard.Paste(at, _camera.Is3D);
        _status = pasted != null ? $"Pasted {pasted.Count}" : "The clipboard holds no scene";
    }

    private void Undo() => _status = _undo.Undo() ? "Undo" : "Nothing to undo";
    private void Redo() => _status = _undo.Redo() ? "Redo" : "Nothing to redo";

    private void DrawToolbar()
    {
        if (!ImGui.BeginMainMenuBar()) return;
        var time = _app.Time;
        var blocked = _state.PlayBlockedReason;
        var why = blocked ?? _state.PlayWaitReason; // networked, or a scene switch in flight in edit mode
        ImGui.BeginDisabled(why != null);
        if (!_state.IsPlaying)
        {
            if (ImGui.Button("Play")) _state.Play();
        }
        else if (ImGui.Button("Stop")) _state.Stop();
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
        ModeButton("Move", GizmoMode.Move, "W");
        ModeButton("Rotate", GizmoMode.Rotate, "E");
        ModeButton("Scale", GizmoMode.Scale, "R");
        if (ImGui.Button(_gizmo.Local ? "Local" : "World")) _gizmo.Local = !_gizmo.Local;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Gizmo axes: the active entity's own (Local) or the world's.");
        if (ImGui.Button(_grid.PivotCenter ? "Centre" : "Active")) _grid.PivotCenter = !_grid.PivotCenter;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Gizmo pivot: the selection's centre, or the active entity's origin.");
        Toggle("Grid", ref _grid.Show, "Show the grid in the edit view.");
        Toggle("Hide HUD", ref _hideScreenDraw, "Hide the game's Draw.Screen drawing in the edit view.\nGame UI canvases stay visible: click them to select, drag to move, handles to resize.");
        Toggle("Snap", ref _grid.Snap, "Absolute snapping: positions, rotations and scales land on multiples of their steps.\nHold Ctrl while dragging a gizmo (or placing) to invert it.");
        if (ImGui.BeginMenu("Steps"))
        {
            ImGui.SetNextItemWidth(90);
            ImGui.DragFloat("2D step (px)", ref _grid.Step2D, 0.5f, 0.5f, 1024f, "%.1f");
            ImGui.SetNextItemWidth(90);
            ImGui.DragFloat("3D step (m)", ref _grid.Step3D, 0.01f, 0.01f, 100f, "%.2f");
            ImGui.SetNextItemWidth(90);
            ImGui.DragFloat("Angle (deg)", ref _grid.AngleDegrees, 0.5f, 0.5f, 180f, "%.1f");
            ImGui.SetNextItemWidth(90);
            ImGui.DragFloat("Scale step", ref _grid.ScaleStep, 0.01f, 0.01f, 10f, "%.2f");
            ImGui.EndMenu();
        }
        DrawAlignMenu();
        if (ImGui.Button(_camera.Is3D ? "3D" : "2D")) _camera.Toggle();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Editor camera. 2D: middle/right-drag pans, wheel zooms. 3D: right-drag orbits, middle-drag pans, wheel zooms. F frames the selection.");

        ImGui.Separator();
        ImGui.TextUnformatted("Scene");
        ImGui.SetNextItemWidth(200);
        var path = _state.ScenePath;
        if (ImGui.InputText("##scene", ref path, 260)) _state.ScenePath = path;
        if (ImGui.Button("Open")) OpenScene(_state.ScenePath);
        if (ImGui.Button("Save"))
        {
            Try(() => { _state.SaveScene(_state.ScenePath); return $"Saved {_state.ScenePath}"; });
            _assets.MarkDirty();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Saves every root entity; relative to the asset root");
        if (_status.Length > 0) Ui.Dim(_status);
        ImGui.Separator();
        Ui.Dim("F2: game view");
        ImGui.EndMainMenuBar();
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
            if (ImGui.MenuItem(label)) _status = _aligner.Align(axis, edge, is3D) ? $"Aligned {label}" : "Select 2 or more entities with transforms";
        }

        void DistributeItem(string label, int axis)
        {
            if (ImGui.MenuItem(label, "", false, _state.Selection.Count >= 3))
                _status = _aligner.Distribute(axis, is3D) ? "Distributed" : "Select 3 or more entities with transforms";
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

    private void OpenScene(string path)
    {
        _state.ScenePath = path;
        Try(() => { _state.OpenScene(path); return $"Opened {path}"; });
    }

    private void Try(Func<string> action)
    {
        try { _status = action(); }
        catch (Exception e)
        {
            _status = e.Message;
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
            if (DockBuilder.GetNode(id) == IntPtr.Zero) BuildDefaultLayout(id, viewport.WorkSize);
            else
            {
                // A stale imgui.ini (from before a window existed, or with it left floating): dock each editor window
                // without a saved dock node next to its default partner.
                foreach (var (window, partner) in DefaultPartners)
                    if (DockBuilder.SavedDockId(window) == 0) _toDock.Add((window, partner));
            }
        }
        ImGui.DockSpaceOverViewport(id, viewport, ImGuiDockNodeFlags.PassthruCentralNode);
    }

    /// <summary>Each editor window with the window it shares a node with in the default layout.</summary>
    private static readonly (string Window, string Partner)[] DefaultPartners =
    [
        (HierarchyWindow, StatsWindow), (StatsWindow, HierarchyWindow),
        (InspectorWindow, AssetBrowser.Window), (AssetBrowser.Window, InspectorWindow),
        (SceneSettingsPanel.Window, InspectorWindow),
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
    private static void BuildDefaultLayout(uint id, Vector2 size)
    {
        DockBuilder.RemoveNode(id);
        DockBuilder.AddNode(id, DockBuilder.DockSpaceFlag | (int)ImGuiDockNodeFlags.PassthruCentralNode);
        DockBuilder.SetNodeSize(id, size);
        DockBuilder.SplitNode(id, DockBuilder.DirLeft, 0.22f, out var left, out var rest);
        DockBuilder.SplitNode(rest, DockBuilder.DirRight, 0.32f, out var right, out _);
        DockBuilder.SplitNode(left, DockBuilder.DirDown, 0.25f, out var leftBottom, out var leftTop);
        DockBuilder.SplitNode(right, DockBuilder.DirDown, 0.32f, out var rightBottom, out var rightTop);
        DockBuilder.DockWindow(HierarchyWindow, leftTop);
        DockBuilder.DockWindow(StatsWindow, leftBottom);
        DockBuilder.DockWindow(InspectorWindow, rightTop);
        DockBuilder.DockWindow(SceneSettingsPanel.Window, rightTop); // a tab next to the Inspector
        DockBuilder.DockWindow(AssetBrowser.Window, rightBottom);
        DockBuilder.Finish(id);
    }

    // ---------------------------------------------------------------- hidden checks

    /// <summary>--editor-playtest: Play, wait, Stop, and log the entity count and the selected entity's position each time.</summary>
    private void RunPlaytest(double seconds)
    {
        var now = _app.Time.RealElapsed;
        switch (_testPhase)
        {
            case 0 when now >= 0.5:
                _log.LogInformation("Playtest before Play: {Count} entities, selected {Pos}", _app.World.Count, Describe(_state.Selected));
                _state.Play();
                _testStart = now;
                _testPhase = 1;
                break;
            case 1 when now >= _testStart + seconds:
                _log.LogInformation("Playtest before Stop: {Count} entities, selected {Pos}", _app.World.Count, Describe(_state.Selected));
                _state.Stop();
                _log.LogInformation("Playtest after Stop: {Count} entities, selected {Pos}, paused {Paused}",
                    _app.World.Count, Describe(_state.Selected), _app.Time.Paused);
                _testPhase = 2;
                _app.RequestExit();
                break;
        }
    }

    /// <summary>
    /// --editor-undotest: moves the selection like a gizmo drag would (one merged command over several steps), then
    /// undoes and redoes it, logging the position each time; also deletes and restores it. Exits afterwards.
    /// </summary>
    private void RunUndoTest()
    {
        if (_testPhase != 0 || _app.Time.RealElapsed < 0.5) return;
        _testPhase = 1;
        var e = _state.Selected;
        _log.LogInformation("Undotest selected {Pos}", Describe(e));
        if (e.TryGet<Transform3D>(out var t3))
        {
            var info = ComponentInfo.For(typeof(Transform3D))!;
            var key = new object();
            for (var i = 1; i <= 5; i++) // a drag: five merged steps of +0.5 on X
                _undo.Execute(new SetComponentCommand(e, info, t3, t3 with { Position = t3.Position + new Vector3(0.5f * i, 0, 0) }, key));
        }
        else if (e.TryGet<Transform2D>(out var t2))
        {
            var info = ComponentInfo.For(typeof(Transform2D))!;
            var key = new object();
            for (var i = 1; i <= 5; i++)
                _undo.Execute(new SetComponentCommand(e, info, t2, t2 with { Position = t2.Position + new Vector2(8f * i, 0) }, key));
        }
        _undo.CloseMerge();
        _log.LogInformation("Undotest after move: {Pos} ({Steps} undo step(s))", Describe(e), _undo.Count);
        _undo.Undo();
        _log.LogInformation("Undotest after undo: {Pos}", Describe(e));
        _undo.Redo();
        _log.LogInformation("Undotest after redo: {Pos}", Describe(e));
        var count = _app.World.Count;
        _undo.Execute(SubtreeCommand.Delete(e));
        var afterDelete = _app.World.Count;
        _undo.Undo();
        var restored = _undo.Resolve(e);
        _log.LogInformation("Undotest delete: {Before} -> {Deleted} -> undo {Restored} entities; restored {Pos}",
            count, afterDelete, _app.World.Count, Describe(restored));
        _undo.Undo();
        _log.LogInformation("Undotest undo of the move on the restored entity: {Pos}", Describe(restored));
        _app.RequestExit();
    }

    /// <summary>
    /// --editor-leveltest: one step per frame (so world matrices catch up): place a prefab through the drop code path,
    /// select 3 entities, move them with snapping, align, copy, paste, undo, redo; logs positions throughout, then
    /// keeps the pasted selection, saves editor-leveltest.png and exits.
    /// </summary>
    private void RunLevelTest()
    {
        if (_app.Time.RealElapsed < 1.0 || !_camera.Active) return;
        var is3D = _camera.Is3D;
        var view = _camera.View;
        switch (_testPhase++)
        {
            case 0:
            {
                var path = FindPrefab();
                _log.LogInformation("Leveltest: snap {Snap}, steps 2D {Step2D} / 3D {Step3D}, {Mode} view; placing {Path}",
                    _grid.Snap, _grid.Step2D, _grid.Step3D, is3D ? "3D" : "2D", path ?? "(none found)");
                if (path == null || !_placement.Begin(path, is3D)) { _app.RequestExit(); return; }
                var screen = new Vector2(view.ViewportX + view.ViewportWidth * 0.5f + 37, view.ViewportY + view.ViewportHeight * 0.5f + 23);
                _placement.MoveTo(_placement.PlacementPoint(in view, is3D, screen, snap: true));
                _testEntity = _placement.Commit();
                _log.LogInformation("Leveltest placed: {Entity} at {Pos} (undo steps {Steps})", _labels.Label(_testEntity), Placement.Position(_testEntity), _undo.Count);
                break;
            }
            case 1:
            {
                // The placed one plus the two lowest-id roots with visuals.
                var picked = new List<Entity>();
                foreach (var root in EditorState.CollectRoots(_app.World))
                {
                    if (picked.Count == 2) break;
                    if (root == _testEntity || (is3D ? !root.Has<Transform3D>() : !root.Has<Transform2D>())) continue;
                    if (is3D && root.Get<Transform3D>().Position.Y < 0) continue; // not the ground
                    if (root.Has<Yeti.Graphics.MeshRenderer>() || root.Has<Yeti.Graphics.ModelRenderer>() || root.Has<Yeti.Graphics.Sprite>()
                        || root.Has<Yeti.Graphics.RectShape>() || root.Has<Yeti.Graphics.CircleShape>())
                        picked.Add(root);
                }
                picked.Add(_testEntity);
                _state.SetSelection(picked, _testEntity);
                LogSelection("selected");
                break;
            }
            case 2:
            {
                _state.RootMost(_rootMost, _labels);
                if (!_gizmo.Resolve(_rootMost, _state.Selected, is3D, out var reference, out var pivot)) break;
                _gizmo.Transform.Begin(_gizmo.Targets, reference, is3D, pivot);
                var key = new object();
                Vector3[] axes = is3D ? [Vector3.UnitX, Vector3.UnitZ] : [Vector3.UnitX, Vector3.UnitY];
                var raw = is3D ? new Vector3(0.37f, 0, 0.61f) : new Vector3(13f, 5f, 0);
                for (var i = 1; i <= 4; i++) _gizmo.Transform.Move(raw * i / 4f, axes, snap: true, key); // a drag: merged
                _undo.CloseMerge();
                _log.LogInformation("Leveltest snapped move by raw {Raw} (pivot {Pivot}, reference {Ref}): {Steps} undo steps", raw, pivot, _labels.Label(reference), _undo.Count);
                LogSelection("after move");
                break;
            }
            case 3:
                _aligner.Align(0, AlignTo.Min, is3D);
                LogSelection("after align X min");
                break;
            case 4:
            {
                var before = _app.World.Count;
                var copied = _clipboard.Copy();
                var pasted = _clipboard.Paste(null, is3D);
                _log.LogInformation("Leveltest copy {Copied}, paste {Pasted}: entities {Before} -> {After}", copied, pasted?.Count ?? 0, before, _app.World.Count);
                LogSelection("pasted");
                _undo.Undo();
                _log.LogInformation("Leveltest undo paste: entities {Count}", _app.World.Count);
                _undo.Redo();
                _state.ResolveSelection(_undo);
                _log.LogInformation("Leveltest redo paste: entities {Count}", _app.World.Count);
                LogSelection("after redo");
                // A non-scene clipboard is ignored.
                var none = _clipboard.PasteText("hello, not a scene", null, is3D); // what Paste does with the clipboard's text
                _log.LogInformation("Leveltest paste of plain text: {Result}", none == null ? "ignored" : "PASTED (wrong)");
                break;
            }
            case 40:
                _app.Resources.Get<Yeti.Graphics.Window>().Screenshot("editor-leveltest.png");
                _log.LogInformation("Leveltest: screenshot editor-leveltest.png");
                break;
            case 43:
                _app.RequestExit();
                break;
        }
    }

    private Entity _testEntity;

    private void LogSelection(string what)
    {
        var parts = new List<string>();
        foreach (var e in _state.Selection) parts.Add($"{_labels.Label(e)}{(e == _state.Selected ? "*" : "")} {Placement.Position(e)}");
        _log.LogInformation("Leveltest {What} ({Count}): {List}", what, _state.Selection.Count, string.Join("; ", parts));
    }

    /// <summary>A prefab to place: the first *.prefab.json under the asset root, else the smallest *.scene.json.</summary>
    private string? FindPrefab()
    {
        var root = _app.Resources.Get<AssetServer>().Root;
        if (!Directory.Exists(root)) return null;
        var prefab = Directory.GetFiles(root, "*.prefab.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal).FirstOrDefault()
                     ?? Directory.GetFiles(root, "*.scene.json", SearchOption.AllDirectories).OrderBy(f => new FileInfo(f).Length).FirstOrDefault();
        return prefab == null ? null : Path.GetRelativePath(root, prefab).Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string Describe(Entity e)
    {
        if (!e.IsAlive) return "none";
        if (e.TryGet<Transform2D>(out var t2)) return $"#{e.Id} at {t2.Position}";
        if (e.TryGet<Transform3D>(out var t3)) return $"#{e.Id} at {t3.Position}";
        return $"#{e.Id}";
    }
}
