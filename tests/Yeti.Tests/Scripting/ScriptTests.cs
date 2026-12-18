using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Testing;
using Yeti.Tests.Authoring;

namespace Yeti.Tests.Scripting;

/// <summary>What scripts did, in order; a resource so script instances made by reflection can reach it.</summary>
public sealed class ScriptJournal
{
    public readonly List<string> Lines = [];
    public Action<Script, string>? Hook; // runs inside a callback, to make structural changes from there
    public void Add(Script s, string what)
    {
        Lines.Add($"{s.GetType().Name}#{s.Entity.Id}:{what}");
        Hook?.Invoke(s, what);
    }
}

public class Recorder : Script
{
    private ScriptJournal J => GetResource<ScriptJournal>();
    public override void OnStart() => J.Add(this, "start");
    public override void OnFixedUpdate() => J.Add(this, "fixed");
    public override void OnUpdate() => J.Add(this, "update");
    public override void OnDestroy() => J.Add(this, "destroy");
}

public sealed class Recorder2 : Recorder;

public sealed class Thrower : Script
{
    public int Updates;
    public override void OnUpdate()
    {
        Updates++;
        throw new InvalidOperationException("boom");
    }
}

public sealed class Fields : Script
{
    public Entity Target;
    public DataAsset<M14Data> Data;
    public float Speed = 1;
    public List<Entity> Others = [];
    [SerializeField] private int _secret = 1;
    public int Runtime { get; set; } // a property: never saved

    public int Secret { get => _secret; set => _secret = value; }
}

/// <summary>Records whether its data asset was loaded when it started.</summary>
public sealed class DataAtStart : Script
{
    public DataAsset<M14Data> Data;
    public int ValueAtStart = -1;

    public override void OnStart()
    {
        if (GetResource<DataAssets>().TryGet(Data, out var data)) ValueAtStart = data.V;
    }
}

/// <summary>Scripts (D-037, D-044, D-047): lifecycle, structural changes from callbacks, faults, fields, cost.</summary>
public class ScriptTests
{
    private static TestApp Create(ScriptsConfig? config = null)
    {
        var options = config == null ? new TestAppOptions() : new TestAppOptions { EarlyPlugins = [new ScriptsPlugin(config)] };
        var test = TestApp.Create(options, app => app.Resources.Insert(new ScriptJournal()));
        return test;
    }

    private static ScriptRunner Runner(TestApp t) => t.Get<ScriptRunner>();
    private static List<string> Lines(TestApp t) => t.Get<ScriptJournal>().Lines;

    [Fact]
    public void Callbacks_run_in_phase_order_by_entity_id_then_script_order()
    {
        using var test = Create();
        var runner = Runner(test);
        var second = test.World.CreateEntity();
        var first = test.World.CreateEntity();
        Assert.True(first.Id > second.Id);
        runner.Add<Recorder>(first);
        runner.Add<Recorder>(second);
        runner.Add<Recorder2>(second);

        test.Step();
        Assert.Equal(
        [
            $"Recorder#{second.Id}:start", $"Recorder2#{second.Id}:start", $"Recorder#{first.Id}:start",
            $"Recorder#{second.Id}:fixed", $"Recorder2#{second.Id}:fixed", $"Recorder#{first.Id}:fixed",
            $"Recorder#{second.Id}:update", $"Recorder2#{second.Id}:update", $"Recorder#{first.Id}:update",
        ], Lines(test));
        Assert.All(runner.GetScripts(second).ToArray(), s => Assert.True(s!.IsStarted));
        Assert.Equal(2, runner.EntityCount);
    }

    [Fact]
    public void Removing_a_script_its_component_or_its_entity_calls_OnDestroy_once()
    {
        using var test = Create();
        var runner = Runner(test);
        var a = test.World.CreateEntity();
        var b = test.World.CreateEntity();
        var c = test.World.CreateEntity();
        var sa = runner.Add<Recorder>(a);
        var sb = runner.Add<Recorder>(b);
        var sc = runner.Add<Recorder>(c);
        var notStarted = runner.Add<Recorder2>(c);
        notStarted.Enabled = false;
        test.Step();
        Lines(test).Clear();

        Assert.True(runner.Remove(sa));
        Assert.False(runner.Remove(sa));
        b.Remove<Scripts>();
        c.Delete();
        test.Step();

        Assert.Equal(1, Lines(test).Count(l => l == $"Recorder#{a.Id}:destroy"));
        Assert.Contains($"Recorder#{b.Id}:destroy", Lines(test));
        Assert.Contains($"Recorder#{c.Id}:destroy", Lines(test));
        Assert.DoesNotContain(Lines(test), l => l.StartsWith("Recorder2", StringComparison.Ordinal)); // never started: no OnDestroy
        Assert.True(sa.IsDestroyed && sb.IsDestroyed && sc.IsDestroyed && notStarted.IsDestroyed);
        Assert.Equal(1, runner.EntityCount); // a keeps its (now empty) Scripts component
    }

