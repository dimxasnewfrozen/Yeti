using System.Text;
using Yeti.Assets;

namespace Yeti.Tests;

/// <summary>M21 CT2: the import redirect manifest (<c>.yeti/imports.json</c>) and the asset server reading products under their source's key.</summary>
public sealed class ImportRedirectsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("yeti-redirects-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class PathLoader : IAssetLoader<string>
    {
        public IReadOnlyList<string> Extensions { get; } = [".png", ".ktx2"];

        public string? LoadOnWorker(AssetLoadContext context) => context.Path + "|" + Encoding.UTF8.GetString(context.ReadAllBytes());
    }

    private void WriteFile(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void A_redirected_asset_reads_its_product_under_the_source_key()
    {
        WriteFile("textures/rock.png", "png");
        WriteFile("textures/rock.png.ktx2", "ktx2");
        WriteFile("textures/moss.png", "moss");
        WriteFile(ImportRedirects.ManifestPath, """{ "version": 1, "redirects": { "textures/rock.png": "textures/rock.png.ktx2" } }""");
        using var server = new AssetServer(new AssetConfig { Root = _root });
        server.Register(new PathLoader());
        var rock = server.LoadNow<string>("textures/rock.png");
        var moss = server.LoadNow<string>("textures/moss.png");
        Assert.True(server.TryGet<string>(rock, out var rockText));
        Assert.EndsWith("rock.png.ktx2|ktx2", rockText, StringComparison.Ordinal);
        Assert.EndsWith("textures/rock.png", server.GetPath(rock), StringComparison.Ordinal); // the key stays the source
        Assert.True(server.TryGet<string>(moss, out var mossText));
        Assert.EndsWith("moss.png|moss", mossText, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_manifest_sources_load()
    {
        WriteFile("rock.png", "png");
        using var server = new AssetServer(new AssetConfig { Root = _root });
        server.Register(new PathLoader());
        Assert.True(server.TryGet<string>(server.LoadNow<string>("rock.png"), out var text));
        Assert.EndsWith("|png", text, StringComparison.Ordinal);
        Assert.Equal(0, server.Redirects.Count);
    }

    [Theory]
    [InlineData("""{ "version": 2, "redirects": { "a.png": "a.png.ktx2" } }""")]
    [InlineData("""not json""")]
    [InlineData("""[1, 2]""")]
    [InlineData("""{ "version": 1, "redirects": { "a.png": "../../outside.ktx2" } }""")]
    [InlineData("""{ "version": 1, "redirects": { "a.png": 5 } }""")]
    public void Malformed_manifests_and_entries_are_ignored_with_a_warning(string json)
    {
        var warnings = new List<string>();
        var redirects = ImportRedirects.Parse(Encoding.UTF8.GetBytes(json), _root, warnings.Add);
        Assert.Equal(0, redirects.Count);
        Assert.NotEmpty(warnings);
        var source = Path.Combine(_root, "a.png");
        Assert.Equal(source, redirects.Resolve(source));
    }
}
