using Yeti.Client;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>Yeti is an SDK (D-012, D-013): Yeti.Client's public API must not expose third-party types.</summary>
public class SdkBoundaryTests
{
    [Fact(Skip = "Graphics SDK lands in M2 phase 2")]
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
