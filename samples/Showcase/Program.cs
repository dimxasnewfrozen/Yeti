using System.Globalization;
using Microsoft.Extensions.Logging;
using Showcase;
using Yeti;
using Yeti.Client;
using Yeti.Graphics;

// The M22 showcase (working title "Valley", docs/design/advanced-visuals.md D5): a procedural valley with huts, a stream,
// trees and a row of material spheres, lit by PBR and image-based lighting with a reflection probe, from night to dawn.
// It grows with each M22 step; every feature it shows has a toggle in the panel.
//
//   (no flags)               fly: hold the right mouse button to look, WASD move, Q/E down/up, Shift fast; Tab walks
//                            on the ground; F1 hides the panel; the time slider runs from night (21:00) to morning (9:00)
//   --hour H                 start at hour H (default 7.5: just after sunrise)
//   --view huts|valley|meadow|spheres|sunrise  the starting viewpoint (default huts; spheres: the material spheres and the stream;
//                            sunrise: east into the low sun)
//   --classic                start with Lighting.Model = Classic
//   --dof                    start with depth of field on (auto focus)
//   --cpu-foliage, --no-hiz  start with foliage on the CPU, or the GPU's Hi-Z occlusion culling off (A/B comparisons)
//   --meshlets on|off        start with GPU meshlets on native Vulkan (default off, the engine's default; they're built at
//                            load either way, so the panel's toggle switches them live)
//   --rt on|off|LIST         ray tracing on native Vulkan with ray queries (M23b B2; default off, the engine's default):
//                            on traces shadows, ambient occlusion, reflections and global illumination; LIST picks some
//                            (shadows,ao,reflections,gi; gi: M23b B3a's probe volume);
//                            each falls back to its raster feature elsewhere. The panel toggles them (where supported)
//   --vrs on|off             variable-rate shading on native Vulkan (M23b B4; default off, the engine's default): the
//                            rate image from contrast, motion and the mist, the sky and particles at 2x2. The panel
//                            toggles it (where supported); YETI_DEBUG_VRS_VIEW=1 tints the tiles by their rate
//   --fireflies N            light N fireflies (0..1000, default 600)
//   --no-clustered           start with clustered lighting off (the uniform path: 8 point lights per camera)
//   --heatmap                start with the light clusters' heat map on
//   --fog on|off             start with volumetric fog (the valley mist, SDL3) on or off (default on)
//   --fog-density D          the mist's density at dawn, per meter (default 0.03)
//   --bench S                v-sync off; after 3 s, log the mean frame time over S seconds and exit (a rough A/B)
//   --taa on|off, --ssr on|off  start with temporal anti-aliasing or screen-space reflections off (default on; SDL3 only)
//   --pan R                  turn the camera at R radians per second (a moving capture, to check for ghosting)
//   --no-panel               start with the panel hidden (F1 shows it)
//   --frame-times N          v-sync off; logs the median frame time of N frames (after 120 to settle) and exits
//   --rain                   start with rain (GPU particles)
//   --tour                   play the guided tour (night to dawn, about 70 s; the panel's Play button does the same)
//   --measure F              v-sync off; measure feature F with the A/B probe (D-076 D4), log it and exit: its GPU time
//                            on native Vulkan (M23b B6: the feature's passes, its fallback's and the camera pass where
//                            the cost sits there), its frame time delta elsewhere:
//                            taa, ssr, ao, bloom, dof, exposure, ibl, probe, clustered, gpu-foliage, hiz, rain, pbr, fog,
//                            meshlets, rt-shadows, rt-ao, rt-reflections, rt-gi (M23b B2, B3a: against their raster
//                            fallbacks), vrs (M23b B4: against full-rate shading), gpu-particles (M23b B6: against the CPU)
//   --golden night|dawn|rain a fixed golden shot: sets the hour, view, weather and fireflies, hides the panel, and saves
//                            showcase-<name>.png at a fixed frame with a fixed frame time, then exits
//   --record DIR             play the tour and save every frame as DIR/frame_00000.png.., then exit (for a video; set
//                            YETI_DEBUG_FIXED_DELTA, e.g. 0.0333333 for 30 fps, so frames step evenly however slow the save is)
//   --smoke N                save showcase-smoke.png after N seconds and exit
//   --smoke-frames N         save showcase-smoke.png at frame N with a fixed frame time (golden screenshots) and exit
//   --backend vulkan|sdl3|raylib  the client backend; default: the engine's (native Vulkan on Windows and Linux, SDL3 on
//                            macOS; raylib lacks most of the showcase's features)
//   --window WxH, --msaa N   the window's size and multisampling (samples/Shared/WindowArgs.cs)
var options = ShowcaseOptions.Parse(args);
var screenshot = "showcase-smoke.png";
if (options.Golden is { } preset)
{
    // A golden shot: the preset's scene, no panel, and --smoke-frames at the preset's frame.
    (options.Hour, options.View, options.Rain, options.Fireflies, options.NoPanel) = (preset.Hour, preset.View, preset.Rain, preset.Fireflies, true);
    if (!args.Contains(Yeti.Samples.SmokeFrames.Flag)) args = [.. args, Yeti.Samples.SmokeFrames.Flag, preset.Frames.ToString(CultureInfo.InvariantCulture)];
    screenshot = preset.Screenshot;
}
var app = new App(new AppConfig { Name = "Showcase" });
var golden = args.Contains(Yeti.Samples.SmokeFrames.Flag);

