using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Transforms;

/// <summary>
/// M16 phase 2 in the 3D sandbox: a crowd of animated robots for GPU skinning. G spawns or removes the crowd (300 robots
/// by default, each playing one of the robot's clips from its own start time), K switches the skinning between GPU and
/// CPU, so the frame time of the same crowd can be compared.
/// </summary>
/// <remarks>
/// Flags: <c>--crowd N</c> starts with N robots (and G toggles N), <c>--skinning cpu|gpu</c> picks the skinning path
/// (<see cref="Animators.Skinning"/>, GPU by default). With <c>--bench</c> the frame-time log (ShadowsAndInstancing.cs)
/// includes how many robots skinned on each path.
/// </remarks>
internal static class Crowd
{
    public static void Add(App app, string[] args)
    {
        var state = new CrowdState { Count = 300 };
        var at = Array.IndexOf(args, "--crowd");
        var spawn = false;
        if (at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], CultureInfo.InvariantCulture, out var count) && count > 0)
            (state.Count, spawn) = (count, true);
        var skinningAt = Array.IndexOf(args, "--skinning");
        if (skinningAt >= 0 && skinningAt + 1 < args.Length)
            app.Resources.Get<Animators>().Skinning = args[skinningAt + 1].Equals("cpu", StringComparison.OrdinalIgnoreCase) ? SkinningMode.Cpu : SkinningMode.Gpu;
        app.OnStartup(a =>
        {
            if (spawn) state.Spawn(a);
        });
        app.AddSystem(Phase.Update, new CrowdToggleSystem(app, state));
    }

    /// <summary>Marks a crowd robot, so G can remove them all.</summary>
    internal struct CrowdMember : IComponent;

    internal sealed class CrowdState
    {
        public int Count;
        public bool Spawned;

        /// <summary>A grid of robots behind the field (z -16 and further), facing the camera's start, each on its own clip and time.</summary>
        public void Spawn(App app)
        {
            var models = app.Resources.Get<Models>();
            Model model;
            ModelAnimations clips;
            try
            {
                model = models.Load("robot.glb");
                clips = models.LoadAnimations("robot.glb");
            }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
            {
                app.Log.LogWarning("No crowd: {Message}", e.Message);
                return;
            }
            // Every 5th robot uses the toon surface shader (the built-in vertex shader), every 7th the bob shader with its
            // own .vert: GPU skinning compiles skinned variants of both, and each shader's robots batch together.
            var shaders = app.Resources.Get<Shaders>();
            var toon = TryLoad(app, shaders, "toon.frag");
            var bob = TryLoad(app, shaders, "bob.frag");
            var names = new string[models.ClipCount(clips)];
            for (var i = 0; i < names.Length; i++) names[i] = models.ClipName(clips, i) ?? "";
            var rng = new Random(500);
            var columns = (int)MathF.Ceiling(MathF.Sqrt(Count * 2f));
            const float spacing = 1.1f;
            for (var i = 0; i < Count; i++)
            {
                var (row, column) = Math.DivRem(i, columns);
                var position = new Vector3((column - (columns - 1) / 2f) * spacing + (float)rng.NextDouble() * 0.3f, 0, -16f - row * spacing);
                var clip = names.Length > 0 ? names[i % names.Length] : null;
                var duration = names.Length > 0 ? models.ClipDuration(clips, i % names.Length) : 0f;
                var renderer = new ModelRenderer(model);
                if (i % 7 == 3 && bob.IsValid)
                {
                    renderer.Shader = bob;
                    renderer.Uniforms.Set("bob", 0.25f);
                }
                else if (i % 5 == 1 && toon.IsValid)
                {
                    renderer.Shader = toon;
                    renderer.Uniforms.Set("rimColor", new Color(255, 240, 180, 230));
                    renderer.Uniforms.Set("bands", 3f);
                }
                app.World.CreateEntity(
                    new Transform3D(position, Quaternion.CreateFromYawPitchRoll(0.4f + (float)rng.NextDouble() * 0.6f, 0, 0), new Vector3(0.3f)),
                    renderer,
                    new Animator(clips, clip) { Time = (float)rng.NextDouble() * duration },
                    new CrowdMember());
            }
            // A floor under the crowd (it stands beyond the physics ground), so its animated shadows have somewhere to fall.
            var rows = (Count + columns - 1) / columns;
            var size = new Vector3(columns * spacing + 2f, 0.1f, rows * spacing + 2f);
            app.World.CreateEntity(new Transform3D(new Vector3(0, -0.06f, -16f - (rows - 1) * spacing / 2), Quaternion.Identity, size),
                new MeshRenderer(app.Resources.Get<Meshes>().Cube(1f), new Material(new Color(150, 152, 158))), new CrowdMember());
            Spawned = true;
            app.Log.LogInformation("crowd: {Count} robots, {Skinning} skinning", Count, app.Resources.Get<Animators>().Skinning);
        }

        private static Shader TryLoad(App app, Shaders shaders, string path)
        {
            try
            {
                return shaders.LoadSurface(path);
            }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
            {
                app.Log.LogWarning("Crowd shader {Path}: {Message}", path, e.Message);
                return default;
            }
        }

        public void Despawn(App app)
        {
            var buffer = app.World.CreateCommandBuffer();
            foreach (var chunk in app.World.Query<CrowdMember>().Chunks)
                foreach (var entity in chunk.Entities)
                    buffer.DeleteEntity(entity.Id);
            buffer.Playback();
            Spawned = false;
        }
    }

    /// <summary>G spawns or removes the crowd, K switches GPU/CPU skinning.</summary>
    private sealed class CrowdToggleSystem(App a, CrowdState state) : GameSystem
    {
        protected override void OnUpdate()
        {
            var devices = a.Resources.Get<InputDevices>();
            if (devices.WasKeyPressed(Key.G))
            {
                if (state.Spawned) state.Despawn(a);
                else state.Spawn(a);
            }
            if (devices.WasKeyPressed(Key.K))
            {
                var animators = a.Resources.Get<Animators>();
                animators.Skinning = animators.Skinning == SkinningMode.Gpu ? SkinningMode.Cpu : SkinningMode.Gpu;
                a.Log.LogInformation("skinning: {Skinning}", animators.Skinning);
            }
        }
    }
}
