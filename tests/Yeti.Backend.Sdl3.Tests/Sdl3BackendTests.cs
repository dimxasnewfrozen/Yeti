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
        // The SDL3 backend's own natives: win-x64, linux-x64 and macOS (M21 MO1: osx-arm64, osx-x64 and SPIRV-Cross's
        // universal osx), one libSDL3.so and one libSDL3.dylib per RID.
        var backend = Directory.GetFiles(natives, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f).Contains("sdl3", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(f).Contains("glslang", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(f).Contains("spirv-cross", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(natives, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal);
        Assert.Equal(["linux-x64/native/libSDL3.so", "linux-x64/native/libglslang.so", "linux-x64/native/libspirv-cross.so",
            "osx-arm64/native/libSDL3.dylib", "osx-arm64/native/libglslang.dylib", "osx-x64/native/libSDL3.dylib", "osx-x64/native/libglslang.dylib",
            "osx/native/libspirv-cross.dylib", "win-x64/native/SDL3.dll", "win-x64/native/glslang.dll", "win-x64/native/spirv-cross.dll"], backend);
        // raylib's natives belong to the raylib backend and are kept for every platform it ships (M20 review).
        Assert.True(File.Exists(Path.Combine(natives, "linux-x64", "native", "libraylib.so")));
        Assert.True(Directory.GetFiles(natives, "libraylib.dylib", SearchOption.AllDirectories).Length > 0);
        Assert.True(File.Exists(Path.Combine(natives, "win-x86", "native", "raylib.dll")));
    }
}
