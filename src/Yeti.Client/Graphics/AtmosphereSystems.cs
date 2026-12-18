using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Shows the world's <see cref="TimeOfDay"/>: evaluates its <see cref="DayCycleProfile"/> at <see cref="TimeOfDay.Hours"/>
/// and applies it to the sun light (rotation, colour, intensity), <see cref="Lighting"/> (hemispheric ambient, fog
/// colour) and the procedural <see cref="Sky"/> colours. Runs late in <see cref="Phase.Update"/>, after gameplay set the
/// hour and before transforms propagate. Costs nothing without a <see cref="TimeOfDay"/>. Never advances the hour.
/// </summary>
internal sealed class TimeOfDaySystem(Lighting lighting) : GameSystem
{
    private readonly DayCycleProfile _default = DayCycleProfile.CreateDefault();
    private Query<TimeOfDay> _clocks = null!;
    private Query<Transform3D, DirectionalLight> _suns = null!;
    private Query<Sky> _skies = null!;
    private DataAssets? _data;

    protected override void OnAttach()
    {
        _clocks = World.Query<TimeOfDay>();
        _suns = World.Query<Transform3D, DirectionalLight>();
        _skies = World.Query<Sky>();
        Resources.TryGet(out _data);
    }

    protected override void OnUpdate()
    {
        if (_clocks.Count == 0) return;
        TimeOfDay clock = default;
        var found = false;
        foreach (var chunk in _clocks.Chunks)
        {
            if (chunk.Length == 0) continue;
            clock = chunk.Span1[0];
            found = true;
            break;
        }
        if (!found) return;

        var profile = _data != null && clock.Profile.IsValid && _data.TryGet(clock.Profile, out var loaded) && loaded != null ? loaded : _default;
        var state = DayCycle.Evaluate(profile, clock.Hours);
        Apply(state, clock.Sun);
    }

    private void Apply(in DaylightState state, Entity sun)
    {
        // The sun: the named light, else the first directional light.
        if (!(sun.IsAlive && sun.Has<DirectionalLight>() && sun.Has<Transform3D>()))
        {
            sun = default;
            foreach (var chunk in _suns.Chunks)
            {
                if (chunk.Length == 0) continue;
                sun = chunk.Entities[0];
                break;
            }
        }
        if (sun.IsAlive)
        {
            ref var t = ref sun.Get<Transform3D>();
            t.Rotation = DayCycle.LookRotation(state.SunDirection);
            ref var light = ref sun.Get<DirectionalLight>();
            light.Color = state.SunColor;
            light.Intensity = state.SunIntensity;
        }

        lighting.Ambient = new AmbientLight(state.AmbientSky, state.AmbientIntensity);
        lighting.GroundAmbient = new AmbientLight(state.AmbientGround, state.AmbientIntensity);
        if (state.FogColor is { } fogColor && lighting.Fog is { } fog)
        {
            fog.Color = fogColor;
            lighting.Fog = fog;
        }

        foreach (var chunk in _skies.Chunks)
            foreach (ref var sky in chunk.Span1)
            {
                if (!sky.FollowTimeOfDay || sky.Mode != SkyMode.Procedural) continue;
                sky.Zenith = state.SkyZenith;
                sky.Horizon = state.SkyHorizon;
                sky.Ground = state.SkyGround;
            }
    }
}

/// <summary>
/// Lets the first <see cref="Sky"/> with <see cref="Sky.FogFromSky"/> colour the fog, and the first with
/// <see cref="Sky.AmbientFromSky"/> set the hemispheric ambient light. Runs right after <see cref="TimeOfDaySystem"/>.
/// </summary>
internal sealed class SkyEnvironmentSystem(Lighting lighting) : GameSystem
{
    private Query<Sky> _skies = null!;

    protected override void OnAttach() => _skies = World.Query<Sky>();

    protected override void OnUpdate()
    {
        if (_skies.Count == 0) return;
        bool fogDone = lighting.Fog == null, ambientDone = false;
        foreach (var chunk in _skies.Chunks)
            foreach (ref readonly var sky in chunk.Span1)
            {
                if (!sky.Enabled) continue;
                if (!fogDone && sky.FogFromSky)
                {
                    var fog = lighting.Fog!.Value;
                    fog.Color = sky.Horizon;
                    lighting.Fog = fog;
                    fogDone = true;
                }
                if (!ambientDone && sky.AmbientFromSky)
                {
                    var intensity = float.IsFinite(sky.AmbientIntensity) ? MathF.Max(0f, sky.AmbientIntensity) : 0.4f;
                    lighting.Ambient = new AmbientLight(SkyMath.AmbientSky(sky), intensity);
                    lighting.GroundAmbient = new AmbientLight(sky.Ground, intensity);
                    ambientDone = true;
                }
                if (fogDone && ambientDone) return;
            }
    }
}
