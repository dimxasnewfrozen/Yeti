using System.Text;
using System.Text.Json;
using Xunit;
using Yeti.Import.Tool;

namespace Yeti.Import.Tests;

/// <summary>
/// The <c>yeti-import</c> tool over a published asset folder: products replace their sources, sidecars and
/// item metadata pick settings, sidecars are removed, and <c>.yeti/imports.json</c> is exactly what Core's
/// <c>ImportRedirects</c> reads. Run in-process through <see cref="ImportTool.Run"/>.
/// </summary>
public sealed class ImportToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yeti-import-tool-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Assets => Path.Combine(_dir, "assets");

    private string Cache => Path.Combine(_dir, "cache");

    private void Write(string rel, byte[] bytes)
    {
        var path = Path.Combine(Assets, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private void Write(string rel, string text) => Write(rel, Encoding.UTF8.GetBytes(text));

    private static byte[] Png(int size) => TestImages.Png(size, size, TestImages.Gradient(size, size));

    /// <summary>An uncompressed 24-bit BMP, bottom-up rows.</summary>
    private static byte[] Bmp(int width, int height)
    {
        var stride = (width * 3 + 3) & ~3;
        var bytes = new byte[54 + stride * height];
        void U32(int o, int v) => BitConverter.TryWriteBytes(bytes.AsSpan(o), v);
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        U32(2, bytes.Length);
        U32(10, 54);
        U32(14, 40);
        U32(18, width);
        U32(22, height);
        bytes[26] = 1;
        bytes[28] = 24;
        U32(34, stride * height);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var o = 54 + y * stride + x * 3;
                bytes[o] = (byte)(x * 4);
                bytes[o + 1] = (byte)(y * 4);
                bytes[o + 2] = 200;
            }
        return bytes;
    }

    private (int Exit, string Out, string Err) Run(params string[] extra)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        string[] args = [Assets, "--cache", Cache, .. extra];
        var exit = ImportTool.Run(args, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    private Dictionary<string, string> Manifest()
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Assets, ".yeti", "imports.json")));
        Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
        return doc.RootElement.GetProperty("redirects").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
    }

    private static uint VkFormat(string path) => BitConverter.ToUInt32(File.ReadAllBytes(path), 12);

    [Fact]
    public void Publishing_replaces_sources_with_products_and_writes_the_manifest()
    {
        Write("textures/rock.png", Png(128));
        Write("textures/normal.png", Png(64));
        Write("textures/normal.png.import.json", """{ "usage": "normal" }""");
        Write("ui/icon.png", Png(16)); // under the 64 px minimum
        Write("ui/logo.png", Png(128));
        Write("ui/logo.png.import.json", """{ "compression": "none" }""");
        Write("sky.bmp", Bmp(64, 64)); // through raylib's CPU decoder
        Write("photo.jpg", Yeti.Fixtures.Jpegs.Baseline); // through the game's JPEG decoder
        Write("old.tga", new byte[18]); // not supported: ships as it is
        Write("main.scene.json", "{}");

        var (exit, output, error) = Run("--compression", "bc", "--parallel", "2");
        Assert.True(exit == 0, output + error);

        Assert.Equal(new Dictionary<string, string>
        {
            ["photo.jpg"] = "photo.jpg.ktx2",
            ["sky.bmp"] = "sky.bmp.ktx2",
            ["textures/normal.png"] = "textures/normal.png.ktx2",
            ["textures/rock.png"] = "textures/rock.png.ktx2",
        }, Manifest());
        Assert.Equal(145u, VkFormat(Path.Combine(Assets, "textures", "rock.png.ktx2"))); // BC7
        Assert.Equal(141u, VkFormat(Path.Combine(Assets, "textures", "normal.png.ktx2"))); // BC5 for a normal map
        Assert.Equal(145u, VkFormat(Path.Combine(Assets, "sky.bmp.ktx2")));
        Assert.False(File.Exists(Path.Combine(Assets, "textures", "rock.png")));
        Assert.False(File.Exists(Path.Combine(Assets, "sky.bmp")));
        Assert.True(File.Exists(Path.Combine(Assets, "ui", "icon.png")));
        Assert.True(File.Exists(Path.Combine(Assets, "ui", "logo.png")));
        Assert.True(File.Exists(Path.Combine(Assets, "old.tga")));
        Assert.True(File.Exists(Path.Combine(Assets, "main.scene.json")));
        Assert.Empty(Directory.GetFiles(Assets, "*.import.json", SearchOption.AllDirectories)); // sidecars never ship
        Assert.Contains("warning YI004", output); // the TGA
        Assert.Contains("4 imported (0 from the cache)", output);
    }

    [Fact]
    public void A_second_publish_comes_from_the_cache_and_is_byte_identical()
    {
        Write("rock.png", Png(128));
        Assert.Equal(0, Run("--compression", "bc").Exit);
        var first = File.ReadAllBytes(Path.Combine(Assets, "rock.png.ktx2"));
        Directory.Delete(Assets, recursive: true);

        Write("rock.png", Png(128));
        var (exit, output, _) = Run("--compression", "bc");
        Assert.Equal(0, exit);
        Assert.Contains("1 imported (1 from the cache)", output);
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(Assets, "rock.png.ktx2")));
    }

    [Fact]
    public void Item_metadata_overrides_the_project_and_sidecars_override_the_items()
    {
        Write("a.png", Png(32)); // small, but the item says bc
        Write("b.png", Png(128)); // the item says bc4, its sidecar says bc1
        Write("b.png.import.json", """{ "compression": "bc1" }""");
        Write("c.png", Png(128)); // the item says none
        var overrides = Path.Combine(_dir, "overrides.txt");
        File.WriteAllText(overrides, "a.png\tcompression=bc;usage=normal\nb.png\tcompression=bc4\nc.png\tcompression=none\n");

        var (exit, output, error) = Run("--compression", "none", "--overrides", overrides);
        Assert.True(exit == 0, output + error);
        Assert.Equal(["a.png", "b.png"], Manifest().Keys.Order());
        Assert.Equal(141u, VkFormat(Path.Combine(Assets, "a.png.ktx2"))); // bc + normal = BC5
        Assert.Equal(133u, VkFormat(Path.Combine(Assets, "b.png.ktx2"))); // the sidecar's BC1
        Assert.True(File.Exists(Path.Combine(Assets, "c.png")));
    }

    [Fact]
    public void Nothing_to_redirect_removes_a_stale_manifest_and_product()
    {
        Write("rock.png", Png(128));
        Assert.Equal(0, Run("--compression", "bc").Exit);
        Write("rock.png", Png(128)); // published again over the same folder, now uncompressed
        Assert.Equal(0, Run("--compression", "none").Exit);
        Assert.False(File.Exists(Path.Combine(Assets, ".yeti", "imports.json")));
        Assert.False(File.Exists(Path.Combine(Assets, "rock.png.ktx2")));
        Assert.True(File.Exists(Path.Combine(Assets, "rock.png")));
    }

    [Fact]
    public void A_broken_texture_fails_with_a_canonical_error()
    {
        Write("bad.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0]);
        var (exit, _, error) = Run("--compression", "bc");
        Assert.Equal(1, exit);
        Assert.Contains(Path.Combine(Assets, "bad.png") + ": error YI001: ", error);
    }

    [Fact]
    public void Bad_arguments_exit_2()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(2, ImportTool.Run(["--compression", "bc9", Assets], output, error));
        Assert.Equal(2, ImportTool.Run([], output, error));
        Assert.Contains("YI002", error.ToString());
    }
}
