using Friflo.Engine.ECS.Systems;
using ImGuiNET;
using rlImGui_cs;
using Yeti.Client;

namespace Yeti.Editor;

/// <summary>
/// Sets up Dear ImGui on the raylib window and shows a stats overlay (toggle with F1).
/// Requires <see cref="ClientPlugin"/>; add it after.
/// </summary>
public sealed class DebugOverlayPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.HasPlugin<ClientPlugin>())
            throw new InvalidOperationException($"{nameof(DebugOverlayPlugin)} requires {nameof(ClientPlugin)} to be added first.");

        app.OnStartup(_ => rlImGui.Setup(darkTheme: true));
        app.OnShutdown(_ => rlImGui.Shutdown());
        app.AddSystem(Phase.RenderUI, new ImGuiFrameSystem(app));
    }

    private sealed class ImGuiFrameSystem(App app) : BaseSystem
    {
        private bool _visible = true;

        protected override void OnUpdateGroup()
        {
            if (Raylib_cs.Raylib.IsKeyPressed(Raylib_cs.KeyboardKey.F1))
                _visible = !_visible;

            rlImGui.Begin();
            if (_visible) DrawStats();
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
                ImGui.Text($"Frame      {time.Delta * 1000:F2} ms");
                ImGui.Text($"Fixed tick {time.FixedTick}  ({time.FixedStepsThisFrame}/frame)");
                ImGui.Text($"Entities   {app.World.Count}");
                ImGui.TextDisabled("F1 to hide");
            }
            ImGui.End();
        }
    }
}
