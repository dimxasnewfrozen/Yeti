using System.Text;
using Yeti.Assets;
using Yeti.Testing;

namespace Yeti.Tests.Assets;

/// <summary>
/// <see cref="AssetLoadContext.Resolve"/> (and so every loader's <c>Dependency</c>, <c>ReadAllBytes(path)</c>,
/// <c>OpenRead(path)</c> and <c>Exists</c>) keeps reads inside the asset folder, whatever the provider (M15 review).
/// </summary>
public class AssetContainmentTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "yeti-containment", "assets");

    private static AssetLoadContext Context(string path, IFileProvider? files = null) =>
        new(Path.GetFullPath(path, Root), isReload: false, files, Root);

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("../../secret.txt")]
    [InlineData("sub/../../../secret.txt")]
    [InlineData("../assets-sibling/x.txt")] // a sibling folder whose name starts like the root's
    public void Paths_leaving_the_asset_root_are_refused(string path)
    {
        var context = Context("models/a.gltf");
        var deep = path.StartsWith("..", StringComparison.Ordinal) ? "../" + path : path; // from models/, one more level
        var e = Assert.Throws<ArgumentException>(() => context.Resolve(deep));
        Assert.Contains("outside the asset folder", e.Message);
        Assert.Throws<ArgumentException>(() => context.Dependency(deep));
        Assert.Throws<ArgumentException>(() => context.ReadAllBytes(deep));
        Assert.Throws<ArgumentException>(() => context.OpenRead(deep));
        Assert.False(context.Exists(deep));
        Assert.Empty(context.Dependencies);
    }

    [Fact]
    public void Unc_paths_are_refused_on_Windows()
    {
        // On Linux and macOS a backslash is an ordinary file-name character, so this is just an odd file name inside
        // the asset folder; only Windows treats it as a network share (and would send credentials to it).
        if (!OperatingSystem.IsWindows()) return;
        var context = Context("models/a.gltf");
        var e = Assert.Throws<ArgumentException>(() => context.Resolve(@"\\server\share\secret.txt"));
        Assert.Contains("outside the asset folder", e.Message);
        Assert.False(context.Exists(@"\\server\share\secret.txt"));
    }

    [Fact]
    public void Absolute_paths_elsewhere_are_refused_and_absolute_paths_inside_are_not()
    {
        var context = Context("models/a.gltf");
        var elsewhere = Path.Combine(Path.GetTempPath(), "elsewhere.bin");
        Assert.Throws<ArgumentException>(() => context.Resolve(elsewhere));
        Assert.Throws<ArgumentException>(() => context.Resolve(Path.GetPathRoot(Root)!));
        var inside = Path.Combine(Root, "textures", "t.png");
        Assert.Equal(inside, context.Resolve(inside)); // raylib's file callback hands back absolute paths
        Assert.Equal(context.Path, context.Resolve(context.Path));
    }

    [Theory]
    [InlineData("b.bin", "models/b.bin")]
    [InlineData("../shared/b.bin", "shared/b.bin")]
    [InlineData("sub/../b.bin", "models/b.bin")]
    [InlineData("./../models/../textures/t.png", "textures/t.png")]
    public void Relative_paths_that_stay_inside_still_resolve(string path, string expected)
    {
        var context = Context("models/a.gltf");
        Assert.Equal(Path.GetFullPath(expected, Root), context.Resolve(path));
        Assert.Equal(AssetServer.ToKey(Path.GetFullPath(expected, Root)), AssetServer.ToKey(context.Dependency(path)));
    }

    [Fact]
    public void An_asset_loaded_from_outside_the_root_is_contained_to_its_own_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "yeti-containment", "elsewhere", "fonts");
        var context = new AssetLoadContext(Path.Combine(folder, "a.ttf?size=20"), false, null, Root);
        Assert.Equal(folder, context.ContainmentRoot);
        Assert.Equal(Path.Combine(folder, "a.ttf"), context.Resolve("a.ttf"));
        Assert.Throws<ArgumentException>(() => context.Resolve("../secret.txt"));
        Assert.Throws<ArgumentException>(() => context.Resolve(Path.Combine(Root, "x.txt")));
    }

    [Fact]
    public void Virtual_paths_resolve_and_are_contained_in_the_asset_root()
    {
        var context = new AssetLoadContext("yeti:thing?x=1", false, null, Root);
        Assert.Equal(Path.Combine(Root, "data", "x.bin"), context.Resolve("data/x.bin"));
        Assert.Throws<ArgumentException>(() => context.Resolve("../x.bin"));
        Assert.Throws<ArgumentException>(() => context.Resolve(Path.Combine(Path.GetTempPath(), "x.bin")));
    }

    /// <summary>Reads each <c>dep:</c> line's file through the context.</summary>
    private sealed class DepReader : IAssetLoader<TextAsset>
    {
        public IReadOnlyList<string> Extensions => [".deps"];

        public TextAsset LoadOnWorker(AssetLoadContext context)
        {
            var text = new StringBuilder();
            foreach (var line in Encoding.UTF8.GetString(context.ReadAllBytes()).Split('\n', StringSplitOptions.TrimEntries))
                if (line.StartsWith("dep:", StringComparison.Ordinal))
                    text.Append(Encoding.UTF8.GetString(context.ReadAllBytes(context.Dependency(line[4..]))));
            return new TextAsset { Text = text.ToString() };
        }
    }

    [Fact]
    public void A_loader_through_the_asset_server_and_a_memory_provider_is_contained()
    {
        using var t = TestApp.Create(app => app.Resources.Get<AssetServer>().Register(new DepReader()));
        var outside = Path.GetFullPath(Path.Combine(t.Files.Root, "..", "secret.txt"));
        t.Files.Write(outside, "SECRET");
        t.Files.Write("shared/ok.txt", "ok");
        t.Files.Write("levels/good.deps", "dep:../shared/ok.txt");
        t.Files.Write("levels/bad.deps", "dep:../../secret.txt");
        t.Files.Write("levels/abs.deps", "dep:" + outside);

        var good = t.Assets.LoadNow<TextAsset>("levels/good.deps");
        Assert.True(t.Assets.TryGet<TextAsset>(good, out var asset));
        Assert.Equal("ok", asset.Text);
        var bad = Assert.ThrowsAny<Exception>(() => t.Assets.LoadNow<TextAsset>("levels/bad.deps"));
        Assert.DoesNotContain("SECRET", bad.ToString());
        Assert.ThrowsAny<Exception>(() => t.Assets.LoadNow<TextAsset>("levels/abs.deps"));
    }

    [Fact]
    public void A_loader_reading_from_a_zip_pack_is_contained_and_dotdot_inside_works()
    {
        var root = Path.Combine(Path.GetTempPath(), "yeti-containment-zip", "assets");
        using var zip = new ZipFileProvider(DataAndFileProviderTests.Zip(
            ("shared/ok.txt", "ok"), ("levels/good.deps", "dep:../shared/ok.txt"), ("levels/bad.deps", "dep:../../assets/shared/ok.txt/../../../x.txt")), root);
        using var assets = new AssetServer(new AssetConfig { Root = root, Files = zip, HotReload = false });
        assets.Register(new DepReader());
        Assert.True(assets.TryGet<TextAsset>(assets.LoadNow<TextAsset>("levels/good.deps"), out var good));
        Assert.Equal("ok", good.Text);
        var e = Assert.ThrowsAny<Exception>(() => assets.LoadNow<TextAsset>("levels/bad.deps"));
        Assert.Contains("outside the asset folder", e.ToString());
    }
}
