using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Input;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>The editor's ImGui layer: F2, the toolbar, the dock space and the panels.</summary>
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
    private readonly ILogger _log;
    private string _status = "";
    private bool _layoutChecked;

    // --editor-playtest
    private readonly double? _playtest;
    private int _playtestPhase;
    private double _playtestStart;

    public EditorUi(App app, EditorState state, double? playtest)
    {
        _app = app;
        _state = state;
        _playtest = playtest;
        _devices = app.Resources.Get<InputDevices>();
        _layers = app.Resources.Get<ImGuiLayers>();
        _log = app.CreateLogger<EditorState>();
        _stats = new StatsView(app);
        var labels = new EntityLabels();
        _hierarchy = new HierarchyPanel(app.World, state, labels);
        _inspector = new InspectorPanel(app, state, labels);
    }

    public void Draw()
    {
        if (_devices.WasKeyPressed(Key.F2) && !ImGui.GetIO().WantTextInput)
            _state.EditMode = !_state.EditMode;
        if (_playtest is { } seconds) RunPlaytest(seconds);

        _layers.HideOverlay = _state.EditMode;
        if (!_state.EditMode) return;
        if (!_state.Selected.IsAlive) _state.Selected = default;

        DrawToolbar();
        DrawDockSpace();
        _hierarchy.Draw();
        _inspector.Draw();
        if (ImGui.Begin(StatsWindow)) _stats.Draw();
        ImGui.End();
    }

    private void DrawToolbar()
    {
        if (!ImGui.BeginMainMenuBar()) return;
        var time = _app.Time;
        if (!_state.IsPlaying)
        {
            if (ImGui.Button("Play")) _state.Play();
        }
        else if (ImGui.Button("Stop")) _state.Stop();
        if (ImGui.Button(time.Paused ? "Resume" : "Pause")) time.Paused = !time.Paused;
        ImGui.BeginDisabled(!time.Paused);
        if (ImGui.Button("Step")) time.StepOnce();
        ImGui.EndDisabled();
        ImGui.TextDisabled(_state.IsPlaying ? (time.Paused ? "playing (paused)" : "playing") : "editing");

        ImGui.Separator();
        ImGui.TextUnformatted("Scene");
        ImGui.SetNextItemWidth(260);
        var path = _state.ScenePath;
        if (ImGui.InputText("##scene", ref path, 260)) _state.ScenePath = path;
        if (ImGui.Button("Open")) Try(() => { _state.OpenScene(_state.ScenePath); return $"Opened {_state.ScenePath}"; });
        if (ImGui.Button("Save")) Try(() => { _state.SaveScene(_state.ScenePath); return $"Saved {_state.ScenePath}"; });
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Saves every root entity; relative to the asset root");
        if (_status.Length > 0) ImGui.TextDisabled(_status);
        ImGui.Separator();
        ImGui.TextDisabled("F2: game view");
        ImGui.EndMainMenuBar();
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
        }
        ImGui.DockSpaceOverViewport(id, viewport, ImGuiDockNodeFlags.PassthruCentralNode);
    }

    /// <summary>Hierarchy and Stats on the left, Inspector on the right, the game in the middle. imgui.ini keeps later changes.</summary>
    private static void BuildDefaultLayout(uint id, Vector2 size)
    {
        DockBuilder.RemoveNode(id);
        DockBuilder.AddNode(id, DockBuilder.DockSpaceFlag | (int)ImGuiDockNodeFlags.PassthruCentralNode);
        DockBuilder.SetNodeSize(id, size);
        DockBuilder.SplitNode(id, DockBuilder.DirLeft, 0.24f, out var left, out var rest);
        DockBuilder.SplitNode(rest, DockBuilder.DirRight, 0.34f, out var right, out _);
        DockBuilder.SplitNode(left, DockBuilder.DirDown, 0.28f, out var leftBottom, out var leftTop);
        DockBuilder.DockWindow(HierarchyWindow, leftTop);
        DockBuilder.DockWindow(StatsWindow, leftBottom);
        DockBuilder.DockWindow(InspectorWindow, right);
        DockBuilder.Finish(id);
    }

    /// <summary>--editor-playtest: Play, wait, Stop, and log the entity count and the selected entity's position each time.</summary>
    private void RunPlaytest(double seconds)
    {
        var now = _app.Time.RealElapsed;
        switch (_playtestPhase)
        {
            case 0 when now >= 0.5:
                _log.LogInformation("Playtest before Play: {Count} entities, selected {Pos}", _app.World.Count, Describe(_state.Selected));
                _state.Play();
                _playtestStart = now;
                _playtestPhase = 1;
                break;
            case 1 when now >= _playtestStart + seconds:
                _log.LogInformation("Playtest before Stop: {Count} entities, selected {Pos}", _app.World.Count, Describe(_state.Selected));
                _state.Stop();
                _log.LogInformation("Playtest after Stop: {Count} entities, selected {Pos}, paused {Paused}",
                    _app.World.Count, Describe(_state.Selected), _app.Time.Paused);
                _playtestPhase = 2;
                _app.RequestExit();
                break;
        }
    }

    private static string Describe(Entity e)
    {
        if (!e.IsAlive) return "none";
        if (e.TryGet<Transform2D>(out var t2)) return $"#{e.Id} at {t2.Position}";
        if (e.TryGet<Transform3D>(out var t3)) return $"#{e.Id} at {t3.Position}";
        return $"#{e.Id}";
    }
}
