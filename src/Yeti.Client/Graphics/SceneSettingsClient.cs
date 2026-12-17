using Yeti.Scenes;

namespace Yeti.Graphics;

/// <summary>
/// Applies the active <see cref="SceneSettings"/> to the client when they change (<see cref="ActiveSceneSettings.Version"/>):
/// the clear color to <see cref="Window"/>, the ambient light, fog and shadow distance/strength to <see cref="Lighting"/>. Each group is re-applied
/// only when its own fields change, so lighting the game sets isn't overwritten by unrelated settings edits (a gravity
/// tweak, a new default camera). Values that go back to unset restore what <see cref="Lighting"/> held before the scene
/// overrode them. The default camera is read live by <see cref="Cameras"/> and the audio player. Runs in First, after
/// the scene settings update.
/// </summary>
internal sealed class SceneSettingsClientSystem(ActiveSceneSettings settings, Window window, Lighting lighting, Color windowClear) : GameSystem
{
    private int _version;
    private Color? _appliedClear;
    private (Color? Color, float? Intensity) _appliedAmbient;
    private (Color? Color, float? Start, float? End, Color? Fallback) _appliedFog;
    private bool _ambientOverridden;
    private AmbientLight _savedAmbient;
    private bool _fogOverridden;
    private Fog? _savedFog;
    private (float? Distance, float? Strength) _appliedShadows;
    private bool _shadowsOverridden;
    private ShadowSettings _savedShadows;

    protected override void OnUpdate()
    {
        if (settings.Version == _version) return;
        _version = settings.Version;
        var s = settings.HasValue ? settings.Value : default;

        if (s.ClearColor != _appliedClear)
        {
            window.SceneClearColor = s.ClearColor;
            _appliedClear = s.ClearColor;
        }

        // Ambient: either field overrides; the other keeps the value from before the override.
        var ambient = (s.AmbientColor, s.AmbientIntensity);
        if (ambient != _appliedAmbient)
        {
            _appliedAmbient = ambient;
            if (s.AmbientColor.HasValue || s.AmbientIntensity.HasValue)
            {
                if (!_ambientOverridden)
                {
                    _savedAmbient = lighting.Ambient;
                    _ambientOverridden = true;
                }
                lighting.Ambient = new AmbientLight(s.AmbientColor ?? _savedAmbient.Color, s.AmbientIntensity ?? _savedAmbient.Intensity);
            }
            else if (_ambientOverridden)
            {
                lighting.Ambient = _savedAmbient;
                _ambientOverridden = false;
            }
        }

        // Shadows: either field overrides; the other keeps the value from before the override.
        var shadows = (s.ShadowDistance, s.ShadowStrength);
        if (shadows != _appliedShadows)
        {
            _appliedShadows = shadows;
            if (s.ShadowDistance.HasValue || s.ShadowStrength.HasValue)
            {
                if (!_shadowsOverridden)
                {
                    _savedShadows = lighting.Shadows;
                    _shadowsOverridden = true;
                }
                var applied = lighting.Shadows;
                applied.Distance = s.ShadowDistance ?? _savedShadows.Distance;
                applied.Strength = s.ShadowStrength ?? _savedShadows.Strength;
                lighting.Shadows = applied;
            }
            else if (_shadowsOverridden)
            {
                var restored = lighting.Shadows;
                restored.Distance = _savedShadows.Distance;
                restored.Strength = _savedShadows.Strength;
                lighting.Shadows = restored;
                _shadowsOverridden = false;
            }
        }

        // Fog: any field overrides; it is on when end > start. The clear color counts only as the colour fallback.
        var fogSet = s.FogColor.HasValue || s.FogStart.HasValue || s.FogEnd.HasValue;
        var fog = (s.FogColor, s.FogStart, s.FogEnd, fogSet && !s.FogColor.HasValue ? s.ClearColor : null);
        if (fog == _appliedFog) return;
        _appliedFog = fog;
        if (fogSet)
        {
            if (!_fogOverridden)
            {
                _savedFog = lighting.Fog;
                _fogOverridden = true;
            }
            var start = s.FogStart ?? _savedFog?.Start ?? 0f;
            var end = s.FogEnd ?? _savedFog?.End;
            var color = s.FogColor ?? _savedFog?.Color ?? s.ClearColor ?? windowClear;
            lighting.Fog = end is { } e && float.IsFinite(start) && float.IsFinite(e) && e > start
                ? new Fog(color, start, e)
                : null;
        }
        else if (_fogOverridden)
        {
            lighting.Fog = _savedFog;
            _fogOverridden = false;
        }
    }
}