// The player's graphics settings (the panel's quality row); goldens ignore them.
if (!golden)
    app.AddPlugin(new GraphicsSettingsPlugin());
var config = new WindowConfig { Width = 1280, Height = 720, Title = "Yeti: Showcase" };
if (options.FrameTimes > 0 || options.Measure != null) config = config with { VSync = false, TargetFps = 0 };
if (options.Bench > 0) config = config with { VSync = false, TargetFps = 0 };
// GPU meshlets (native Vulkan, opt-in in the engine; --meshlets on draws them): built at mesh upload either way
// (BuildWhileOff, M23b B6), so the panel's toggle switches them live.
app.Resources.Insert(new MeshletRendering { Mode = options.Meshlets ? MeshletRenderingMode.Auto : MeshletRenderingMode.Off, BuildWhileOff = true });
// M23b B2: ray-traced shadows, occlusion and reflections (off unless --rt; the panel's toggles switch them live).
var rayTracing = app.Resources.Insert(new RayTracing());
Showcase.Panel.ApplyRayTracing(rayTracing, options.RtShadows, options.RtAo, options.RtReflections, options.RtGi);
// M23b B4: variable-rate shading (off unless --vrs on; the panel's toggle switches it live).
app.Resources.Insert(new VariableRateShading { Mode = options.Vrs ? VariableRateShadingMode.On : VariableRateShadingMode.Off });
app.AddPlugin(new ClientPlugin(Yeti.Samples.WindowArgs.Apply(config, args)))
    .AddPlugin(new Yeti.UI.Settings.SettingsMenuPlugin());

Valley.Add(app, options);
FlyCamera.Add(app, options);
Lights.Add(app, options); // M22 S5: lanterns, embers and fireflies
Mist.Add(app, options); // M22 S8: volumetric fog
Effects.Add(app, options); // M22 S9: the campfire's GPU particles and rain
Panel.Add(app, options, settingsMenu: !golden);
Measure.Add(app, options); // M22 S9: the A/B probe (the panel's Measure row, --measure); GPU time on native (M23b B6)
Costs.Add(app); // M23b B6: each feature's GPU time beside its toggle, and the GPU frame
var tour = app.Resources.Insert(new TourState());
if (options.Tour) tour.Start();
app.AddSystem(Phase.Update, new TourSystem(tour, app.Resources.Get<CameraState>(), app.Resources.Get<PanelState>(),
    app.Resources.Get<Yeti.Terrains.TerrainQueries>()), SystemOrder.Late + 1);

