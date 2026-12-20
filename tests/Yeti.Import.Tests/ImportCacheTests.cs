using System.Text;
using Xunit;

namespace Yeti.Import.Tests;

public sealed class ImportCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yeti-import-tests-" + Guid.NewGuid().ToString("N"));

    public ImportCacheTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    /// <summary>Upper-cases text files and counts how often it really runs.</summary>
    private sealed class CountingProcessor(string key = "count/1") : IAssetProcessor
    {
        public int Runs;
        public IReadOnlyList<string> Extensions => [".txt"];
        public string ProductExtension => ".up";
        public string CacheKey => key;

        public ProcessResult Process(ImportContext context)
        {
            Runs++;
            if (context.Settings.Compression == TextureCompression.None) return ProcessResult.UseSource("none");
            return ProcessResult.Made(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(context.Source.Span).ToUpperInvariant()));
        }
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Key_covers_source_settings_and_processor()
    {
        var p = new CountingProcessor();
        var bytes = "abc"u8.ToArray();
        var key = ImportCache.ComputeKey(bytes, ImportSettings.Default, p);
        Assert.Matches("^[0-9a-f]{64}$", key);
        Assert.Equal(key, ImportCache.ComputeKey(bytes, ImportSettings.Default, new CountingProcessor()));
        Assert.NotEqual(key, ImportCache.ComputeKey("abd"u8, ImportSettings.Default, p));
        Assert.NotEqual(key, ImportCache.ComputeKey(bytes, ImportSettings.Default with { Mips = false }, p));
        Assert.NotEqual(key, ImportCache.ComputeKey(bytes, ImportSettings.Default with { Scale = 2 }, p));
        Assert.NotEqual(key, ImportCache.ComputeKey(bytes, ImportSettings.Default, new CountingProcessor("count/2")));
    }

    [Fact]
    public void Second_import_is_a_cache_hit_and_a_rename_still_hits()
    {
        var cache = new ImportCache(Path.Combine(_dir, "cache"));
        var processor = new CountingProcessor();
        var pipeline = new ImportPipeline(cache).Add(processor);
        var source = Write("a.txt", "hello");

        var first = pipeline.Import(source);
        Assert.False(first.FromCache);
        Assert.Equal("HELLO", File.ReadAllText(first.ProductPath!));
        Assert.StartsWith(cache.Root, first.ProductPath);
        Assert.EndsWith(".up", first.ProductPath);

        var second = pipeline.Import(source);
        Assert.True(second.FromCache);
        Assert.Equal(first.ProductPath, second.ProductPath);
        Assert.Equal(1, processor.Runs);

        // The key is the content, not the name: a renamed copy reuses the product.
        var renamed = Write("b.txt", "hello");
        Assert.True(pipeline.Import(renamed).FromCache);
        Assert.Equal(1, processor.Runs);

        // Changing the content re-imports.
        File.WriteAllText(source, "changed");
        Assert.False(pipeline.Import(source).FromCache);
        Assert.Equal(2, processor.Runs);
        Assert.Equal(2, Directory.GetFiles(cache.Root).Length);       // no temporary files left behind
    }

    [Fact]
    public void Sidecar_settings_apply_and_change_the_key()
    {
        var processor = new CountingProcessor();
        var pipeline = new ImportPipeline(new ImportCache(Path.Combine(_dir, "cache"))).Add(processor);
        var source = Write("c.txt", "x");
        var product = pipeline.Import(source).ProductPath;

        File.WriteAllText(ImportSettings.SidecarPath(source), """{ "compression": "none" }""");
        var result = pipeline.Import(source);
        Assert.Null(result.ProductPath);                                // the processor chose to keep the source
        Assert.Equal("none", result.Note);

        File.WriteAllText(ImportSettings.SidecarPath(source), """{ "mips": false }""");
        var other = pipeline.Import(source);
        Assert.NotEqual(product, other.ProductPath);
    }

    [Fact]
    public void Sidecar_problems_are_warnings_not_failures()
    {
        var warnings = new List<string>();
        var settings = ImportSettings.ParseSidecar("""
            { "compression": "bc9", "mips": "yes", "srgb": true, "usage": "normal", "quality": "best",
              "frameRate": -1, "scale": 0.5, "colour": 1 }
            """u8, ImportSettings.Default, warnings);
        Assert.Equal(TextureCompression.Auto, settings.Compression);
        Assert.True(settings.Mips);
        Assert.True(settings.Srgb);
        Assert.Equal(TextureUsage.Normal, settings.Usage);
        Assert.Equal(TextureQuality.Best, settings.Quality);
        Assert.Null(settings.FrameRate);
        Assert.Equal(0.5f, settings.Scale);
        Assert.Equal(4, warnings.Count); // compression, mips, frameRate, unknown "colour"

        warnings.Clear();
        Assert.Same(ImportSettings.Default, ImportSettings.ParseSidecar("{ not json"u8, ImportSettings.Default, warnings));
        Assert.Single(warnings);
        Assert.Equal(TextureCompression.Auto, ImportSettings.ParseSidecar("""{ "compression": "3" }"""u8, ImportSettings.Default).Compression);
    }

    [Fact]
    public void Files_without_a_processor_pass_through()
    {
        var pipeline = new ImportPipeline(new ImportCache(Path.Combine(_dir, "cache"))).Add(new CountingProcessor());
        var result = pipeline.Import(Write("d.json", "{}"));
        Assert.Null(result.ProductPath);
        Assert.Null(pipeline.FindProcessor("x.json"));
        Assert.NotNull(pipeline.FindProcessor("X.TXT"));
    }

    [Fact]
    public void Texture_import_end_to_end_through_the_cache()
    {
        var pipeline = new ImportPipeline(ImportCache.ForProject(_dir)).Add(new TextureProcessor());
        var png = Path.Combine(_dir, "rock.png");
        File.WriteAllBytes(png, TestImages.Png(64, 64, TestImages.Gradient(64, 64)));
        File.WriteAllText(ImportSettings.SidecarPath(png), """{ "quality": "fast" }""");

        var result = pipeline.Import(png);
        Assert.False(result.FromCache);
        Assert.Contains(Path.Combine(".yeti", "import-cache"), result.ProductPath);
        Assert.EndsWith(".ktx2", result.ProductPath);
        Assert.StartsWith("BC7", result.Note);
        Assert.True(pipeline.Import(png).FromCache);
        Assert.Equal("rock.png.ktx2", ImportPipeline.ProductName("rock.png", pipeline.Processors[0]));
    }

    [Fact]
    public void Cache_paths_refuse_odd_keys_and_extensions()
    {
        var cache = new ImportCache(_dir);
        Assert.Throws<ArgumentException>(() => cache.GetPath("../x", ".ktx2"));
        Assert.Throws<ArgumentException>(() => cache.GetPath(new string('a', 64), "/../x"));
    }

    [Fact]
    public void Import_assemblies_expose_no_third_party_types()
    {
        Assert.Empty(Yeti.Testing.SdkBoundary.FindViolations(typeof(ImportPipeline).Assembly));
        Assert.Empty(Yeti.Testing.SdkBoundary.FindViolations(typeof(Fbx.FbxConverter).Assembly));
    }

    [Fact]
    public void Only_yeti_import_references_the_encoder()
    {
        var root = Yeti.Testing.SdkBoundary.FindRepoRoot(AppContext.BaseDirectory);
        Assert.NotNull(root);
        Assert.Empty(Yeti.Testing.SdkBoundary.FindImportPackageReferences(root));
    }
}
