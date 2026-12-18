using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Systems;
using Yeti.Transforms;
using static Yeti.Tests.Transforms.TransformMathTests;

namespace Yeti.Tests.Transforms;

public class TransformPropagationTests
{
    private const double Step = 0.02; // 50 Hz

    private static App NewApp(Action<ILoggingBuilder>? logging = null)
    {
        var app = new App(new AppConfig { FixedHz = 50, ConfigureLogging = logging });
        app.AddPlugin<TransformPlugin>();
        return app;
    }

    private static Entity Spawn2D(App app, float x, float y, float rot = 0) =>
        app.World.CreateEntity(new Transform2D(new Vector2(x, y), rot));

    private static Vector2 World2D(Entity e) => e.Get<WorldMatrix>().Position2D;
    private static Vector2 Render2D(Entity e)
    {
        var m = e.Get<RenderMatrix>().Value;
        return new Vector2(m.M41, m.M42);
    }

    [Fact]
    public void Matrices_are_added_automatically()
    {
        var app = NewApp();
        var e2 = Spawn2D(app, 5, 6);
        var e3 = app.World.CreateEntity(new Transform3D(new Vector3(1, 2, 3)));
        var partial = Spawn2D(app, 7, 8);
        partial.Add(new WorldMatrix()); // has one matrix but not the other
        app.Startup();
        app.Update(Step);

        Assert.True(e2.Has<WorldMatrix>() && e2.Has<RenderMatrix>());
        Assert.Equal(new Vector2(5, 6), World2D(e2));
        Assert.Equal(new Vector2(5, 6), Render2D(e2));
        Assert.Equal(new Vector3(1, 2, 3), e3.Get<WorldMatrix>().Translation);
        Assert.Equal(new Vector2(7, 8), Render2D(partial));
        Assert.Equal(new Vector2(7, 8), World2D(partial));
    }

