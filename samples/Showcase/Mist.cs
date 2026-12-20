using System.Numerics;
using Yeti;
using Yeti.Atmosphere;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Showcase;

/// <summary>The valley mist's switch and density (the panel's "Volumetric fog" row and slider).</summary>
internal sealed class MistSettings
{
    /// <summary>Whether volumetric fog runs (SDL3; the distance fog otherwise).</summary>
    public bool Enabled = true;

    /// <summary>The height fog's density on the valley floor at its thickest (dawn), per meter.</summary>
    public float Density = 0.03f;
}

/// <summary>
/// M22 S8: the valley's mist (<see cref="Lighting.VolumetricFog"/>): height fog that pools on the valley floor, densest
/// around dawn and thinning through the morning, with drifting wisps; a band of denser mist along the stream
/// (<see cref="FogVolume"/>s); the low sun's shafts through the trees and the lanterns' halos at night (clustered lights
/// scattering in the fog). On the raylib backend the distance fog stays.
/// </summary>
internal static class Mist
{
    /// <summary>The valley floor's height (m), where the mist is densest.</summary>
    public const float Floor = 7f;

    public static void Add(App app, ShowcaseOptions options)
    {
        var mist = app.Resources.Insert(new MistSettings { Enabled = options.Fog, Density = options.FogDensity });
        app.OnStartup(a =>
        {
            var lighting = a.Resources.Get<Lighting>();
            lighting.VolumetricFog = new VolumetricFog
            {
                Mode = mist.Enabled ? VolumetricFogMode.On : VolumetricFogMode.Off,
                Distance = 180f,
                BaseHeight = Floor,
                HeightFalloff = 0.14f,
                Density = mist.Density,
                Albedo = new Color(235, 240, 250),
                Anisotropy = 0.7f,
                NoiseScale = 0.06f,
                NoiseStrength = 0.7f,
                Wind = new Vector3(0.8f, 0.05f, 0.4f),
            };
            // Denser mist along the stream: soft ellipsoids following its bed.
            for (var z = -120f; z <= 120f; z += 30f)
            {
                var x = -6f * MathF.Sin(z * 0.02f);
                a.World.CreateEntity(new Transform3D(new Vector3(x, Valley.Height(x, z) + 1f, z)) { Scale = new Vector3(18f, 5f, 40f) },
                    new FogVolume { Shape = FogVolumeShape.Sphere, Density = 0.04f, EdgeFalloff = 0.8f, Albedo = new Color(230, 236, 248) }, new Name("Stream mist"));
            }
        });
        app.AddSystem(Phase.Update, new MistSystem(mist), SystemOrder.Late + 120); // after the time of day (Late + 100)
    }

    /// <summary>How thick the mist is at an hour, 0..1: thick through the night and dawn, burning off by mid-morning.</summary>
    public static float Thickness(float hour)
    {
        if (hour >= 4f && hour < 7.5f) return 1f;
        if (hour >= 7.5f && hour < 11f) return 1f - 0.75f * (hour - 7.5f) / 3.5f;
        if (hour >= 11f && hour < 18f) return 0.25f;
        return 0.65f; // the night
    }
}

/// <summary>Sets the volumetric fog from the panel's switch and density and the hour.</summary>
internal sealed class MistSystem(MistSettings mist) : GameSystem
{
    private Query<TimeOfDay> _time = null!;

    protected override void OnAttach() => _time = App.World.Query<TimeOfDay>();

    protected override void OnUpdate()
    {
        var hour = 7.5f;
        foreach (var chunk in _time.Chunks)
            if (chunk.Length > 0) hour = chunk.Span1[0].Hours;
        var lighting = App.Resources.Get<Lighting>();
        var fog = lighting.VolumetricFog;
        fog.Mode = mist.Enabled ? VolumetricFogMode.On : VolumetricFogMode.Off;
        fog.Density = mist.Density * Mist.Thickness(hour);
        lighting.VolumetricFog = fog;
    }
}
