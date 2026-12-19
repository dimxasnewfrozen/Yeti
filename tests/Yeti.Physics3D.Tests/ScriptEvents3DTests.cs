using System.Numerics;
using Yeti.Scripting;
using Yeti.Transforms;
using static Yeti.Physics3D.Tests.Kit3D;

namespace Yeti.Physics3D.Tests;

/// <summary>Physics events reaching entity scripts inside the step (D-047).</summary>
public class ScriptEvents3DTests
{
    public sealed class Listener : Script,
        IScriptHandler<CollisionEnter3D>, IScriptHandler<CollisionExit3D>,
        IScriptHandler<TriggerEnter3D>, IScriptHandler<TriggerExit3D>, IScriptHandler<JointBrokenEvent3D>
    {
        public List<string> Log = [];
        public string Name = "";
        public List<CollisionEnter3D> Enters = [];
        public List<TriggerEnter3D> TriggerEnters = [];
        public Action? OnEnter;

        public void OnEvent(in CollisionEnter3D e)
        {
            Assert.Equal(Entity, e.Self);
            Enters.Add(e);
            Log.Add($"begin:{Name}");
            OnEnter?.Invoke();
        }

        public void OnEvent(in CollisionExit3D e)
        {
            Assert.Equal(Entity, e.Self);
            Log.Add($"end:{Name}");
        }

        public void OnEvent(in TriggerEnter3D e)
        {
            Assert.Equal(Entity, e.Self);
            TriggerEnters.Add(e);
            Log.Add($"enter:{Name}");
        }

        public void OnEvent(in TriggerExit3D e)
        {
            Assert.Equal(Entity, e.Self);
            Log.Add($"exit:{Name}");
        }

        public void OnEvent(in JointBrokenEvent3D e)
        {
            Assert.Equal(Entity, e.Joint);
            Log.Add($"broken:{Name}");
        }

        public override void OnFixedUpdate() => Log.Add($"fixed:{Name}");
    }

    private static Listener Listen(App app, Entity e, string name, List<string> log)
    {
        var s = app.Scripts().Add<Listener>(e);
        s.Name = name;
        s.Log = log;
        return s;
    }

    [Fact]
    public void Collision_enter_and_exit_reach_both_entities_before_fixed_updates()
    {
        var app = NewApp(out var rec);
        var log = new List<string>();
        var ground = app.Ground();
        var cube = app.Cube(new Vector3(0, 1, 0));
        var g = Listen(app, ground, "ground", log);
        var c = Listen(app, cube, "cube", log);
        app.Step(60);

        var begin = Assert.Single(rec.Begin);
        var cEnter = Assert.Single(c.Enters);
        var gEnter = Assert.Single(g.Enters);
        Assert.Equal((cube, ground), (cEnter.Self, cEnter.Other));
        Assert.Equal((ground, cube), (gEnter.Self, gEnter.Other));
        Assert.Equal(-cEnter.Normal, gEnter.Normal);
        Assert.True(cEnter.Normal.Y < -0.9f, $"from the cube down to the ground, got {cEnter.Normal}");
        var first = log.FindIndex(l => l.StartsWith("begin:", StringComparison.Ordinal));
        Assert.Equal(begin.A == cube ? "begin:cube" : "begin:ground", log[first]);
        // Same step: the handlers ran before that step's fixed updates.
        Assert.StartsWith("begin:", log[first + 1]);
        Assert.StartsWith("fixed:", log[first + 2]);

        log.Clear();
        cube.Get<Transform3D>().Position = new Vector3(0, 5, 0);
        app.Step(2);
        Assert.Contains("end:cube", log);
        Assert.Contains("end:ground", log);
    }

    [Fact]
    public void Trigger_enter_and_exit_reach_both_entities()
    {
        var app = NewApp();
        var log = new List<string>();
        var trigger = app.Body(new Vector3(0, -3, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(4, 1, 4)) with { IsTrigger = true });
        var cube = app.Cube(Vector3.Zero);
        var t = Listen(app, trigger, "trigger", log);
        var c = Listen(app, cube, "cube", log);
        app.Step(120);
        Assert.Equal(["enter:trigger", "enter:cube", "exit:trigger", "exit:cube"], log.Where(l => !l.StartsWith("fixed", StringComparison.Ordinal)));
        Assert.True(Assert.Single(t.TriggerEnters).SelfIsTrigger);
        Assert.False(Assert.Single(c.TriggerEnters).SelfIsTrigger);
    }

    [Fact]
    public void Joint_broken_reaches_the_joint_entity_script()
    {
        var app = NewApp();
        var log = new List<string>();
        var cube = app.Cube(Vector3.Zero);
        cube.Add(Joint3D.Distance(default, Vector3.Zero, new Vector3(0, 1, 0), 1) with { BreakForce = 0.5f });
        Listen(app, cube, "cube", log);
        app.Step(10);
        Assert.Single(log, l => l == "broken:cube");
    }

