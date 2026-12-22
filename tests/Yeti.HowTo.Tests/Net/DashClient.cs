using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Net;

namespace NetGame;

/// <summary>Sends the dash key, and draws dashing balls bigger.</summary>
public sealed class DashClientPlugin : IPlugin
{
    public void Build(App app)
    {
        DashNet.Configure(app.Resources.Get<NetClient>());
        var key = app.Resources.Get<InputActions>().Button("dash").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        app.AddSystem(Phase.FixedUpdate, new SendDashSystem(key, app.Resources.Get<NetInput<DashInput>>()));
        app.AddSystem(Phase.Update, new DashVisualsSystem());
    }
}

public sealed class SendDashSystem(InputAction key, NetInput<DashInput> input) : GameSystem
{
    protected override void OnUpdate() => input.Current.Pressed = key.IsDown;
}

public sealed class DashVisualsSystem : QuerySystem<Dash, Ball, CircleShape>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                chunk.Span3[i].Radius = chunk.Span2[i].Radius * (chunk.Span1[i].Left > 0f ? 1.4f : 1f);
    }
}
