using System.Numerics;
using Yeti.Systems;
using Yeti.Testing;

namespace Yeti.Tests;

public class EcsFacadeTests
{
    private struct Pos : IComponent { public Vector2 Value; }
    private struct Vel : IComponent { public Vector2 Value; }
    private struct Hp : IComponent { public int Value; }
    private struct Mass : IComponent { public float Value; }
    private struct Spin : IComponent { public float Value; }
    private struct Armor : IComponent { public int Value; }
    private struct Speed : IComponent { public float Value; }
    private struct Team : IComponent { public byte Value; }
    private struct Level : IComponent { public int Value; }
    private struct Shield : IComponent { public int Value; }
    private struct Enemy : ITag { }
    private struct Frozen : ITag { }

    // ---------- World / Entity ----------

    [Fact]
    public void Create_get_and_count_entities()
    {
        var world = new World();
        var a = world.CreateEntity();
        var b = world.CreateEntity(new Pos { Value = new(1, 2) });
        var c = world.CreateEntity(new Pos(), new Vel(), new Hp(), new Mass(), new Spin());
        Assert.Equal(3, world.Count);
        Assert.True(a.IsAlive && b.IsAlive && c.IsAlive);
        Assert.Equal(b, world.GetEntity(b.Id));
        Assert.Same(world, b.World);
        Assert.Equal(new Vector2(1, 2), b.Get<Pos>().Value);
        Assert.True(c.Has<Vel>() && c.Has<Hp>() && c.Has<Mass>());
    }

    [Fact]
    public void Five_component_overload_sets_every_component()
    {
        var world = new World();
        var e = world.CreateEntity(new Pos { Value = Vector2.One }, new Vel { Value = Vector2.UnitX },
            new Hp { Value = 3 }, new Mass { Value = 2 }, new Spin { Value = 9 });
        Assert.Equal(Vector2.One, e.Get<Pos>().Value);
        Assert.Equal(9f, e.Get<Spin>().Value);
        Assert.Equal(3, e.Get<Hp>().Value);
        Assert.Equal(2f, e.Get<Mass>().Value);
        Assert.Equal(Vector2.UnitX, e.Get<Vel>().Value);
    }

    [Fact]
    public void Overloads_up_to_eight_components_set_every_component_without_allocating()
    {
        var world = new World();
        var six = world.CreateEntity(new Pos(), new Vel(), new Hp { Value = 6 }, new Mass(), new Spin(), new Armor { Value = 1 });
        var seven = world.CreateEntity(new Pos(), new Vel(), new Hp(), new Mass(), new Spin(), new Armor(), new Speed { Value = 7 });
        var e = world.CreateEntity(new Pos { Value = Vector2.One }, new Vel { Value = Vector2.UnitX }, new Hp { Value = 3 },
            new Mass { Value = 2 }, new Spin { Value = 9 }, new Armor { Value = 4 }, new Speed { Value = 5 }, new Team { Value = 8 });
        Assert.Equal((6, 1), (six.Get<Hp>().Value, six.Get<Armor>().Value));
        Assert.Equal(7f, seven.Get<Speed>().Value);
        Assert.False(seven.Has<Team>());
        Assert.Equal((Vector2.One, Vector2.UnitX, 3, 2f, 9f, 4, 5f, (byte)8),
            (e.Get<Pos>().Value, e.Get<Vel>().Value, e.Get<Hp>().Value, e.Get<Mass>().Value, e.Get<Spin>().Value,
             e.Get<Armor>().Value, e.Get<Speed>().Value, e.Get<Team>().Value));

        // Once the archetype exists, creating more allocates nothing beyond the entity's own storage.
        for (var i = 0; i < 2000; i++) world.CreateEntity(new Pos(), new Vel(), new Hp(), new Mass(), new Spin(), new Armor(), new Speed(), new Team()).Delete();
        Action create = () =>
        {
            for (var i = 0; i < 100; i++)
                world.CreateEntity(new Pos(), new Vel(), new Hp(), new Mass(), new Spin(), new Armor(), new Speed(), new Team()).Delete();
        };
        Allocations.AssertNone(create);
    }

