using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Navigation;
using Yeti.Physics2D;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Stress;

// ---------------------------------------------------------------- types the scenario registers and saves

/// <summary>A component with a converted field and a string, saved in scenes.</summary>
[SceneName("stress.marker")]
public struct StressMarker : IComponent
{
    public int Value;
    public StressClip Clip;
    public string? Label;
}

/// <summary>A handle-like value saved through a converter named by its attribute (created on first use).</summary>
[SceneValueConverter(typeof(StressClipConverter))]
public readonly record struct StressClip(int Id);

public sealed class StressClipConverter : SceneValueConverter<StressClip>
{
    public override void Write(Utf8JsonWriter writer, StressClip value) => writer.WriteStringValue("clip-" + value.Id.ToString(CultureInfo.InvariantCulture));
    public override StressClip Read(JsonElement json) => new(int.Parse(json.GetString()!.AsSpan(5), CultureInfo.InvariantCulture));
}

/// <summary>A value with a converter each App registers itself (one slot type per App, so registrations don't clash).</summary>
public readonly record struct StressKey<TSlot>(int Value) where TSlot : struct;

public sealed class StressKeyConverter<TSlot> : SceneValueConverter<StressKey<TSlot>> where TSlot : struct
{
    public override void Write(Utf8JsonWriter writer, StressKey<TSlot> value) => writer.WriteStringValue("key:" + value.Value.ToString(CultureInfo.InvariantCulture));
    public override StressKey<TSlot> Read(JsonElement json) => new(int.Parse(json.GetString()!.AsSpan(4), CultureInfo.InvariantCulture));
}

#pragma warning disable CS1591
public struct Slot0; public struct Slot1; public struct Slot2; public struct Slot3; public struct Slot4; public struct Slot5;
public struct Slot6; public struct Slot7; public struct Slot8; public struct Slot9; public struct Slot10; public struct Slot11;
public struct Slot12; public struct Slot13; public struct Slot14; public struct Slot15;
#pragma warning restore CS1591

/// <summary>A data asset with a converted field.</summary>
[DataAsset, SceneName("stress.tuning")]
public sealed class StressTuning
{
    public float Speed = 1;
    public int Count;
    public StressClip Clip;
    public List<string> Tags = [];
}

/// <summary>A per-App data asset type holding that App's own registered converter's value.</summary>
public sealed class StressKeyed<TSlot> where TSlot : struct
{
    public StressKey<TSlot> Key;
}

/// <summary>A script: counts fixed steps and controller hits, and drives animation parameters.</summary>
public sealed class StressScript : Script, IScriptHandler<ControllerHit3D>
{
    public int Steps;
    public int Hits;

    public override void OnFixedUpdate()
    {
        Steps++;
        ref var parameters = ref Entity.Get<AnimationParameters>();
        parameters.SetFloat("speed", Steps * 0.5f);
        if (Steps % 10 == 0) parameters.SetTrigger("jump");
        parameters.SetBool("grounded", Steps % 2 == 0);
    }

    public void OnEvent(in ControllerHit3D e) => Hits++;
}

// ---------------------------------------------------------------- the scenario

/// <summary>
/// One App's worth of headless engine use (scenes, converters, data assets, scripts, 2D and 3D physics with
/// controllers, navigation, animation parameters), reduced to a digest string. Every App gets the same inputs, so every
/// digest must be the same, and correct; <see cref="RunParallel"/> runs many at once on separate threads.
/// </summary>
public static class MultiAppScenario
{
    /// <summary>The result of one App: its digest, or the error that stopped it.</summary>
    public readonly record struct Result(int App, string Digest, string? Error);

