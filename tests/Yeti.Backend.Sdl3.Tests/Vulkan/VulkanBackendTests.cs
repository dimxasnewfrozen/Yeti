using Yeti.Backend.Vulkan;
using Yeti.Testing;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>M23 A1 (D-077): the native Vulkan backend's skeleton, its public surface, the package boundary and native pruning.</summary>
public class VulkanBackendTests
{
    [Fact]
    public void Create_returns_the_vulkan_backend_on_sdl3s_platform_whose_device_needs_the_window_first()
    {
        var backend = VulkanBackend.Create();

        Assert.Equal("vulkan", backend.Name);
        using var platform = backend.CreatePlatform(); // no SDL call until the window is created
        Assert.IsType<Sdl3Platform>(platform);
        Assert.Equal("vulkan", platform.Name);
        Assert.True(platform.HasGpu);
        Assert.Same(Sdl3Importers.Instance, backend.CreateImporters());
    }

    [Fact]
    public void The_public_surface_is_only_the_factory_and_exposes_no_third_party_types()
    {
        var assembly = typeof(VulkanBackend).Assembly;
        Assert.Equal(["Yeti.Backend.Vulkan.VulkanBackend"], assembly.GetExportedTypes().Select(t => t.FullName));
        var violations = SdkBoundary.FindViolations(assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Backend.Vulkan's public API:\n" + string.Join("\n", violations));
        Assert.Contains("Vortice", SdkBoundary.ForbiddenNamespaces); // Vortice.Vulkan and its VMA binding
    }

    [Fact]
    public void Only_the_vulkan_backend_references_its_libraries_privately()
    {
        var root = SdkBoundary.FindRepoRoot(AppContext.BaseDirectory);
        Assert.True(root != null, "Yeti.slnx not found above " + AppContext.BaseDirectory);
        var found = SdkBoundary.FindVulkanReferences(root!);
        Assert.True(found.Count == 0, "Projects that reference the Vulkan backend's libraries outside it:\n" + string.Join("\n", found));

        var project = File.ReadAllText(Path.Combine(root!, "src", "Yeti.Backend.Vulkan", "Yeti.Backend.Vulkan.csproj"));
        foreach (var package in SdkBoundary.VulkanPackages)
            Assert.Contains($"<PackageReference Include=\"{package}\" PrivateAssets=\"compile\" />", project, StringComparison.Ordinal);
        // Design D10 (Q8): it reuses the SDL3 backend through a project reference, and SDL stays inside that backend.
        Assert.Contains("<ProjectReference Include=\"../Yeti.Backend.Sdl3/Yeti.Backend.Sdl3.csproj\" />", project, StringComparison.Ordinal);
        Assert.DoesNotContain("<PackageReference Include=\"SDL3-CS", project, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_win_x64_and_linux_x64_vma_natives_reach_bin()
    {
        var natives = Path.Combine(AppContext.BaseDirectory, "runtimes");
        Assert.True(Directory.Exists(natives), natives);
        var vma = Directory.GetFiles(natives, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f).Contains("vma", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(natives, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal);
        Assert.Equal(["linux-x64/native/libvma.so", "win-x64/native/vma.dll"], vma);
    }
}