    [Fact]
    public void Build_creates_any_number_of_components_and_tags_in_one_change_without_allocating()
    {
        var world = new World();
        var e = world.Build()
            .With(new Pos { Value = Vector2.One }).With(new Vel { Value = Vector2.UnitX }).With(new Hp { Value = 3 })
            .With(new Mass { Value = 2 }).With(new Spin { Value = 9 }).With(new Armor { Value = 4 }).With(new Speed { Value = 5 })
            .With(new Team { Value = 8 }).With(new Level { Value = 10 }).With(new Shield { Value = 11 })
            .WithTag<Enemy>().Create();
        Assert.Equal((Vector2.One, Vector2.UnitX, 3, 2f, 9f, 4, 5f, (byte)8, 10, 11),
            (e.Get<Pos>().Value, e.Get<Vel>().Value, e.Get<Hp>().Value, e.Get<Mass>().Value, e.Get<Spin>().Value,
             e.Get<Armor>().Value, e.Get<Speed>().Value, e.Get<Team>().Value, e.Get<Level>().Value, e.Get<Shield>().Value));
        Assert.True(e.HasTag<Enemy>());

        // A builder is single-use: a finished one (or a copy) throws, and the next one starts empty.
        var builder = world.Build().With(new Hp { Value = 1 });
        var copy = builder;
        var one = builder.Create();
        Assert.Throws<InvalidOperationException>(() => copy.With(new Vel()));
        Assert.Throws<InvalidOperationException>(() => builder.Create());
        Assert.Throws<InvalidOperationException>(() => default(EntityBuilder).Create());
        var plain = world.Build().With(new Mass()).Create();
        Assert.True(one.Has<Hp>() && !plain.Has<Hp>() && !plain.HasTag<Enemy>());

        // Warm, building allocates nothing beyond the entity's own storage.
        for (var i = 0; i < 2000; i++) Ten(world).Delete();
        Allocations.AssertNone(() =>
        {
            for (var i = 0; i < 100; i++) Ten(world).Delete();
        });

        static Entity Ten(World world) => world.Build().With(new Pos()).With(new Vel()).With(new Hp()).With(new Mass()).With(new Spin())
            .With(new Armor()).With(new Speed()).With(new Team()).With(new Level()).With(new Shield()).WithTag<Enemy>().Create();
    }

    [Fact]
    public void Get_returns_a_reference_that_writes_through()
    {
        var world = new World();
        var e = world.CreateEntity(new Hp { Value = 10 });
        e.Get<Hp>().Value -= 3;
        ref var hp = ref e.Get<Hp>();
        hp.Value *= 2;
        Assert.Equal(14, e.Get<Hp>().Value);
    }

    [Fact]
    public void Add_set_remove_and_try_get()
    {
        var world = new World();
        var e = world.CreateEntity();
        Assert.False(e.TryGet<Hp>(out _));
        Assert.Throws<InvalidOperationException>(() => e.Set(new Hp { Value = 1 }));

        Assert.True(e.Add(new Hp { Value = 1 }));   // added
        Assert.False(e.Add(new Hp { Value = 2 }));  // overwritten
        Assert.True(e.TryGet<Hp>(out var hp));
        Assert.Equal(2, hp.Value);

        e.Set(new Hp { Value = 5 });
        Assert.Equal(5, e.Get<Hp>().Value);

        Assert.True(e.Remove<Hp>());
        Assert.False(e.Remove<Hp>());
        Assert.False(e.Has<Hp>());
    }

    [Fact]
    public void Tags_are_added_and_removed()
    {
        var world = new World();
        var e = world.CreateEntity();
        Assert.False(e.HasTag<Enemy>());
        Assert.True(e.AddTag<Enemy>());
        Assert.False(e.AddTag<Enemy>());
        Assert.True(e.HasTag<Enemy>());
        Assert.True(e.RemoveTag<Enemy>());
        Assert.False(e.HasTag<Enemy>());
    }