    /// <summary>
    /// Loads the engine's assemblies, then the stress components' (a fresh process's first scene-name lookup scans them
    /// in load order, so the racing types are reached last, after other Apps had time to start registering them).
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void LoadAssemblies()
    {
        Type[] engine = [typeof(App), typeof(TestApp), typeof(PhysicsWorld2D), typeof(PhysicsWorld3D), typeof(NavMesh3D)];
        GC.KeepAlive(engine);
        LoadComponents();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void LoadComponents() => GC.KeepAlive(typeof(StressC0));

    /// <summary>Runs <paramref name="apps"/> Apps at once, on their own threads, released together.</summary>
    public static Result[] RunParallel(int apps)
    {
        var results = new Result[apps];
        using var start = new Barrier(apps);
        var threads = new Thread[apps];
        for (var i = 0; i < apps; i++)
        {
            var index = i;
            threads[i] = new Thread(() =>
            {
                start.SignalAndWait();
                try { results[index] = new Result(index, RunOne(index), null); }
                catch (Exception e) { results[index] = new Result(index, "error", e.ToString()); }
            }, 16 * 1024 * 1024)
            { IsBackground = true, Name = $"stress-app-{index}" };
            threads[i].Start();
        }
        foreach (var t in threads) t.Join();
        return results;
    }

    /// <summary>One App's run, on the calling thread. Throws if anything comes out wrong.</summary>
    public static string RunOne(int index)
    {
        var digest = new StringBuilder();
        using var t = TestApp.Create(app => app
            .AddPlugin(new Physics2DPlugin())
            .AddPlugin(new Physics3DPlugin())
            .AddPlugin(new NavigationPlugin()));
        t.Get<ScriptRunner>().Running = true;

        // First registrations, racing: half the Apps save components first (registering their types by type), the
        // other half load a scene naming them first (looking them up by name), so the two paths meet while the
        // process-wide registry is still filling (the SceneSchema race fixed in 269ef08 dropped such components).
        if (index % 2 == 0)
        {
            // Saved alone first, so its registration is this App's first (the one a racing name lookup can meet).
            var first = t.World.CreateEntity(new StressC0 { V = 5 });
            var firstText = t.SceneJson(null, first);
            first.Delete();
            var firstBack = t.SpawnScene(firstText, "first.scene.json");
            Check(firstBack.TryGet<StressC0>(out var c0) && c0.V == 5, "the first saved component");
            firstBack.Delete();
            var e = t.World.CreateEntity(new Transform3D(Vector3.One), new Name("Racer"));
            StressComponents.AddAll(e, 100);
            var text = t.SceneJson(null, e);
            e.DeleteTree();
            var back = t.SpawnScene(text, "racer.scene.json");
            Check(back.TryGet<Name>(out var racer) && racer.Value == "Racer" && StressComponents.HasAll(back, 100), "saved and loaded components");
            back.DeleteTree();
        }
        else
        {
            var back = t.SpawnScene(RacerScene(), "racer.scene.json");
            Check(back.TryGet<Name>(out var racer) && racer.Value == "Racer" && StressComponents.HasAll(back, 100),
                "loaded components: " + string.Join(" | ", t.Log.Warnings));
            back.DeleteTree();
        }

        // Converters: this App's own registration, and a data asset using it.
        Keyed(index % 16, t, digest);

        // Data assets with an attribute converter and a list.
        t.Files.Write("tuning.data.json", """{ "type": "stress.tuning", "version": 1, "data": { "Speed": 2.5, "Count": 3, "Clip": "clip-7", "Tags": ["a", "b"] } }""");
        var data = t.Get<DataAssets>();
        var tuning = data.Get(data.LoadNow<StressTuning>("tuning.data.json"));
        Check(tuning.Speed == 2.5f && tuning.Count == 3 && tuning.Clip == new StressClip(7) && tuning.Tags.SequenceEqual(["a", "b"]), "data asset");
        digest.Append(CultureInfo.InvariantCulture, $"data {tuning.Speed} {tuning.Count} {tuning.Clip.Id};");

        // Scenes: save entities with engine and game components, load the text back, spawn it.
        var world = t.World;
        var root = world.CreateEntity(new Transform3D(new Vector3(1, 2, 3)), new StressMarker { Value = 42, Clip = new StressClip(9), Label = "root" }, new Name("Root"));
        var child = world.CreateEntity(new Transform3D(new Vector3(0, 1, 0)), new StressMarker { Value = 7, Clip = new StressClip(3) }, new Name("Child"));
        root.AddChild(child);
        var json = t.SceneJson(null, root);
        root.DeleteTree();
        var spawned = t.SpawnScene(json, "stress.scene.json");
        Check(spawned.TryGet<Name>(out var rootName) && rootName.Value == "Root" && spawned.Get<StressMarker>() is { Value: 42, Label: "root" } m && m.Clip.Id == 9, "scene root");
        var spawnedChild = t.Find("Child");
        Check(spawnedChild.Get<StressMarker>().Clip.Id == 3 && spawnedChild.Get<Transform3D>().Position == new Vector3(0, 1, 0), "scene child");
        Check(t.Log.Warnings.Count == 0, "scene warnings: " + string.Join(" | ", t.Log.Warnings));
        digest.Append(CultureInfo.InvariantCulture, $"scene {json.Length};");

        // 3D physics: a controller walking into a wall with a script listening, a box falling, a ray.
        var physics3 = t.Get<PhysicsWorld3D>();
        world.CreateEntity(new Transform3D(new Vector3(0, -0.5f, 0)), RigidBody3D.Static, Collider3D.Box(new Vector3(40, 1, 40)));
        world.CreateEntity(new Transform3D(new Vector3(3, 1, 0)), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 2, 4)));
        var box = world.CreateEntity(new Transform3D(new Vector3(-3, 4, 0)), RigidBody3D.Dynamic, Collider3D.Box(new Vector3(1, 1, 1)));
        var hero = world.CreateEntity(new Transform3D(new Vector3(0, 0.05f, 0)), new CharacterController3D(), new AnimationParameters());
        var script = t.Get<ScriptRunner>().Add<StressScript>(hero);
        t.Step();
        for (var i = 0; i < 90; i++)
        {
            t.StepFixed(1);
            physics3.Move(hero, new Vector3(4f, -2f, 0) * (1f / 60));
        }
        var heroAt = hero.Get<Transform3D>().Position;
        Check(heroAt.X is > 1.8f and < 2.6f && hero.Get<CharacterControllerState3D>().IsGrounded, $"3D controller at {heroAt}");
        Check(box.Get<Transform3D>().Position.Y is > 0.3f and < 0.7f, "3D box resting");
        Check(script.Hits > 0 && script.Steps >= 90, $"script hits {script.Hits} steps {script.Steps}");
        Check(physics3.Raycast(new Vector3(-3, 10, 0), -Vector3.UnitY, 20, uint.MaxValue, out var hit3) && hit3.Entity == box, "3D ray");
        ref readonly var anim = ref hero.Get<AnimationParameters>();
        Check(anim.GetFloat("speed") == script.Steps * 0.5f && anim.GetBool("grounded") == (script.Steps % 2 == 0), "animation parameters");
        digest.Append(CultureInfo.InvariantCulture, $"3d {Round(heroAt)} {Round(box.Get<Transform3D>().Position)} {script.Hits > 0} {anim.GetFloat("speed")};");