    [Fact]
    public void Scripts_added_mid_frame_start_at_the_next_PreUpdate()
    {
        using var test = Create();
        var runner = Runner(test);
        var spawner = test.World.CreateEntity();
        runner.Add<Recorder>(spawner);
        Entity late = default;
        test.Get<ScriptJournal>().Hook = (s, what) =>
        {
            if (what != "update" || late.IsAlive) return;
            late = s.World.CreateEntity();
            s.GetResource<ScriptRunner>().Add<Recorder2>(late);
        };
        test.Step();
        Assert.DoesNotContain(Lines(test), l => l.StartsWith("Recorder2", StringComparison.Ordinal));
        test.Step();
        Assert.Equal($"Recorder2#{late.Id}:start", Lines(test).First(l => l.StartsWith("Recorder2", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("fixed")]
    [InlineData("update")]
    [InlineData("destroy")]
    public void Structural_changes_from_any_callback_are_safe(string where)
    {
        using var test = Create();
        var runner = Runner(test);
        var entities = new List<Entity>();
        for (var i = 0; i < 6; i++)
        {
            var e = test.World.CreateEntity(new M14N { N = i });
            runner.Add<Recorder>(e);
            entities.Add(e);
        }
        var fired = 0;
        test.Get<ScriptJournal>().Hook = (s, what) =>
        {
            if (what != where || fired > 0) return;
            fired++;
            var world = s.World;
            // Delete itself and a later entity, add a scripted entity, and change components on another one.
            var r = s.GetResource<ScriptRunner>();
            entities[4].Delete();
            entities[2].Remove<M14N>();
            r.Add<Recorder2>(world.CreateEntity());
            r.Add<Recorder2>(entities[3]);
            s.Entity.Delete();
        };
        if (where == "destroy")
        {
            test.Step();
            runner.Remove(runner.Get<Recorder>(entities[0])!);
        }

        test.Step(3);
        Assert.Equal(1, fired);
        Assert.Contains(Lines(test), l => l.StartsWith("Recorder2", StringComparison.Ordinal) && l.EndsWith(":update", StringComparison.Ordinal));
        Assert.False(entities[4].IsAlive);
        test.Log.AssertNoErrors();
        // Nothing updated on the deleted entity after the frame it died in.
        var last = Lines(test).FindLastIndex(l => l.Contains($"#{entities[4].Id}:", StringComparison.Ordinal) && l.StartsWith("Recorder:", StringComparison.Ordinal));
        Assert.True(last < 0 || !Lines(test)[last].EndsWith(":update", StringComparison.Ordinal) || where == "update");
    }

    [Fact]
    public void A_script_that_throws_is_disabled_by_default()
    {
        using var test = Create();
        var thrower = Runner(test).Add<Thrower>(test.World.CreateEntity());
        var other = Runner(test).Add<Recorder>(test.World.CreateEntity());
        test.Step(3);
        Assert.Equal(1, thrower.Updates);
        Assert.False(thrower.Enabled);
        Assert.Single(test.Log.Errors);
        Assert.Contains("disabled", test.Log.Errors[0]);
        Assert.Equal(3, Lines(test).Count(l => l.EndsWith(":update", StringComparison.Ordinal))); // the others keep running
        Assert.True(other.Enabled);
    }

    [Fact]
    public void With_DisableOnException_off_a_throwing_script_keeps_running()
    {
        using var test = Create(new ScriptsConfig { DisableOnException = false });
        var thrower = Runner(test).Add<Thrower>(test.World.CreateEntity());
        test.Step(3);
        Assert.Equal(3, thrower.Updates);
        Assert.True(thrower.Enabled);
        Assert.Equal(3, test.Log.Errors.Count);
    }

    [Fact]
    public void Fields_are_saved_and_restored_with_entities_remapped_and_assets_loaded()
    {
        using var test = Create();
        test.Files.Write("d.data.json", """{ "type": "m14.data", "version": 1, "data": { "V": 8 } }""");
        var target = test.World.CreateEntity(new Name("Target"));
        var holder = test.World.CreateEntity(new Name("Holder"));
        holder.AddChild(target);
        var script = Runner(test).Add<Fields>(holder);
        script.Target = target;
        script.Others = [holder, target];
        script.Data = test.Get<DataAssets>().LoadNow<M14Data>("d.data.json");
        script.Speed = 2.5f;
        script.Secret = 42;
        script.Runtime = 7;
        script.Enabled = false;

        var json = test.SceneJson(null, holder); // flushes the script's fields first
        Assert.Contains("\"_secret\"", json);
        Assert.Contains("d.data.json", json);
        Assert.DoesNotContain("Runtime", json);

        using var other = Create();
        other.Files.Write("d.data.json", """{ "type": "m14.data", "version": 1, "data": { "V": 8 } }""");
        var copy = other.Spawn(other.LoadScene("holder.scene.json", json));
        other.Step();
        other.WaitForAssets(); // script asset fields load in the background
        var restored = Runner(other).Get<Fields>(copy)!;
        Assert.Equal(copy.Children[0], restored.Target);
        Assert.Equal([copy, copy.Children[0]], restored.Others);
        Assert.Equal(8, other.Get<DataAssets>().Get(restored.Data).V);
        Assert.Equal(2.5f, restored.Speed);
        Assert.Equal(42, restored.Secret);
        Assert.Equal(0, restored.Runtime);
        Assert.False(restored.Enabled);
        Assert.False(restored.IsStarted); // disabled scripts don't start
    }

    [Fact]
    public void A_session_snapshot_round_trips_links_local_copies_and_script_fields()
    {
        // The editor's Ctrl+R reload (D-045): session save, a fresh process, restore.
        using var test = Create();
        test.Files.Write("d.data.json", """{ "type": "m14.data", "version": 1, "data": { "V": 2 } }""");
        var prefab = test.LoadScene("prefab.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "Yeti.Name": { "Value": "Inside" } } } ] }""");
        var linked = test.Spawn(prefab, SpawnOptions.Linked | SpawnOptions.Authored);
        linked.Add(new Name("Linked"));
        var local = test.Spawn(prefab, SpawnOptions.Linked | SpawnOptions.Authored);
        local.Add(new Name("Local"));
        test.Scenes.MakeLocal(local);
        var script = Runner(test).Add<Fields>(test.World.CreateEntity(new Name("Scripted"), new Authored()));
        script.Target = linked;
        script.Data = test.Get<DataAssets>().LoadNow<M14Data>("d.data.json");
        test.World.CreateEntity(new Name("Runtime"));
        test.Step();

        var snapshot = test.SceneJson(SceneSaveOptions.Session);
        var editorBefore = test.SceneJson(SceneSaveOptions.Editor);

        using var restored = Create(); // a new process: same files, empty world
        foreach (var file in test.Files.Files) restored.Files.Write(file, test.Files.ReadAllBytes(file));
        restored.SpawnAll(restored.Scenes.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(snapshot)), "session"));
        restored.Step();
        restored.WaitForAssets();

        var linkedAgain = restored.Find("Linked");
        Assert.True(linkedAgain.Has<SceneLink>());
        Assert.Equal(linkedAgain, restored.FindAll("Inside").Single(e => e.HasTag<SceneLinkContent>()).Parent); // re-expanded from the source
        var localAgain = restored.Find("Local");
        Assert.False(localAgain.Has<SceneLink>());
        Assert.Equal(localAgain, restored.FindAll("Inside").Single(e => !e.HasTag<SceneLinkContent>()).Parent);
        restored.Find("Runtime"); // runtime entities are in a session snapshot

        var fields = Runner(restored).Get<Fields>(restored.Find("Scripted"))!;
        Assert.Equal(linkedAgain, fields.Target);
        Assert.Equal(2, restored.Get<DataAssets>().Get(fields.Data).V);
        Assert.Equal(editorBefore, restored.SceneJson(SceneSaveOptions.Editor)); // the same authored file, same ids
    }

    [Fact]
    public void Unknown_script_types_and_fields_are_kept_through_a_save()
    {
        using var test = Create();
        var json = """
            { "version": 1, "entities": [ { "id": 1, "components": { "yeti.scripts": { "Items": [
              { "Type": "Nope.Missing", "Fields": [ { "Name": "X", "Value": "1" } ] },
              { "Type": "Yeti.Tests.Scripting.Fields", "Fields": [ { "Name": "Gone", "Value": "3" }, { "Name": "Speed", "Value": "4" } ] } ] } } } ] }
            """;
        var e = test.SpawnScene(json);
        test.Step();
        var scripts = Runner(test).GetScripts(e);
        Assert.Null(scripts[0]);
        Assert.Equal(4f, ((Fields)scripts[1]!).Speed);
        var saved = test.SceneJson(null, e);
        Assert.Contains("Nope.Missing", saved);
        Assert.Contains("\"Gone\"", saved);
        Assert.Contains(test.Log.Warnings, w => w.Contains("Nope.Missing"));
    }

    [Fact]
    public void ReloadAll_destroys_and_recreates_scripts_from_flushed_data()
    {
        using var test = Create();
        var e = test.World.CreateEntity();
        var before = Runner(test).Add<Fields>(e);
        test.Step();
        before.Speed = 9;
        Runner(test).ReloadAll();
        Assert.True(before.IsDestroyed);
        test.Step();
        var after = Runner(test).Get<Fields>(e)!;
        Assert.NotSame(before, after);
        Assert.Equal(9, after.Speed);
        Assert.True(after.IsStarted);
    }

    [Fact]
    public void Nothing_runs_while_the_runner_is_stopped()
    {
        using var test = Create(new ScriptsConfig { Running = false });
        var s = Runner(test).Add<Recorder>(test.World.CreateEntity());
        test.Step(2);
        Assert.Empty(Lines(test));
        Assert.False(s.IsStarted);
        Assert.Equal(0, Runner(test).Raise(s.Entity, 1));
        Runner(test).Running = true;
        test.Step();
        Assert.True(s.IsStarted);
    }

    [Fact]
    public void Frames_allocate_nothing_when_no_entity_has_scripts()
    {
        using var test = Create();
        test.World.CreateEntity(new M14N()); // a world with entities, but no scripts
        test.Step(30); // warm up (JIT, first-use caches)
        var runner = Runner(test);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 200; i++)
        {
            runner.Sync(0.016f);
            runner.FixedUpdate(0.016f);
            runner.Update(0.016f);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        before = GC.GetAllocatedBytesForCurrentThread();
        test.Step(200); // the whole default frame, scripts plugin included
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Steady_state_script_calls_allocate_nothing()
    {
        using var test = Create();
        Runner(test).Add<Fields>(test.World.CreateEntity());
        test.Step(30);
        var before = GC.GetAllocatedBytesForCurrentThread();
        test.Step(200);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static string DataAtStartScene(string asset) =>
        $$"""{ "version": 1, "entities": [ { "id": 1, "components": { "yeti.scripts": { "Items": [ { "Type": "{{GameTypes.NameOf(typeof(DataAtStart))}}", "Fields": [ { "Name": "Data", "Asset": "{{asset}}" } ] } ] } } } ] }""";

    [Fact]
    public void A_synchronous_scene_load_gives_scripts_their_data_assets_at_start()
    {
        using var test = Create();
        test.Files.Write("d.data.json", """{ "type": "m14.data", "version": 1, "data": { "V": 5 } }""");
        var scene = test.LoadScene("s.scene.json", DataAtStartScene("d.data.json")); // synchronous, like its component assets
        Assert.Equal(0, test.Assets.PendingCount); // the data asset loaded with the scene, nothing queued
        var spawned = test.Spawn(scene);
        test.Step(); // no WaitForAssets: the scene already holds the loaded asset
        Assert.Equal(5, Runner(test).Get<DataAtStart>(spawned)!.ValueAtStart);

        // The scene holds one reference and the script another; releasing the scene leaves the script's.
        var id = Runner(test).Get<DataAtStart>(spawned)!.Data.Id;
        Assert.Equal(2, test.Assets.GetRefCount(id));
        test.Scenes.Release(scene);
        Assert.Equal(1, test.Assets.GetRefCount(id));
    }

    [Fact]
    public void An_asynchronous_scene_waits_for_its_script_assets()
    {
        using var test = Create();
        test.Files.Write("d.data.json", """{ "type": "m14.data", "version": 1, "data": { "V": 6 } }""");
        test.Files.Write("a.scene.json", DataAtStartScene("d.data.json"));
        var handle = test.Scenes.LoadAsync("a.scene.json");
        test.WaitForAssets();
        Assert.Equal(LoadState.Loaded, test.Scenes.GetState(handle));
        Assert.True(test.Scenes.TryGet(handle, out var scene));
        Assert.False(scene.HasPendingAssets(test.Assets)); // the script asset was counted and has finished

        var spawned = test.Spawn(handle);
        test.Step();
        Assert.Equal(6, Runner(test).Get<DataAtStart>(spawned)!.ValueAtStart);
    }

    [Fact]
    public void A_script_asset_that_names_a_missing_file_is_logged_and_the_scene_still_loads()
    {
        using var test = Create();
        var scene = test.LoadScene("m.scene.json", DataAtStartScene("missing.data.json"));
        var spawned = test.Spawn(scene);
        test.Step();
        test.WaitForAssets();
        Assert.Equal(-1, Runner(test).Get<DataAtStart>(spawned)!.ValueAtStart);
        Assert.Contains(test.Log.Warnings, w => w.Contains("missing.data.json"));
    }
}
