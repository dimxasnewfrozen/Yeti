using System.Globalization;

namespace Wildwood.Client;

/// <summary>What the developer panel switches on and off, in the panel's order.</summary>
internal enum Feature
{
    Taa, Ssr, Occlusion, Bloom, DepthOfField, Exposure,
    Mist, Haze, ContactShadows, Ibl, Pbr, Wind, Translucency, GpuFoliage, HiZ, Vrs, Meshlets,
    RtShadows, RtOcclusion, RtReflections, RtGi,
}

/// <summary>The least a feature needs to run; the panel says so where it can't.</summary>
internal enum Needs
{
    /// <summary>Every backend.</summary>
    Any,

    /// <summary>Native Vulkan or SDL3 (compute, motion vectors).</summary>
    Compute,

    /// <summary>Native Vulkan.</summary>
    Native,

    /// <summary>Native Vulkan on a GPU with ray queries.</summary>
    RayTracing,

    /// <summary>Native Vulkan on a GPU with variable-rate shading.</summary>
    ShadingRate,
}

/// <summary>
/// One feature of the panel: its <c>--measure</c> name, its label, what it needs, and the render-graph passes that cost
/// its time (names, or <c>"prefix *"</c> patterns, as <c>GpuPassTimings</c> takes them) beside its fallback's. A cost
/// inside a camera's scene pass can't be timed by pass: such a feature has no passes (all of it) or
/// <paramref name="PlusCamera"/> (some of it), and the panel's Measure row gives it.
/// </summary>
/// <param name="Feature">The feature.</param>
/// <param name="Id">Its <c>--measure</c> name.</param>
/// <param name="Label">Its label in the panel.</param>
/// <param name="Needs">What it needs to run.</param>
/// <param name="Passes">The passes it owns (none: its whole cost is in the camera pass).</param>
/// <param name="PlusCamera">Part of its cost is in the camera pass too.</param>
/// <param name="Fallback">The short name of what it replaces, or null.</param>
/// <param name="FallbackPasses">The fallback's passes (null: the fallback's cost is in the camera pass, or on the CPU).</param>
internal sealed record FeatureRow(Feature Feature, string Id, string Label, Needs Needs, string[] Passes, bool PlusCamera = false,
    string? Fallback = null, string[]? FallbackPasses = null)
{
    /// <summary>The camera's scene pass.</summary>
    public const string Camera = "camera";

    /// <summary>
    /// The passes the A/B probe sums: the feature's, its fallback's (so the result is the cost against it), and the camera
    /// pass where part of the feature's own cost sits there.
    /// </summary>
    public string[] ProbePasses { get; } = [.. Passes, .. FallbackPasses ?? [], .. Passes.Length == 0 || PlusCamera ? [Camera] : Array.Empty<string>()];
}

/// <summary>The panel's features and the text of their GPU-time cells.</summary>
internal static class Features
{
    /// <summary>Every feature, indexed by <see cref="Feature"/>.</summary>
    public static readonly FeatureRow[] Rows =
    [
        new(Feature.Taa, "taa", "TAA", Needs.Compute, ["temporal anti-aliasing"]),
        new(Feature.Ssr, "ssr", "SSR", Needs.Compute, ["ssr *"]),
        new(Feature.Occlusion, "ao", "GTAO", Needs.Any, ["ambient occlusion*"]),
        new(Feature.Bloom, "bloom", "Bloom", Needs.Any, ["bloom"]),
        new(Feature.DepthOfField, "dof", "Depth of field", Needs.Any, ["depth of field"]),
        new(Feature.Exposure, "exposure", "Auto-exposure", Needs.Any, ["exposure *"]),
        new(Feature.Mist, "fog", "Mist (volumetric)", Needs.Compute, ["fog *"], Fallback: "haze"),
        new(Feature.Haze, "haze", "Distance haze", Needs.Any, []),
        new(Feature.ContactShadows, "contact", "Contact shadows", Needs.Native, ["contact shadow *"], PlusCamera: true),
        new(Feature.Ibl, "ibl", "Image-based light", Needs.Any, []),
        new(Feature.Pbr, "pbr", "PBR (off: Classic)", Needs.Any, []),
        new(Feature.Wind, "wind", "Wind", Needs.Native, ["shadow atlas"], PlusCamera: true),
        new(Feature.Translucency, "translucency", "Leaf translucency", Needs.Compute, []),
        new(Feature.GpuFoliage, "gpu-foliage", "GPU foliage", Needs.Compute, ["foliage *"], PlusCamera: true, Fallback: "CPU"),
        new(Feature.HiZ, "hiz", "Hi-Z culling", Needs.Compute, ["foliage hi-z *"], PlusCamera: true),
        new(Feature.Vrs, "vrs", "VRS", Needs.ShadingRate, ["variable rate shading: rate image"], PlusCamera: true),
        new(Feature.Meshlets, "meshlets", "GPU meshlets", Needs.Native, ["meshlet *"], PlusCamera: true, Fallback: "classic"),
        new(Feature.RtShadows, "rt-shadows", "RT shadows", Needs.RayTracing, [], Fallback: "maps", FallbackPasses: ["shadow atlas"]),
        new(Feature.RtOcclusion, "rt-ao", "RT occlusion", Needs.RayTracing, ["ray tracing: ambient occlusion", "ambient occlusion blur"], Fallback: "GTAO",
            FallbackPasses: ["ambient occlusion*"]),
        new(Feature.RtReflections, "rt-reflections", "RT reflections", Needs.RayTracing, ["ray tracing: reflections*"], Fallback: "SSR", FallbackPasses: ["ssr *"]),
        new(Feature.RtGi, "rt-gi", "RT global light", Needs.RayTracing, ["ray tracing: GI *"], PlusCamera: true, Fallback: "IBL"),
    ];

    /// <summary>The feature with a <c>--measure</c> name.</summary>
    /// <exception cref="ArgumentException">No such feature.</exception>
    public static Feature Find(string id) => Array.Find(Rows, r => r.Id == id)?.Feature
        ?? throw new ArgumentException($"--measure takes one of {string.Join(", ", Rows.Select(r => r.Id))}, not '{id}'.");

    /// <summary>A time in milliseconds: three decimals, or "-" when it wasn't measured.</summary>
    public static string Ms(double ms) => double.IsNaN(ms) ? "-" : ms.ToString("0.000", CultureInfo.InvariantCulture);

    /// <summary>
    /// A cell's text: <paramref name="on"/> says whether the feature runs now (else its fallback, or nothing),
    /// <paramref name="value"/> is the active side's rolling median (NaN when its passes didn't run), and the last values
    /// are those measured for the feature and its fallback while each was active.
    /// </summary>
    public static string Cell(FeatureRow row, bool on, double value, double lastOn, double lastFallback)
    {
        var inCamera = row.Passes.Length == 0;
        var shown = on ? value : lastOn;
        var feature = inCamera ? "in camera pass" : Ms(shown) + (row.PlusCamera && !double.IsNaN(shown) ? "+cam" : "");
        if (row.Fallback == null) return on || inCamera ? feature : double.IsNaN(lastOn) ? "off" : $"off ({Ms(lastOn)})";
        var fallback = row.FallbackPasses == null ? "cam" : Ms(on ? lastFallback : value);
        return $"{feature} | {row.Fallback} {fallback}";
    }
}
