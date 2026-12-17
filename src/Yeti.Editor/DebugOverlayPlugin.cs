using ImGuiNET;
using rlImGui_cs;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.Editor;

/// <summary>
/// Sets up Dear ImGui on the raylib window and shows a stats overlay (toggle with F1).
/// Requires <see cref="ClientPlugin"/>; add it after.
/// </summary>
/// <remarks>
/// Each frame it reports ImGui's mouse/keyboard capture to <see cref="InputDevices.MouseCapturedByUI"/> and
/// <see cref="InputDevices.KeyboardCapturedByUI"/> (and, while the editor's edit view is on, captures gamepads with
/// <see cref="InputDevices.GamepadCapturedByUI"/>), so clicking or typing in an ImGui window doesn't also
/// trigger game input actions (one frame of latency, as usual for ImGui).
/// The overlay system is appended to <see cref="Phase.RenderUI"/> at startup, after <see cref="ClientPlugin"/>'s, so it
/// draws on top of <see cref="Draw.Screen"/> and is included in <see cref="Window.Screenshot"/>.
/// <see cref="EditorPlugin"/> adds this plugin itself and draws its panels inside the same ImGui frame.
/// </remarks>
public sealed class DebugOverlayPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.HasPlugin<ClientPlugin>())
            throw new InvalidOperationException($"{nameof(DebugOverlayPlugin)} requires {nameof(ClientPlugin)} to be added first.");

        var layers = app.Resources.GetOrInsert(() => new ImGuiLayers());
        app.OnStartup(a =>
        {
            rlImGui.Setup(darkTheme: true, enableDocking: true);
            a.AddSystem(Phase.RenderUI, new ImGuiFrameSystem(a, layers), SystemOrder.Final); // after the client's screen pass
        });
        app.OnShutdown(_ => rlImGui.Shutdown());
    }

    private sealed class ImGuiFrameSystem(App app, ImGuiLayers layers) : GameSystem
    {
        private readonly InputDevices _devices = app.Resources.Get<InputDevices>();
        private readonly StatsView _stats = new(app);
        private bool _visible = true;

        protected override void OnUpdate()
        {
            // The raylib input backend drains raylib's char queue in First (into InputDevices.Text), so rlImGui's own
            // GetCharPressed loop in Begin finds it empty: hand ImGui the typed characters here instead (no doubling).
            var typed = _devices.Text;
            if (!typed.IsEmpty)
            {
                var input = ImGui.GetIO();
                for (var i = 0; i < typed.Length; i++)
                    input.AddInputCharacterUTF16(typed[i]);
            }

            rlImGui.Begin();
            var io = ImGui.GetIO();
            if (_devices.WasKeyPressed(Key.F1) && !io.WantTextInput)
                _visible = !_visible;

            var list = layers.List;
            for (var i = 0; i < list.Count; i++)
                list[i].Draw();
            if (_visible && !layers.HideOverlay) DrawOverlay();

            _devices.MouseCapturedByUI = io.WantCaptureMouse || layers.CaptureInput;
            _devices.KeyboardCapturedByUI = io.WantCaptureKeyboard || layers.CaptureInput;
            _devices.GamepadCapturedByUI = layers.CaptureInput; // ImGui doesn't navigate with pads; only the edit view takes them

            rlImGui.End();
        }

        private void DrawOverlay()
        {
            ImGui.SetNextWindowPos(new System.Numerics.Vector2(10, 10), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowBgAlpha(0.75f);
            if (ImGui.Begin("Yeti", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoDocking))
            {
                _stats.Draw();
                ImGui.TextDisabled("F1 to hide");
            }
            ImGui.End();
        }
    }
}

/// <summary>Something drawn inside the single ImGui frame of <see cref="DebugOverlayPlugin"/>.</summary>
internal interface IImGuiLayer
{
    void Draw();
}

/// <summary>Layers drawn in the overlay's ImGui frame, before the stats overlay. A resource.</summary>
internal sealed class ImGuiLayers
{
    public readonly List<IImGuiLayer> List = [];

    /// <summary>Set by a layer (the editor in edit mode) that shows the stats itself.</summary>
    public bool HideOverlay;

    /// <summary>Set by a layer (the editor while editing) that takes all mouse and keyboard input from game actions.</summary>
    public bool CaptureInput;
}

/// <summary>The frame stats, shared by the F1 overlay and the editor's Stats panel.</summary>
internal sealed class StatsView(App app)
{
    private readonly Window _window = app.Resources.Get<Window>();
    private readonly Cameras _cameras = app.Resources.Get<Cameras>();

    public void Draw()
    {
        var time = app.Time;
        ImGui.Text($"FPS        {Raylib_cs.Raylib.GetFPS()}");
        ImGui.Text($"Frame      {time.RealDelta * 1000:F2} ms");
        ImGui.Text($"Time scale {time.Scale:0.###}{(time.Paused ? "  PAUSED" : "")}");
        ImGui.Text($"Fixed tick {time.FixedTick}  ({time.FixedStepsThisFrame}/frame)");
        ImGui.Text($"Entities   {app.World.Count}");
        ImGui.Text($"Window     {_window.Width}x{_window.Height}  cameras {_cameras.Count}");
    }
}
