using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Editor.Tests;
using Yeti.Graphics;
using TextureFormat = Yeti.Backend.TextureFormat;

namespace Yeti.Client.Tests;

/// <summary>
/// A scratch <c>dotnet new yeti-3d</c> game (engine source mode) published through Yeti.Build: the import step (M21 CT3)
/// puts KTX2 products in the asset pack with redirects that load, and the Steam step (ST2) copies Valve's library from a
/// fake SDK, fails clearly without one, and leaves <c>steam_appid.txt</c> out. One game, several publishes.
/// </summary>
[Collection(GpuInteropCollection.Name)]
public sealed class PublishPipelineTests(PublishPipelineTests.Game game) : IClassFixture<PublishPipelineTests.Game>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(8);

    /// <summary>The scratch game, created once: textures (one with a sidecar, one under a YetiTexture item) and a fake Steamworks SDK.</summary>
    public sealed class Game : IDisposable
    {
        private readonly TempDir _dir = new();

        public Game()
        {
            var hive = _dir["hive"];
            var install = Run.Dotnet(_dir.Path, Timeout, ["new", "install", Path.Combine(Repo.Root, "templates", "content"), "--force", "--debug:custom-hive", hive]);
            Assert.True(install.ExitCode == 0, install.ToString());
            Root = _dir["Pub3D"];
            var create = Run.Dotnet(_dir.Path, Timeout, ["new", "yeti-3d", "-n", "Pub3D", "-o", Root, "--YetiSource", Path.Combine(Repo.Root, "src"), "--debug:custom-hive", hive]);
            Assert.True(create.ExitCode == 0, create.ToString());

            var textures = Path.Combine(Root, "assets", "textures");
            Directory.CreateDirectory(textures);
            File.Copy(Png(128, 128, Checker(128)), Path.Combine(textures, "checker.png"));
            File.Copy(Png(64, 64, Checker(64)), Path.Combine(textures, "normal.png"));
            File.WriteAllText(Path.Combine(textures, "normal.png.import.json"), """{ "usage": "normal" }""");
            File.Copy(Png(128, 128, Checker(128)), Path.Combine(textures, "ui.png"));
            File.Copy(Png(8, 8, Checker(8)), Path.Combine(textures, "tiny.png"));
            File.WriteAllText(Path.Combine(Root, "assets", "steam_appid.txt"), "480");
            var client = Path.Combine(Root, "Pub3D.Client", "Pub3D.Client.csproj");
            File.WriteAllText(client, File.ReadAllText(client).Replace("</Project>", """
                  <ItemGroup>
                    <YetiTexture Include="../assets/textures/ui.png" Compression="none" />
                  </ItemGroup>
                </Project>
                """, StringComparison.Ordinal));

            Sdk = _dir["steamworks"];
            foreach (var (folder, file) in new[] { ("win64", "steam_api64.dll"), ("linux64", "libsteam_api.so"), ("osx", "libsteam_api.dylib") })
            {
                var path = Path.Combine(Sdk, "sdk", "redistributable_bin", folder, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "fake " + file);
            }
        }

        public string Root { get; }

        public string Sdk { get; }

        /// <summary>Publishes the client (framework-dependent, Release) to a new folder.</summary>
        internal (RunResult Result, string Output) Publish(string name, params string[] properties)
        {
            var output = _dir[name];
            string[] args = ["publish", Path.Combine(Root, "Pub3D.Client", "Pub3D.Client.csproj"), "-c", "Release", "-o", output, "-nologo", "-p:YetiAssetPack=zip", .. properties];
            return (Run.Dotnet(Root, Timeout, args), output);
        }

        public void Dispose() => _dir.Dispose();

        private string Png(int width, int height, byte[] rgba)
        {
            var path = _dir["png-" + Guid.NewGuid().ToString("N")];
            Yeti.Tools.CompareShots.Png.Save(path, new Yeti.Tools.CompareShots.RgbaImage(width, height, rgba));
            return path;
        }

        private static byte[] Checker(int size)
        {
            var rgba = new byte[size * size * 4];
            for (var i = 0; i < size * size; i++)
            {
                var on = ((i % size / 8) + (i / size / 8)) % 2 == 0;
                rgba[i * 4] = on ? (byte)240 : (byte)40;
                rgba[i * 4 + 1] = on ? (byte)200 : (byte)90;
                rgba[i * 4 + 2] = 128;
                rgba[i * 4 + 3] = 255;
            }
            return rgba;
        }
    }

    [Fact]
    public void A_3d_publish_packs_ktx2_products_whose_redirects_load()
    {
        var (run, output) = game.Publish("bc");
        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.Contains("yeti-import: 2 imported", run.Output);

        var pack = Path.Combine(output, "assets.yetipak");
        using (var zip = ZipFile.OpenRead(pack))
        {
            var entries = zip.Entries.ToDictionary(e => e.FullName);
            Assert.Contains("textures/checker.png.ktx2", entries.Keys);
            Assert.Contains("textures/normal.png.ktx2", entries.Keys);
            Assert.DoesNotContain("textures/checker.png", entries.Keys);
            Assert.Contains("textures/ui.png", entries.Keys); // <YetiTexture Compression="none">
            Assert.Contains("textures/tiny.png", entries.Keys); // under YetiTextureMinSize
            Assert.DoesNotContain(entries.Keys, k => k.EndsWith(".import.json", StringComparison.Ordinal));
            var ktx = entries["textures/checker.png.ktx2"];
            Assert.Equal(ktx.Length, ktx.CompressedLength); // stored, so streaming can read ranges
            using var manifest = JsonDocument.Parse(ReadAll(entries[".yeti/imports.json"]));
            Assert.Equal(1, manifest.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(["textures/checker.png", "textures/normal.png"],
                manifest.RootElement.GetProperty("redirects").EnumerateObject().Select(p => p.Name).ToArray());
        }
        // The importer is build time only.
        Assert.False(File.Exists(Path.Combine(output, "Yeti.Import.dll")));
        Assert.False(File.Exists(Path.Combine(output, "BCnEncoder.dll")));
        Assert.False(File.Exists(Path.Combine(output, "steam_appid.txt")));
        Assert.False(File.Exists(Path.Combine(output, "assets", "steam_appid.txt")));
        Assert.DoesNotContain("steam_appid.txt", ZipFile.OpenRead(pack).Entries.Select(e => e.FullName).ToArray().AsEnumerable());

        // The source keys load the products, through the pack.
        using var device = new RecordingDevice();
        GpuInterop.Attach(device);
        try
        {
            var root = Path.Combine(output, "assets");
            using var assets = new AssetServer(new AssetConfig { Root = root, Files = new ZipFileProvider(pack, root) }, NullLogger.Instance);
            var window = new Window("t", 64, 64);
            window.Opened(new NullWindowSurface(new NullPlatformOptions()), gpu: true);
            var textures = new Textures(window, assets);
            var checker = device.Describe(textures.Handle(textures.Load("textures/checker.png").Id));
            Assert.Equal((TextureFormat.Bc7, 128, 8), (checker.Format, checker.Width, checker.MipLevels));
            var normal = device.Describe(textures.Handle(textures.Load("textures/normal.png").Id));
            Assert.Equal(TextureFormat.Bc5, normal.Format);
            var ui = device.Describe(textures.Handle(textures.Load("textures/ui.png").Id));
            Assert.Equal(TextureFormat.Rgba8, ui.Format);
            Assert.Empty(device.Validate());
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    [Fact]
    public void Steam_publishes_copy_the_library_from_the_sdk_or_fail_clearly()
    {
        var (copied, output) = game.Publish("steam", "-p:YetiTextureCompression=none", $"-p:YetiSteamSdk={game.Sdk}", "-p:YetiSteamAppIdFile=true");
        Assert.True(copied.ExitCode == 0, copied.ToString());
        var library = OperatingSystem.IsWindows() ? "steam_api64.dll" : OperatingSystem.IsMacOS() ? "libsteam_api.dylib" : "libsteam_api.so";
        Assert.Equal("fake " + library, File.ReadAllText(Path.Combine(output, library)));
        Assert.Contains("steam_appid.txt", ZipFile.OpenRead(Path.Combine(output, "assets.yetipak")).Entries.Select(e => e.FullName).ToArray().AsEnumerable());
        // Publish output only: the build folder never gets Valve's file.
        Assert.Empty(Directory.GetFiles(Path.Combine(game.Root, "Pub3D.Client", "bin"), library, SearchOption.AllDirectories));

        var (missing, _) = game.Publish("steam-missing", "-p:YetiTextureCompression=none", $"-p:YetiSteamSdk={Path.Combine(game.Sdk, "nowhere")}");
        Assert.NotEqual(0, missing.ExitCode);
        Assert.Contains("no Steamworks redistributable_bin folder there", missing.Output);

        var (noRid, _) = game.Publish("steam-arm", "-p:YetiTextureCompression=none", $"-p:YetiSteamSdk={game.Sdk}", "-r", "linux-arm64", "--self-contained", "false", "-p:PublishReadyToRun=false");
        Assert.NotEqual(0, noRid.ExitCode);
        Assert.Contains("no steam_api library for linux-arm64", noRid.Output);
    }

    private static byte[] ReadAll(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
