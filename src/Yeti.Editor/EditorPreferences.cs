using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Yeti.Editor;

/// <summary>
/// The editor's own preferences (the UI zoom), kept in <see cref="EditorConfig.PreferencesFile"/> as a small JSON
/// object, apart from game saves. Read once at startup; written when a value changes.
/// </summary>
internal sealed class EditorPreferences
{
    /// <summary>The zoom range and the step of Zoom In/Out.</summary>
    public const float MinZoom = 0.5f, MaxZoom = 3f, ZoomStep = 0.1f;

    private readonly string? _path;
    private readonly ILogger _log;

    private EditorPreferences(string? path, ILogger log)
    {
        _path = path;
        _log = log;
    }

    /// <summary>The user's zoom of the editor UI, on top of the display scale and <see cref="EditorConfig.UiScale"/>. 1 = 100%.</summary>
    public float UiZoom { get; set; } = 1f;

    /// <summary><paramref name="zoom"/> rounded to whole percent and clamped to <see cref="MinZoom"/>–<see cref="MaxZoom"/>.</summary>
    public static float ClampZoom(float zoom) =>
        float.IsFinite(zoom) ? Math.Clamp(MathF.Round(zoom * 100f) / 100f, MinZoom, MaxZoom) : 1f;

    /// <summary>Reads <paramref name="path"/> (relative to the working directory); a missing or bad file gives the defaults.</summary>
    public static EditorPreferences Load(string? path, ILogger log)
    {
        var prefs = new EditorPreferences(path, log);
        if (path == null || !File.Exists(path)) return prefs;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("uiZoom", out var zoom) && zoom.TryGetSingle(out var value))
                prefs.UiZoom = ClampZoom(value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning("Editor: could not read preferences from {Path}: {Message}", path, e.Message);
        }
        return prefs;
    }

    /// <summary>Writes the preferences, unless the file is turned off. Failures are logged, not thrown.</summary>
    public void Save()
    {
        if (_path == null) return;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, string.Create(CultureInfo.InvariantCulture, $"{{ \"uiZoom\": {UiZoom:0.##} }}\n"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Editor: could not save preferences to {Path}: {Message}", _path, e.Message);
        }
    }
}
