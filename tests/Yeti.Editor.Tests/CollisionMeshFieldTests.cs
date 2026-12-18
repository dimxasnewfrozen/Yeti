using Yeti.Assets;
using Yeti.Physics3D;

namespace Yeti.Editor.Tests;

/// <summary>
/// The inspector edits <see cref="Collider3D.Mesh"/> like any asset handle: a file dropped on the field loads through
/// the handle's asset type (<see cref="CollisionMeshData"/>), whose loader reads .obj, .gltf and .glb.
/// </summary>
public sealed class CollisionMeshFieldTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Collider3D_is_editable_and_its_mesh_field_loads_a_dropped_model_file()
    {
        var info = ComponentInfo.For(typeof(Collider3D));
        Assert.NotNull(info);
        Assert.False(info.ReadOnly, info.Unsupported);

        File.WriteAllText(Path.Combine(_dir.Path, "rock.obj"), "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        File.WriteAllText(Path.Combine(_dir.Path, "notes.txt"), "not a model");
        var app = new App(new AppConfig { Assets = new AssetConfig { Root = _dir.Path, HotReload = false } });
        app.AddPlugin(new Physics3DPlugin());
        var assets = app.Resources.Get<AssetServer>();
        try
        {
            // What the field does with a dropped path: AssetServer.LoadNow(handle's asset type, path).
            var id = assets.LoadNow(typeof(CollisionMeshData), "rock.obj");
            Assert.True(id > 0);
            Assert.Equal(LoadState.Loaded, assets.GetState(id));
            Assert.Throws<NotSupportedException>(() => assets.LoadNow(typeof(CollisionMeshData), "notes.txt")); // shown as the field's error
        }
        finally
        {
            assets.Dispose();
        }
    }
}
