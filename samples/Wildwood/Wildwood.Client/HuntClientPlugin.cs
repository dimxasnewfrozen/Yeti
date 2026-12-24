using Yeti;
using Yeti.Graphics;

namespace Wildwood.Client;

/// <summary>
/// What a player sees, hears and presses: the forest's look and dressing, the camera, the keys, the HUD, the sounds and the
/// developer panel. The game adds it after <see cref="HuntPlugin"/>; YetiEditor adds it too (<c>editorPlugins</c> in
/// <c>yeti.project.json</c>), so the level is dressed while it is edited and Play is the real game.
/// </summary>
public sealed class HuntClientPlugin : IPlugin
{
    private readonly ClientState _state;
    private readonly DevOptions _options;
    private readonly string? _backend;

    /// <summary>The game as a player gets it (YetiEditor creates the plugin this way).</summary>
    public HuntClientPlugin() : this(new ClientState(), new DevOptions(), null) { }

    internal HuntClientPlugin(ClientState state, DevOptions options, string? backend) => (_state, _options, _backend) = (state, options, backend);

    /// <inheritdoc />
    public void Build(App app)
    {
        app.Resources.Insert(_state);
        DevTools.Add(app, _options, _backend);
        var hunt = app.Resources.Get<HuntState>();
        Look.Add(app, _state);
        CameraControl.Add(app, _state);
        Controls.Add(app, _state);
        app.AddSystem(Phase.Update, new HudSystem(hunt, _state, app.Resources.Get<Draw>(), app.Resources.Get<Window>()), SystemOrder.Late + 60);
        app.AddSystem(Phase.Update, new HuntSoundsSystem(hunt, _state), SystemOrder.Late + 40);
    }
}
