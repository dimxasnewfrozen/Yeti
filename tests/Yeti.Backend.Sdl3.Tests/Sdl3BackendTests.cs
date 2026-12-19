using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>M20 T0 (D-074): the SDL3 backend's skeleton, its public surface and the package boundary.</summary>
public class Sdl3BackendTests
{
    [Fact]
    public void Create_returns_a_non_raylib_backend_whose_gpu_device_needs_the_window_first()
    {
        var backend = Sdl3Backend.Create();

        Assert.Equal("sdl3", backend.Name);
        Assert.False(backend.IsRaylib);       // the client adds the neutral InputBackendPlugin
        using var platform = backend.CreatePlatform(); // P1: no SDL call until the window is created
        Assert.Equal("sdl3", platform.Name);
        Assert.True(platform.HasGpu);
        Assert.Null(platform.GetClipboard());
        var e = Assert.Throws<InvalidOperationException>(() => platform.CreateDevice(new DeviceOptions())); // G1: no SDL call before the window
        Assert.Contains("window", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_public_surface_is_only_the_factory_and_exposes_no_third_party_types()
    {
        var assembly = typeof(Sdl3Backend).Assembly;
        Assert.Equal(["Yeti.Backend.Sdl3.Sdl3Backend"], assembly.GetExportedTypes().Select(t => t.FullName));
        var violations = SdkBoundary.FindViolations(assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Backend.Sdl3's public API:\n" + string.Join("\n", violations));
        Assert.Contains("SDL3", SdkBoundary.ForbiddenNamespaces);
        Assert.Contains("SharpGLTF", SdkBoundary.ForbiddenNamespaces);
    }

    [Fact]
    public void Only_the_sdl3_backend_references_its_libraries_and_it_reaches_raylib_only_through_the_raylib_backend()
    {
        var root = SdkBoundary.FindRepoRoot(AppContext.BaseDirectory);
        Assert.True(root != null, "Yeti.slnx not found above " + AppContext.BaseDirectory);
        var sdl3 = SdkBoundary.FindSdl3References(root!);
        Assert.True(sdl3.Count == 0, "Projects that reference the SDL3 backend's libraries outside it:\n" + string.Join("\n", sdl3));
        var raylib = SdkBoundary.FindRaylibReferences(root!);
        Assert.True(raylib.Count == 0, "Projects that reference Raylib-cs outside the raylib backend:\n" + string.Join("\n", raylib));

        var project = File.ReadAllText(Path.Combine(root!, "src", "Yeti.Backend.Sdl3", "Yeti.Backend.Sdl3.csproj"));
        Assert.Contains("<ProjectReference Include=\"../Yeti.Backend.Raylib/Yeti.Backend.Raylib.csproj\" />", project, StringComparison.Ordinal);
        foreach (var package in SdkBoundary.Sdl3Packages)
            Assert.Contains($"<PackageReference Include=\"{package}\" PrivateAssets=\"compile\" />", project, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_supported_rids_natives_reach_bin()
    {
        var natives = Path.Combine(AppContext.BaseDirectory, "runtimes");
        Assert.True(Directory.Exists(natives), natives);
        var rids = Directory.GetDirectories(natives).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["linux-x64", "win-x64"], rids);
        var linux = Directory.GetFiles(Path.Combine(natives, "linux-x64", "native")).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(["libSDL3.so", "libglslang.so", "libraylib.so", "libspirv-cross.so"], linux); // raylib: audio and decoding
        var windows = Directory.GetFiles(Path.Combine(natives, "win-x64", "native")).Select(Path.GetFileName);
        Assert.Contains("SDL3.dll", windows);
    }
}
