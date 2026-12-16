using Yeti.Client;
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

/// <summary>Yeti.Editor hides ImGui, rlImGui and raylib from games the same way (D-012).</summary>
public class EditorSdkBoundaryTests
{
    [Fact]
    public void Editor_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(Yeti.Editor.DebugOverlayPlugin).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Editor's public API:\n" + string.Join("\n", violations));
    }
}