    [Fact]
    public void Deleted_and_null_entities_are_not_alive()
    {
        var world = new World();
        var e = world.CreateEntity();
        var copy = e;
        e.Delete();
        Assert.False(e.IsAlive);
        Assert.False(copy.IsAlive);
        Assert.Equal(0, world.Count);
        Assert.False(world.TryGetEntity(e.Id, out _));
        Assert.Throws<ArgumentException>(() => world.GetEntity(e.Id));
        Assert.False(world.TryGetEntity(0, out _));
        Assert.False(world.TryGetEntity(-1, out _));
        Assert.False(world.TryGetEntity(1_000_000, out _));

        Entity none = default;
        Assert.False(none.IsAlive);
        Assert.Equal("Entity(null)", none.ToString());
        Assert.Throws<InvalidOperationException>(() => none.World);
    }

    [Fact]
    public void A_recycled_id_does_not_revive_an_old_handle()
    {
        var world = new World();
        var old = world.CreateEntity();
        old.Delete();
        var fresh = world.CreateEntity();
        Assert.Equal(old.Id, fresh.Id); // ids are recycled...
        Assert.False(old.IsAlive);      // ...but the old handle stays dead
        Assert.NotEqual(old, fresh);
        Assert.True(fresh.IsAlive);
    }

    [Fact]
    public void Equality_and_hashing()
    {
        var world = new World();
        var a = world.CreateEntity();
        var b = world.CreateEntity();
        Assert.True(a == world.GetEntity(a.Id));
        Assert.True(a != b);
        Assert.True(a.Equals((object)world.GetEntity(a.Id)));
        Assert.Equal(a.GetHashCode(), world.GetEntity(a.Id).GetHashCode());
        Assert.Equal(default(Entity), default(Entity));
        var set = new HashSet<Entity> { a, b, world.GetEntity(a.Id) };
        Assert.Equal(2, set.Count);
    }

    [Fact]
    public void ToString_names_the_components()
    {
        var world = new World();
        var e = world.CreateEntity(new Hp { Value = 1 });
        Assert.Contains("Hp", e.ToString());
        e.Delete();
        Assert.Contains("deleted", e.ToString());
    }

    // ---------- hierarchy ----------

    [Fact]
    public void Hierarchy_add_remove_and_enumerate_children()
    {
        var world = new World();
        var parent = world.CreateEntity();
        var c1 = world.CreateEntity();
        var c2 = world.CreateEntity();
        parent.AddChild(c1);
        parent.AddChild(c2);

        Assert.Equal(2, parent.ChildCount);
        Assert.Equal(parent, c1.Parent);
        Assert.False(parent.Parent.IsAlive);
        Assert.Equal(c2, parent.Children[1]);
        var seen = new List<Entity>();
        foreach (var child in parent.Children) seen.Add(child);
        Assert.Equal([c1, c2], seen);
        Assert.Equal([c1, c2], parent.Children.ToList()); // IEnumerable<Entity> for LINQ

        Assert.True(parent.RemoveChild(c1));
        Assert.False(parent.RemoveChild(c1));
        Assert.False(c1.Parent.IsAlive);
        Assert.Equal(1, parent.Children.Count);
    }

    [Fact]
    public void Reparenting_moves_the_child_and_its_subtree()
    {
        var world = new World();
        var a = world.CreateEntity();
        var b = world.CreateEntity();
        var child = world.CreateEntity();
        var grandchild = world.CreateEntity();
        a.AddChild(child);
        child.AddChild(grandchild);
        b.AddChild(child);
        Assert.Equal(0, a.ChildCount);
        Assert.Equal(b, child.Parent);
        Assert.Equal(child, grandchild.Parent);
    }

