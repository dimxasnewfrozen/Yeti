using System.Globalization;
using Microsoft.Extensions.Logging;
using Wildwood;
using Wildwood.Client;
using Yeti;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Transforms;

// Wildwood: a short third-person hunt. Follow a stag's tracks through a sunlit old forest to a clearing and take it with
// the bow. Gameplay is Wildwood.Shared (headless); this adds what a player sees, hears and presses.
//
//   (no flags)               play: WASD, Shift, right mouse (raise the bow, look), left mouse (draw, release), R at the end
//   --smoke-flow             the autopilot plays the hunt to "The End" (no coordinates: it follows the tracks by
//                            component) and saves wildwood-flow-*.png on the way; exits 1 if it doesn't finish
//   --smoke N                save wildwood-smoke.png after N seconds and exit
//   --smoke-frames N         save wildwood-smoke.png at frame N with a fixed frame time and exit
//   --view hunter|stag|aim   a close look at the hunter, the stag, or the hunter drawing the bow (--view-distance D)
//   --cpu-skinning           skin the characters on the CPU (an A/B check of the GPU path)
//   --bench                  with --smoke N: log the mean frame time and draw counts
//   --no-woods, --no-undergrowth, --no-mist   leave a part of the look out (A/B checks)
//   --build-world <dir>      the code tool: regenerate the terrain, woods, tree models, sounds, prefabs, data assets and
//                            level into <dir> (the editor owns them afterwards)
//   --editor                 (Debug) open the level in the editor
//
//   The developer panel (F1, README "Developer panel"); these work without opening it:
//   --panel                  start with the panel open
//   --hour H                 the time of day (the level's clock says 8.25)
//   --rt on|off|LIST         ray tracing on native Vulkan: on for all of it, or some of shadows,ao,reflections,gi
//   --vrs on|off, --meshlets on|off   variable-rate shading, GPU meshlets (native Vulkan)
//   --pan R                  turn the camera at R radians per second (a moving capture, to check for ghosting)
//   --measure F              v-sync off; measure feature F against its fallback, log it and exit (Features.cs has the names)
//   --frame-times N          v-sync off; log the median time of N frames (after 120 to settle) and exit
//   --golden path|clearing|night|rain   save wildwood-NAME.png, a fixed shot (assets/goldens), at frame 240 with a fixed
//                            frame time, and exit (--smoke-frames N: at another frame)
//
//   --backend vulkan|sdl3|raylib, --window WxH, --msaa N   (samples/Shared/WindowArgs.cs)
string? After(string flag) => Array.IndexOf(args, flag) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
var buildWorld = After("--build-world");
var smokeFlow = args.Contains("--smoke-flow");
var smoke = After("--smoke") is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : -1;
var dev = DevOptions.Parse(args);
var screenshot = "wildwood-smoke.png";
if (dev.Golden != null)
{
    screenshot = $"wildwood-{dev.Golden}.png";
    if (!args.Contains(Yeti.Samples.SmokeFrames.Flag)) args = [.. args, Yeti.Samples.SmokeFrames.Flag, DevOptions.GoldenFrames.ToString(CultureInfo.InvariantCulture)];
}
#if DEBUG
var editor = args.Contains("--editor");
#else
var editor = false;
#endif

var app = new App(new AppConfig { Name = "Wildwood" });
var golden = args.Contains(Yeti.Samples.SmokeFrames.Flag);
if (!golden && !smokeFlow) app.AddPlugin(new GraphicsSettingsPlugin());
var config = Yeti.Samples.WindowArgs.Apply(new WindowConfig { Width = 1280, Height = 720, Title = "Wildwood" }, args);
if (dev.FrameTimes > 0 || dev.Measure != null) config = config with { VSync = false, TargetFps = 0 };
if (dev.BuildMeshlets) app.Resources.Insert(new MeshletRendering { BuildWhileOff = true }); // made when the meshes load; drawing them stays off
app.AddPlugin(new ClientPlugin(config))
    .AddPlugin(new HuntPlugin(new HuntConfig { LoadScene = buildWorld == null && !editor, Autopilot = smokeFlow }));
#if DEBUG
app.AddPlugin(new Yeti.Editor.EditorPlugin(new Yeti.Editor.EditorConfig
{
    ScenePath = HuntPlugin.MainScene,
    Overlay = new Yeti.Editor.DebugOverlayConfig { ToggleKey = Yeti.Input.Key.F3 }, // F1 is the developer panel
}));
#endif

