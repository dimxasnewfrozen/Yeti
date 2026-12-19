using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Transforms;

/// <summary>
/// M16 in the 3D sandbox (client only): a field of 5,000 swaying blocks (MeshRenderer entities on layer 5, drawn by
/// automatic instancing, with a custom surface shader whose vertex shader also drives their shadows), and the keys for
/// it. F3 shows or hides the field, F4 turns instancing on and off, F10 tints the sun's shadow cascades.
/// </summary>
/// <remarks>
/// Flags: <c>--field</c> starts with the field shown, <c>--no-instancing</c> with instancing off, <c>--cascade-debug</c>
/// with the cascade tint on, <c>--cascades N</c> overrides the sun's cascade count, <c>--bench</c> turns vsync off and logs the average frame time (between second 1 and the
/// smoke screenshot) with the draw counts.
/// </remarks>
internal static class ShadowsAndInstancing
{
    public const int FieldLayer = 5;
    public const int FieldCount = 5000;

    public static void Add(App app, string[] args)
    {
        var state = new FieldState
        {
            Visible = args.Contains("--field"),
            Bench = args.Contains("--bench"),
        };
        // --bench-until S (M18): measure from second 1 to second S instead of 2.9, for small differences (SSAO's cost).
        var untilAt = Array.IndexOf(args, "--bench-until");
        if (untilAt >= 0 && untilAt + 1 < args.Length) state.BenchUntil = double.Parse(args[untilAt + 1], CultureInfo.InvariantCulture);
        if (args.Contains("--no-instancing")) app.Resources.Get<Instancing>().Enabled = false;
        if (args.Contains("--cascade-debug"))
            app.OnStartup(a =>
            {
                var lighting = a.Resources.Get<Lighting>();
                lighting.Shadows = lighting.Shadows with { DebugCascades = true };
            });
        var cascadesAt = Array.IndexOf(args, "--cascades");
        if (cascadesAt >= 0 && cascadesAt + 1 < args.Length && int.TryParse(args[cascadesAt + 1], CultureInfo.InvariantCulture, out var cascades))
            app.OnStartup(a =>
            {
                var lighting = a.Resources.Get<Lighting>();
                lighting.Shadows = lighting.Shadows with { Cascades = cascades, Resolution = cascades == 1 ? 2048 : 1024 };
            });
        app.OnStartup(a => Setup(a, state));
        app.AddSystem(Phase.Update, new FieldToggleSystem(a: app, state));
    }

    private static void Setup(App app, FieldState state)
    {
        if (state.Bench) app.Resources.Get<Window>().VSync = false;
        var meshes = app.Resources.Get<Meshes>();
        var material = new Material(Color.White);
        try
        {
            material.Shader = app.Resources.Get<Shaders>().LoadSurface("grass.frag"); // with grass.vert next to it
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            app.Log.LogWarning("No grass shader, the field uses the default one: {Message}", e.Message);
        }
        material.Uniforms.Set("sway", 0.12f);
        // A post beside the warm point light (Program.cs), so its point-light shadow shows: a long one, radiating away.
        app.World.CreateEntity(new Transform3D(new Vector3(-3.5f, 1f, 5f), Quaternion.Identity, new Vector3(0.3f, 2f, 0.3f)),
            new MeshRenderer(meshes.Cube(1f), new Material(new Color(235, 235, 240))));

        // A band of ground behind the pyramid, x -14..14, z -14..-5: 100 x 50 blocks with seeded jitter, heights and greens.
        var cube = meshes.Cube(1f);
        var rng = new Random(16);
        const int columns = 100, rows = FieldCount / columns;
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < columns; c++)
            {
                var x = -14f + 28f * (c + (float)rng.NextDouble()) / columns;
                var z = -14f + 9f * (r + (float)rng.NextDouble()) / rows;
                var height = 0.15f + 0.55f * (float)rng.NextDouble();
                var width = 0.08f + 0.08f * (float)rng.NextDouble();
                var green = (byte)(120 + rng.Next(110));
                var tint = new Color((byte)(40 + rng.Next(70)), green, (byte)(30 + rng.Next(40)));
                app.World.CreateEntity(
                    new Transform3D(new Vector3(x, height / 2, z), Quaternion.CreateFromYawPitchRoll((float)rng.NextDouble() * MathF.Tau, 0, 0), new Vector3(width, height, width)),
                    new MeshRenderer(cube, material with { Albedo = tint }),
                    new DrawOrder { Layer = FieldLayer });
            }
        state.ApplyVisibility(app.World);
    }

    internal sealed class FieldState
    {
        public bool Visible, Bench;
        public double BenchUntil = 2.9;

        /// <summary>Shows or hides the field by the main (window) camera's layer mask; the minimap never shows it.</summary>
        public void ApplyVisibility(World world)
        {
            foreach (var chunk in world.Query<Camera3D>().Chunks)
                foreach (ref var camera in chunk.Span1)
                {
                    if (camera.Target.IsValid) camera.LayerMask &= ~(1u << FieldLayer);
                    else if (Visible) camera.LayerMask |= 1u << FieldLayer;
                    else camera.LayerMask &= ~(1u << FieldLayer);
                }
        }
    }

    /// <summary>F3 field, F4 instancing, F10 cascade tint; with --bench, the frame-time log.</summary>
    private sealed class FieldToggleSystem(App a, FieldState state) : GameSystem
    {
        private double _sum;
        private int _frames;
        private bool _logged;

        protected override void OnUpdate()
        {
            var devices = a.Resources.Get<InputDevices>();
            if (devices.WasKeyPressed(Key.F3))
            {
                state.Visible = !state.Visible;
                state.ApplyVisibility(World);
            }
            if (devices.WasKeyPressed(Key.F4))
            {
                var instancing = a.Resources.Get<Instancing>();
                instancing.Enabled = !instancing.Enabled;
            }
            if (devices.WasKeyPressed(Key.F10))
            {
                var lighting = a.Resources.Get<Lighting>();
                lighting.Shadows = lighting.Shadows with { DebugCascades = !lighting.Shadows.DebugCascades };
            }
            if (!state.Bench || _logged) return;
            var t = a.Time.RealElapsed;
            if (t < 1.0) return;
            _sum += a.Time.RealDelta;
            _frames++;
            if (t < state.BenchUntil) return;
            _logged = true;
            var stats = a.Resources.Get<RenderStats>();
            var animators = a.Resources.Get<Animators>();
            var ms = _sum / _frames * 1000.0;
            a.Log.LogInformation(
                "bench: field {Field}, instancing {Instancing}, skinning {Skinning} ({Gpu} GPU, {Cpu} CPU animated): {Ms} ms/frame ({Fps} FPS) over {Frames} frames; last frame {Draws} draw calls ({Mesh} single, {Instanced} instanced with {Instances} instances), {Passes} shadow tiles",
                state.Visible ? "on" : "off", a.Resources.Get<Instancing>().Enabled ? "on" : "off",
                animators.Skinning, animators.GpuSkinnedCount, animators.CpuSkinnedCount,
                ms.ToString("F2", CultureInfo.InvariantCulture), (1000.0 / ms).ToString("F0", CultureInfo.InvariantCulture), _frames,
                stats.DrawCalls, stats.MeshDraws, stats.InstancedDraws, stats.Instances, stats.ShadowPasses);
        }
    }
}
