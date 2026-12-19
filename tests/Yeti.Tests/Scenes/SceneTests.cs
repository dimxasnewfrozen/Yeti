using System.Numerics;
using System.Text;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Testing;
using Yeti.Tests.Assets;
using Yeti.Transforms;
using static Yeti.Tests.Assets.AssetTestUtil;

namespace Yeti.Tests.SceneFiles;

public enum SceneKind { Zero, One, Two }

public struct SceneDeep { public int X; public string? Label; }
public struct SceneInner { public Vector2 P; public SceneDeep Deep; }

/// <summary>A handle to a <see cref="VirtualAsset"/> (procedural, virtual paths) for scene tests.</summary>
public readonly struct VirtualHandle(int id) : IAssetHandle<VirtualHandle>
{
    public int AssetId { get; } = id;
    public static Type AssetType => typeof(VirtualAsset);
    public static VirtualHandle FromAssetId(int id) => new(id);
}

/// <summary>A handle to a file-backed <see cref="TextAsset"/> for scene tests.</summary>
public readonly struct TextHandle(int id) : IAssetHandle<TextHandle>
{
    public int AssetId { get; } = id;
    public static Type AssetType => typeof(TextAsset);
    public static TextHandle FromAssetId(int id) => new(id);
}

[SceneName("test.every-kind")]
public struct EveryKind : IComponent
{
    public bool Bool;
    public byte Byte;
    public sbyte SByte;
    public short Int16;
    public ushort UInt16;
    public int Int32;
    public uint UInt32;
    public long Int64;
    public ulong UInt64;
    public float Single;
    public float Infinite;
    public double Double;
    public decimal Decimal;
    public char Char;
    public string? Text;
    public string? NullText;
    public SceneKind Kind;
    public Vector2 V2;
    public Vector3 V3;
    public Vector4 V4;
    public Quaternion Q;
    public Color Color;
    public int? Maybe;
    public float? Nothing;
    public SceneInner Inner;
    public VirtualHandle Procedural;
    public TextHandle File;
    public TextHandle Empty;
    [Transient] public int Runtime;
}

[SceneName("test.link")]
public struct Link : IComponent { public Entity Target; public SceneInner Pad; public Entity Other; }

[SceneName("test.value")]
public struct Value : IComponent { public int N; }

[SceneName("test.tag")]
public struct Marked : ITag;

[Transient]
public struct RuntimeOnly : IComponent { public int N; }

[Transient, SceneName("test.runtime-tag")]
public struct RuntimeTag : ITag;

[SceneName("test.self")]
public struct SelfRef : IComponent { public SceneHandle Scene; public int N; }

/// <summary>An asset whose loader asks for itself again from inside its own <c>LoadNow</c>.</summary>
internal sealed class Reentrant;

internal sealed class ReentrantLoader(AssetServer server) : IAssetLoader<Reentrant>
{
    public int Depth, MaxDepth, InnerId;
    public IReadOnlyList<string> Extensions => [];
    public Reentrant LoadOnWorker(AssetLoadContext context) => new();

    public bool FinishOnMainThread(Reentrant asset, AssetLoadContext context)
    {
        // Bounded on purpose: if the guard regresses this throws instead of overflowing the stack and killing the host.
        if (++Depth > 3) throw new InvalidOperationException("LoadNow recursed into itself.");
        MaxDepth = Math.Max(MaxDepth, Depth);
        try { InnerId = server.LoadNow<Reentrant>(context.Path); }
        finally { Depth--; }
        return true;
    }
}

public class SceneTests
{
    private static (TempDir Dir, AssetServer Server, global::Yeti.Scenes.Scenes Scenes, ListLogger Log) Setup(bool hotReload = false)
    {
        var dir = new TempDir();
        var log = new ListLogger();
        var server = Server(dir, hotReload, log: log);
        server.Register(new VirtualLoader());
        server.Register(new TextLoader());
        return (dir, server, new global::Yeti.Scenes.Scenes(server, log), log);
    }

    private static Entity SaveAndSpawn(global::Yeti.Scenes.Scenes scenes, World from, string path, World into, params Entity[] roots)
    {
        scenes.Save(from, path, roots);
        var scene = scenes.Load(path);
        return scenes.Spawn(scene, into);
    }

    [Fact]
    public void Every_field_kind_round_trips()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("data.txt", "x");
        var procedural = server.LoadNow<VirtualAsset>("yeti:test/thing?size=2");
        var file = server.LoadNow<TextAsset>("data.txt");