if (buildWorld != null)
{
    app.OnStartup(a =>
    {
        WorldBuilder.Build(a, buildWorld);
        a.RequestExit();
    });
    app.Run();
    return;
}

if (args.Contains("--cpu-skinning")) app.Resources.Get<Animators>().Skinning = SkinningMode.Cpu; // an A/B check of the skinning path
var state = app.Resources.Insert(new ClientState
{
    Scripted = smokeFlow, View = After("--view"),
    ViewDistance = After("--view-distance") is { } vd ? float.Parse(vd, CultureInfo.InvariantCulture) : 0f,
    NoWoods = args.Contains("--no-woods"), NoUndergrowth = args.Contains("--no-undergrowth"),
});
var devState = DevTools.Add(app, dev, config.Backend?.Name);
if (args.Contains("--no-mist")) devState.Look[Feature.Mist] = false;
if (dev.Golden != null) Golden.Add(app, state, dev.Golden);
var hunt = app.Resources.Get<HuntState>();
Look.Add(app, state);
CameraControl.Add(app, state);
Controls.Add(app, state);
app.AddSystem(Phase.Update, new HudSystem(hunt, state, app.Resources.Get<Draw>(), app.Resources.Get<Window>()), SystemOrder.Late + 60);
app.AddSystem(Phase.Update, new HuntSoundsSystem(hunt, state), SystemOrder.Late + 40);
if (smokeFlow) SmokeFlow.Add(app, hunt);
app.OnStartup(a =>
{
#if DEBUG
    if (editor) a.Resources.Get<Yeti.Editor.EditorState>().OpenScene(HuntPlugin.MainScene);
#endif
    if (args.Contains("--clips"))
    {
        // The clip names an animation graph can use, for each animated model.
        var models = a.Resources.Get<Models>();
        foreach (var path in (string[])["models/quaternius/hunter.glb", "models/quaternius/stag.glb"])
        {
            var clips = models.LoadAnimations(path);
            for (var i = 0; i < models.ClipCount(clips); i++)
                a.Log.LogInformation("{Model} clip {Index}: {Name} ({Seconds:F2} s)", path, i, models.ClipName(clips, i), models.ClipDuration(clips, i));
        }
    }
});
if (args.Contains("--clips"))
{
    var logged = false;
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (logged && hunt.Creature.IsAlive && app.Time.Frame % 30 == 0)
            app.Log.LogInformation("stag: mood {Mood}, graph state {State} at {Time:F2}, animator clip {Clip}", hunt.Creature.Get<Creature>().Mood,
                hunt.Creature.Get<AnimationGraphPlayer>().State, hunt.Creature.Get<AnimationGraphPlayer>().NormalizedTime, hunt.Creature.Get<Animator>().Clip);
        if (logged || app.Time.RealElapsed < 3 || !hunt.Hunter.IsAlive) return;
        logged = true;
        var animator = hunt.Hunter.Get<Animator>();
        if (hunt.Creature.IsAlive) hunt.Creature.Get<Health>().Current = 0f; // --clips also fells the stag at 3 s (a check of its fall)
        app.Log.LogInformation("hunter animator: clip {Clip} t {Time} playing {Playing}, graph state {State}, bones {Bones}", animator.Clip, animator.Time, animator.Playing,
            hunt.Hunter.Get<AnimationGraphPlayer>().State, app.Resources.Get<Animators>().BoneCount(hunt.Hunter));
    }), SystemOrder.Late + 20);
}
if (!Yeti.Samples.SmokeFrames.Add(app, args, screenshot) && smoke > 0)
{
    var window = app.Resources.Get<Window>();
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < smoke) return;
        window.Screenshot("wildwood-smoke.png");
        app.RequestExit();
    }));
}
if (args.Contains("--bench"))
{
    // With --smoke N: the mean frame time from second 2 on, the last frame's draw counts, and the costliest systems.
    var (sum, frames) = (0.0, 0);
    app.Profiler.Enabled = true;
    app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
    {
        if (app.Time.RealElapsed < 2) return;
        sum += app.Time.RealDelta;
        if (++frames % 30 != 0 && app.Time.RealElapsed < smoke - 0.1) return;
        var stats = app.Resources.Get<RenderStats>();
        app.Log.LogInformation("bench: {Ms:F2} ms/frame over {Frames} frames; {Draws} mesh draws, {Instanced} instanced draws, {Instances} instances, {Shadows} shadow passes",
            sum / frames * 1000, frames, stats.MeshDraws, stats.InstancedDraws, stats.Instances, stats.ShadowPasses);
        var profiler = app.Profiler;
        var top = Enumerable.Range(0, profiler.MarkerCount).Select(m => (Name: profiler.GetName(m), profiler.GetStats(m).Average))
            .Where(m => m.Name.Length > 0).OrderByDescending(m => m.Average).Take(10);
        app.Log.LogInformation("bench: costliest: {Top}", string.Join(", ", top.Select(m => $"{m.Name} {m.Average:F2}")));
    }), SystemOrder.Late + 300);
}
app.Run();

