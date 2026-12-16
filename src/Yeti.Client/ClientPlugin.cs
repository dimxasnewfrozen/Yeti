using Yeti.Client.Input;
using Yeti.Graphics;

namespace Yeti.Client;

/// <summary>
/// Opens the game window and drives the app from it, and sets up rendering and input. Do not add this plugin to
/// dedicated-server builds.
/// </summary>
/// <remarks>
/// <para>Adds the resources <see cref="WindowConfig"/>, <see cref="Window"/>, <see cref="Cameras"/> and
/// <see cref="Draw"/>, and the keyboard/mouse/gamepad backend (<see cref="RaylibInputPlugin"/>).</para>
/// <para>Rendering systems are appended at startup, so they run after every system added while building: the camera
/// pass (renderables plus world-space <see cref="Draw"/>) is last in <see cref="Phase.Render"/>, and
/// <see cref="Draw.Screen"/> is replayed last in <see cref="Phase.RenderUI"/>, before overlays that are also appended
/// at startup by plugins added later (such as the editor's).</para>
/// </remarks>
public sealed class ClientPlugin(WindowConfig? window = null) : IPlugin
{
    /// <summary>Creates the plugin with default window settings.</summary>
    public ClientPlugin() : this(null) { }

    /// <inheritdoc />
    public void Build(App app)
    {
        var config = window ?? new WindowConfig();
        app.Resources.Insert(config);
        var win = app.Resources.Insert(new Window(config.Title ?? app.Config.Name, config.Width, config.Height));
        var draw = app.Resources.Insert(new Draw());
        var cameras = app.Resources.Insert(new Cameras(app.World, win));
        app.Runner = new RaylibRunner(config, win, draw);
        app.AddPlugin(new RaylibInputPlugin());

        RenderableKind[] kinds = [new CircleKind(), new RectKind()];
        app.OnStartup(a =>
        {
            a.AddSystem(Phase.Render, new RenderSystem(cameras, draw, kinds));
            a.AddSystem(Phase.RenderUI, new ScreenDrawSystem(draw));
        });
    }
}
