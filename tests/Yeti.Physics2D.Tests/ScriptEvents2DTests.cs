using System.Numerics;
using Yeti.Scripting;
using Yeti.Transforms;
using static Yeti.Physics2D.Tests.Kit2D;

namespace Yeti.Physics2D.Tests;

/// <summary>Physics events reaching entity scripts inside the step (D-047).</summary>
public class ScriptEvents2DTests
{
    /// <summary>Logs every physics event it gets as "kind:self:other", plus its fixed updates.</summary>
    public sealed class Listener : Script,
        IScriptHandler<CollisionEnter2D>, IScriptHandler<CollisionExit2D>,
        IScriptHandler<TriggerEnter2D>, IScriptHandler<TriggerExit2D>, IScriptHandler<JointBrokenEvent2D>
    {
        public List<string> Log = [];
        public string Name = "";
        public List<CollisionEnter2D> Enters = [];
        public List<TriggerEnter2D> TriggerEnters = [];
        public Func<Entity, bool>? DeleteOnEnter;

        public void OnEvent(in CollisionEnter2D e)
        {
            Assert.Equal(Entity, e.Self);
            Enters.Add(e);
            Log.Add($"begin:{Name}");
            if (DeleteOnEnter?.Invoke(e.Other) == true) Entity.Delete();
        }

        public void OnEvent(in CollisionExit2D e)
        {
            Assert.Equal(Entity, e.Self);
            Log.Add($"end:{Name}");
        }

        public void OnEvent(in TriggerEnter2D e)
        {
            Assert.Equal(Entity, e.Self);
            TriggerEnters.Add(e);
            Log.Add($"enter:{Name}");
        }

        public void OnEvent(in TriggerExit2D e)
        {
            Assert.Equal(Entity, e.Self);
            Log.Add($"exit:{Name}");
        }

        public void OnEvent(in JointBrokenEvent2D e)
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
    public void Collision_enter_and_exit_reach_both_entities_with_self_relative_normals()
    {
        var app = NewApp(out var rec);
        var log = new List<string>();
        var ground = app.Ground();
        var box = app.Box(new Vector2(0, 50));
        var g = Listen(app, ground, "ground", log);
        var b = Listen(app, box, "box", log);
        app.Step(60);

        var begin = Assert.Single(rec.Begin);
        var bEnter = Assert.Single(b.Enters);
        var gEnter = Assert.Single(g.Enters);
        Assert.Equal((box, ground), (bEnter.Self, bEnter.Other));
        Assert.Equal((ground, box), (gEnter.Self, gEnter.Other));
        Assert.Equal(1f, bEnter.Normal.Y, 1e-3f); // from the box (above) down to the ground
        Assert.Equal(-1f, gEnter.Normal.Y, 1e-3f);
        // Within the pair, A receives first.
        var first = log.FindIndex(l => l.StartsWith("begin:"));
        Assert.Equal(begin.A == box ? "begin:box" : "begin:ground", log[first]);

        log.Clear();
        box.Get<Transform2D>().Position = new Vector2(0, -300); // lift it away
        app.Step(2);
        Assert.Contains("end:box", log);
        Assert.Contains("end:ground", log);
    }

    [Fact]
    public void Trigger_enter_and_exit_reach_both_entities_and_say_which_is_the_trigger()
    {
        var app = NewApp();
        var log = new List<string>();
        var trigger = app.Body(new Vector2(0, 100), RigidBody2D.Static, Collider2D.Box(new Vector2(40, 40)) with { IsTrigger = true });
        var mover = app.Body(Vector2.Zero, new RigidBody2D { GravityScale = 0 }, Collider2D.Box(new Vector2(10, 10)));
        var t = Listen(app, trigger, "trigger", log);
        var m = Listen(app, mover, "mover", log);
        app.Step();
        app.Physics().SetVelocity(mover, new Vector2(0, 300));
        app.Step(90);

        Assert.Equal(["enter:trigger", "enter:mover", "exit:trigger", "exit:mover"], log.Where(l => !l.StartsWith("fixed")));
        Assert.True(Assert.Single(t.TriggerEnters).SelfIsTrigger);
        Assert.False(Assert.Single(m.TriggerEnters).SelfIsTrigger);
        Assert.Equal(trigger, m.TriggerEnters[0].Other);
    }

    [Fact]
    public void Events_arrive_before_fixed_updates_and_in_the_documented_order()
    {
        var app = NewApp();
        var log = new List<string>();
        var ground = app.Ground();
        var trigger = app.Body(new Vector2(0, 80), RigidBody2D.Static, Collider2D.Box(new Vector2(300, 40)) with { IsTrigger = true });
        var old = app.Box(new Vector2(-100, 79.5f)); // resting on the ground, inside the trigger
        var joint = app.World.CreateEntity(Joint2D.Distance(default, Vector2.Zero, new Vector2(-100, 0), 79.5f) with { BodyA = old });
        Listen(app, ground, "ground", log);
        Listen(app, trigger, "trigger", log);
        Listen(app, joint, "joint", log);
        app.Step(30);

        // In one step: the old box goes (end, trigger exit, joint loses a body) and a new one appears overlapping the
        // ground and the trigger (begin, trigger enter).
        log.Clear();
        old.Delete();
        app.Box(new Vector2(100, 85));
        app.Step();

        var events = log.Where(l => !l.StartsWith("fixed")).Select(l => l.Split(':')[0]).ToList();
        string[] order = ["begin", "end", "enter", "exit", "broken"];
        Assert.Equal(order, events.Distinct());
        // Handlers run inside the physics step, before any fixed update of the same step.
        Assert.True(log.FindLastIndex(l => !l.StartsWith("fixed")) < log.FindIndex(l => l.StartsWith("fixed")),
            string.Join(", ", log));
    }

    [Fact]
    public void Joint_broken_reaches_the_joint_entity_script()
    {
        var app = NewApp();
        var log = new List<string>();
        var body = app.Box(Vector2.Zero);
        body.Add(Joint2D.Distance(default, Vector2.Zero, new Vector2(0, -50), 50) with { BreakForce = 1 });
        Listen(app, body, "body", log);
        app.Step(10);
        Assert.Single(log, l => l == "broken:body");
    }

    [Fact]
    public void Handlers_deleting_bodies_mid_dispatch_are_safe()
    {
        var app = NewApp();
        var log = new List<string>();
        var ground = app.Ground();
        var listeners = new List<Listener>();
        var boxes = new List<Entity>();
        // Five boxes land in the same step; each one's handler deletes the box to its right and itself.
        for (var i = 0; i < 5; i++)
            boxes.Add(app.Box(new Vector2(-100 + i * 40, 50)));
        for (var i = 0; i < 5; i++)
        {
            var s = Listen(app, boxes[i], $"box{i}", log);
            var right = i + 1 < 5 ? boxes[i + 1] : ground;
            listeners.Add(s);
            // Deletes the neighbour, not the contact partner, so later events in the same dispatch name dead entities.
            var neighbour = right;
            s.DeleteOnEnter = other =>
            {
                if (neighbour.IsAlive && neighbour != ground) neighbour.Delete();
                return other == ground;
            };
        }
        Listen(app, ground, "ground", log);
        app.Step(60);
        app.Step(5);

        Assert.All(boxes, b => Assert.False(b.IsAlive));
        Assert.True(ground.IsAlive);
        Assert.Equal(1, app.Physics().BodyCount);
        Assert.All(listeners, l => Assert.True(l.Enabled, $"{l.Name} faulted"));
        // A deleted entity never receives an event after its deletion.
        foreach (var l in listeners)
            Assert.True(log.Count(x => x == $"begin:{l.Name}") <= 1);
    }

    /// <summary>The internal raiser the step system calls, as an allocation-free delegate.</summary>
    private static readonly Action<ScriptRunner?, CollisionEvents2D> Raise =
        typeof(PhysicsWorld2D).Assembly.GetType("Yeti.Physics2D.ScriptEventRaiser2D", throwOnError: true)!
            .GetMethod("Raise")!.CreateDelegate<Action<ScriptRunner?, CollisionEvents2D>>();

    public sealed class Counter : Script, IScriptHandler<CollisionEnter2D>, IScriptHandler<CollisionExit2D>
    {
        public int Count;
        public void OnEvent(in CollisionEnter2D e) => Count++;
        public void OnEvent(in CollisionExit2D e) => Count++;
    }

    /// <summary>Four bouncing balls on the ground; returns the app once a step has produced contact begins.</summary>
    private static App Bouncing(out Entity ground)
    {
        var app = NewApp();
        ground = app.Ground();
        for (var i = 0; i < 4; i++)
            app.Body(new Vector2(-60 + i * 40, 0), RigidBody2D.Dynamic, Collider2D.Circle(8) with { Restitution = 1 });
        return app;
    }

    [Fact]
    public void Raising_events_allocates_nothing_with_or_without_scripts()
    {
        var app = Bouncing(out var ground);
        var events = app.Resources.Get<CollisionEvents2D>();
        var runner = app.Scripts();
        while (events.Begin.Length == 0) app.Step();

        // No runner, and a runner without scripted entities (after one warm-up call of each).
        Raise(null, events);
        Raise(runner, events);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Raise(null, events);
            Raise(runner, events);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        // Scripts on one entity of the pair and on an unrelated entity.
        var counter = runner.Add<Counter>(ground);
        runner.Add<Counter>(app.World.CreateEntity());
        runner.Sync();
        Raise(runner, events); // first dispatch per event type may warm caches
        var start = counter.Count;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) Raise(runner, events);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(start + 1000 * events.Begin.Length, counter.Count);
    }

    [Fact]
    public void Physics_steps_allocate_the_same_with_and_without_scripts()
    {
        // Box2D.NET's own step allocates a little; Yeti's script delivery must add nothing on top of it.
        static long Measure(bool scripts, out int handled)
        {
            var app = Bouncing(out var ground);
            Counter? counter = null;
            if (scripts) counter = app.Scripts().Add<Counter>(ground);
            app.Step(120);
            var start = counter?.Count ?? 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            app.Step(120);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            handled = (counter?.Count ?? 0) - start;
            return allocated;
        }

        var without = Measure(false, out _);
        var with = Measure(true, out var handled);
        Assert.True(handled > 0, "the ground's script handled events during the measurement");
        Assert.Equal(without, with);
    }
}