if (options.Record is { } recordDir)
{
    // A frame sequence of the tour (encode it with ffmpeg); the panel stays hidden while the tour plays.
    Directory.CreateDirectory(recordDir);
    var window = app.Resources.Get<Window>();
    var (recorded, started) = (0, false);
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (tour.Playing) started = true;
        else if (started) { app.RequestExit(); return; }
        window.Screenshot(Path.Combine(recordDir, string.Create(CultureInfo.InvariantCulture, $"frame_{recorded++:D5}.png")));
    }), SystemOrder.Late + 2);
}
else if (options.FrameTimes > 0)
{
    // A frame-time probe (the D-076 D4 "frame time delta": SDL_gpu has no GPU timestamps): the median of N frames.
    var times = new List<double>();
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.Frame > 120) times.Add(app.Time.RealDelta * 1000.0);
        if (times.Count < options.FrameTimes) return;
        times.Sort();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"frame time: median {times[times.Count / 2]:F3} ms over {times.Count} frames"));
        app.RequestExit();
    }));
}
else if (!Yeti.Samples.SmokeFrames.Add(app, args, screenshot) && options.Smoke > 0)
{
    var window = app.Resources.Get<Window>();
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < options.Smoke) return;
        window.Screenshot("showcase-smoke.png");
        app.RequestExit();
    }));
}
if (options.Bench > 0)
{
    var log = app.Log;
    var (frames, start) = (0, -1.0);
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        var now = app.Time.RealElapsed;
        if (now < 3) return;
        if (start < 0) start = now;
        frames++;
        if (now - start < options.Bench) return;
        log.LogInformation("Bench: {Frames} frames in {Seconds:F1} s, mean frame time {Ms:F2} ms", frames, now - start, (now - start) * 1000 / frames);
        app.RequestExit();
    }));
}
app.Run();

namespace Showcase
{
    /// <summary>The showcase's command-line flags.</summary>
    internal sealed class ShowcaseOptions
    {
        public float Hour = 7.5f;
        public string View = "huts";
        public double Smoke = -1;
        public bool Classic;
        public bool Dof;
        public bool CpuFoliage;
        public bool NoHiZ;
        public bool Meshlets;
        public bool RtShadows, RtAo, RtReflections, RtGi;
        public bool Vrs;
        public int Fireflies = 600;
        public bool NoClustered;
        public bool Heatmap;
        public double Bench = -1;
        public bool Taa = true, Ssr = true, NoPanel;
        public float Pan;
        public int FrameTimes;
        public bool Fog = true;
        public float FogDensity = 0.03f;
        public bool Rain, Tour;
        public string? Record;
        public string? Measure;
        public GoldenPreset? Golden;

        public static ShowcaseOptions Parse(string[] args)
        {
            string? After(string flag) => Array.IndexOf(args, flag) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
            return new ShowcaseOptions
            {
                Hour = After("--hour") is { } h ? float.Parse(h, CultureInfo.InvariantCulture) : 7.5f,
                View = After("--view") ?? "huts",
                Smoke = After("--smoke") is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : -1,
                Classic = args.Contains("--classic"),
                Dof = args.Contains("--dof"),
                CpuFoliage = args.Contains("--cpu-foliage"),
                NoHiZ = args.Contains("--no-hiz"),
                Meshlets = After("--meshlets") == "on",
                RtShadows = Rt(After("--rt"), "shadow"),
                RtAo = Rt(After("--rt"), "ao"),
                RtReflections = Rt(After("--rt"), "reflection"),
                RtGi = RtWord(After("--rt"), "gi"),
                Vrs = After("--vrs") == "on",
                Fireflies = After("--fireflies") is { } f ? int.Parse(f, CultureInfo.InvariantCulture) : 600,
                NoClustered = args.Contains("--no-clustered"),
                Heatmap = args.Contains("--heatmap"),
                Bench = After("--bench") is { } b ? double.Parse(b, CultureInfo.InvariantCulture) : -1,
                Taa = After("--taa") != "off",
                Ssr = After("--ssr") != "off",
                NoPanel = args.Contains("--no-panel"),
                Pan = After("--pan") is { } pan ? float.Parse(pan, CultureInfo.InvariantCulture) : 0f,
                FrameTimes = After("--frame-times") is { } n ? int.Parse(n, CultureInfo.InvariantCulture) : 0,
                Fog = After("--fog") != "off",
                FogDensity = After("--fog-density") is { } d ? float.Parse(d, CultureInfo.InvariantCulture) : 0.03f,
                Rain = args.Contains("--rain"),
                Tour = args.Contains("--tour") || args.Contains("--record"),
                Record = After("--record"),
                Measure = After("--measure"),
                Golden = After("--golden") is { } g ? GoldenPreset.Parse(g) : null,
            };
        }

        /// <summary>Whether --rt's value turns on the effect named <paramref name="name"/> (on: all; off or none: none).</summary>
        private static bool Rt(string? value, string name) =>
            value != null && value != "off" && (value == "on" || value.Contains(name, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether --rt's value turns on the effect named exactly <paramref name="name"/> in its list (on: all).</summary>
        private static bool RtWord(string? value, string name) =>
            value != null && (value == "on" || value.Split(',').Any(part => part.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)));
    }
}