    [Fact]
    public void Deleting_a_parent_detaches_its_children()
    {
        var world = new World();
        var parent = world.CreateEntity();
        var child = world.CreateEntity();
        parent.AddChild(child);
        parent.Delete();
        Assert.True(child.IsAlive);
        Assert.False(child.Parent.IsAlive);
    }

    [Fact]
    public void DeleteTree_deletes_all_descendants_and_nothing_else()
    {
        var world = new World();
        var other = world.CreateEntity();
        var root = world.CreateEntity();
        var leaves = new List<Entity>();
        var mid = world.CreateEntity();
        root.AddChild(mid);
        for (var i = 0; i < 3; i++) { var leaf = world.CreateEntity(new Hp()); mid.AddChild(leaf); leaves.Add(leaf); }
        var deep = root; // a 500-deep chain must not overflow
        for (var i = 0; i < 500; i++) { var next = world.CreateEntity(); deep.AddChild(next); deep = next; }
        var parent = world.CreateEntity();
        parent.AddChild(root); // the tree's own parent survives and loses the child

        root.DeleteTree();
        Assert.False(root.IsAlive || mid.IsAlive || deep.IsAlive || leaves.Any(l => l.IsAlive));
        Assert.Equal(2, world.Count);
        Assert.True(other.IsAlive && parent.IsAlive);
        Assert.Equal(0, parent.ChildCount);

        // Steady state: same-sized trees delete without allocating.
        void Build()
        {
            var r = world.CreateEntity();
            for (var i = 0; i < 50; i++) r.AddChild(world.CreateEntity());
            r.DeleteTree();
        }
        Build(); Build();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Build();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Command_buffer_DeleteTree_applies_on_playback()
    {
        var world = new World();
        var root = world.CreateEntity();
        var child = world.CreateEntity();
        root.AddChild(child);
        var commands = world.CreateCommandBuffer();
        commands.DeleteTree(root.Id);
        commands.DeleteTree(root.Id); // already gone by then: skipped
        Assert.Equal(2, commands.Count);
        Assert.True(child.IsAlive);
        commands.Playback();
        Assert.False(root.IsAlive || child.IsAlive);
        Assert.Equal(0, commands.Count);
    }

    // ---------- queries ----------

    private static World WorldWithMovers(int count)
    {
        var world = new World();
        for (var i = 0; i < count; i++)
            world.CreateEntity(new Pos { Value = new(i, 0) }, new Vel { Value = Vector2.UnitY });
        return world;
    }

    [Fact]
    public void Chunks_expose_spans_and_entities_in_step()
    {
        var world = WorldWithMovers(100);
        world.CreateEntity(new Pos());          // no Vel: not matched
        var query = world.Query<Pos, Vel>();
        Assert.Equal(100, query.Count);

        var visited = 0;
        foreach (var chunk in query.Chunks)
        {
            var pos = chunk.Span1;
            var vel = chunk.Span2;
            Assert.Equal(chunk.Length, pos.Length);
            Assert.Equal(chunk.Length, chunk.Entities.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                pos[i].Value += vel[i].Value;
                Assert.Equal(chunk.Entities[i].Id, chunk.Entities.Ids[i]);
                Assert.Equal(pos[i].Value, chunk.Entities[i].Get<Pos>().Value);
                visited++;
            }
            var (p, v, entities) = chunk;
            Assert.Equal(pos.Length, p.Length);
            Assert.Equal(vel.Length, v.Length);
            var n = 0;
            foreach (var e in entities) { Assert.True(e.Has<Vel>()); n++; }
            Assert.Equal(chunk.Length, n);
        }
        Assert.Equal(100, visited);
    }

    [Fact]
    public void All_arities_iterate_and_ForEach_passes_refs()
    {
        var world = new World();
        for (var i = 0; i < 10; i++)
            world.CreateEntity(new Pos(), new Vel { Value = Vector2.One }, new Hp { Value = i }, new Mass { Value = 1 });

        var q1 = world.Query<Hp>();
        var q3 = world.Query<Pos, Vel, Hp>();
        var q4 = world.Query<Pos, Vel, Hp, Mass>();
        q1.ForEach((ref Hp hp, Entity _) => hp.Value += 100);
        q3.ForEach((ref Pos p, ref Vel v, ref Hp _, Entity _) => p.Value += v.Value);
        q4.ForEach((ref Pos p, ref Vel _, ref Hp _, ref Mass m, Entity e) =>
        {
            p.Value *= m.Value * 2;
            Assert.True(e.IsAlive);
        });

        var sum = 0;
        foreach (var chunk in q1.Chunks)
            foreach (var hp in chunk.Span1) sum += hp.Value;
        Assert.Equal(1045, sum);
        foreach (var chunk in q4.Chunks)
            foreach (var p in chunk.Span1) Assert.Equal(new Vector2(2, 2), p.Value);
        Assert.Equal(10, q4.Count);
        foreach (var chunk in q4.Chunks)
            Assert.Equal(chunk.Length, chunk.Span4.Length);
    }

    [Fact]
    public void Tag_and_component_filters_accumulate()
    {
        var world = new World();
        var plain = world.CreateEntity(new Hp());
        var enemy = world.CreateEntity(new Hp());
        enemy.AddTag<Enemy>();
        var frozenEnemy = world.CreateEntity(new Hp());
        frozenEnemy.AddTag<Enemy>();
        frozenEnemy.AddTag<Frozen>();
        var heavyEnemy = world.CreateEntity(new Hp(), new Mass());
        heavyEnemy.AddTag<Enemy>();

        Assert.Equal(4, world.Query<Hp>().Count);
        Assert.Equal(3, world.Query<Hp>().WithTag<Enemy>().Count);
        Assert.Equal(1, world.Query<Hp>().WithTag<Enemy>().WithTag<Frozen>().Count);
        Assert.Equal(2, world.Query<Hp>().WithTag<Enemy>().WithoutTag<Frozen>().Count);
        Assert.Equal(1, world.Query<Hp>().WithTag<Enemy>().WithoutTag<Frozen>().Without<Mass>().Count);
        Assert.Equal(1, world.Query<Hp>().WithoutTag<Enemy>().Count);

        // Queries stay live: later changes are reflected.
        var enemies = world.Query<Hp>().WithTag<Enemy>();
        plain.AddTag<Enemy>();
        Assert.Equal(4, enemies.Count);
    }

    [Fact]
    public void Structural_changes_are_allowed_after_iterating_chunks()
    {
        // Regression: the chunk enumerator must end the iteration (Dispose) or the world keeps rejecting
        // structural changes as if still inside the loop.
        var world = WorldWithMovers(5);
        var query = world.Query<Pos>();
        foreach (var chunk in query.Chunks)
            _ = chunk.Length;
        var first = world.GetEntity(1);
        first.Add(new Hp());
        first.Delete();
        world.CreateEntity(new Pos());
        Assert.Equal(5, query.Count);
    }

    // ---------- command buffer ----------

    [Fact]
    public void Command_buffer_defers_changes_until_playback_and_is_reusable()
    {
        var world = WorldWithMovers(10);
        var commands = world.CreateCommandBuffer();
        var query = world.Query<Pos, Vel>();

        foreach (var chunk in query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (chunk.Span1[i].Value.X >= 5)
                    commands.DeleteEntity(chunk.Entities.Ids[i]);
        Assert.Equal(5, commands.Count);
        Assert.Equal(10, world.Count);
        commands.Playback();
        Assert.Equal(5, world.Count);
        Assert.Equal(0, commands.Count);

        // Reuse for creation, components, tags and hierarchy.
        var parentId = commands.CreateEntity();
        var childId = commands.CreateEntity();
        commands.Add(parentId, new Hp { Value = 7 });
        commands.Add(childId, new Pos());
        commands.AddTag<Enemy>(childId);
        commands.AddChild(parentId, childId);
        var survivor = world.Query<Pos, Vel>().Chunks.GetEnumerator();
        survivor.MoveNext();
        var someone = survivor.Current.Entities[0];
        survivor.Dispose();
        commands.Remove<Vel>(someone.Id);
        commands.Playback();

        var parent = world.GetEntity(parentId);
        var child = world.GetEntity(childId);
        Assert.Equal(7, parent.Get<Hp>().Value);
        Assert.True(child.HasTag<Enemy>());
        Assert.Equal(parent, child.Parent);
        Assert.False(someone.Has<Vel>());

        commands.RemoveTag<Enemy>(childId);
        commands.RemoveChild(parentId, childId);
        commands.Playback();
        Assert.False(child.HasTag<Enemy>());
        Assert.False(child.Parent.IsAlive);

        commands.DeleteEntity(parentId);
        commands.Clear();
        commands.Playback();
        Assert.True(parent.IsAlive);
    }

    // ---------- systems ----------

    private sealed class MoveSystem : QuerySystem<Pos, Vel>
    {
        public int Attached;
        protected override void OnAttach()
        {
            Attached++;
            Query.WithoutTag<Frozen>();
            Assert.NotNull(World);
            Assert.NotNull(App);
            Assert.NotNull(Resources);
        }

        protected override void OnUpdate()
        {
            foreach (var chunk in Query.Chunks)
            {
                var pos = chunk.Span1;
                var vel = chunk.Span2;
                for (var i = 0; i < chunk.Length; i++)
                    pos[i].Value += vel[i].Value * Delta;
            }
        }
    }

    private sealed class Probe : GameSystem
    {
        public World? SeenWorld;
        public void TouchWorld() => SeenWorld = World;
        protected override void OnUpdate() { }
    }

    [Fact]
    public void Query_system_gets_its_query_on_attach_and_runs_with_delta()
    {
        var app = new App(new AppConfig { FixedHz = 50 });
        var moving = app.World.CreateEntity(new Pos(), new Vel { Value = new(1, 0) });
        var frozen = app.World.CreateEntity(new Pos(), new Vel { Value = new(1, 0) });
        frozen.AddTag<Frozen>();
        var system = new MoveSystem();
        app.AddSystem(Phase.FixedUpdate, system);
        Assert.Equal(1, system.Attached);

        app.Startup();
        app.Update(0.1); // 4 or 5 fixed steps of 0.02, depending on rounding
        Assert.True(app.Time.FixedStepsThisFrame >= 4);
        Assert.Equal(app.Time.FixedStepsThisFrame * 0.02f, moving.Get<Pos>().Value.X, 4);
        Assert.Equal(0f, frozen.Get<Pos>().Value.X);
    }

    [Fact]
    public void A_system_can_be_added_only_once_and_needs_an_app_for_its_world()
    {
        var probe = new Probe();
        Assert.Throws<InvalidOperationException>(probe.TouchWorld);
        var app = new App();
        app.AddSystem(Phase.Update, probe);
        probe.TouchWorld();
        Assert.Same(app.World, probe.SeenWorld);
        Assert.Throws<InvalidOperationException>(() => app.AddSystem(Phase.Update, probe));
        Assert.Throws<InvalidOperationException>(() => new App().AddSystem(Phase.Update, probe));
    }

    [Fact]
    public void Disabled_systems_are_skipped_and_GetPhase_lists_run_order()
    {
        var app = new App();
        var runs = new List<string>();
        var a = new ActionSystem(() => runs.Add("a"));
        var b = new ActionSystem(() => runs.Add("b"));
        app.AddSystem(Phase.Update, a).AddSystem(Phase.Update, b);
        var phase = app.GetPhase(Phase.Update);
        Assert.Equal(b, phase[^1]);
        Assert.Equal(a, phase[^2]);
        Assert.IsNotType<List<GameSystem>>(phase); // read-only view

        app.Startup();
        app.Update(0.01);
        b.Enabled = false;
        app.Update(0.01);
        Assert.Equal(["a", "b", "a"], runs);
    }

    [Fact]
    public void Systems_run_sorted_by_order_then_insertion()
    {
        var app = new App();
        var runs = new List<string>();
        GameSystem Log(string name) => new ActionSystem(() => runs.Add(name));
        app.AddSystem(Phase.FixedUpdate, Log("default1"))
            .AddSystem(Phase.FixedUpdate, Log("late"), SystemOrder.Late)
            .AddSystem(Phase.FixedUpdate, Log("physics"), SystemOrder.Physics)
            .AddSystem(Phase.FixedUpdate, Log("default2"))
            .AddSystem(Phase.FixedUpdate, Log("before"), SystemOrder.BeforePhysics)
            .AddSystem(Phase.FixedUpdate, Log("physics+1"), SystemOrder.Physics + 1);
        var phase = app.GetPhase(Phase.FixedUpdate);
        Assert.All(phase.Take(2), s => Assert.Equal(SystemOrder.Engine, s.Order)); // transform snapshot, input latch
        app.Startup();
        app.RunPhase(Phase.FixedUpdate, 0);
        Assert.Equal(["before", "physics", "physics+1", "default1", "default2", "late"], runs);
    }

    [Fact]
    public void A_system_inserted_before_the_running_one_waits_for_the_next_update()
    {
        var app = new App();
        var runs = new List<string>();
        var added = false;
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            runs.Add("adder");
            if (added) return;
            added = true;
            app.AddSystem(Phase.Update, new ActionSystem(() => runs.Add("early")), SystemOrder.BeforePhysics);
        }));
        app.Startup();
        app.RunPhase(Phase.Update, 0);
        app.RunPhase(Phase.Update, 0);
        Assert.Equal(["adder", "early", "adder"], runs);
    }

    [Fact]
    public void A_system_added_during_its_phase_runs_in_the_same_update()
    {
        var app = new App();
        var runs = 0;
        var added = false;
        app.AddSystem(Phase.Update, new ActionSystem(() =>
        {
            if (added) return;
            added = true;
            app.AddSystem(Phase.Update, new ActionSystem(() => runs++));
        }));
        app.Startup();
        app.Update(0.01);
        Assert.Equal(1, runs);
    }

    // ---------- allocations ----------

    [Fact]
    public void Steady_state_iteration_and_entity_access_do_not_allocate()
    {
        var world = WorldWithMovers(1000);
        for (var i = 0; i < 100; i++) world.CreateEntity(new Pos(), new Vel(), new Hp()); // second archetype
        var query = world.Query<Pos, Vel>();
        var parent = world.CreateEntity();
        for (var i = 0; i < 10; i++) parent.AddChild(world.CreateEntity());
        var commands = world.CreateCommandBuffer();
        ForEachEntity<Pos, Vel> step = static (ref Pos p, ref Vel v, Entity _) => p.Value += v.Value;
        var app = new App();
        app.AddSystem(Phase.Update, new MoveSystem());
        app.Startup();

        void Frame()
        {
            foreach (var chunk in query.Chunks)
            {
                var pos = chunk.Span1;
                var vel = chunk.Span2;
                for (var i = 0; i < chunk.Length; i++)
                    pos[i].Value += vel[i].Value;
                foreach (var e in chunk.Entities)
                    _ = e.Get<Pos>().Value;
            }
            query.ForEach(step);
            foreach (var child in parent.Children)
                _ = child.Id + child.Parent.Id;
            var e1 = world.GetEntity(1);
            e1.Get<Pos>().Value.X += 1;
            _ = e1.Has<Hp>() && e1.TryGet<Vel>(out _) && e1 == parent;
            // Structural changes through a reused command buffer.
            commands.Add(e1.Id, new Mass { Value = 1 });
            commands.Playback();
            commands.Remove<Mass>(e1.Id);
            commands.Playback();
            app.Update(0.016);
        }

        Frame(); Frame(); // warm up (archetypes, buffers, JIT)
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) Frame();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
