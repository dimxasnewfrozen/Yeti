using System.Text.Json;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Testing;

namespace Yeti.Tests.Authoring;

[DataAsset, SceneName("m14.data")]
public sealed class M14Data { public int V; }

public struct M14Slot { public Entity Target; public DataAsset<M14Data> Data; public int N; }

[SceneName("m14.slots")]
public struct M14Slots : IComponent
{
    public M14Slot[]? Array;
    public List<M14Slot>? List;
    public List<Entity>? Targets;
    public int[]? Numbers;
}

/// <summary>A mutable class a converter writes as one string; its Copy makes a new instance.</summary>
public sealed class M14Bag { public List<string> Items = []; }

public sealed class M14BagConverter : SceneValueConverter<M14Bag?>
{
    public int Copies;
    public override void Write(Utf8JsonWriter writer, M14Bag? value) => writer.WriteStringValue(value == null ? null : string.Join(",", value.Items));
    public override M14Bag? Read(JsonElement json) =>
        json.ValueKind == JsonValueKind.Null ? null : new M14Bag { Items = [.. (json.GetString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)] };
    public override M14Bag? Copy(M14Bag? value)
    {
        Copies++;
        return value == null ? null : new M14Bag { Items = [.. value.Items] };
    }
}

[SceneName("m14.bag")]
public struct M14BagHolder : IComponent { public M14Bag? Bag; }

public sealed class M14Late { public int X; }

public sealed class M14LateConverter : SceneValueConverter<M14Late?>
{
    public override void Write(Utf8JsonWriter writer, M14Late? value) => writer.WriteNumberValue(value?.X ?? 0);
    public override M14Late? Read(JsonElement json) => new() { X = json.GetInt32() * 10 }; // marks that it was used
}

[SceneName("m14.late")]
public struct M14LateHolder : IComponent { public M14Late? Late; }

public struct M14Early { public int X; }

public sealed class M14EarlyConverter : SceneValueConverter<M14Early>
{
    public override void Write(Utf8JsonWriter writer, M14Early value) => writer.WriteNumberValue(value.X);
    public override M14Early Read(JsonElement json) => new() { X = json.GetInt32() };
}

[SceneName("m14.early")]
public struct M14EarlyHolder : IComponent { public M14Early Early; }

/// <summary>Arrays and lists in scenes, and value converters (D-038).</summary>
public class CollectionAndConverterTests
{
    [Fact]
    public void Arrays_and_lists_of_structs_are_deep_copied_per_spawn_with_references_remapped()
    {
        using var test = TestApp.Create();
        test.Files.Write("d.data.json", """{ "type": "m14.data", "version": 1, "data": { "V": 5 } }""");
        var scene = test.LoadScene("slots.scene.json", """
            { "version": 1, "entities": [
              { "id": 1, "components": { "Yeti.Name": { "Value": "Holder" }, "m14.slots": {
                  "Array": [ { "Target": 2, "Data": "d.data.json", "N": 1 }, { "Target": null, "Data": null, "N": 2 } ],
                  "List": [ { "Target": 1, "Data": "d.data.json", "N": 3 } ],
                  "Targets": [ 2, 1, null ],
                  "Numbers": [ 4, 5 ] } } },
              { "id": 2, "parent": 1, "components": { "Yeti.Name": { "Value": "Child" } } } ] }
            """);

        var a = test.Spawn(scene);
        var b = test.Spawn(scene);
        ref var sa = ref a.Get<M14Slots>();
        ref var sb = ref b.Get<M14Slots>();
        var childA = a.Children[0];
        var childB = b.Children[0];

        Assert.Equal(childA, sa.Array![0].Target);
        Assert.Equal(childB, sb.Array![0].Target);
        Assert.Equal(default, sa.Array[1].Target);
        Assert.Equal(a, sa.List![0].Target);
        Assert.Equal(b, sb.List![0].Target);
        Assert.Equal([childA, a, default], sa.Targets!);
        Assert.Equal([childB, b, default], sb.Targets!);

        var data = test.Get<DataAssets>();
        Assert.Equal(5, data.Get(sa.Array[0].Data).V);
        Assert.Equal(sa.Array[0].Data, sb.List[0].Data); // the same loaded asset
        Assert.False(sa.Array[1].Data.IsValid);

        // Nothing is shared between instances or with the template.
        Assert.NotSame(sa.Array, sb.Array);
        Assert.NotSame(sa.List, sb.List);
        Assert.NotSame(sa.Numbers, sb.Numbers);
        sa.Array[0].N = 99;
        sa.List.Add(default);
        sa.Numbers![0] = 99;
        var c = test.Spawn(scene);
        Assert.Equal(1, c.Get<M14Slots>().Array![0].N);
        Assert.Single(c.Get<M14Slots>().List!);
        Assert.Equal(4, c.Get<M14Slots>().Numbers![0]);

        // Round trip: references stay inside the saved subtree, asset paths stay relative.
        var json = test.SceneJson(null, a);
        Assert.Contains("\"d.data.json\"", json);
        var again = test.Spawn(test.LoadScene("again.scene.json", json));
        Assert.Equal(again.Children[0], again.Get<M14Slots>().Array![0].Target);
        Assert.Equal(again, again.Get<M14Slots>().Targets![1]);
    }

