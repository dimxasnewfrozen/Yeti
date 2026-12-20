using Yeti.Assets;
using Yeti.Persistence;

namespace Yeti.Tests.Assets;

/// <summary>M21 MO3: inside a macOS app bundle the assets are in Contents/Resources; data goes to Application Support.</summary>
public sealed class MacBundleTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yeti-bundle-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_bundle_reads_its_content_from_contents_resources()
    {
        var macos = Path.Combine(_dir, "Game.app", "Contents", "MacOS");
        var resources = Path.Combine(_dir, "Game.app", "Contents", "Resources");
        Directory.CreateDirectory(macos);
        Assert.Equal(macos + Path.DirectorySeparatorChar, AssetConfig.ContentDirectoryFor(macos + Path.DirectorySeparatorChar)); // no Resources yet
        Directory.CreateDirectory(resources);
        Assert.Equal(resources + Path.DirectorySeparatorChar, AssetConfig.ContentDirectoryFor(macos + Path.DirectorySeparatorChar));
        Assert.Equal(resources + Path.DirectorySeparatorChar, AssetConfig.ContentDirectoryFor(macos));
    }

    [Fact]
    public void Other_folders_are_their_own_content()
    {
        var plain = Path.Combine(_dir, "Game", "Contents", "MacOS"); // not a .app
        Directory.CreateDirectory(plain);
        Directory.CreateDirectory(Path.Combine(_dir, "Game", "Contents", "Resources"));
        Assert.Equal(plain, AssetConfig.ContentDirectoryFor(plain));
        Assert.Equal(_dir, AssetConfig.ContentDirectoryFor(_dir));
    }

    [Fact]
    public void Mac_data_goes_to_application_support()
    {
        var home = Path.Combine(_dir, "home");
        Assert.Equal(Path.Combine(home, "Library", "Application Support"), SaveGames.DataRoot(macOS: true, Path.Combine(home, ".config"), home));
        Assert.Equal(Path.Combine(home, ".config"), SaveGames.DataRoot(macOS: false, Path.Combine(home, ".config"), home));
        Assert.EndsWith("data", SaveGames.DataRoot(macOS: false, "", home));
    }
}
