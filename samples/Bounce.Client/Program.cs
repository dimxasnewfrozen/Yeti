using System.Numerics;
using Bounce;
using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;
using Raylib_cs;
using Yeti;
using Yeti.Client;

var app = new App(new AppConfig { Name = "Bounce" })
    .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
#if DEBUG
    .AddPlugin<Yeti.Editor.DebugOverlayPlugin>()
#endif
    .AddPlugin<BouncePlugin>();

app.AddSystem(Phase.Update, new FitArenaToWindowSystem(app.Resources.Get<Arena>()));
app.AddSystem(Phase.Render, new BallRenderSystem(app.Time));

// --smoke <seconds>: save bounce-smoke.png and exit after N seconds (CI / quick checks).
if (args is ["--smoke", var secs])
{
    var after = double.Parse(secs, System.Globalization.CultureInfo.InvariantCulture);
    app.AddSystem(Phase.RenderUI, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.Elapsed < after) return;
        Raylib.TakeScreenshot("bounce-smoke.png");
        app.RequestExit();
    }));
}

app.Run();

/// <summary>Keeps the playfield the size of the window.</summary>
sealed class FitArenaToWindowSystem(Arena arena) : BaseSystem
{
    protected override void OnUpdateGroup()
    {
        arena.Width = Raylib.GetScreenWidth();
        arena.Height = Raylib.GetScreenHeight();
    }
}

/// <summary>Draws balls interpolated between the last two fixed steps for smooth motion at any FPS.</summary>
sealed class BallRenderSystem(Time time) : QuerySystem<Position2D, PreviousPosition2D, Ball>
{
    protected override void OnUpdate()
    {
        var alpha = (float)time.FixedAlpha;
        Query.ForEachEntity((ref Position2D pos, ref PreviousPosition2D prev, ref Ball ball, Entity _) =>
        {
            var p = Vector2.Lerp(prev.Value, pos.Value, alpha);
            var c = ball.Rgba;
            Raylib.DrawCircleV(p, ball.Radius, new Color((byte)(c >> 16), (byte)(c >> 8), (byte)c, (byte)(c >> 24)));
        });
    }
}