    [Fact]
    public void A_converter_writes_reads_and_copies_its_type_per_spawn()
    {
        var converter = new M14BagConverter();
        SceneValueConverters.Register(converter);
        Assert.True(SceneValueConverters.IsRegistered(typeof(M14Bag)));
        Assert.Throws<InvalidOperationException>(() => SceneValueConverters.Register(new M14BagConverter())); // already registered

        using var test = TestApp.Create();
        test.World.CreateEntity(new M14BagHolder { Bag = new M14Bag { Items = ["a", "b"] } });
        var json = test.SceneJson();
        Assert.Contains("\"Bag\": \"a,b\"", json.Replace("\"Bag\":\"a,b\"", "\"Bag\": \"a,b\""));

        var scene = test.LoadScene("bag.scene.json", json);
        var x = test.Spawn(scene);
        var y = test.Spawn(scene);
        Assert.Equal(["a", "b"], x.Get<M14BagHolder>().Bag!.Items);
        Assert.NotSame(x.Get<M14BagHolder>().Bag, y.Get<M14BagHolder>().Bag);
        Assert.True(converter.Copies >= 2);
    }

    [Fact]
    public void Registering_after_the_type_was_used_is_refused()
    {
        using var test = TestApp.Create();
        var spawned = test.SpawnScene("""{ "version": 1, "entities": [ { "id": 1, "components": { "m14.early": { "Early": { "X": 3 } } } } ] }""");
        Assert.Equal(3, spawned.Get<M14EarlyHolder>().Early.X); // built by the reflection rules
        var e = Assert.Throws<InvalidOperationException>(() => SceneValueConverters.Register(new M14EarlyConverter()));
        Assert.Contains("already built", e.Message);
        Assert.False(SceneValueConverters.IsRegistered(typeof(M14Early)));
    }

    [Fact]
    public void A_converter_registered_while_a_worker_waits_to_build_the_type_is_used_by_that_parse()
    {
        // Deterministic: hold the schema's build lock (as a registration in progress would) before the worker starts, so
        // the worker's parse can't have built M14Late's metadata yet; register under the lock; then let it go.
        using var test = TestApp.Create();
        test.Files.Write("late.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "m14.late": { "Late": 4 } } } ] }""");
        SceneHandle handle;
        Monitor.Enter(SceneSchema.BuildLock);
        try
        {
            handle = test.Scenes.LoadAsync("late.scene.json"); // parsed on a worker
            // Give the pool a moment to pick the parse up, so it is usually blocked on the lock (the outcome doesn't depend on it).
            var deadline = Environment.TickCount64 + 2000;
            while (ThreadPool.PendingWorkItemCount > 0 && Environment.TickCount64 < deadline) Thread.Yield();
            SceneValueConverters.Register(new M14LateConverter()); // reentrant on this thread
        }
        finally
        {
            Monitor.Exit(SceneSchema.BuildLock);
        }
        test.WaitForAssets();
        Assert.Equal(LoadState.Loaded, test.Scenes.GetState(handle));
        Assert.Equal(40, test.Spawn(handle).Get<M14LateHolder>().Late!.X);
    }

    [Fact]
    public void Unsupported_field_types_name_the_field()
    {
        using var test = TestApp.Create();
        var e = Assert.Throws<NotSupportedException>(() =>
        {
            test.World.CreateEntity(new M14Unsupported { Map = [] });
            test.SceneJson();
        });
        Assert.Contains("Map", e.Message);
    }

    [Fact]
    public void Collections_reject_bad_json_with_the_file_and_field()
    {
        using var test = TestApp.Create();
        var e = Assert.Throws<InvalidDataException>(() => test.LoadScene("bad.scene.json",
            """{ "version": 1, "entities": [ { "id": 1, "components": { "m14.slots": { "Numbers": [ 1, "x" ] } } } ] }"""));
        Assert.Contains("bad.scene.json", e.Message);
        Assert.Contains("Numbers", e.Message);
    }
}

[SceneName("m14.unsupported")]
public struct M14Unsupported : IComponent { public Dictionary<string, int> Map; }
