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
internal sealed class EditorUi : IImGuiLayer
{
    public const string HierarchyWindow = "Hierarchy", InspectorWindow = "Inspector", StatsWindow = "Stats";

    private readonly App _app;
    private readonly EditorState _state;
    private readonly InputDevices _devices;
    private readonly ImGuiLayers _layers;
    private readonly StatsView _stats;
    private readonly HierarchyPanel _hierarchy;
    private readonly InspectorPanel _inspector;
    private readonly AssetBrowser _assets;
    private readonly EditorCamera _camera;
    private readonly Picking _picking;
    private readonly Gizmo _gizmo;
    private readonly UndoStack _undo;
    private readonly EntityLabels _labels;
    private readonly ILogger _log;
    private string _status = "";
    private bool _layoutChecked;
    private readonly List<(string Window, string Partner)> _toDock = [];

    // Hidden checks: --editor-playtest <seconds>, --editor-undotest.
    private readonly double? _playtest;
    private readonly bool _undotest;
    private int _testPhase;
    private double _testStart;

    public EditorUi(App app, EditorState state, EditorConfig config, double? playtest, bool undotest)
    {
        _app = app;
        _state = state;
        _playtest = playtest;
        _undotest = undotest;
        _undo = state.Undo;
        _devices = app.Resources.Get<InputDevices>();
        _layers = app.Resources.Get<ImGuiLayers>();
        _log = app.CreateLogger<EditorState>();
        _stats = new StatsView(app);
        var labels = _labels = new EntityLabels();
        _hierarchy = new HierarchyPanel(app.World, state, _undo, labels);
        _inspector = new InspectorPanel(app, state, _undo, labels);
        _assets = new AssetBrowser(app.Resources.Get<AssetServer>(), OpenScene);
        _camera = new EditorCamera(app);
        _picking = new Picking(app);
        _gizmo = new Gizmo(config, _undo);
    }

    public void Draw()
    {
        var io = ImGui.GetIO();
        var selected = _undo.Resolve(_state.Selected); // follows entities recreated by undo
        _state.Selected = selected.IsAlive ? selected : default;

        if (_devices.WasKeyPressed(Key.F2) && !io.WantTextInput)
            _state.EditMode = !_state.EditMode;
        if (_playtest is { } seconds) RunPlaytest(seconds);
        if (_undotest) RunUndoTest();

        _layers.HideOverlay = _state.EditMode;
        if (!_state.EditMode)
        {
            _layers.CaptureInput = false;
            _camera.Release();
            return;
        }

        DrawToolbar();
        // After the toolbar, so Play/Stop/Pause clicked this frame take effect this frame (no stale edit view).
        var editView = _state.EditMode && (!_state.IsPlaying || _app.Time.Paused);
        _layers.CaptureInput = editView; // clicks, keys and pads in the scene drive the editor, not the game
        DrawDockSpace();
        _hierarchy.Draw();
        _inspector.Draw();
        _assets.Draw();
        if (ImGui.Begin(StatsWindow)) _stats.Draw();
        ImGui.End();
        DockNewWindows();

        // While the game runs, its keys are its own unless an editor window has focus.
        var keyboardFree = !io.WantTextInput;
        if (keyboardFree && (editView || ImGui.IsWindowFocused(ImGuiFocusedFlags.AnyWindow))) Shortcuts(io, editView);
        if (editView) UpdateScene(io, keyboardFree);
        else _camera.Release();

        if (!ImGui.IsAnyItemActive() && !_gizmo.Dragging) _undo.CloseMerge();
    }

    /// <summary>The editor camera, gizmo and picking over the scene.</summary>
    private void UpdateScene(ImGuiIOPtr io, bool keyboardFree)
    {
        var selected = _state.Selected;
        _camera.Follow(selected);
        _camera.Apply();
        var view = _camera.View;
        var hovered = !io.WantCaptureMouse; // over the scene, not over an editor window
        _camera.Control(hovered, keyboardFree, selected);

        if (!_camera.Is3D) DrawOutline2D(in view, selected);
        _gizmo.Update(in view, _camera.Is3D, _state.IsReadOnly(selected, _labels) ? default : selected, hovered);
        if (hovered && !_gizmo.Busy && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            _state.Selected = _camera.Is3D ? _picking.Pick3D(in view, io.MousePos) : _picking.Pick2D(in view, io.MousePos);
    }

    private void DrawOutline2D(in Yeti.Graphics.CameraView view, Entity selected)
    {
        if (!selected.IsAlive || !_picking.Shape2D(selected, out var shape)) return;
        var dl = ImGui.GetBackgroundDrawList();
        var col = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.2f, 0.9f));
        if (shape.Radius > 0)
        {
            dl.AddCircle(view.WorldToScreen(shape.Center), shape.Radius * view.Zoom, col, 48, 1.5f);
            return;
        }
        var a = view.WorldToScreen(shape.Corner(0));
        var b = view.WorldToScreen(shape.Corner(1));
        var c = view.WorldToScreen(shape.Corner(3));
        var d = view.WorldToScreen(shape.Corner(2));
        dl.AddQuad(a, b, c, d, col, 1.5f);
    }

    private void Shortcuts(ImGuiIOPtr io, bool editView)
    {
        if (io.KeyCtrl)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Z)) { if (io.KeyShift) Redo(); else Undo(); }
            else if (ImGui.IsKeyPressed(ImGuiKey.Y)) Redo();
            else if (ImGui.IsKeyPressed(ImGuiKey.D)) _hierarchy.DuplicateSelected();
            return;
        }
        if (ImGui.IsKeyPressed(ImGuiKey.Delete)) _hierarchy.DeleteSelected();
        if (!editView || _gizmo.Dragging) return;
        if (ImGui.IsKeyPressed(ImGuiKey.W)) _gizmo.Mode = GizmoMode.Move;
        if (ImGui.IsKeyPressed(ImGuiKey.E)) _gizmo.Mode = GizmoMode.Rotate;
        if (ImGui.IsKeyPressed(ImGuiKey.R)) _gizmo.Mode = GizmoMode.Scale;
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
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Gizmo axes: the entity's own (Local) or the world's. Hold Ctrl while dragging to snap.");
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

    private static string Describe(Entity e)
    {
        if (!e.IsAlive) return "none";
        if (e.TryGet<Transform2D>(out var t2)) return $"#{e.Id} at {t2.Position}";
        if (e.TryGet<Transform3D>(out var t3)) return $"#{e.Id} at {t3.Position}";
        return $"#{e.Id}";
    }
}
