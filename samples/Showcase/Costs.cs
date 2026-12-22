using System.Globalization;
using Yeti;
using Yeti.Graphics;
using Yeti.UI;

namespace Showcase;

/// <summary>
/// What one panel feature costs on the GPU (M23b B6): the render-graph passes it owns (names, or <c>"prefix *"</c>
/// patterns, as <see cref="GpuPassTimings"/> takes them) and, for a feature that replaces a fallback, the fallback's.
/// A cost that sits inside a camera's scene pass can't be timed by pass: <see cref="InCamera"/> (all of it) or
/// <see cref="PlusCamera"/> (some of it), and the A/B Measure button gives it.
/// </summary>
/// <param name="Id">The feature's <c>--measure</c> name.</param>
/// <param name="Passes">The passes it owns (none: its whole cost is in the camera pass).</param>
/// <param name="PlusCamera">Part of its cost (draws, savings, lookups) is in the camera pass too.</param>
/// <param name="Fallback">The short name of the fallback it replaces, or null.</param>
/// <param name="FallbackPasses">The fallback's passes (none: the fallback's cost is in the camera pass, or on the CPU).</param>
internal sealed record CostRow(string Id, string[] Passes, bool PlusCamera = false, string? Fallback = null, string[]? FallbackPasses = null)
{
    /// <summary>The camera's scene pass.</summary>
    public const string Camera = "camera";

    /// <summary>Its whole cost is inside the camera pass.</summary>
    public bool InCamera => Passes.Length == 0;

    /// <summary>The fallback's cost is inside the camera pass (or on the CPU): it has no passes of its own.</summary>
    public bool FallbackInCamera => Fallback != null && (FallbackPasses == null || FallbackPasses.Length == 0);

    /// <summary>
    /// The passes the A/B probe sums in GPU-time mode: the feature's, its fallback's (so the result is the cost against
    /// it), and the camera pass where part of the feature's own cost sits there. A fallback that lives in the camera pass
    /// (the distance fog) doesn't pull it in: the camera pass varies by far more than such a fallback costs.
    /// </summary>
    public string[] ProbePasses { get; } = [.. Passes, .. FallbackPasses ?? [], .. Passes.Length == 0 || PlusCamera ? [Camera] : Array.Empty<string>()];
}

/// <summary>
/// The panel's GPU-time readout (M23b B6, D-077 D9): the feature table, a cell beside each toggle and the "GPU frame"
/// line, refreshed twice a second from <see cref="GpuPassTimings"/>' rolling medians. Where a feature replaces a fallback,
/// the cell shows both: the active one measured, the other from its last measurement or "-". Without pass timings (SDL3,
/// raylib) the cells stay empty and the Measure row reports the frame time delta. Presentation only: the timings and the
/// probe are engine mechanism, so a game's own debug panel can show the same with its own table.
/// </summary>
internal static class Costs
{
    /// <summary>Every feature with a GPU cost, by <c>--measure</c> name.</summary>
    public static readonly CostRow[] Rows =
    [
        new("taa", ["temporal anti-aliasing"]),
        new("ssr", ["ssr *"]),
        new("ao", ["ambient occlusion*"]),
        new("bloom", ["bloom"]),
        new("dof", ["depth of field"]),
        new("exposure", ["exposure *"]),
        new("clustered", ["light clusters"], PlusCamera: true, Fallback: "uniform"),
        new("gpu-foliage", ["foliage *"], PlusCamera: true, Fallback: "CPU"),
        new("hiz", ["foliage hi-z *"], PlusCamera: true),
        new("gpu-particles", ["particles *"], PlusCamera: true, Fallback: "CPU"),
        new("rain", ["particles *"], PlusCamera: true),
        new("fog", ["fog *"], Fallback: "distance"),
        new("meshlets", ["meshlet *"], PlusCamera: true, Fallback: "classic"),
        new("rt-shadows", [], Fallback: "maps", FallbackPasses: ["shadow atlas"]),
        new("rt-ao", ["ray tracing: ambient occlusion", "ambient occlusion blur"], Fallback: "GTAO", FallbackPasses: ["ambient occlusion*"]),
        new("rt-reflections", ["ray tracing: reflections*"], Fallback: "SSR", FallbackPasses: ["ssr *"]),
        new("rt-gi", ["ray tracing: GI *"], PlusCamera: true, Fallback: "IBL"),
        new("vrs", ["variable rate shading: rate image"], PlusCamera: true),
        new("ibl", []), new("probe", []), new("pbr", []),
    ];