namespace Wildwood.Client
{
    /// <summary>
    /// <c>--smoke-flow</c>: the autopilot (Wildwood.Shared) plays the hunt; this saves a screenshot at each beat (the forest
    /// path, the clearing, a full draw, the fallen stag, the end), prints PASS or FAIL per beat, and exits 0 when the hunt reaches "The
    /// End" within <see cref="TimeoutSeconds"/> of game time, 1 otherwise.
    /// </summary>
    internal static class SmokeFlow
    {
        public const float TimeoutSeconds = 360f;

        public static void Add(App app, HuntState hunt)
        {
            var window = app.Resources.Get<Window>();
            var taken = new bool[5];
            app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
            {
                void Shot(int i, string name)
                {
                    if (taken[i]) return;
                    taken[i] = true;
                    window.Screenshot($"wildwood-flow-{i + 1}-{name}.png");
                    app.Log.LogInformation("smoke-flow PASS {Beat} at {Seconds:F1} s ({Phase})", name, hunt.Elapsed, hunt.Phase);
                }
                var drawn = hunt.Hunter.IsAlive && hunt.Hunter.TryGet<Hunter>(out var h) ? h.Draw : 0f;
                if (hunt.Phase == HuntPhase.Tracking && hunt.Elapsed > 14f) Shot(0, "path");
                if (hunt.Phase == HuntPhase.Stalking && hunt.PhaseTime > 1.5f) Shot(1, "clearing");
                if (hunt.Phase <= HuntPhase.Stalking && drawn > 0.9f && !taken[2] && hunt.Creature.IsAlive)
                {
                    var eye = app.Resources.Get<ClientState>().Camera;
                    var to = hunt.Creature.WorldPosition() + new System.Numerics.Vector3(0, 1.1f, 0) - eye.WorldPosition();
                    var forward = System.Numerics.Vector3.Transform(-System.Numerics.Vector3.UnitZ, eye.Get<Yeti.Transforms.Transform3D>().Rotation);
                    app.Log.LogInformation("smoke-flow: aiming at the stag {Distance:F1} m away, {Angle:F1} degrees off the view's centre",
                        to.Length(), MathF.Acos(Math.Clamp(System.Numerics.Vector3.Dot(System.Numerics.Vector3.Normalize(to), forward), -1f, 1f)) * 180f / MathF.PI);
                }
                if (hunt.Phase <= HuntPhase.Stalking && drawn > 0.9f) Shot(2, "aim");
                if (hunt.Phase == HuntPhase.Fallen && hunt.PhaseTime > 2.5f) Shot(3, "fallen");
                if (hunt.Phase == HuntPhase.End && hunt.PhaseTime > 1.6f)
                {
                    Shot(4, "end");
                    var missing = Array.IndexOf(taken, false);
                    app.Log.LogInformation("smoke-flow {Result}: the hunt ended after {Seconds:F1} s of game time, {Shots} arrows, {Missing}",
                        missing < 0 ? "PASS" : "FAIL", hunt.Elapsed, hunt.Hunter.IsAlive ? hunt.Hunter.Get<Hunter>().Shots : 0,
                        missing < 0 ? "all five shots saved" : $"no shot {missing + 1}");
                    Environment.ExitCode = missing < 0 ? 0 : 1;
                    app.RequestExit();
                }
                else if (hunt.Elapsed > TimeoutSeconds)
                {
                    app.Log.LogError("smoke-flow FAIL: no end after {Seconds} s (phase {Phase}, next track {Track})", TimeoutSeconds, hunt.Phase,
                        hunt.NextTrack.IsAlive && hunt.NextTrack.TryGet<Track>(out var t) ? t.Order : -1);
                    window.Screenshot("wildwood-flow-fail.png");
                    Environment.ExitCode = 1;
                    app.RequestExit();
                }
            }), SystemOrder.Late + 200);
        }
    }
}
