using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>Yeti is an SDK (D-012, D-013): Yeti.Client's public API must not expose third-party types.</summary>
public class SdkBoundaryTests
{
    [Fact]
    public void Client_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(ClientPlugin).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Client's public API:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Client_public_api_exposes_no_ecs_storage_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(ClientPlugin).Assembly, "Friflo");
        Assert.True(violations.Count == 0, "Friflo types in Yeti.Client's public API:\n" + string.Join("\n", violations));
    }
}

/// <summary>M19: the backend packages' public API (ClientBackend, RaylibBackend) exposes no backend library either.</summary>
public class BackendSdkBoundaryTests
{
    [Fact]
    public void Backend_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(Yeti.Backend.ClientBackend).Assembly);
        violations.AddRange(SdkBoundary.FindViolations(typeof(Yeti.Backend.Raylib.RaylibBackend).Assembly));
        Assert.True(violations.Count == 0, "Third-party types in the backends' public API:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Backend_public_surface_is_only_the_opaque_handle_and_the_factory()
    {
        Assert.Equal(["Yeti.Backend.ClientBackend"], typeof(Yeti.Backend.ClientBackend).Assembly.GetExportedTypes().Select(t => t.FullName));
        Assert.Equal(["Yeti.Backend.Raylib.RaylibBackend"], typeof(Yeti.Backend.Raylib.RaylibBackend).Assembly.GetExportedTypes().Select(t => t.FullName));
        Assert.Empty(typeof(Yeti.Backend.ClientBackend).GetConstructors()); // no public constructor: games can't derive
    }
}

/// <summary>
/// M19 S11 (D-073): only the raylib backend (and its parity tests) references Raylib-cs, the rule
/// <c>tools/check-sdk-boundary.ps1</c> enforces in CI.
/// </summary>
public class RaylibReferenceTests
{
    [Fact]
    public void Only_the_raylib_backend_references_raylib()
    {
        var root = SdkBoundary.FindRepoRoot(AppContext.BaseDirectory);
        Assert.True(root != null, "Yeti.slnx not found above " + AppContext.BaseDirectory);
        var violations = SdkBoundary.FindRaylibReferences(root!);
        Assert.True(violations.Count == 0, "Projects that reference Raylib-cs outside the raylib backend:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Yeti_Client_and_Yeti_Editor_compile_without_raylib()
    {
        foreach (var assembly in new[] { typeof(ClientPlugin).Assembly, typeof(Yeti.Editor.DebugOverlayPlugin).Assembly })
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name == "Raylib-cs");
    }
}

/// <summary>Yeti.Editor hides ImGui and raylib from games the same way (D-012).</summary>
public class EditorSdkBoundaryTests
{
    [Fact]
    public void Editor_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(Yeti.Editor.DebugOverlayPlugin).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Editor's public API:\n" + string.Join("\n", violations));
    }
}
