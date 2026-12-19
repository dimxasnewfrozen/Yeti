using System.Numerics;
using Microsoft.Extensions.Logging;
using Sandbox3D;
using Yeti;
using Yeti.Animation;
using Yeti.Graphics;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// Hidden M17 check flags. Each drives the scene from fixed ticks, logs what happened, saves a screenshot at a chosen
/// tick and exits:
/// <list type="bullet">
/// <item><c>--hero</c>: the hero runs up the ramp, jumps off the deck (<c>sandbox3d-hero-jump.png</c> mid-air), lands,
/// stops and waves (<c>sandbox3d-hero-wave.png</c>).</item>
/// <item><c>--hero-platform</c>: the hero stands on the moving platform and waves; logs its offset in the platform's
/// frame, which stays put while the platform moves and turns (<c>sandbox3d-hero-platform.png</c>).</item>
/// <item><c>--hero-terrain</c> (M18, implies <c>--terrain</c>): the hero walks off the ground box onto the terrain and runs up
/// the dirt path into the hills; logs its height and ground (<c>sandbox3d-hero-terrain.png</c> on the slope).</item>
/// <item><c>--click-walk</c>: once the navmesh is baked, sends every walker to one point, as a Ctrl+click near them would
/// (<c>sandbox3d-click-walk.png</c> while they walk; <c>--nav-debug</c> adds the navmesh and paths).</item>
/// </list>
/// </summary>
internal static class Scripted
{
    public static void Add(App app, string[] args, CharacterView view, WalkOrders orders)
    {
        Script? script = args.Contains("--hero") ? new HeroRun()
            : args.Contains("--hero-platform") ? new HeroPlatform()
            : args.Contains("--hero-terrain") ? new HeroTerrain()
            : args.Contains("--click-walk") ? new ClickWalk(orders, app.Resources.Get<NavMesh3D>())
            : null;
        if (script == null) return;
        view.Scripted = script is not ClickWalk;
        app.AddSystem(Phase.FixedUpdate, new ScriptSystem(script, view), SystemOrder.BeforePhysics);
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            if (script.Screenshot is { } name)
            {
                app.Resources.Get<Window>().Screenshot(name);
                app.Log.LogInformation("script: tick {Tick} saved {Name}", app.Time.FixedTick, name);
                script.Screenshot = null;
            }
            if (script.Done) app.RequestExit();
        }), SystemOrder.Late + 20);
    }

    /// <summary>A scripted run: called once per fixed step with the step number since the run started.</summary>
    private abstract class Script
    {
        public string? Screenshot;
        public bool Done;
        public abstract void Step(App app, CharacterView view, long tick);

        protected static void Log(App app, CharacterView view, long tick, string what)
        {
            var hero = view.Hero;
            hero.TryGet<CharacterControllerState3D>(out var state);
            var animators = app.Resources.Get<Animators>();
            var layers = "";
            for (var l = 0; l < animators.LayerCount(hero); l++)
                if (animators.TryGetLayerState(hero, l, out var layer)) layers += $" [{layer}]";
            var anim = hero.Get<AnimationParameters>();
            // The feet as last posed (IK included): with foot placement, on uneven ground they differ in height.
            var feet = "";
            foreach (var bone in (ReadOnlySpan<string>)["Foot.L", "Foot.R"])
                if (animators.TryGetBoneMatrix(hero, animators.FindBone(hero, bone), out var m)) feet += $" {bone} {m.Translation.Y:0.000}";
            app.Log.LogInformation("script {What}: tick {Tick} hero at {Position} grounded {Grounded} on {Ground} speed {Speed:0.00} waveWeight {Wave:0.00}{Layers}{Feet}",
                what, tick, hero.Get<Transform3D>().Position, state.IsGrounded, state.GroundEntity.IsAlive ? state.GroundEntity.Id : 0,
                anim.GetFloat("speed"), anim.GetFloat("waveWeight"), layers, feet);
        }
    }

    private sealed class ScriptSystem(Script script, CharacterView view) : GameSystem
    {
        private long _start = -1;

        protected override void OnUpdate()
        {
            if (!view.Hero.IsAlive || script.Done) return;
            if (_start < 0) _start = App.Time.FixedTick;
            script.Step(App, view, App.Time.FixedTick - _start);
        }
    }

    private sealed class HeroRun : Script
    {
        public override void Step(App app, CharacterView view, long tick)
        {
            ref var input = ref view.Hero.Get<HeroInput>();
            input.Move = tick switch
            {
                < 20 => Vector2.Zero,
                < 105 => new Vector2(-1, 0),        // run up the ramp and across the deck
                < 150 => new Vector2(-0.2f, -1f),   // jump off the deck's corner, towards the steps
                _ => Vector2.Zero,
            };
            if (tick == 112) input.Jump = true;
            if (tick == 165) input.Wave = true;
            if (tick % 15 == 0 || tick is 113 or 126) Log(app, view, tick, "hero");
            if (tick == 126) Screenshot = "sandbox3d-hero-jump.png";
            if (tick == 205) Screenshot = "sandbox3d-hero-wave.png";
            if (tick == 215) Done = true;
        }
    }

    private sealed class HeroPlatform : Script
    {
        private Entity _platform;

        public override void Step(App app, CharacterView view, long tick)
        {
            if (!_platform.IsAlive)
                foreach (var chunk in app.World.Query<MovingPlatform>().Chunks)
                    if (chunk.Length > 0) _platform = chunk.Entities[0];
            var platform = _platform.Get<Transform3D>();
            if (tick == 10)
                view.Hero.Teleport(view.Hero.Get<Transform3D>() with { Position = platform.Position + new Vector3(0.3f, Course.PlatformSize.Y / 2 + 0.02f, 0.2f) });
            if (tick == 150) view.Hero.Get<HeroInput>().Wave = true;
            if (tick >= 30 && tick % 30 == 0)
            {
                // The hero's position and facing in the platform's frame: constant while it rides.
                var hero = view.Hero.Get<Transform3D>();
                var local = Vector3.Transform(hero.Position - platform.Position, Quaternion.Conjugate(platform.Rotation));
                var turn = Quaternion.Concatenate(Quaternion.Conjugate(platform.Rotation), hero.Rotation);
                app.Log.LogInformation("script platform: tick {Tick} platform at {Platform} hero local {Local} relative yaw {Yaw:0.000}",
                    tick, platform.Position, local, 2 * MathF.Atan2(turn.Y, turn.W));
                Log(app, view, tick, "platform");
            }
            if (tick == 185) Screenshot = "sandbox3d-hero-platform.png";
            if (tick == 300) Done = true;
        }
    }

    private sealed class HeroTerrain : Script
    {
        public override void Step(App app, CharacterView view, long tick)
        {
            ref var input = ref view.Hero.Get<HeroInput>();
            if (tick == 5)
                view.Hero.Teleport(view.Hero.Get<Transform3D>() with { Position = new Vector3(12f, 0f, 4f), Rotation = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0, 0) });
            input.Move = tick is >= 20 and < 165 ? new Vector2(1f, 0.15f * MathF.Cos(tick * 0.02f)) : Vector2.Zero;
            if (tick % 20 == 0) Log(app, view, tick, "terrain");
            if (tick == 175) Screenshot = "sandbox3d-hero-terrain.png";
            if (tick == 280) Done = true;
        }
    }

    private sealed class ClickWalk(WalkOrders orders, NavMesh3D mesh) : Script
    {
        private static readonly Vector3 Point = new(-4f, 0f, 9f);
        private long _sentAt = -1;

        public override void Step(App app, CharacterView view, long tick)
        {
            if (_sentAt < 0)
            {
                if (!mesh.IsReady || tick < 30) return;
                _sentAt = tick;
                orders.Pending.Add(Point); // what a Ctrl+click on the ground there queues
                orders.Last = Point;
                orders.LastTime = app.Time.RealElapsed + 1e6; // keep the marker up for the screenshot
                Walkers.Send(app.World, mesh, Point, 30f); // every walker, so the picture shows them all
                orders.Pending.Clear();
                app.Log.LogInformation("script click-walk: tick {Tick} sent the walkers to {Point}; navmesh {Polygons} polygons", tick, Point, mesh.Data?.PolygonCount);
            }
            var since = tick - _sentAt;
            if (since % 60 == 0 || since == 100)
                foreach (var chunk in app.World.Query<Transform3D, NavAgent, AnimationParameters>().Chunks)
                    for (var i = 0; i < chunk.Length; i++)
                    {
                        var agent = chunk.Span2[i];
                        app.Log.LogInformation("script click-walk: +{Since} walker {Id} at {Position} {Status} remaining {Remaining:0.0} desired {Desired:0.00} anim speed {Speed:0.00}",
                            since, chunk.Entities[i].Id, chunk.Span1[i].Position, agent.Status, agent.RemainingDistance, agent.DesiredVelocity.Length(), chunk.Span3[i].GetFloat("speed"));
                    }
            if (since == 100) Screenshot = "sandbox3d-click-walk.png";
            if (since == 420) Done = true;
        }
    }
}
