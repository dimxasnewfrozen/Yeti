using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Wildwood.Client;

/// <summary>
/// The golden shots (<c>--golden NAME</c>): spawns <see cref="DevOptions.GoldenPath"/> beside the level and puts the
/// level's camera where its <see cref="GoldenShot"/> stands. Everything else about a shot (a campfire, the rain) is
/// content of its prefab. With <c>--smoke-frames</c>' fixed frame time the wind, the animations and the exposure are the
/// same in every run.
/// </summary>
internal static class Golden
{
    /// <summary>Spawns the shot named <paramref name="name"/> at startup, after the level.</summary>
    public static void Add(App app, ClientState state, string name) => app.OnStartup(a =>
    {
        var scenes = a.Resources.Get<Scenes>();
        var scene = scenes.Load(DevOptions.GoldenPath(name));
        scenes.SpawnAll(scene, a.World, new Entity[scenes.Get(scene).RootCount]);
        foreach (var chunk in a.World.Query<GoldenShot, Transform3D>().Chunks)
            if (chunk.Length > 0) state.Shot = chunk.Entities[0];
        var camera = default(Entity);
        foreach (var chunk in a.World.Query<HuntCamera, PostProcess, Sky>().Chunks)
            if (chunk.Length > 0) camera = chunk.Entities[0];
        if (!state.Shot.IsAlive || !camera.IsAlive) throw new InvalidDataException($"--golden {name}: no wildwood.golden-shot in {DevOptions.GoldenPath(name)}, or no camera in the level.");

        var shot = state.Shot.Get<GoldenShot>();
        camera.Get<PostProcess>().ScreenSpaceReflections.Enabled |= shot.Reflections;
        if (state.Shot.TryGet<Sky>(out var sky))
        {
            camera.Get<Sky>() = sky;
            state.Shot.Remove<Sky>(); // one sky in the world
        }
        if (shot.Hour is { } hour)
            foreach (var chunk in a.World.Query<TimeOfDay>().Chunks)
                foreach (ref var clock in chunk.Span1) clock.Hours = hour;
        foreach (var chunk in a.World.Query<ForestLook>().Chunks)
            foreach (ref var look in chunk.Span1)
            {
                (look.Shadows.DepthBias, look.Shadows.NormalBias) = (shot.ShadowDepthBias ?? look.Shadows.DepthBias, shot.ShadowNormalBias ?? look.Shadows.NormalBias);
                (look.HazeColor, look.HazeStart, look.HazeEnd) = (shot.HazeColor ?? look.HazeColor, shot.HazeStart ?? look.HazeStart, shot.HazeEnd ?? look.HazeEnd);
            }
        a.Log.LogInformation("Wildwood: golden shot {Name}", name);
    });
}
