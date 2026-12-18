using System.Globalization;
using Forest;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.AI;
using Yeti.Atmosphere;
using Yeti.Dialogue;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Transforms;

// The Forest slice without a window: the same level, navmesh, enemies' behaviour trees, combat (attack windows from the
// clips' timing, since nothing animates here) and day clock. A real multiplayer server would add Yeti.Net and drive
// each player's PlayerInput from the network; this one shows that the gameplay runs headless.
//   --ticks N                 exit after N fixed ticks (CI)
//   --save-navmesh <file>     bake the navmesh, save it and exit (assets/forest.navmesh)
//   --prebaked-navmesh        load assets/forest.navmesh instead of baking
var ticksAt = Array.IndexOf(args, "--ticks");
var maxTicks = ticksAt >= 0 && ticksAt + 1 < args.Length ? long.Parse(args[ticksAt + 1], CultureInfo.InvariantCulture) : long.MaxValue;
var saveAt = Array.IndexOf(args, "--save-navmesh");
var savePath = saveAt >= 0 && saveAt + 1 < args.Length ? args[saveAt + 1] : null;

var app = new App(new AppConfig { Name = "Forest.Server", FixedHz = 60, HeadlessTickHz = 60 })
    .AddPlugin(new ForestPlugin(new ForestConfig { TimedAttacks = true, HitStopSeconds = 0f, PrebakedNavMesh = args.Contains("--prebaked-navmesh") && savePath == null }));

var game = app.Resources.Get<ForestGame>();
var navMesh = app.Resources.Get<NavMesh3D>();
var physics = app.Resources.Get<PhysicsWorld3D>();
var started = DateTime.UtcNow;
var bakeLogged = false;
var nextReport = 1.0;
app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
{
    if (navMesh.Data is { } data && !bakeLogged)
    {
        bakeLogged = true;
        app.Log.LogInformation("navmesh ready: {Polygons} polygons in {Tiles} tiles, {Seconds:0.0} s after start", data.PolygonCount, data.TileCount,
            (DateTime.UtcNow - started).TotalSeconds);
        if (savePath != null)
        {
            using (var file = File.Create(savePath)) data.Save(file, includeSource: false);
            app.Log.LogInformation("navmesh saved to {Path} ({Bytes} bytes)", Path.GetFullPath(savePath), new FileInfo(savePath).Length);
            app.RequestExit();
            return;
        }
    }
    if (app.Time.Elapsed >= nextReport || app.Time.FixedTick >= maxTicks)
    {
        nextReport += 1.0;
        var enemies = 0;
        var chasing = 0;
        var agents = app.Resources.Get<AIAgents>();
        foreach (var chunk in app.World.Query<Enemy>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                enemies++;
                if (agents.TryGetBlackboard(chunk.Entities[i], out var bb) && bb.Find("mode") is var m and >= 0 && bb.GetString(m) == "chase") chasing++;
            }
        var hours = 0f;
        foreach (var chunk in app.World.Query<TimeOfDay>().Chunks)
            if (chunk.Length > 0) hours = chunk.Span1[0].Hours;
        var player = game.Player.IsAlive ? game.Player.Get<Transform3D>().Position : default;
        app.Log.LogInformation("tick {Tick}: player at {Player}, {Enemies} enemies ({Chasing} chasing), navmesh {Polygons} polygons, {Bodies} awake bodies, {Hours:0.00} h, quest stage {Stage}",
            app.Time.FixedTick, player, enemies, chasing, navMesh.Data?.PolygonCount ?? 0, physics.AwakeBodyCount, hours,
            Quest.Stage(app.Resources.Get<DialogueRunner>().Variables));
    }
    if (app.Time.FixedTick >= maxTicks && savePath == null) app.RequestExit();
}));

app.Run();
