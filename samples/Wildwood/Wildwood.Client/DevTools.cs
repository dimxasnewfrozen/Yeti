using System.Globalization;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;

namespace Wildwood.Client;

/// <summary>What the developer tools share: the options, the overrides, what this machine can run, and the measurement.</summary>
internal sealed class DevState(DevOptions options, string? backend)
{
    /// <summary>The command line.</summary>
    public readonly DevOptions Options = options;

    /// <summary>The overrides on the level's look.</summary>
    public readonly DevLook Look = new();

    /// <summary>The backend named on the command line, or null for the default.</summary>
    public readonly string? Backend = backend;

    /// <summary>Whether the panel is open: the mouse is the panel's, and the bow stays down.</summary>
    public bool Open = options.Panel;

    /// <summary>The probe that runs or ran last.</summary>
    public FrameTimeProbe? Probe;
}

/// <summary>
/// The developer tools: the panel (F1), the A/B probe and <c>--frame-times</c>. Until something is switched they change
/// nothing: the overrides are empty, and the panel's entities don't exist before it first opens.
/// </summary>
internal static class DevTools
{
    /// <summary>Adds the tools (before the look and the camera, which read <see cref="DevState"/>).</summary>
    public static DevState Add(App app, DevOptions options, string? backend)
    {
        var state = app.Resources.Insert(new DevState(options, backend));
        state.Look.Apply(options);
        app.AddPlugin(new FrameTimeProbePlugin()); // and GpuPassTimingsPlugin, for the panel's cells
        var toggle = app.Resources.Get<InputActions>().Button("wildwood.panel").Bind(Key.F1);
        app.AddSystem(Phase.Update, new DevPanelSystem(state, toggle), SystemOrder.Late + 80);
        app.AddSystem(Phase.Update, new MeasureSystem(state, app.Resources.Get<FrameTimeProbes>()), SystemOrder.Late + 85);
        app.AddSystem(Phase.Update, new DevLookSystem(state.Look), SystemOrder.Late + 90); // before the time of day (Late + 100)
        if (options.FrameTimes > 0) app.AddSystem(Phase.Update, FrameTimes(app, options.FrameTimes));
        return state;
    }

    /// <summary>Why a feature can't run here (the backend, the GPU or the quality tier), or null when it can.</summary>
    public static string? Missing(App app, DevState state, Feature feature)
    {
        // The engine doesn't say which backend it opened; what only native Vulkan has tells it from SDL3.
        var rayTracing = app.Resources.Get<RayTracing>().Supported;
        var shadingRate = app.Resources.Get<VariableRateShading>().Supported;
        var native = rayTracing || shadingRate || app.Resources.Get<GpuPassTimings>().Supported;
        var here = Features.Rows[(int)feature].Needs switch
        {
            Needs.Compute => state.Backend != "raylib",
            Needs.Native => native,
            Needs.RayTracing => rayTracing,
            Needs.ShadingRate => shadingRate,
            _ => true,
        };
        if (!here) return native ? "not on this GPU" : "not on this backend";
        if (feature == Feature.Meshlets && !state.Options.BuildMeshlets) return "start with --panel";
        var quality = app.Resources.Get<RenderQuality>();
        var allowed = feature switch
        {
            Feature.Taa => quality.Taa,
            Feature.Ssr => quality.Ssr,
            Feature.Occlusion => quality.Gtao,
            Feature.Bloom => quality.Bloom,
            Feature.DepthOfField => quality.DepthOfField,
            Feature.ContactShadows => quality.ContactShadows,
            Feature.Ibl => quality.Ibl,
            Feature.GpuFoliage or Feature.HiZ => quality.MaxGpuFoliageInstances > 0,
            _ => true,
        };
        return allowed ? null : "not at this quality tier";
    }

    /// <summary><c>--frame-times N</c>: the median of N frame times after 120 to settle, then exit.</summary>
    private static Yeti.Systems.ActionSystem FrameTimes(App app, int count)
    {
        var times = new List<double>(count);
        return new Yeti.Systems.ActionSystem(() =>
        {
            if (app.Time.Frame > 120) times.Add(app.Time.RealDelta * 1000.0);
            if (times.Count < count) return;
            times.Sort();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"frame time: median {times[times.Count / 2]:F3} ms over {times.Count} frames"));
            app.RequestExit();
        });
    }
}

/// <summary>
/// The A/B cost probe (<see cref="FrameTimeProbe"/>, D-076 D4, D-077 D9) on one feature: v-sync off, 120 frames to settle,
/// then six off/on pairs of 60-frame windows. On native Vulkan it is the GPU time of the feature's passes, its fallback's
/// and the camera pass where part of the cost sits there; elsewhere the whole frame's time. The panel's Measure row
/// starts it; <c>--measure F</c> starts it here, logs the result and exits.
/// </summary>
internal sealed class MeasureSystem(DevState state, FrameTimeProbes probes) : GameSystem
{
    private bool _started;

    /// <summary>A probe that switches <paramref name="feature"/>.</summary>
    public static FrameTimeProbe Probe(DevLook look, Feature feature)
    {
        var row = Features.Rows[(int)feature];
        return new(row.Id, () => look[feature], on => look[feature] = on) { Passes = row.ProbePasses };
    }

    protected override void OnUpdate()
    {
        if (state.Options.Measure is not { } feature || App.Time.Frame < 5) return; // the timings know the device after the first frames
        if (!_started)
        {
            _started = true;
            if (DevTools.Missing(App, state, feature) is { } missing)
            {
                App.Log.LogError("Measure: {Feature}: {Reason}", Features.Rows[(int)feature].Id, missing);
                Environment.ExitCode = 1;
                App.RequestExit();
                return;
            }
            state.Probe = Probe(state.Look, feature);
            probes.Start(state.Probe);
        }
        if (state.Probe is not { Running: false } probe) return;
        App.Log.LogInformation("Measure: {Result}", probe.Result?.ToString() ?? "cancelled");
        App.RequestExit();
    }
}
