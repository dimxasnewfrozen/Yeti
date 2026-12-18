using System.Numerics;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// The editor's navigation tools, present only when <c>Yeti.Navigation</c> is loaded and its plugin added: the
/// Navigation panel (bake settings, Bake, progress and errors, "Use this navmesh"), View &gt; Navigation, and in Play
/// an optional click-to-set-destination tool for the selected agents.
/// </summary>
internal sealed class NavigationTools : IEditorPanel
{
    public const string WindowTitle = "Navigation";

    private readonly App _app;
    private readonly EditorState _state;
    private NavBakeSettings _settings;

    private NavigationTools(App app, EditorState state, NavBridge nav)
    {
        _app = app;
        _state = state;
        Nav = nav;
        Baker = new NavMeshBaker(nav, app.Resources.Get<AssetServer>());
        View = new NavigationDebugDraw(nav);
        _settings = nav.GetSettings();
    }

    /// <summary>Binds to the app's navigation, or null without it.</summary>
    public static NavigationTools? TryCreate(App app, EditorState state) =>
        NavBridge.TryCreate(app.Resources) is { } nav ? new NavigationTools(app, state, nav) : null;

    public string Title => WindowTitle;
    public NavBridge Nav { get; }
    public NavMeshBaker Baker { get; }
    public NavigationDebugDraw View { get; }

    /// <summary>View &gt; Navigation.</summary>
    public bool Show { get; set; }

    /// <summary>The click-to-set-destination tool (Play only).</summary>
    public bool ClickToMove { get; set; }

    /// <summary>The last destination the tool set, for its marker.</summary>
    public Vector3? LastDestination { get; private set; }

    /// <summary>The bake settings the panel shows (copied from the navmesh at start).</summary>
    public ref NavBakeSettings Settings => ref _settings;

    public void Draw(EditorContext context)
    {
        var gui = context.Gui;
        Baker.Poll();
        gui.Label(Nav.IsReady ? "Navmesh ready" : "No navmesh");
        gui.SameLine();
        var show = Show;
        if (gui.Checkbox("Show (View > Navigation)", ref show)) Show = show;

        if (gui.CollapsingHeader("Bake"))
        {
            gui.FloatField("Agent radius", ref _settings.AgentRadius, 0.01f, 0.01f, 10f);
            gui.FloatField("Agent height", ref _settings.AgentHeight, 0.01f, 0.05f, 20f);
            gui.FloatField("Max climb", ref _settings.AgentMaxClimb, 0.01f, 0f, 10f);
            gui.FloatField("Max slope (deg)", ref _settings.AgentMaxSlope, 0.5f, 0f, 90f);
            gui.FloatField("Cell size", ref _settings.CellSize, 0.005f, 0.01f, 5f);
            var target = NavMeshBaker.PathFor(_state.ScenePath);
            gui.LabelDim("Writes " + target);
            var running = Baker.State == NavBakeState.Running;
            gui.BeginDisabled(running);
            if (gui.Button("Bake")) Baker.Start(_state.ScenePath, _settings);
            gui.EndDisabled();
            gui.Tooltip("Bakes from the scene's static colliders (NavigationPhysics3DPlugin) and NavOffMeshLink components, on a background thread.");
            if (running)
            {
                gui.SameLine();
                if (gui.SmallButton("Cancel")) Baker.Cancel();
                var t = (float)Baker.Elapsed;
                gui.ProgressBar(t - MathF.Floor(t), "Baking...");
            }
            gui.SameLine();
            gui.BeginDisabled(running || !Baker.Exists(target));
            if (gui.Button("Use this navmesh")) Baker.Use(target);
            gui.EndDisabled();
            gui.Tooltip("Loads " + target + " into the navmesh and follows changes to it. Games load it with NavMeshAsset.Load and NavMesh3D.Use.");
            if (Baker.Message is { } message)
            {
                if (Baker.State == NavBakeState.Failed) gui.LabelColored(new Color(255, 120, 100, 255), message);
                else gui.LabelWrapped(message);
            }
        }

        if (gui.CollapsingHeader("Agents"))
        {
            var count = Nav.Agents.Fill();
            gui.LabelDim(count == 1 ? "1 agent" : count + " agents");
            var click = ClickToMove;
            gui.BeginDisabled(!_state.IsPlaying);
            if (gui.Checkbox("Click to set destination", ref click)) ClickToMove = click;
            gui.EndDisabled();
            gui.Tooltip("In Play: a left click in the view sends the selected agents there (on the navmesh nearest the clicked surface).");
            if (Nav.GridWidth > 0) gui.LabelDim($"2D grid: {Nav.GridWidth} x {Nav.GridHeight} cells");
        }
    }

    /// <summary>The click tool, every editor frame: a left click over the scene sets the selected agents' destination.</summary>
    public void Update(EditorContext context)
    {
        if (!ClickToMove) return;
        if (!_state.IsPlaying)
        {
            ClickToMove = false;
            return;
        }
        var agents = false;
        foreach (var e in _state.Selection) agents |= Nav.IsAgent(e);
        if (!agents) return;
        if (context.IsEditView) context.CaptureViewport = true; // the click is the tool's, not a selection
        var io = ImGui.GetIO();
        if (io.WantCaptureMouse || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;
        var (origin, direction) = context.IsEditView || !_app.Resources.TryGet<Cameras>(out var cameras)
            ? context.Viewport.ScreenRay(io.MousePos)
            : cameras.ScreenRay(io.MousePos);
        if (!TryDestination(origin, direction, out var destination))
        {
            context.SetStatus("No navmesh under the cursor.");
            return;
        }
        var n = 0;
        foreach (var e in _state.Selection)
            if (Nav.SetDestination(e, destination)) n++;
        LastDestination = destination;
        context.SetStatus($"Sent {n} agent(s) to {destination.X:0.0}, {destination.Y:0.0}, {destination.Z:0.0}");
    }

    /// <summary>The navmesh point for a view ray: the surface it hits (rendered meshes), else the y = 0 plane, snapped to the navmesh.</summary>
    internal bool TryDestination(Vector3 origin, Vector3 direction, out Vector3 destination)
    {
        destination = default;
        Vector3 hit;
        if (_state.Ui is { } ui && ui.Picking.Surface(origin, direction, 10_000f, default, out var surface)) hit = surface;
        else if (MathF.Abs(direction.Y) > 1e-5f && -origin.Y / direction.Y is var t and > 0) hit = origin + direction * t;
        else return false;
        return Nav.SamplePosition(hit, 2f, out destination);
    }

    /// <summary>Records the view and the destination marker (call in <see cref="Phase.Update"/>).</summary>
    public void Record(Draw draw)
    {
        if (Show) View.Record(draw);
        if (ClickToMove && LastDestination is { } d)
        {
            var c = new Color(255, 230, 80, 255);
            draw.SphereWire(d, 0.25f, c);
            draw.Line3D(d, d + new Vector3(0, 1, 0), c);
        }
    }
}