        // 2D physics: a controller walking along a floor into a wall.
        var physics2 = t.Get<PhysicsWorld2D>();
        world.CreateEntity(new Transform2D(new Vector2(0, 10)), RigidBody2D.Static, Collider2D.Box(new Vector2(4000, 20)));
        world.CreateEntity(new Transform2D(new Vector2(200, -50)), RigidBody2D.Static, Collider2D.Box(new Vector2(32, 100)));
        var runner = world.CreateEntity(new Transform2D(new Vector2(0, -32.5f)), new CharacterController2D());
        t.Step();
        for (var i = 0; i < 90; i++)
        {
            t.StepFixed(1);
            physics2.Move(runner, new Vector2(240f, 30f) * (1f / 60));
        }
        var runnerAt = runner.Get<Transform2D>().Position;
        Check(runnerAt.X is > 160f and < 170f && runner.Get<CharacterControllerState2D>().IsGrounded, $"2D controller at {runnerAt}");
        digest.Append(CultureInfo.InvariantCulture, $"2d {Round(runnerAt)};");

        // Navigation: bake a navmesh around a wall, find paths, walk an agent; a grid path.
        var mesh = t.Get<NavMesh3D>();
        var g = new NavGeometry();
        g.AddBox(new Vector3(20, 0.2f, 20), Matrix4x4.CreateTranslation(0, -0.1f, 0)); // floor, top at y = 0
        g.AddBox(new Vector3(1, 2, 16), Matrix4x4.CreateTranslation(0, 1, -2)); // a wall with a gap at z 6..10
        mesh.Bake(g);
        var corners = new Vector3[32];
        Check(mesh.FindPath(new Vector3(-5, 0, -5), new Vector3(5, 0, -5), corners, out var n) == NavPathStatus.Complete && n >= 3, "navmesh path");
        var agent = new NavAgent { MovesTransform = true };
        agent.SetDestination(new Vector3(5, 0, -5));
        var walker = world.CreateEntity(new Transform3D(new Vector3(-5, 0, -5)), agent);
        for (var i = 0; i < 60 * 12 && !walker.Get<NavAgent>().Is(NavAgentStatus.Arrived); i++) t.StepFixed(1);
        Check(walker.Get<NavAgent>().Is(NavAgentStatus.Arrived), "agent arrived");
        var grid = new NavGrid2D(32, 32, Vector2.One);
        for (var y = 0; y < 28; y++) grid.SetWalkable(16, y, false);
        var gridCorners = new Vector2[64];
        Check(grid.FindPath(new Vector2(2.5f, 2.5f), new Vector2(30.5f, 2.5f), gridCorners, out var gn) == NavPathStatus.Complete, "grid path");
        digest.Append(CultureInfo.InvariantCulture, $"nav {n} {Round(corners[1])} {gn} {Round(walker.Get<Transform3D>().Position)};");