        var value = new EveryKind
        {
            Bool = true, Byte = 200, SByte = -100, Int16 = -30000, UInt16 = 60000, Int32 = int.MinValue, UInt32 = uint.MaxValue,
            Int64 = long.MinValue, UInt64 = ulong.MaxValue, Single = 0.1f, Infinite = float.NegativeInfinity, Double = Math.PI,
            Decimal = 12345.6789m, Char = '"',
            Text = "quote \" backslash \\ newline \n tab \t unicode é ✓ control \u0001 end",
            NullText = null, Kind = SceneKind.Two,
            V2 = new(1.5f, -2), V3 = new(1, 2, 3), V4 = new(1, 2, 3, 4), Q = Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, 0.1f),
            Color = new Color(1, 2, 3, 4), Maybe = 7, Nothing = null,
            Inner = new SceneInner { P = new(9, 8), Deep = new SceneDeep { X = 42, Label = "deep" } },
            Procedural = new VirtualHandle(procedural), File = new TextHandle(file), Empty = default, Runtime = 99,
        };
        var world = new World();
        var source = world.CreateEntity(value);
        source.AddTag<Marked>();

        var into = new World();
        var copy = SaveAndSpawn(scenes, world, "rt.scene.json", into, source);
        var got = copy.Get<EveryKind>();

        var expected = value;
        expected.Runtime = 0; // [Transient] fields keep their default
        Assert.Equal(expected, got);
        Assert.True(float.IsNegativeInfinity(got.Infinite));
        Assert.Equal(procedural, got.Procedural.AssetId);
        Assert.Equal(file, got.File.AssetId);
        Assert.True(copy.HasTag<Marked>());

        // Assets are saved by path: virtual as is, files relative to the root.
        var json = File.ReadAllText(dir.File("rt.scene.json"));
        Assert.Contains("\"yeti:test/thing?size=2\"", json);
        Assert.Contains("\"data.txt\"", json);
        Assert.DoesNotContain("Runtime", json);
        Assert.Contains("\"Kind\": \"Two\"", json);
        Assert.Contains("\"#01020304\"", json);
    }

    [Fact]
    public void Output_is_deterministic_and_stable_across_a_round_trip()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var root = world.CreateEntity(new Transform2D(new Vector2(1, 2)), new Value { N = 1 });
        var child = world.CreateEntity(new Transform2D(new Vector2(3, 4)), new Link());
        root.AddChild(child);
        child.Get<Link>().Target = root;
        world.CreateEntity(new Value { N = 2 }).AddTag<Marked>();

        scenes.Save(world, "a.scene.json");
        scenes.Save(world, "b.scene.json");
        var a = File.ReadAllBytes(dir.File("a.scene.json"));
        Assert.Equal(a, File.ReadAllBytes(dir.File("b.scene.json")));
        Assert.DoesNotContain((byte)'\r', a);

        // Load, spawn into an empty world, save again: the same bytes.
        var into = new World();
        var spawned = scenes.Spawn(scenes.Load("a.scene.json"), into);
        var roots = spawned.Children.ToArray(); // two top-level entities came back under a wrapping root
        scenes.Save(into, "c.scene.json", roots);
        Assert.Equal(Encoding.UTF8.GetString(a), File.ReadAllText(dir.File("c.scene.json")));
    }

    [Fact]
    public void Entity_references_are_remapped_per_spawn()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var a = world.CreateEntity(new Link());
        var b = world.CreateEntity(new Link());
        a.AddChild(b);
        a.Get<Link>().Target = b;
        b.Get<Link>().Target = a;
        b.Get<Link>().Other = b; // self reference
        scenes.Save(world, "pair.scene.json", [a]);

        var scene = scenes.Load("pair.scene.json");
        var into = new World();
        var roots = Enumerable.Range(0, 3).Select(_ => scenes.Spawn(scene, into)).ToArray();
        Assert.Equal(6, into.Count);
        foreach (var root in roots)
        {
            var child = Assert.Single(root.Children);
            Assert.Equal(child, root.Get<Link>().Target);
            Assert.Equal(root, child.Get<Link>().Target);
            Assert.Equal(child, child.Get<Link>().Other);
            Assert.Equal(default, root.Get<Link>().Other);
        }
        Assert.Equal(3, roots.Select(r => r.Get<Link>().Target).Distinct().Count());
    }

    [Fact]
    public void A_reference_outside_the_saved_entities_is_saved_as_null_with_a_warning()
    {
        var (dir, server, scenes, log) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var outside = world.CreateEntity();
        var saved = world.CreateEntity(new Link { Target = outside });

        var copy = SaveAndSpawn(scenes, world, "out.scene.json", new World(), saved);
        Assert.Equal(default, copy.Get<Link>().Target);
        Assert.Contains("\"Target\": 0", File.ReadAllText(dir.File("out.scene.json")));
        Assert.Contains(log.Warnings, w => w.Contains("Target") && w.Contains("isn't being saved"));
    }

    [Fact]
    public void Unknown_component_tag_and_field_names_are_skipped()
    {
        var (dir, server, scenes, log) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("unknown.scene.json", """
            { "version": 1, "entities": [
              { "id": 1, "components": {
                  "No.Such.Component": { "X": 1 },
                  "test.tag": {},
                  "test.value": { "N": 5, "NoSuchField": [1, 2], "AlsoMissing": { "deep": true } } },
                "tags": ["No.Such.Tag", "test.value", "test.tag"] },
              { "id": 2, "parent": 1, "components": { "No.Such.Component": {} } } ] }
            """);

        var root = scenes.Spawn(scenes.Load("unknown.scene.json"), new World());
        Assert.Equal(5, root.Get<Value>().N);
        Assert.True(root.HasTag<Marked>());
        Assert.Equal(1, root.ChildCount); // the entity made only of unknown components is still created
        Assert.Contains(log.Warnings, w => w.Contains("No.Such.Component"));
        Assert.Contains(log.Warnings, w => w.Contains("No.Such.Tag"));
        Assert.Contains(log.Warnings, w => w.Contains("NoSuchField"));
        Assert.Single(log.Warnings, w => w.Contains("'No.Such.Component'")); // logged once
    }

    [Fact]
    public void Spawn_wraps_several_top_level_entities_in_a_new_root()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var into = new World();

        // One top-level entity: it is the root.
        var single = world.CreateEntity(new Transform2D(new Vector2(5, 0)), new Value { N = 1 });
        var root = SaveAndSpawn(scenes, world, "one.scene.json", into, single);
        Assert.Equal(1, root.Get<Value>().N);

        // All 2D: an identity Transform2D root.
        var a2 = world.CreateEntity(new Transform2D(new Vector2(1, 0)));
        var b2 = world.CreateEntity(new Transform2D(new Vector2(2, 0)));
        root = SaveAndSpawn(scenes, world, "two2d.scene.json", into, a2, b2);
        Assert.Equal(2, root.ChildCount);
        Assert.Equal(Transform2D.Identity, root.Get<Transform2D>());
        Assert.False(root.Has<Transform3D>());

        // All 3D: an identity Transform3D root.
        var a3 = world.CreateEntity(new Transform3D(Vector3.One));
        var b3 = world.CreateEntity(new Transform3D(Vector3.Zero));
        root = SaveAndSpawn(scenes, world, "two3d.scene.json", into, a3, b3);
        Assert.Equal(2, root.ChildCount);
        Assert.Equal(Transform3D.Identity, root.Get<Transform3D>());
        Assert.False(root.Has<Transform2D>());

        // Mixed: a bare root.
        root = SaveAndSpawn(scenes, world, "mixed.scene.json", into, a2, a3);
        Assert.Equal(2, root.ChildCount);
        Assert.False(root.Has<Transform2D>() || root.Has<Transform3D>());

        // Empty: a bare root with no children.
        root = SaveAndSpawn(scenes, world, "empty.scene.json", into);
        Assert.Equal(0, root.ChildCount);
        Assert.False(root.Has<Transform2D>());

        // A parent adopts the root.
        var parent = into.CreateEntity();
        var scene = scenes.Load("one.scene.json");
        var adopted = scenes.Spawn(scene, into, parent);
        Assert.Equal(parent, adopted.Parent);
        Assert.Equal(1, scenes.Get(scene).RootCount);
        Assert.Equal(1, scenes.Get(scene).EntityCount);
    }

    [Fact]
    public void Releasing_a_scene_releases_its_asset_references()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("data.txt", "x");
        dir.Write("assets.scene.json", """
            { "version": 1, "entities": [ { "id": 1, "components": {
                "test.every-kind": { "Procedural": "yeti:test/p", "File": "data.txt", "Empty": null } } } ] }
            """);

        var scene = scenes.Load("assets.scene.json");
        Assert.Equal(scene, scenes.Load("assets.scene.json")); // cached; two references to the scene
        Assert.True(server.TryGetId<TextAsset>("data.txt", out var file));
        Assert.True(server.TryGetId<VirtualAsset>("yeti:test/p", out var procedural));
        Assert.Equal(1, server.GetRefCount(file)); // one per scene, however often it is loaded
        Assert.Equal(1, server.GetRefCount(procedural));

        var spawned = scenes.Spawn(scene, new World());
        Assert.Equal(file, spawned.Get<EveryKind>().File.AssetId);
        Assert.Equal(0, spawned.Get<EveryKind>().Empty.AssetId);
        Assert.Equal(1, server.GetRefCount(file)); // spawning adds none

        scenes.Release(scene);
        Assert.Equal(LoadState.Loaded, scenes.GetState(scene));
        scenes.Release(scene);
        Assert.Equal(LoadState.NotLoaded, scenes.GetState(scene));
        Assert.Equal(0, server.GetRefCount(file));
        Assert.Equal(LoadState.NotLoaded, server.GetState(file));
        Assert.Equal(LoadState.NotLoaded, server.GetState(procedural));
        Assert.Throws<ArgumentException>(() => scenes.Spawn(scene, new World()));

        // Async loading reaches the same state.
        var async = scenes.LoadAsync("assets.scene.json");
        Assert.True(Pump(server, () => scenes.GetState(async) == LoadState.Loaded && server.PendingCount == 0));
        Assert.Equal(1, server.GetRefCount(file));
        Assert.Equal(LoadState.Loaded, server.GetState(file));
    }

    [Fact]
    public void Hot_reload_changes_later_spawns_only()
    {
        // Migrated to Yeti.Testing (M14): in-memory files notify the watcher at once, so no disk watcher or CI skip.
        using var test = TestApp.Create();
        const string template = """{ "version": 1, "entities": [ { "id": 1, "components": { "test.value": { "N": NUM } } } ] }""";
        var scene = test.LoadScene("v.scene.json", template.Replace("NUM", "1"));
        var first = test.Spawn(scene);
        var reloads = 0;
        test.App.AddSystem(Phase.First, new Yeti.Systems.ActionSystem(() =>
        {
            foreach (var e in test.Assets.Events)
                if (e.Kind == AssetEventKind.Reloaded && e.Id == scene.Id) reloads++;
        }));

        test.Files.Write("v.scene.json", template.Replace("NUM", "2"));
        test.WaitForAssets();

        var second = test.Spawn(scene);
        Assert.Equal(1, first.Get<Value>().N);
        Assert.Equal(2, second.Get<Value>().N);
        Assert.Equal(1, reloads);
    }

    [Theory]
    [InlineData("""{ "version": 2, "entities": [] }""")]
    [InlineData("""{ "version": 0, "entities": [] }""")]
    public void Unsupported_versions_are_rejected(string json)
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("v.scene.json", json);
        Assert.Throws<NotSupportedException>(() => scenes.Load("v.scene.json"));
        Assert.True(server.TryGetId<Scene>("v.scene.json", out var id));
        Assert.Equal(LoadState.Failed, server.GetState(id));
    }

    [Theory]
    [InlineData("cycle", """{ "version": 1, "entities": [ { "id": 1, "parent": 2 }, { "id": 2, "parent": 1 } ] }""")]
    [InlineData("self", """{ "version": 1, "entities": [ { "id": 1, "parent": 1 } ] }""")]
    [InlineData("unknown parent", """{ "version": 1, "entities": [ { "id": 1, "parent": 9 } ] }""")]
    [InlineData("duplicate id", """{ "version": 1, "entities": [ { "id": 1 }, { "id": 1 } ] }""")]
    [InlineData("no id", """{ "version": 1, "entities": [ { "parent": 0 } ] }""")]
    [InlineData("no version", """{ "entities": [] }""")]
    [InlineData("no entities", """{ "version": 1 }""")]
    [InlineData("bad field type", """{ "version": 1, "entities": [ { "id": 1, "components": { "test.value": { "N": "five" } } } ] }""")]
    [InlineData("bad vector", """{ "version": 1, "entities": [ { "id": 1, "components": { "Yeti.Transforms.Transform2D": { "Position": [1] } } } ] }""")]
    [InlineData("bad enum", """{ "version": 1, "entities": [ { "id": 1, "components": { "test.every-kind": { "Kind": "Nine" } } } ] }""")]
    [InlineData("bad color", """{ "version": 1, "entities": [ { "id": 1, "components": { "test.every-kind": { "Color": "#12" } } } ] }""")]
    public void Invalid_scenes_are_rejected_with_InvalidDataException(string name, string json)
    {
        _ = name;
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("bad.scene.json", json);
        Assert.Throws<InvalidDataException>(() => scenes.Load("bad.scene.json"));
    }

    [Theory]
    [InlineData("components not an object", """{ "version": 1, "entities": [ { "id": 1, "components": [] } ] }""")]
    [InlineData("tags not an array", """{ "version": 1, "entities": [ { "id": 1, "tags": 5 } ] }""")]
    [InlineData("tag not a string", """{ "version": 1, "entities": [ { "id": 1, "tags": [5] } ] }""")]
    [InlineData("fractional parent", """{ "version": 1, "entities": [ { "id": 1 }, { "id": 2, "parent": 1.5 } ] }""")]
    [InlineData("entity not an object", """{ "version": 1, "entities": [ 5 ] }""")]
    [InlineData("malformed JSON", """{ "version": 1, "entities": [ { "id": 1, }""")]
    [InlineData("component not an object", """{ "version": 1, "entities": [ { "id": 1, "components": { "test.value": 5 } } ] }""")]
    public void Structurally_invalid_scenes_are_rejected_with_InvalidDataException(string name, string json) =>
        Invalid_scenes_are_rejected_with_InvalidDataException(name, json);

    [Fact]
    public void Interpolation_markers_are_saved_empty_and_reset_on_spawn()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var e2 = world.CreateEntity(new Transform2D(new Vector2(5, 5)), new PreviousTransform2D { Value = new Transform2D(new Vector2(100, 100)) });
        var e3 = world.CreateEntity(new Transform3D(new Vector3(1, 2, 3)), new PreviousTransform3D { Value = new Transform3D(new Vector3(-9, -9, -9)) });

        var root = SaveAndSpawn(scenes, world, "interp.scene.json", new World(), e2, e3);
        var json = File.ReadAllText(dir.File("interp.scene.json"));
        Assert.Contains("\"Yeti.Transforms.PreviousTransform2D\": {}", json);
        Assert.Contains("\"Yeti.Transforms.PreviousTransform3D\": {}", json);
        Assert.DoesNotContain("100", json);

        var c2 = root.Children[0];
        var c3 = root.Children[1];
        Assert.Equal(c2.Get<Transform2D>(), c2.Get<PreviousTransform2D>().Value);
        Assert.Equal(new Vector2(5, 5), c2.Get<Transform2D>().Position);
        Assert.Equal(c3.Get<Transform3D>(), c3.Get<PreviousTransform3D>().Value);
    }

    [Fact]
    public void Transient_components_and_matrices_are_not_saved()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var e = world.CreateEntity(new Value { N = 3 }, new RuntimeOnly { N = 4 }, new WorldMatrix(), new RenderMatrix());

        var copy = SaveAndSpawn(scenes, world, "transient.scene.json", new World(), e);
        var json = File.ReadAllText(dir.File("transient.scene.json"));
        Assert.DoesNotContain("RuntimeOnly", json);
        Assert.DoesNotContain("WorldMatrix", json);
        Assert.DoesNotContain("RenderMatrix", json);
        Assert.Equal(3, copy.Get<Value>().N);
        Assert.False(copy.Has<RuntimeOnly>());
    }

    [Fact]
    public void Saving_rejects_other_worlds_and_virtual_paths()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var other = new World().CreateEntity();
        Assert.Throws<ArgumentException>(() => scenes.Save(world, "x.scene.json", [other]));
        Assert.Throws<ArgumentException>(() => scenes.Save(world, "yeti:scene/x"));
    }

    /// <summary>
    /// The server-level guard the scene self-reference relies on, checked with a loader whose recursion is bounded, so
    /// a regression fails here instead of overflowing the stack.
    /// </summary>
    private static void AssertLoadNowIsNotReentrant()
    {
        using var server = new AssetServer(new AssetConfig { HotReload = false });
        var loader = new ReentrantLoader(server);
        server.Register(loader);
        var id = server.LoadNow<Reentrant>("yeti:test/reentrant");
        Assert.Equal(1, loader.MaxDepth);
        Assert.Equal(id, loader.InnerId);
        Assert.Equal(LoadState.Loaded, server.GetState(id));
        Assert.Equal(2, server.GetRefCount(id)); // the outer LoadNow and the nested request
    }

    [Fact]
    public void A_nested_LoadNow_of_an_asset_being_loaded_returns_its_id_instead_of_recursing() => AssertLoadNowIsNotReentrant();

    [Fact]
    public void A_scene_that_refers_to_itself_loads_without_recursing_or_keeping_itself_alive()
    {
        AssertLoadNowIsNotReentrant(); // if that guard were broken, the loads below could overflow the stack
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        const string sync = """{ "version": 1, "entities": [ { "id": 1, "components": { "test.self": { "Scene": "self.scene.json", "N": 1 } } } ] }""";
        dir.Write("self.scene.json", sync);
        dir.Write("self-async.scene.json", sync.Replace("self.scene.json", "self-async.scene.json"));

        var scene = scenes.Load("self.scene.json");
        Assert.Equal(1, server.GetRefCount(scene.Id)); // only the caller's; the self-reference adds none
        var copy = scenes.Spawn(scene, new World());
        Assert.Equal(scene, copy.Get<SelfRef>().Scene);
        scenes.Release(scene);
        Assert.Equal(LoadState.NotLoaded, scenes.GetState(scene));

        var later = scenes.LoadAsync("self-async.scene.json");
        Assert.True(Pump(server, () => scenes.GetState(later) == LoadState.Loaded));
        Assert.Equal(1, server.GetRefCount(later.Id));
        Assert.Equal(later, scenes.Spawn(later, new World()).Get<SelfRef>().Scene);
        scenes.Release(later);
        Assert.Equal(LoadState.NotLoaded, scenes.GetState(later));
    }

    [Fact]
    public void SpawnAll_returns_the_top_level_entities_without_a_wrapping_root()
    {
        var (dir, server, scenes, _) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        var world = new World();
        var a = world.CreateEntity(new Value { N = 1 });
        var b = world.CreateEntity(new Value { N = 2 });
        a.AddChild(world.CreateEntity(new Value { N = 3 }));
        scenes.Save(world, "many.scene.json", [a, b]);
        var scene = scenes.Load("many.scene.json");
        Assert.Equal(2, scenes.Get(scene).RootCount);

        var into = new World();
        var parent = into.CreateEntity();
        Span<Entity> roots = new Entity[3];
        Assert.Equal(2, scenes.SpawnAll(scene, into, roots, parent));
        Assert.Equal(1, roots[0].Get<Value>().N);
        Assert.Equal(2, roots[1].Get<Value>().N);
        Assert.Equal(default, roots[2]);
        Assert.Equal(parent, roots[0].Parent);
        Assert.Equal(parent, roots[1].Parent);
        Assert.Equal(3, roots[0].Children[0].Get<Value>().N);
        Assert.Equal(4, into.Count); // the parent plus three spawned entities: no wrapping root

        var top = new World();
        Assert.Equal(2, scenes.SpawnAll(scene, top, new Entity[2]));
        Assert.Equal(3, top.Count);
        Assert.Throws<ArgumentException>(() => scenes.SpawnAll(scene, top, new Entity[1]));
    }

    [Fact]
    public void Transient_types_found_in_a_file_are_skipped_and_warned_about_once()
    {
        var (dir, server, scenes, log) = Setup();
        using var dirScope = dir;
        using var serverScope = server;
        dir.Write("transient.scene.json", """
            { "version": 1, "entities": [
              { "id": 1, "components": { "Yeti.Tests.SceneFiles.RuntimeOnly": { "N": 4 }, "test.value": { "N": 1 } }, "tags": ["test.runtime-tag"] },
              { "id": 2, "components": { "Yeti.Tests.SceneFiles.RuntimeOnly": { "N": 5 } }, "tags": ["test.runtime-tag"] } ] }
            """);
        var scene = scenes.Load("transient.scene.json");
        var root = scenes.Spawn(scene, new World());
        foreach (var e in root.Children)
        {
            Assert.False(e.Has<RuntimeOnly>());
            Assert.False(e.HasTag<RuntimeTag>());
        }
        Assert.Equal(1, root.Children[0].Get<Value>().N);
        Assert.Single(log.Warnings, w => w.Contains("RuntimeOnly"));
        Assert.Single(log.Warnings, w => w.Contains("test.runtime-tag"));
    }
}
