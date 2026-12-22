using Yeti.Assets;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free parts of the client loaders: primitive mesh paths, font size paths, and the files a model declares as
/// hot-reload dependencies.
/// </summary>
public class AssetLoaderLogicTests
{
    public static TheoryData<string> MeshKeys => new()
    {
        "yeti:mesh/cube?size=1",
        "yeti:mesh/cube?size=0.25",
        "yeti:mesh/sphere?radius=0.3&rings=16&slices=16",
        "yeti:mesh/plane?width=10&depth=2.5&resX=4&resZ=3",
        "yeti:mesh/cylinder?radius=0.5&height=1&slices=16",
        "yeti:mesh/capsule?radius=0.5&height=2&rings=8&slices=16",
    };

    [Theory, MemberData(nameof(MeshKeys))]
    public void Mesh_paths_round_trip(string path)
    {
        var key = MeshKey.Parse(path);
        Assert.Equal(path, key.Path);
        Assert.Equal(key, MeshKey.Parse(key.Path));
    }

    [Fact]
    public void Mesh_paths_take_defaults_and_any_parameter_order()
    {
        Assert.Equal(new MeshKey(MeshShape.Cube, 1f, 0, 0, 0), MeshKey.Parse("yeti:mesh/cube"));
        Assert.Equal(new MeshKey(MeshShape.Sphere, 0.5f, 0, 16, 16), MeshKey.Parse("yeti:mesh/sphere"));
        Assert.Equal(new MeshKey(MeshShape.Capsule, 0.5f, 2f, 8, 16), MeshKey.Parse("yeti:mesh/capsule?"));
        Assert.Equal(MeshKey.Parse("yeti:mesh/plane?width=2&depth=3&resX=1&resZ=1"),
            MeshKey.Parse("yeti:mesh/plane?resZ=1&depth=3&width=2"));
        Assert.Equal("yeti:mesh/sphere?radius=0.1&rings=16&slices=16", new MeshKey(MeshShape.Sphere, 0.1f, 0, 16, 16).Path);
    }

    [Theory]
    [InlineData("yeti:mesh/cube", "yeti:mesh/cube?size=1")]
    [InlineData("yeti:mesh/cube?size=1.0", "yeti:mesh/cube?size=1")]
    [InlineData("yeti:mesh/cube?size=1e0&", "yeti:mesh/cube?size=1")]
    [InlineData("yeti:mesh/sphere?slices=16&radius=.5", "yeti:mesh/sphere?radius=0.5&rings=16&slices=16")]
    [InlineData("yeti:mesh/plane?resZ=2&width=3.50", "yeti:mesh/plane?width=3.5&depth=1&resX=1&resZ=2")]
    [InlineData("yeti:mesh/capsule?height=+3&rings=08", "yeti:mesh/capsule?radius=0.5&height=3&rings=8&slices=16")]
    public void Mesh_paths_canonicalize(string path, string canonical)
    {
        Assert.Equal(canonical, MeshKey.Parse(path).Path);
        Assert.Equal(MeshKey.Parse(canonical), MeshKey.Parse(path));
        Assert.Equal(canonical, MeshKey.Parse(canonical).Path);
    }

    [Theory]
    [InlineData("yeti:model/cube", typeof(NotSupportedException))]
    [InlineData("yeti:mesh/torus", typeof(NotSupportedException))]
    [InlineData("yeti:mesh/cube?radius=1", typeof(ArgumentException))]
    [InlineData("yeti:mesh/cube?size", typeof(ArgumentException))]
    [InlineData("yeti:mesh/cube?size=big", typeof(ArgumentException))]
    [InlineData("yeti:mesh/cube?size=0", typeof(ArgumentOutOfRangeException))]
    [InlineData("yeti:mesh/cube?size=NaN", typeof(ArgumentOutOfRangeException))]
    [InlineData("yeti:mesh/sphere?rings=2", typeof(ArgumentOutOfRangeException))]
    [InlineData("yeti:mesh/capsule?radius=1&height=1", typeof(ArgumentOutOfRangeException))]
    [InlineData("yeti:mesh/plane?resX=1.5", typeof(ArgumentException))]
    public void Bad_mesh_paths_are_rejected(string path, Type exception) =>
        Assert.IsAssignableFrom(exception, Record.Exception(() => MeshKey.Parse(path)));

    [Theory]
    [InlineData("fonts/ui.ttf", 32, "fonts/ui.ttf")]
    [InlineData("fonts/ui.ttf", 48, "fonts/ui.ttf?size=48")]
    [InlineData("C:/a b/ui.otf", 7, "C:/a b/ui.otf?size=7")]
    public void Font_paths_split_and_join(string file, int size, string path)
    {
        Assert.Equal(path, FontKey.Join(file, new FontOptions { Size = size }));
        var key = FontKey.Parse(path);
        Assert.Equal((file, size), (key.File, key.Size));
    }

    [Theory]
    [InlineData("ui.ttf?size=0")]
    [InlineData("ui.ttf?size=-3")]
    [InlineData("ui.ttf?size=big")]
    [InlineData("ui.ttf?size=")]
    public void Bad_font_sizes_are_rejected(string path) =>
        Assert.Throws<ArgumentException>(() => FontKey.Parse(path));

    [Fact]
    public void Model_dependencies_are_found_for_obj_and_gltf()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "tex"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "box.obj"), "# a box\nmtllib box.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            File.WriteAllText(Path.Combine(dir, "box.mtl"), "newmtl m\nKd 1 1 1\nmap_Kd tex/albedo.png\nbump tex/normal.png\n");
            File.WriteAllText(Path.Combine(dir, "scene.gltf"), """
                { "asset": { "version": "2.0" },
                  "buffers": [ { "uri": "scene.bin", "byteLength": 4 }, { "uri": "data:application/octet-stream;base64,AAAA", "byteLength": 3 } ],
                  "images": [ { "uri": "tex/my%20image.png" }, { "bufferView": 0, "mimeType": "image/png" } ] }
                """);

            var loader = new ModelLoader(new Window("test", 1, 1));
            string Key(string relative) => AssetServer.ToKey(Path.GetFullPath(relative, dir));

            var obj = new AssetLoadContext(Path.Combine(dir, "box.obj"), isReload: false);
            Assert.NotNull(loader.LoadOnWorker(obj));
            Assert.Equal([Key("box.mtl"), Key("tex/albedo.png"), Key("tex/normal.png")], obj.Dependencies);

            var gltf = new AssetLoadContext(Path.Combine(dir, "scene.gltf"), isReload: false);
            Assert.NotNull(loader.LoadOnWorker(gltf));
            Assert.Equal([Key("tex/my image.png"), Key("scene.bin")], gltf.Dependencies); // images, then buffers; data: URIs skipped

            Assert.Throws<FileNotFoundException>(() => loader.LoadOnWorker(new AssetLoadContext(Path.Combine(dir, "nope.obj"), false)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
