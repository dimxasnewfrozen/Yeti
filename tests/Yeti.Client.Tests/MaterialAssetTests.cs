using System.Numerics;
using System.Text;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Terrains;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>Material files shared by many objects (<see cref="Materials"/>): resolving, batching, saving and live edits.</summary>
public sealed class MaterialAssetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("yeti-materials-").FullName;
    private readonly App _app;
    private readonly Materials _materials;
    private readonly Scenes.Scenes _scenes;

    public MaterialAssetTests()
    {
        _app = new App(new AppConfig { SaveStorage = new MemorySaveStorage(), Assets = new AssetConfig { Root = _root, HotReload = false } });
        _app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }));
        _materials = _app.Resources.Get<Materials>();
        _scenes = _app.Resources.Get<Scenes.Scenes>();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string Write(string name, string text)
    {
        var file = Path.Combine(_root, name);
        File.WriteAllText(file, text);
        return file;
    }

    private string SceneOf(params Entity[] roots)
    {
        using var stream = new MemoryStream();
        _scenes.Save(_app.World, stream, roots);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [Fact]
    public void A_shared_material_gives_its_values_except_the_overridden_ones_and_edits_reach_every_user()
    {
        Write("bark.material.json", """{ "type": "yeti.material", "version": 1, "data": { "Albedo": "#805020FF", "Roughness": 0.4, "TwoSided": true, "Translucency": 0.5, "Wind": { "Trunk": 0.3 } } }""");
        var bark = _materials.Load("bark.material.json");
        var plain = new Material(bark);
        var own = new Material(bark) { Albedo = Color.Red, Metallic = 1f, Overrides = MaterialFields.Albedo };

        var m = _materials.Resolve(plain);
        Assert.Equal((new Color(0x80, 0x50, 0x20), 0.4f, true, 0.5f, 0.3f), (m.Albedo, m.Roughness, m.TwoSided, m.Translucency, m.Wind.Trunk));
        m = _materials.Resolve(own);
        Assert.Equal((Color.Red, 0.4f, 0f), (m.Albedo, m.Roughness, m.Metallic)); // Metallic isn't named, so it isn't its own

        var changed = _materials.Resolve(plain);
        changed.Roughness = 0.9f;
        _materials.Set(bark, changed);
        Assert.Equal(0.9f, _materials.Resolve(own).Roughness);
        _materials.Save(bark);
        Assert.Contains("\"Roughness\": 0.9", File.ReadAllText(Path.Combine(_root, "bark.material.json")));

        // The file changes: the same handle has the new values.
        Write("bark.material.json", """{ "type": "yeti.material", "version": 1, "data": { "Roughness": 0.1 } }""");
        _app.Resources.Get<AssetServer>().ReloadNow(bark.Id);
        Assert.Equal((Color.White, 0.1f), (_materials.Resolve(plain).Albedo, _materials.Resolve(plain).Roughness));
    }

    [Fact]
    public void Every_material_field_can_be_overridden()
    {
        var names = typeof(Material).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Select(f => f.Name).Where(n => n is not (nameof(Material.Shared) or nameof(Material.Overrides))).ToArray();
        Assert.Equal(names, Enum.GetNames<MaterialFields>().Where(n => n != nameof(MaterialFields.None)));
        foreach (var name in names)
        {
            var field = typeof(Material).GetField(name)!;
            object from = default(Material); // zeros, where a new material has values
            object to = default(Material);
            object value = field.FieldType == typeof(bool) ? true : field.FieldType == typeof(float) ? 3f : field.FieldType == typeof(Color) ? Color.Red
                : field.FieldType == typeof(Texture) ? Texture.FromAssetId(7) : field.FieldType == typeof(Shader) ? Shader.FromAssetId(7)
                : field.FieldType == typeof(WindResponse) ? new WindResponse(1f) : new MaterialUniforms { Uniform0 = new MaterialUniform { Name = "a" } };
            field.SetValue(from, value);
            var result = (Material)to;
            Materials.Apply((Material)from, Materials.FieldOf(name), ref result);
            Assert.Equal(value, field.GetValue(result));
        }
    }

    [Fact]
    public void Scenes_save_the_path_and_only_the_overridden_values_and_inline_materials_as_before()
    {
        _materials.Create("bark.material.json", new Material(Color.Green) { Roughness = 0.2f });
        var bark = _materials.Load("bark.material.json");
        var e = _app.World.CreateEntity(new MeshRenderer(default, new Material(bark) { Roughness = 0.7f, Overrides = MaterialFields.Roughness | MaterialFields.Albedo }));
        Assert.Contains("""{ "Shared": "bark.material.json", "Overrides": "Albedo, Roughness", "Albedo": "#FFFFFFFF", "Roughness": 0.7 }""", SceneOf(e));

        var inline = SceneOf(_app.World.CreateEntity(new MeshRenderer(default, new Material(new Color(255, 0, 0)))));
        Assert.DoesNotContain("Shared", inline);
        Assert.DoesNotContain("Overrides", inline);
        Assert.Contains("\"Material\": { \"Albedo\": \"#FF0000FF\", \"Texture\": null,", inline);

        var scene = _scenes.Load(new MemoryStream(Encoding.UTF8.GetBytes(SceneOf(e))));
        var copy = _scenes.Spawn(scene, _app.World);
        Assert.Equal(bark, copy.Get<MeshRenderer>().Material.Shared);
        var drawn = _materials.Resolve(copy.Get<MeshRenderer>().Material);
        Assert.Equal((Color.White, 0.7f), (drawn.Albedo, drawn.Roughness));

        // Renaming the file rewrites what names it.
        _scenes.Save(_app.World, "level.scene.json", [e]);
        Assert.Equal(1, AssetReferences.Rewrite(_root, "bark.material.json", "trees/bark.material.json", ["level.scene.json"]).References);
    }

    [Fact]
    public void Users_of_one_material_batch_like_equal_inline_ones_and_resolving_allocates_nothing()
    {
        var bark = _materials.Create("bark.material.json", new Material(Color.Green) { Roughness = 0.2f });
        Material[] used =
        [
            new(bark), new(bark), new(bark) { Albedo = Color.Red, Overrides = MaterialFields.Albedo }, // the tint is per instance
            new(Color.Blue) { Roughness = 0.2f }, // the same values, inline
            new(bark) { Roughness = 0.9f, Overrides = MaterialFields.Roughness },
        ];
        var items = new MeshRendererKind.Item[used.Length];
        var run = new RenderItem3D[used.Length];
        for (var i = 0; i < used.Length; i++) run[i] = new RenderItem3D { Payload = i };
        Gather();
        Assert.Equal(4, MeshRendererKind.BatchEnd(run, items, 0, false));
        var before = GC.GetAllocatedBytesForCurrentThread();
        Gather();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Gather() // as the renderer copies them each frame
        {
            Material scratch = default;
            for (var i = 0; i < used.Length; i++) items[i] = new MeshRendererKind.Item { Mesh = 1, Material = _materials.Resolve(used[i], ref scratch) };
        }
    }

    [Fact]
    public void Prototypes_are_filled_in_without_touching_the_component()
    {
        var leaf = _materials.Create("leaf.material.json", new Material(Color.Green) { Translucency = 1f });
        ScatterPrototype[] inline = [ScatterPrototype.ForMesh(default, new Material(Color.Red))];
        ScatterPrototype[] shared = [ScatterPrototype.ForMesh(default, new Material(leaf)), inline[0]];
        ScatterPrototype[] buffer = [];
        Assert.Same(inline, _materials.Resolve(inline, ref buffer));
        var resolved = _materials.Resolve(shared, ref buffer);
        Assert.Equal((Color.Green, 1f), (resolved[0].Material.Albedo, resolved[0].Material.Translucency));
        Assert.Equal(Color.Red, resolved[1].Material.Albedo);
        Assert.Equal(Color.White, shared[0].Material.Albedo);
        Assert.Same(resolved, _materials.Resolve(shared, ref buffer)); // the same buffer each frame
    }

    [Fact]
    public void Model_slots_match_by_index_and_batch_when_they_draw_the_same()
    {
        var bark = new Material(SharedMaterial.FromAssetId(3));
        MaterialSlot[] a = [new(2, bark), new(0, new Material(Color.Red))];
        Assert.Equal((1, -1, 0), (MaterialSlot.Find(a, 0), MaterialSlot.Find(a, 1), MaterialSlot.Find(a, 2)));
        Assert.Equal(-1, MaterialSlot.Find(null, 0));
        Assert.True(MaterialSlot.Same(null, []));
        Assert.True(MaterialSlot.Same(a, a));
        Assert.True(MaterialSlot.Same([new(2, bark)], [new(2, bark)]));
        Assert.False(MaterialSlot.Same([new(2, bark)], [new(1, bark)]));
        Assert.False(MaterialSlot.Same([new(2, bark with { Overrides = MaterialFields.Albedo })], [new(2, bark)]));

        var json = SceneOf(_app.World.CreateEntity(new ModelRenderer(default) { Materials = [new(1, new Material(_materials.Create("m.material.json", new Material())))] }));
        Assert.Contains("\"Materials\": [{ \"Index\": 1, \"Material\": { \"Shared\": \"m.material.json\" } }]", json);
        Assert.DoesNotContain("Materials", SceneOf(_app.World.CreateEntity(new ModelRenderer(default))));
    }

    [Fact]
    public void Terrain_files_carry_a_layers_material_and_stay_version_3_without_one()
    {
        var data = new TerrainData(33, 33, new Vector2(32, 32), 4f) { Layers = [new TerrainLayer("grass.png")] };
        using var old = new MemoryStream();
        TerrainFile.Write(data, old);
        Assert.Equal(3, BitConverter.ToUInt16(old.ToArray(), 4));
        data.Layers = [new TerrainLayer { Material = "grass.material.json" }];
        using var now = new MemoryStream();
        TerrainFile.Write(data, now);
        now.Position = 0;
        Assert.Equal("grass.material.json", TerrainFile.Read(now).Layers[0].Material);
        old.Position = 0;
        Assert.Equal("grass.png", TerrainFile.Read(old).Layers[0].Texture);
    }

    /// <summary>The code of the guide's "Material files" section (docs/guides/rendering-and-shadows.md).</summary>
    [Fact]
    public void Guide_example()
    {
        Directory.CreateDirectory(Path.Combine(_root, "materials"));
        _materials.Create("materials/bark.material.json", new Material(Color.Brown));
        var (app, mesh, trunk, stump) = (_app, default(Mesh), _app.World.CreateEntity(), _app.World.CreateEntity());

        var materials = app.Resources.Get<Materials>();
        var bark = materials.Load("materials/bark.material.json");
        trunk.Add(new MeshRenderer(mesh, new Material(bark)));
        stump.Add(new MeshRenderer(mesh, new Material(bark) { Albedo = Color.Gray, Overrides = MaterialFields.Albedo })); // its own colour

        Assert.Equal(Color.Brown, materials.Resolve(trunk.Get<MeshRenderer>().Material).Albedo);
        Assert.Equal(Color.Gray, materials.Resolve(stump.Get<MeshRenderer>().Material).Albedo);
    }
}