        t.Log.AssertNoErrors();
        return digest.ToString();
    }

    private static void Keyed(int slot, TestApp t, StringBuilder digest)
    {
        switch (slot)
        {
            case 0: Keyed<Slot0>(t, digest); break;
            case 1: Keyed<Slot1>(t, digest); break;
            case 2: Keyed<Slot2>(t, digest); break;
            case 3: Keyed<Slot3>(t, digest); break;
            case 4: Keyed<Slot4>(t, digest); break;
            case 5: Keyed<Slot5>(t, digest); break;
            case 6: Keyed<Slot6>(t, digest); break;
            case 7: Keyed<Slot7>(t, digest); break;
            case 8: Keyed<Slot8>(t, digest); break;
            case 9: Keyed<Slot9>(t, digest); break;
            case 10: Keyed<Slot10>(t, digest); break;
            case 11: Keyed<Slot11>(t, digest); break;
            case 12: Keyed<Slot12>(t, digest); break;
            case 13: Keyed<Slot13>(t, digest); break;
            case 14: Keyed<Slot14>(t, digest); break;
            default: Keyed<Slot15>(t, digest); break;
        }
    }

    private static void Keyed<TSlot>(TestApp t, StringBuilder digest) where TSlot : struct
    {
        // Once per process per slot (in-process test runs may repeat a slot); Apps never share a slot within a run.
        if (!SceneValueConverters.IsRegistered(typeof(StressKey<TSlot>))) SceneValueConverters.Register(new StressKeyConverter<TSlot>());
        var data = t.Get<DataAssets>();
        using var stream = new MemoryStream();
        data.Write(stream, typeof(StressKeyed<TSlot>), new StressKeyed<TSlot> { Key = new StressKey<TSlot>(31) });
        var text = Encoding.UTF8.GetString(stream.ToArray());
        Check(text.Contains("\"key:31\"", StringComparison.Ordinal), "registered converter writes: " + text);
        t.Files.Write("keyed.data.json", text);
        var back = data.Get(data.LoadNow<StressKeyed<TSlot>>("keyed.data.json"));
        Check(back.Key.Value == 31, "registered converter reads");
        digest.Append("key 31;");
    }

    /// <summary>A scene of one entity with a name, a transform and every StressC* component, as plain text.</summary>
    private static string RacerScene()
    {
        var components = new StringBuilder();
        for (var i = 0; i < StressComponents.Count; i++)
            components.Append(CultureInfo.InvariantCulture, $"\"stress.c{i}\": {{ \"V\": {i + 100} }}, ");
        // The racing components first: the first lookup scans every assembly while the other Apps register them.
        return "{ \"version\": 1, \"entities\": [ { \"id\": 1, \"parent\": 0, \"components\": { " + components
               + "\"Yeti.Name\": { \"Value\": \"Racer\" }, "
               + "\"Yeti.Transforms.Transform3D\": { \"Position\": [1, 1, 1], \"Rotation\": [0, 0, 0, 1], \"Scale\": [1, 1, 1] } } } ] }";
    }

    private static string Round(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"({v.X:F3},{v.Y:F3},{v.Z:F3})");

    private static string Round(Vector2 v) => string.Create(CultureInfo.InvariantCulture, $"({v.X:F3},{v.Y:F3})");

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("Wrong result: " + what);
    }
}
