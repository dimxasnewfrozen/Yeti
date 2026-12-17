using Yeti.Scenes;

namespace Yeti.Graphics;

/// <summary>
/// Applies the active <see cref="SceneSettings"/> to the client when they change (<see cref="ActiveSceneSettings.Version"/>):
/// the clear color to <see cref="Window"/>, the ambient light and fog to <see cref="Lighting"/>. Values that go back to
/// unset restore what <see cref="Lighting"/> held before the scene overrode them. The default camera is read live by
/// <see cref="Cameras"/> and the audio player. Runs in First, after the scene settings update.
/// </summary>
internal sealed class SceneSettingsClientSystem(ActiveSceneSettings settings, Window window, Lighting lighting, Color windowClear) : GameSystem
{
    private int _version;
    private bool _ambientOverridden;
    private AmbientLight _savedAmbient;
    private bool _fogOverridden;
    private Fog? _savedFog;

    protected override void OnUpdate()
    {
        if (settings.Version == _version) return;
        _version = settings.Version;
        var s = settings.HasValue ? settings.Value : default;

        window.SceneClearColor = s.ClearColor;

        // Ambient: either field overrides; the other keeps the value from before the override.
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

        // Fog: any field overrides; it is on when end > start.
        if (s.FogColor.HasValue || s.FogStart.HasValue || s.FogEnd.HasValue)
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
