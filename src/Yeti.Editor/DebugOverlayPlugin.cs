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
/// <see cref="InputDevices.KeyboardCapturedByUI"/>, so clicking or typing in an ImGui window doesn't also
/// trigger game input actions (one frame of latency, as usual for ImGui).
/// The overlay system is appended to <see cref="Phase.RenderUI"/> at startup, after <see cref="ClientPlugin"/>'s, so it
/// draws on top of <see cref="Draw.Screen"/> and is included in <see cref="Window.Screenshot"/>.
/// </remarks>
public sealed class DebugOverlayPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.HasPlugin<ClientPlugin>())
            throw new InvalidOperationException($"{nameof(DebugOverlayPlugin)} requires {nameof(ClientPlugin)} to be added first.");

        app.OnStartup(a =>
        {
            rlImGui.Setup(darkTheme: true);
            a.AddSystem(Phase.RenderUI, new ImGuiFrameSystem(a), SystemOrder.Final); // after the client's screen pass
        });
        app.OnShutdown(_ => rlImGui.Shutdown());
    }

    private sealed class ImGuiFrameSystem(App app) : GameSystem
    {
        private readonly InputDevices _devices = app.Resources.Get<InputDevices>();
        private readonly Window _window = app.Resources.Get<Window>();
        private readonly Cameras _cameras = app.Resources.Get<Cameras>();
        private bool _visible = true;

        protected override void OnUpdate()
        {
            if (_devices.WasKeyPressed(Key.F1))
                _visible = !_visible;

            rlImGui.Begin();
            if (_visible) DrawStats();
            var io = ImGui.GetIO();
            _devices.MouseCapturedByUI = io.WantCaptureMouse;
            _devices.KeyboardCapturedByUI = io.WantCaptureKeyboard;
            rlImGui.End();
        }

        private void DrawStats()
        {
            var time = app.Time;
            ImGui.SetNextWindowPos(new System.Numerics.Vector2(10, 10), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowBgAlpha(0.75f);
            if (ImGui.Begin("Yeti", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing))
            {
                ImGui.Text($"FPS        {Raylib_cs.Raylib.GetFPS()}");
                ImGui.Text($"Frame      {time.RealDelta * 1000:F2} ms");
                ImGui.Text($"Time scale {time.Scale:0.###}{(time.Paused ? "  PAUSED" : "")}");
                ImGui.Text($"Fixed tick {time.FixedTick}  ({time.FixedStepsThisFrame}/frame)");
                ImGui.Text($"Entities   {app.World.Count}");
                ImGui.Text($"Window     {_window.Width}x{_window.Height}  cameras {_cameras.Count}");
                ImGui.TextDisabled("F1 to hide");
            }
            ImGui.End();
        }
    }
}