    [Fact]
    public void Handlers_deleting_bodies_mid_dispatch_are_safe()
    {
        var app = NewApp();
        var log = new List<string>();
        var ground = app.Ground();
        var cubes = new List<Entity>();
        for (var i = 0; i < 5; i++) cubes.Add(app.Cube(new Vector3(-4 + i * 2, 1, 0)));
        var listeners = new List<Listener>();
        for (var i = 0; i < 5; i++)
        {
            var self = cubes[i];
            var neighbour = i + 1 < 5 ? cubes[i + 1] : default;
            var s = Listen(app, self, $"cube{i}", log);
            s.OnEnter = () =>
            {
                if (neighbour.IsAlive) neighbour.Delete();
                self.Delete();
            };
            listeners.Add(s);
        }
        Listen(app, ground, "ground", log);
        app.Step(90);

        Assert.All(cubes, c => Assert.False(c.IsAlive));
        Assert.Equal(1, app.Physics().BodyCount);
        Assert.All(listeners, l => Assert.True(l.Enabled, $"{l.Name} faulted"));
    }

    private static readonly Action<ScriptRunner?, CollisionEvents3D> Raise =
        typeof(PhysicsWorld3D).Assembly.GetType("Yeti.Physics3D.ScriptEventRaiser3D", throwOnError: true)!
            .GetMethod("Raise")!.CreateDelegate<Action<ScriptRunner?, CollisionEvents3D>>();

    public sealed class Counter : Script, IScriptHandler<CollisionEnter3D>
    {
        public int Count;
        public void OnEvent(in CollisionEnter3D e) => Count++;
    }

    [Fact]
    public void Raising_events_allocates_nothing_with_or_without_scripts()
    {
        var app = NewApp();
        var ground = app.Ground();
        for (var i = 0; i < 3; i++) app.Cube(new Vector3(-3 + i * 3, 1, 0));
        var events = app.Resources.Get<CollisionEvents3D>();
        var runner = app.Scripts();
        while (events.Begin.Length == 0) app.Step();

        Raise(null, events);
        Raise(runner, events);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Raise(null, events);
            Raise(runner, events);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        var counter = runner.Add<Counter>(ground);
        runner.Add<Counter>(app.World.CreateEntity());
        runner.Sync();
        Raise(runner, events);
        var start = counter.Count;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) Raise(runner, events);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(start + 1000 * events.Begin.Length, counter.Count);
    }

    public sealed class AllCounter : Script, IScriptHandler<CollisionEnter3D>, IScriptHandler<CollisionExit3D>,
        IScriptHandler<TriggerEnter3D>, IScriptHandler<TriggerExit3D>
    {
        public int Count;
        public void OnEvent(in CollisionEnter3D e) => Count++;
        public void OnEvent(in CollisionExit3D e) => Count++;
        public void OnEvent(in TriggerEnter3D e) => Count++;
        public void OnEvent(in TriggerExit3D e) => Count++;
    }

    [Fact]
    public void Steps_with_contact_events_allocate_nothing_once_warm_with_or_without_scripts()
    {
        // Bepu keeps its own pools, so once they have grown a step allocates nothing (D-020), events or not.
        foreach (var scripts in new[] { false, true })
        {
            var app = NewApp(out var rec);
            var floating = new RigidBody3D { GravityScale = 0 };
            var wall = app.Body(new Vector3(3, 0, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 4, 4)));
            var trigger = app.Body(new Vector3(0, 0, 5), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 4, 4)) with { IsTrigger = true });
            var cube = app.Body(Vector3.Zero, floating, Collider3D.Box(Vector3.One));
            var ball = app.Body(new Vector3(-3, 0, 5), floating, Collider3D.Sphere(0.4f));
            AllCounter? counter = null;
            if (scripts)
            {
                counter = app.Scripts().Add<AllCounter>(wall);
                app.Scripts().Add<AllCounter>(trigger);
            }
            var events = app.Resources.Get<CollisionEvents3D>();
            var step = 0;
            void Shuttle(int steps, ref int seen)
            {
                for (var end = step + steps; step < end; step++)
                {
                    // The cube bumps the wall and backs off, the ball crosses the trigger and back (a 120-step cycle).
                    var sign = step / 60 % 2 == 0 ? 1f : -1f;
                    app.Physics().SetVelocity(cube, new Vector3(sign * 4, 0, 0));
                    app.Physics().SetVelocity(ball, new Vector3(sign * 6, 0, 0));
                    app.Step();
                    seen += events.Begin.Length + events.End.Length;
                }
            }

            var ignored = 0;
            Shuttle(600, ref ignored); // warm up: Bepu's pools and the event buffers reach their size
            rec.Clear(); // the test's recorder keeps its lists' capacity, so it doesn't allocate from here

            // Measure whole cycles on this thread. The runtime can still do one-time, process-wide work on it here: about
            // 12 KB tied to tiered PGO recompilation (it moves with DOTNET_TieredCompilation=0 and goes away with
            // DOTNET_TieredPGO=0), normally around step 30 but past the warm-up when the machine is loaded. A real
            // per-step allocation shows in every window, so the cleanest of a few must be 0.
            var windows = new List<string>();
            var clean = false;
            for (var w = 0; w < 5 && !clean; w++)
            {
                var start = counter?.Count ?? 0;
                var seen = 0;
                var before = GC.GetAllocatedBytesForCurrentThread();
                Shuttle(240, ref seen);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                windows.Add($"{allocated} B");
                Assert.True(seen >= 4, $"the cube keeps touching and leaving the wall during the measurement ({seen})");
                if (counter != null) Assert.True(counter.Count - start >= seen, "the wall's script got every contact event");
                clean = allocated == 0;
            }
            Assert.True(clean, $"every 240-step window allocated (scripts: {scripts}): {string.Join(", ", windows)}");
        }
    }
}
