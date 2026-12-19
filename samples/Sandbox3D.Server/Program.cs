using Microsoft.Extensions.Logging;
using Sandbox3D;
using Yeti;
using Yeti.Animation;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Transforms;

// Optional: --ticks N exits after N fixed ticks (used by CI smoke tests).
var ticksAt = Array.IndexOf(args, "--ticks");
var maxTicks = ticksAt >= 0 && ticksAt + 1 < args.Length ? long.Parse(args[ticksAt + 1]) : long.MaxValue;
// M17: --prebaked-navmesh loads assets/sandbox.navmesh instead of baking; --save-navmesh <file> bakes, saves and exits.
var saveAt = Array.IndexOf(args, "--save-navmesh");
var savePath = saveAt >= 0 && saveAt + 1 < args.Length ? args[saveAt + 1] : null;

// M18: --stream streams the ring of cells too; a server simulates them all, so it loads every one (LoadAll).
var stream = args.Contains("--stream");
var app = new App(new AppConfig { Name = "Sandbox3D.Server", FixedHz = 60, HeadlessTickHz = 60 })
    // M18: --terrain adds the terrain; --save-terrain <file> writes the generated terrain (assets/sandbox.terrain) and exits.
    .AddPlugin(new SandboxPlugin
    {
        PrebakedNavMesh = args.Contains("--prebaked-navmesh"), Terrain = args.Contains("--terrain"),
        Stream = stream, StreamLoadAll = stream
    });

var saveTerrainAt = Array.IndexOf(args, "--save-terrain");
if (saveTerrainAt >= 0 && saveTerrainAt + 1 < args.Length)
{
    Yeti.Terrains.TerrainFile.Save(SandboxTerrain.Generate(), args[saveTerrainAt + 1]);
    app.Log.LogInformation("terrain saved to {Path}", Path.GetFullPath(args[saveTerrainAt + 1]));
    return;
}

var goal = app.Resources.Get<GoalCount>();
var physics = app.Resources.Get<PhysicsWorld3D>();
var navMesh = app.Resources.Get<NavMesh3D>();
var props = app.World.Query<Prop>();
var heroes = app.World.Query<Transform3D, Hero, AnimationParameters>();
var walkers = app.World.Query<NavAgent, Walker>();
var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    if (savePath != null && navMesh.Data is { } data)
    {
        using (var file = File.Create(savePath)) data.Save(file);
        app.Log.LogInformation("navmesh: {Polygons} polygons in {Tiles} tiles saved to {Path}", data.PolygonCount, data.TileCount, Path.GetFullPath(savePath));
        app.RequestExit();
        return;
    }
    if (app.Time.Elapsed >= nextReport || app.Time.FixedTick >= maxTicks)
    {
        nextReport += 1.0;
        app.Log.LogInformation("tick {Tick}, bodies {Bodies}, awake {Awake}, in goal {Goal}", app.Time.FixedTick, props.Count,
            physics.AwakeBodyCount, goal.Value);
        if (stream && app.Resources.TryGet<Yeti.Streaming.WorldStreamer>(out var streamer))
            app.Log.LogInformation("streamed cells: {Loaded}/{Cells} loaded, {Pending} loading", streamer.LoadedCount, streamer.CellCount, streamer.PendingCount);
        // Headless M17: the controller, the navigation agents and the animation parameters all run here, without a graph.
        var walking = 0;
        foreach (var chunk in walkers.Chunks)
            foreach (ref readonly var agent in chunk.Span1)
                if (agent.Is(NavAgentStatus.HasPath) && !agent.Is(NavAgentStatus.Arrived)) walking++;
        foreach (var chunk in heroes.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var grounded = chunk.Entities[i].TryGet<CharacterControllerState3D>(out var state) && state.IsGrounded;
                app.Log.LogInformation("hero at {Position} grounded {Grounded} (anim speed {Speed:0.0}); navmesh {Polygons} polygons; walkers {Walking}/{Walkers} walking",
                    chunk.Span1[i].Position, grounded, chunk.Span3[i].GetFloat("speed"), navMesh.Data?.PolygonCount ?? 0, walking, walkers.Count);
            }
    }
    if (app.Time.FixedTick >= maxTicks) app.RequestExit();
}));

app.Run();