    /// <summary>The row of feature <paramref name="id"/>.</summary>
    public static CostRow Row(string id) => Array.Find(Rows, r => r.Id == id) ?? throw new ArgumentException($"No cost row '{id}'.", nameof(id));

    public static void Add(App app) =>
        app.AddSystem(Phase.Update, new CostSystem(app.Resources.Get<PanelState>(), app.Resources.Get<GpuPassTimings>()), SystemOrder.Late + 30);

    /// <summary>A time in milliseconds for a cell: three decimals, or "-" when it wasn't measured.</summary>
    public static string Ms(double ms) => double.IsNaN(ms) ? "-" : ms.ToString("0.000", CultureInfo.InvariantCulture);

    /// <summary>
    /// The cell's text. <paramref name="on"/>: whether the feature runs now (else its fallback, or nothing);
    /// <paramref name="value"/>: the active side's rolling median (NaN when its passes didn't run); the last values
    /// measured for the feature and its fallback while each was active.
    /// </summary>
    public static string Cell(CostRow row, bool on, double value, double lastOn, double lastFallback)
    {
        var camera = row.PlusCamera ? "+cam" : "";
        var feature = row.InCamera ? "in camera pass" : (on ? Ms(value) : Ms(lastOn)) + (on || !double.IsNaN(lastOn) ? camera : "");
        if (row.Fallback == null) return on || row.InCamera ? feature : double.IsNaN(lastOn) ? "off" : $"off ({Ms(lastOn)})";
        var fallback = row.FallbackInCamera ? "cam" : on ? Ms(lastFallback) : Ms(value);
        return $"{feature} | {row.Fallback} {fallback}";
    }
}

/// <summary>A cost cell: the row, its text, and whether the feature is on (its toggle).</summary>
internal sealed record CostCell(CostRow Row, Entity Text, Func<bool> On)
{
    public double LastOn = double.NaN, LastFallback = double.NaN;
}

/// <summary>Refreshes the cost cells and the "GPU frame" line about twice a second.</summary>
internal sealed class CostSystem(PanelState panel, GpuPassTimings timings) : GameSystem
{
    /// <summary>Seconds between refreshes.</summary>
    private const double Period = 0.5;
    private double _next;
    private bool _supported = true;

    protected override void OnUpdate()
    {
        if (!panel.Root.IsAlive || App.Time.RealElapsed < _next) return;
        _next = App.Time.RealElapsed + Period;
        if (!timings.Supported)
        {
            if (!_supported) return;
            _supported = false;
            Set(panel.GpuFrame, "GPU frame: no GPU timestamps here (Measure: frame time delta)");
            foreach (var cell in panel.CostCells) Set(cell.Text, "");
            return;
        }
        _supported = true;
        Set(panel.GpuFrame, string.Create(CultureInfo.InvariantCulture,
            $"GPU frame {Costs.Ms(timings.FrameMilliseconds)} ms; camera pass (cam) {Costs.Ms(timings.Median(CostRow.Camera))} ms"));
        foreach (var cell in panel.CostCells)
        {
            var row = cell.Row;
            var toggled = cell.On();
            var on = Active(row.Id, toggled);
            if (toggled && !on)
            {
                Set(cell.Text, "RT instead"); // SSR or GTAO, replaced by its ray-traced twin
                continue;
            }
            var value = on ? (row.InCamera ? double.NaN : timings.Median(row.Passes))
                : row.FallbackPasses is { Length: > 0 } f ? timings.Median(f) : double.NaN;
            if (!double.IsNaN(value))
            {
                if (on) cell.LastOn = value;
                else cell.LastFallback = value;
            }
            Set(cell.Text, Costs.Cell(row, on, value, cell.LastOn, cell.LastFallback));
        }
    }

    /// <summary>Whether a feature runs: SSR and GTAO don't while their ray-traced replacements do.</summary>
    private bool Active(string id, bool toggled) => id switch
    {
        "ssr" => toggled && !(panel.RtReflections.IsAlive && panel.RtReflections.Get<UiToggle>().Value),
        "ao" => toggled && !(panel.RtAo.IsAlive && panel.RtAo.Get<UiToggle>().Value),
        _ => toggled,
    };

    private static void Set(Entity label, string text)
    {
        if (!label.IsAlive) return;
        ref var t = ref label.Get<UiText>();
        if (t.Text != text) t.Text = text;
    }
}
