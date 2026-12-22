using System.Globalization;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Graphics;
using Yeti.UI;

namespace Showcase;

/// <summary>What the panel's measure row shows: the chosen feature and the last result.</summary>
internal sealed class MeasureState
{
    public int Feature;
    public string? ExitAfter; // --measure: the feature to measure, then log and exit
    public bool Started;
    public FrameTimeProbe? Probe;
}

/// <summary>
/// The A/B cost readout (D-076 D4, D-077 D9): the panel's Measure row, or <c>--measure &lt;feature&gt;</c>, runs a
/// <see cref="FrameTimeProbe"/> on one feature's panel toggle: v-sync off, 120 frames to settle, then six off/on pairs
/// of 60-frame windows. On the native full tier it measures the <b>GPU time</b> of the feature's passes and its
/// fallback's, plus the camera pass where part of the cost sits there (<see cref="CostRow.ProbePasses"/>); elsewhere
/// (SDL_gpu has no GPU timestamps) the <b>frame time delta</b>, the whole frame's cost. Hold the camera still while it runs.
/// </summary>
internal static class Measure
{
    /// <summary>The measurable features: their <c>--measure</c> names and labels.</summary>
    public static readonly (string Id, string Label)[] Features =
    [
        ("taa", "TAA"), ("ssr", "SSR"), ("ao", "GTAO"), ("bloom", "Bloom"), ("dof", "Depth of field"), ("exposure", "Auto-exposure"),
        ("ibl", "IBL"), ("probe", "Refl. probe"), ("clustered", "Clustered lights"), ("gpu-foliage", "GPU foliage"), ("hiz", "Hi-Z culling"),
        ("rain", "Rain"), ("pbr", "PBR"), ("fog", "Volumetric fog"), ("meshlets", "GPU meshlets"),
        ("rt-shadows", "RT shadows"), ("rt-ao", "RT occlusion"), ("rt-reflections", "RT reflections"), // M23b B2: vs their fallbacks
        ("rt-gi", "RT GI"), // M23b B3a: vs the image-based ambient
        ("vrs", "Variable-rate shading"), // M23b B4: vs every pixel shaded
        ("gpu-particles", "GPU particles"), // M23b B6: vs the CPU
    ];

    /// <summary>The index of a feature by its <c>--measure</c> name.</summary>
    /// <exception cref="ArgumentException">No such feature.</exception>
    public static int Find(string id)
    {
        var i = Array.FindIndex(Features, f => f.Id == id);
        return i >= 0 ? i : throw new ArgumentException($"--measure takes one of {string.Join(", ", Features.Select(f => f.Id))}, not '{id}'.", nameof(id));
    }

    public static void Add(App app, ShowcaseOptions options)
    {
        var state = app.Resources.Insert(new MeasureState());
        if (options.Measure != null) state.Feature = Find(options.Measure);
        state.ExitAfter = options.Measure;
        app.AddPlugin(new FrameTimeProbePlugin()); // and GpuPassTimingsPlugin, for the GPU-time mode and the panel's cells
        app.AddSystem(Phase.Update, new MeasureSystem(state, app.Resources.Get<PanelState>(), app.Resources.Get<FrameTimeProbes>(),
            app.Resources.Get<GpuPassTimings>()), SystemOrder.Late + 20);
    }

    /// <summary>
    /// A probe of feature <paramref name="index"/>, switching its panel toggle (the panel applies it next frame), naming
    /// the passes its GPU-time mode sums (<see cref="Costs"/>).
    /// </summary>
    public static FrameTimeProbe Probe(int index, PanelState panel)
    {
        var (id, _) = Features[index];
        var passes = Costs.Row(id).ProbePasses;
        return id switch
        {
            "taa" => new(id, () => panel.Taa, v => panel.Taa = v) { Passes = passes },
            "ao" => new(id, () => panel.AoMode != 2, v => panel.AoMode = v ? 0 : 2) { Passes = passes },
            _ => Toggle(id, id switch
            {
                "ssr" => panel.Ssr,
                "bloom" => panel.Bloom,
                "dof" => panel.Dof,
                "exposure" => panel.Exposure,
                "ibl" => panel.Ibl,
                "probe" => panel.Probes,
                "clustered" => panel.Clustered,
                "gpu-foliage" => panel.GpuFoliage,
                "hiz" => panel.HiZ,
                "rain" => panel.Rain,
                "fog" => panel.Fog,
                "meshlets" => panel.Meshlets,
                "rt-shadows" => panel.RtShadows,
                "rt-ao" => panel.RtAo,
                "rt-reflections" => panel.RtReflections,
                "rt-gi" => panel.RtGi,
                "vrs" => panel.Vrs,
                "gpu-particles" => panel.GpuParticles,
                _ => panel.Pbr,
            }, passes),
        };
    }

    private static FrameTimeProbe Toggle(string id, Entity toggle, string[] passes) =>
        new(id, () => toggle.Get<UiToggle>().Value, v => toggle.Get<UiToggle>().Value = v) { Passes = passes };
}

/// <summary>The measure row: picks the feature, starts the probe, shows its progress and result; with --measure, logs and exits.</summary>
internal sealed class MeasureSystem(MeasureState state, PanelState panel, FrameTimeProbes probes, GpuPassTimings timings) : GameSystem
{
    private (FrameTimeProbe? Probe, FrameTimeProbeStage Stage, int Percent, int Feature, bool Gpu) _shown = (null, FrameTimeProbeStage.Idle, -1, -1, false);

    protected override void OnUpdate()
    {
        if (!panel.Root.IsAlive || !panel.MeasureButton.IsAlive) return;
        var events = App.Resources.Get<UiEvents>();
        if (events.WasClicked(panel.MeasureFeature) && !probes.Running) state.Feature = (state.Feature + 1) % Measure.Features.Length;
        var start = events.WasClicked(panel.MeasureButton) || (state.ExitAfter != null && !state.Started);
        if (start && !probes.Running)
        {
            state.Started = true;
            state.Probe = Measure.Probe(state.Feature, panel);
            probes.Start(state.Probe);
        }
        var probe = state.Probe;
        var shown = (probe, probe?.Stage ?? FrameTimeProbeStage.Idle, (int)((probe?.Progress ?? 0f) * 100), state.Feature, timings.Supported);
        if (shown == _shown) return; // the labels only change with the feature, the stage or the progress
        _shown = shown;
        panel.MeasureFeatureLabel.Get<UiText>().Text = Measure.Features[state.Feature].Label;
        var text = probe switch
        {
            null => timings.Supported ? "GPU time: Measure (hold still); cam: in camera pass" : "Frame time delta: Measure (hold still)",
            { Running: true } => $"Measuring {probe.Feature} ({FrameTimeProbeResult.LabelOf(probe.Mode)})... {shown.Item3}%",
            { Result: { } r } => string.Create(CultureInfo.InvariantCulture,
                $"{r.Feature} {r.Label}: {r.DeltaMilliseconds:+0.000;-0.000;0.000} ms +/-{r.SpreadMilliseconds:0.000} (on {r.OnMilliseconds:0.000}, off {r.OffMilliseconds:0.000})"),
            _ => "Measurement cancelled",
        };
        panel.MeasureResult.Get<UiText>().Text = text;
        if (state.ExitAfter == null || probe is not { Stage: FrameTimeProbeStage.Done or FrameTimeProbeStage.Cancelled }) return;
        App.Log.LogInformation("Measure: {Result}", probe.Result?.ToString() ?? text);
        App.RequestExit();
    }
}