    [Fact]
    public void Entity_spawned_during_update_gets_matrices_the_same_frame()
    {
        var app = NewApp();
        Entity spawned = default;
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            if (app.Time.Frame == 2)
            {
                var parent = Spawn2D(app, 100, 0);
                spawned = Spawn2D(app, 1, 2);
                parent.AddChild(spawned);
            }
        }));
        app.Startup();
        app.Update(Step);
        Assert.False(spawned.IsAlive);
        app.Update(Step);
        Assert.Equal(new Vector2(101, 2), World2D(spawned));
        Assert.Equal(new Vector2(101, 2), Render2D(spawned));
    }

    [Fact]
    public void Three_level_hierarchy_composes_local_times_parent()
    {
        var app = NewApp();
        var root = Spawn2D(app, 10, 0, MathF.PI / 2);   // +X becomes +Y
        var mid = Spawn2D(app, 5, 0);
        var leaf = Spawn2D(app, 1, 0);
        root.AddChild(mid);
        mid.AddChild(leaf);
        app.Startup();
        app.Update(Step);

        AssertNear(new Vector2(10, 0), World2D(root));
        AssertNear(new Vector2(10, 5), World2D(mid));
        AssertNear(new Vector2(10, 6), World2D(leaf));
        AssertNear(new Vector2(10, 6), Render2D(leaf));
    }

    [Fact]
    public void Deep_hierarchy_does_not_overflow()
    {
        var app = NewApp();
        var root = Spawn2D(app, 0, 0);
        var parent = root;
        Entity last = root;
        for (var i = 0; i < 500; i++)
        {
            last = Spawn2D(app, 1, 0);
            parent.AddChild(last);
            parent = last;
        }
        // also a wide level to exercise stack growth
        for (var i = 0; i < 200; i++)
            root.AddChild(Spawn2D(app, 0, i));
        app.Startup();
        app.Update(Step);
        AssertNear(new Vector2(500, 0), World2D(last));
    }

    [Fact]
    public void Reparenting_mid_run_updates_world_matrix()
    {
        var app = NewApp();
        var a = Spawn2D(app, 100, 0);
        var b = Spawn2D(app, 0, 100);
        var child = Spawn2D(app, 1, 1);
        a.AddChild(child);
        app.Startup();
        app.Update(Step);
        AssertNear(new Vector2(101, 1), World2D(child));

        b.AddChild(child); // moves it from a to b
        app.Update(Step);
        AssertNear(new Vector2(1, 101), World2D(child));

        b.RemoveChild(child); // now a root
        app.Update(Step);
        AssertNear(new Vector2(1, 1), World2D(child));
    }

    [Fact]
    public void Deleting_a_parent_leaves_children_valid()
    {
        var app = NewApp();
        var parent = Spawn2D(app, 100, 0);
        var child = Spawn2D(app, 1, 1);
        var other = Spawn2D(app, 3, 3);
        parent.AddChild(child);
        app.Startup();
        app.Update(Step);
        AssertNear(new Vector2(101, 1), World2D(child));

        parent.Delete();
        app.Update(Step);
        AssertNear(new Vector2(3, 3), World2D(other));
        // The children stay alive and detaches them, so they become roots.
        Assert.True(child.IsAlive);
        Assert.False(child.Parent.IsAlive);
        AssertNear(new Vector2(1, 1), World2D(child));
    }

    [Fact]
    public void Entity_without_transform_passes_parent_matrices_through()
    {
        var app = NewApp();
        var root = Spawn2D(app, 10, 0);
        var group = app.World.CreateEntity();   // no transform
        var leaf = Spawn2D(app, 1, 0);
        root.AddChild(group);
        group.AddChild(leaf);

        var topGroup = app.World.CreateEntity(); // transform-less root above a transform entity
        var under = Spawn2D(app, 4, 4);
        topGroup.AddChild(under);

        app.Startup();
        app.Update(Step);
        AssertNear(new Vector2(11, 0), World2D(leaf));
        AssertNear(new Vector2(4, 4), World2D(under));
        Assert.False(group.Has<WorldMatrix>());
    }

    [Fact]
    public void Child_2D_under_3D_parent()
    {
        var app = NewApp();
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        var parent = app.World.CreateEntity(new Transform3D(new Vector3(10, 20, 30), rot));
        var child = Spawn2D(app, 1, 0);
        parent.AddChild(child);
        app.Startup();
        app.Update(Step);
        AssertNear(new Vector3(10, 21, 30), child.Get<WorldMatrix>().Translation);
    }

    [Fact]
    public void Entity_with_both_transforms_uses_3D()
    {
        var warnings = new WarningCounter();
        var app = NewApp(b => b.AddProvider(warnings));
        var e = app.World.CreateEntity(new Transform2D(new Vector2(1, 1)), new Transform3D(new Vector3(7, 8, 9)));
        var child = Spawn2D(app, 1, 0);
        e.AddChild(child);
        app.Startup();
        app.Update(Step);
        app.Update(Step); // second frame must not warn again or double-process
        Assert.Equal(new Vector3(7, 8, 9), e.Get<WorldMatrix>().Translation);
        AssertNear(new Vector3(8, 8, 9), child.Get<WorldMatrix>().Translation);
        Assert.Equal(1, warnings.Count);
    }

    private sealed class WarningCounter : ILoggerProvider, ILogger
    {
        public int Count;
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(TransformPlugin).FullName ? this : NullLogger.Instance;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Count++;
        }
    }

    // ---------- interpolation ----------

    /// <summary>Moves every 2D entity by +10 X each fixed step.</summary>
    private sealed class Mover : QuerySystem<Transform2D>
    {
        public float Step = 10;
        public float Turn;
        protected override void OnUpdate()
        {
            foreach (var chunk in Query.Chunks)
                foreach (ref var tr in chunk.Span1)
                {
                    tr.Position.X += Step;
                    tr.Rotation += Turn;
                }
        }
    }

    [Fact]
    public void Interpolation_blends_with_fixed_alpha()
    {
        var app = NewApp();
        app.AddSystem(Phase.FixedUpdate, new Mover());
        var e = Spawn2D(app, 0, 0).EnableInterpolation();
        var plain = Spawn2D(app, 0, 0);
        app.Startup();

        app.Update(Step);         // one step: prev 0 -> cur 10, alpha 0
        Assert.Equal(0, app.Time.FixedAlpha, 6);
        AssertNear(new Vector2(10, 0), World2D(e));
        AssertNear(new Vector2(0, 0), Render2D(e));
        AssertNear(new Vector2(10, 0), Render2D(plain)); // not opted in

        app.Update(Step / 2);     // no step, alpha 0.5
        Assert.Equal(0.5, app.Time.FixedAlpha, 6);
        AssertNear(new Vector2(10, 0), World2D(e));
        AssertNear(new Vector2(5, 0), Render2D(e));

        // alpha 1 never comes out of the loop itself; force it and rerun propagation.
        app.Time.FixedAlpha = 1;
        app.RunPhase(Phase.PostUpdate, 0);
        AssertNear(new Vector2(10, 0), Render2D(e));
    }

    [Fact]
    public void Rotation_interpolates_along_the_shortest_path()
    {
        var app = NewApp();
        var deg = MathF.PI / 180;
        app.AddSystem(Phase.FixedUpdate, new Mover { Step = 0, Turn = 20 * deg });
        var e = Spawn2D(app, 0, 0, 350 * deg).EnableInterpolation();
        app.Startup();
        app.Update(Step);         // 350° -> 370° (= 10°)
        e.Get<Transform2D>().Rotation -= 360 * deg; // store it wrapped as 10°
        app.Update(Step / 2);     // alpha 0.5 -> should be 0°, not 180°
        var m = e.Get<RenderMatrix>().Value;
        var dir = Vector2.TransformNormal(Vector2.UnitX, m);
        AssertNear(Vector2.UnitX, dir);
    }

    [Fact]
    public void Interpolated_3D_uses_slerp()
    {
        var app = NewApp();
        var e = app.World.CreateEntity(new Transform3D(Vector3.Zero));
        e.EnableInterpolation();
        app.Startup();
        app.Update(Step);
        e.Get<Transform3D>() = new Transform3D(new Vector3(10, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2));
        app.Update(Step / 2);     // no fixed step; prev = identity at origin, alpha 0.5
        var m = e.Get<RenderMatrix>().Value;
        AssertNear(new Vector3(5, 0, 0), m.Translation);
        var expected = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4));
        AssertNear(expected, Vector3.TransformNormal(Vector3.UnitX, m));
        AssertNear(new Vector3(10, 0, 0), e.Get<WorldMatrix>().Translation);
    }

    [Fact]
    public void Non_interpolated_child_follows_interpolated_parent()
    {
        var app = NewApp();
        app.AddSystem(Phase.FixedUpdate, new Mover());
        var parent = Spawn2D(app, 0, 0).EnableInterpolation();
        var child = app.World.CreateEntity(new Transform3D(new Vector3(0, 1, 0))); // not moved by Mover
        parent.AddChild(child);
        app.Startup();
        app.Update(Step);
        app.Update(Step / 2);     // parent: prev 0, cur 10, alpha .5
        AssertNear(new Vector2(5, 1), Render2D(child));
        AssertNear(new Vector2(10, 1), World2D(child));
    }

    [Fact]
    public void Teleport_prevents_smear()
    {
        var app = NewApp();
        var e = Spawn2D(app, 0, 0).EnableInterpolation();
        app.Startup();
        app.Update(Step);
        e.Teleport(new Transform2D(new Vector2(1000, 0)));
        app.Update(Step / 2);     // alpha .5, no fixed step
        AssertNear(new Vector2(1000, 0), Render2D(e));

        var e3 = app.World.CreateEntity(new Transform3D(Vector3.Zero)).EnableInterpolation();
        e3.Teleport(new Transform3D(new Vector3(0, 0, 500)));
        Assert.Equal(new Vector3(0, 0, 500), e3.Get<PreviousTransform3D>().Value.Position);

        var fresh = app.World.CreateEntity().Teleport(new Transform2D(new Vector2(3, 3)));
        Assert.True(fresh.Has<Transform2D>());
        Assert.False(fresh.Has<PreviousTransform2D>());
    }

    [Fact]
    public void EnableInterpolation_requires_a_transform()
    {
        var app = NewApp();
        Assert.Throws<InvalidOperationException>(() => app.World.CreateEntity().EnableInterpolation());
        var e = Spawn2D(app, 4, 5).EnableInterpolation();
        Assert.Equal(new Vector2(4, 5), e.Get<PreviousTransform2D>().Value.Position);
    }

    [Fact]
    public void Snapshot_runs_before_user_fixed_systems()
    {
        var app = NewApp();
        Vector2 prevSeen = default, curSeen = default;
        var e = Spawn2D(app, 0, 0).EnableInterpolation();
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
        {
            ref var t = ref e.Get<Transform2D>();
            prevSeen = e.Get<PreviousTransform2D>().Value.Position;
            curSeen = t.Position;
            t.Position.X += 10;
        }));
        app.Startup();
        app.Update(Step);
        app.Update(Step);
        // In step 2 the snapshot must already hold step 1's result (10) before the mover runs.
        Assert.Equal(new Vector2(10, 0), prevSeen);
        Assert.Equal(new Vector2(10, 0), curSeen);
        Assert.Equal(new Vector2(10, 0), e.Get<PreviousTransform2D>().Value.Position);
        Assert.Equal(new Vector2(20, 0), e.Get<Transform2D>().Position);
    }

    [Fact]
    public void Zero_and_huge_deltas_are_safe()
    {
        var app = NewApp();
        app.AddSystem(Phase.FixedUpdate, new Mover());
        var e = Spawn2D(app, 0, 0).EnableInterpolation();
        app.Startup();
        app.Update(0);
        AssertNear(Vector2.Zero, Render2D(e));
        app.Update(1000);
        Assert.InRange(app.Time.FixedAlpha, 0, 1);
        var r = Render2D(e);
        Assert.InRange(r.X, 0, World2D(e).X);
    }

    [Fact]
    public void Steady_state_propagation_and_snapshot_do_not_allocate()
    {
        var app = NewApp();
        for (var i = 0; i < 50; i++)
        {
            var root = Spawn2D(app, i, 0).EnableInterpolation();
            var mid = app.World.CreateEntity();
            root.AddChild(mid);
            mid.AddChild(app.World.CreateEntity(new Transform3D(Vector3.One)));
            Spawn2D(app, 0, i); // flat
        }
        app.Startup();
        app.Update(Step); // warm up: adds matrices, grows buffers
        app.Update(Step);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10; i++)
        {
            app.RunPhase(Phase.FixedUpdate, 0);
            app.RunPhase(Phase.PostUpdate, 0);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // ---------- QA review follow-ups (N2, N3, N10) ----------

    [Fact]
    public void Removing_the_transform_removes_stale_matrices()
    {
        var app = NewApp();
        var e2 = Spawn2D(app, 5, 5);
        var e3 = app.World.CreateEntity(new Transform3D(Vector3.One));
        var both = app.World.CreateEntity(new Transform2D(new Vector2(1, 1)), new Transform3D(new Vector3(2, 2, 2)));
        app.Startup();
        app.Update(Step);
        Assert.True(e2.Has<RenderMatrix>() && e3.Has<RenderMatrix>());

        e2.Remove<Transform2D>();
        e3.Remove<Transform3D>();
        both.Remove<Transform3D>(); // still has a 2D transform: keeps its matrices, now from 2D
        app.Update(Step);

        Assert.False(e2.Has<WorldMatrix>());
        Assert.False(e2.Has<RenderMatrix>());
        Assert.False(e3.Has<WorldMatrix>());
        Assert.False(e3.Has<RenderMatrix>());
        Assert.Equal(new Vector2(1, 1), World2D(both));
        Assert.Equal(new Vector2(1, 1), Render2D(both));
    }

    [Fact]
    public void Removing_previous_transform_stops_interpolation()
    {
        var app = NewApp();
        app.AddSystem(Phase.FixedUpdate, new Mover());
        var e = Spawn2D(app, 0, 0).EnableInterpolation();
        app.Startup();
        app.Update(Step);
        app.Update(Step / 2);
        Assert.NotEqual(e.Get<WorldMatrix>().Value, e.Get<RenderMatrix>().Value);

        e.Remove<PreviousTransform2D>();
        app.Update(Step / 4); // still mid-step (alpha .75), no fixed step
        Assert.Equal(e.Get<WorldMatrix>().Value, e.Get<RenderMatrix>().Value);
    }

    [Fact]
    public void Reparenting_an_interpolated_entity_does_not_smear()
    {
        var app = NewApp();
        var a = Spawn2D(app, 0, 0);
        var b = Spawn2D(app, 1000, 0);
        var child = Spawn2D(app, 1, 0).EnableInterpolation();
        a.AddChild(child);
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            if (app.Time.Frame != 2) return;
            // Move under b while keeping the world pose; the local transform is set after AddChild.
            b.AddChild(child);
            child.Get<Transform2D>().Position = new Vector2(-999, 0);
        }));
        app.Startup();
        app.Update(Step);
        app.Update(Step / 2); // frame 2: no fixed step, alpha 0.5

        AssertNear(new Vector2(1, 0), World2D(child));
        AssertNear(new Vector2(1, 0), Render2D(child)); // without the snap: 1000 + lerp(1, -999, .5) = 501
        Assert.Equal(new Vector2(-999, 0), child.Get<PreviousTransform2D>().Value.Position);
    }

    [Fact]
    public void Double_transform_warnings_are_forgotten_when_the_entity_is_deleted()
    {
        var warnings = new WarningCounter();
        var app = NewApp(b => b.AddProvider(warnings));
        var system = app.GetPhase(Phase.PostUpdate).OfType<TransformPropagationSystem>().Single();
        app.Startup();

        var first = app.World.CreateEntity(new Transform2D(), new Transform3D());
        app.Update(Step);
        app.Update(Step);
        Assert.Equal(1, warnings.Count);
        Assert.Equal(1, system.WarnedCount);

        first.Delete();
        Assert.Equal(0, system.WarnedCount);

        app.World.CreateEntity(new Transform2D(), new Transform3D()); // may reuse the id: must warn again
        app.Update(Step);
        Assert.Equal(2, warnings.Count);
        Assert.Equal(1, system.WarnedCount);
    }

    // ---- M15: propagation paths (flat spans, tree roots) ----

    [Fact]
    public void Flat_interpolated_entities_blend_in_2D_and_3D()
    {
        var app = NewApp();
        var e2 = Spawn2D(app, 0, 0).EnableInterpolation();
        var e3 = app.World.CreateEntity(new Transform3D(Vector3.Zero)).EnableInterpolation();
        var plain3 = app.World.CreateEntity(new Transform3D(new Vector3(5, 0, 0)));
        app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
        {
            e2.Get<Transform2D>().Position.X += 10;
            e3.Get<Transform3D>().Position.X += 10;
        }));
        app.Startup();
        app.Update(Step * 1.5); // one step, alpha 0.5

        AssertNear(new Vector2(10, 0), World2D(e2));
        AssertNear(new Vector2(5, 0), Render2D(e2));
        AssertNear(new Vector3(10, 0, 0), e3.Get<WorldMatrix>().Translation);
        AssertNear(new Vector3(5, 0, 0), e3.Get<RenderMatrix>().Value.Translation);
        AssertNear(new Vector3(5, 0, 0), plain3.Get<RenderMatrix>().Value.Translation);
    }

    [Fact]
    public void Flat_entity_with_both_transforms_and_2D_interpolation_uses_3D_uninterpolated()
    {
        var app = NewApp(b => b.AddProvider(new WarningCounter()));
        var e = app.World.CreateEntity(new Transform2D(new Vector2(1, 1)), new Transform3D(new Vector3(7, 8, 9)));
        e.Add(new PreviousTransform2D { Value = new Transform2D(new Vector2(100, 100)) });
        app.Startup();
        app.Update(Step * 0.5);
        Assert.Equal(new Vector3(7, 8, 9), e.Get<WorldMatrix>().Translation);
        Assert.Equal(new Vector3(7, 8, 9), e.Get<RenderMatrix>().Value.Translation);
    }

    [Fact]
    public void Parent_whose_children_were_all_removed_is_still_updated()
    {
        var app = NewApp();
        var parent = Spawn2D(app, 10, 0).EnableInterpolation();
        var child = Spawn2D(app, 1, 0);
        parent.AddChild(child);
        app.Startup();
        app.Update(Step);
        parent.RemoveChild(child); // the parent may keep an empty child list
        parent.Get<Transform2D>().Position = new Vector2(20, 0);
        child.Get<Transform2D>().Position = new Vector2(2, 0);
        app.Update(Step);
        AssertNear(new Vector2(20, 0), World2D(parent));
        AssertNear(new Vector2(2, 0), World2D(child));
    }

    [Fact]
    public void Transform_under_transformless_chain_under_transform_composes()
    {
        var app = NewApp();
        var top = app.World.CreateEntity();             // no transform, no parent
        var root = Spawn2D(app, 100, 0);
        var mid = app.World.CreateEntity();             // no transform
        var leaf = Spawn2D(app, 1, 0);
        var leafChild = Spawn2D(app, 0, 1);
        top.AddChild(root);
        root.AddChild(mid);
        mid.AddChild(leaf);
        leaf.AddChild(leafChild);
        app.Startup();
        app.Update(Step);
        AssertNear(new Vector2(100, 0), World2D(root));
        AssertNear(new Vector2(101, 0), World2D(leaf));
        AssertNear(new Vector2(101, 1), World2D(leafChild));
    }

    [Fact]
    public void Many_flat_and_nested_entities_match_reference_composition()
    {
        var app = NewApp();
        var rng = new Random(1234);
        var all = new List<(Entity entity, Entity parent)>();
        for (var i = 0; i < 300; i++)
        {
            var e = Spawn2D(app, rng.Next(-50, 50), rng.Next(-50, 50), (float)rng.NextDouble());
            if (rng.Next(3) == 0) e.EnableInterpolation();
            Entity parent = default;
            if (i > 0 && rng.Next(2) == 0)
            {
                parent = all[rng.Next(all.Count)].entity;
                parent.AddChild(e);
            }
            all.Add((e, parent));
        }
        app.Startup();
        app.Update(Step);
        foreach (var (e, _) in all)
        {
            var expected = e.Get<Transform2D>().ToMatrix();
            for (var p = e.Parent; p.IsAlive; p = p.Parent)
                expected *= p.Get<Transform2D>().ToMatrix();
            AssertNear(new Vector2(expected.M41, expected.M42), World2D(e));
        }
    }

    // ---- M15: the reparent snap covers command buffers and parent deletion ----

    private static (App app, Entity a, Entity b, Entity child) SnapSetup()
    {
        var app = NewApp();
        var a = Spawn2D(app, 0, 0);
        var b = Spawn2D(app, 1000, 0);
        var child = Spawn2D(app, 1, 0).EnableInterpolation();
        a.AddChild(child);
        return (app, a, b, child);
    }

    [Fact]
    public void Reparent_through_command_buffer_snaps()
    {
        var (app, _, b, child) = SnapSetup();
        var commands = app.World.CreateCommandBuffer();
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            if (app.Time.Frame != 2) return;
            commands.AddChild(b.Id, child.Id);
            commands.Playback();
            child.Get<Transform2D>().Position = new Vector2(-999, 0);
        }));
        app.Startup();
        app.Update(Step);
        app.Update(Step / 2);
        AssertNear(new Vector2(1, 0), Render2D(child));
    }

    [Fact]
    public void Detach_through_command_buffer_snaps()
    {
        var (app, a, _, child) = SnapSetup();
        a.Get<Transform2D>().Position = new Vector2(500, 0);
        var commands = app.World.CreateCommandBuffer();
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            if (app.Time.Frame != 2) return;
            commands.RemoveChild(a.Id, child.Id);
            commands.Playback();
            child.Get<Transform2D>().Position = new Vector2(501, 0); // keep the world pose
        }));
        app.Startup();
        app.Update(Step);
        app.Update(Step / 2);
        AssertNear(new Vector2(501, 0), Render2D(child)); // without the snap: lerp(1, 501, .5) = 251
    }

    [Fact]
    public void Deleting_the_parent_snaps_interpolated_children()
    {
        var (app, a, _, child) = SnapSetup();
        a.Get<Transform2D>().Position = new Vector2(500, 0);
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            if (app.Time.Frame != 2) return;
            a.Delete();
            child.Get<Transform2D>().Position = new Vector2(501, 0);
        }));
        app.Startup();
        app.Update(Step);
        app.Update(Step / 2);
        Assert.False(child.Parent.IsAlive);
        AssertNear(new Vector2(501, 0), Render2D(child));
    }

    [Fact]
    public void Deleting_the_parent_through_command_buffer_snaps_interpolated_children()
    {
        var (app, a, _, child) = SnapSetup();
        a.Get<Transform2D>().Position = new Vector2(500, 0);
        var commands = app.World.CreateCommandBuffer();
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            if (app.Time.Frame != 2) return;
            commands.DeleteEntity(a.Id);
            commands.Playback();
            child.Get<Transform2D>().Position = new Vector2(501, 0);
        }));
        app.Startup();
        app.Update(Step);
        app.Update(Step / 2);
        Assert.False(child.Parent.IsAlive);
        AssertNear(new Vector2(501, 0), Render2D(child));
    }
}
