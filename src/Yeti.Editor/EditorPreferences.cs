using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Yeti.Editor;

/// <summary>
/// The editor's own preferences (the UI zoom, the asset browser's view, recently added types), kept in <see cref="EditorConfig.PreferencesFile"/> as a small JSON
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

    /// <summary>Whether the asset browser lists its files as a tree instead of tiles.</summary>
    public bool AssetList { get; set; }

    private readonly Dictionary<string, List<string>> _recent = new(StringComparer.Ordinal);

    /// <summary>The recently picked type names of a list ("components", "scripts"...), newest first.</summary>
    public IReadOnlyList<string> Recent(string key) => _recent.TryGetValue(key, out var list) ? list : [];

    /// <summary>Puts <paramref name="name"/> first in the <paramref name="key"/> list (at most <paramref name="max"/>) and saves.</summary>
    public void AddRecent(string key, string name, int max)
    {
        if (!_recent.TryGetValue(key, out var list)) _recent[key] = list = [];
        list.Remove(name);
        list.Insert(0, name);
        if (list.Count > max) list.RemoveRange(max, list.Count - max);
        Save();
    }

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
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("assetList", out var list))
                prefs.AssetList = list.ValueKind == JsonValueKind.True;
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("recent", out var recent) && recent.ValueKind == JsonValueKind.Object)
                foreach (var names in recent.EnumerateObject())
                    if (names.Value.ValueKind == JsonValueKind.Array)
                        prefs._recent[names.Name] = names.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning("Editor: could not read preferences from {Path}: {Message}", path, e.Message);
        }
        return prefs;
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>Writes the preferences, unless the file is turned off. Failures are logged, not thrown.</summary>
    public void Save()
    {
        if (_path == null) return;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = new Dictionary<string, object> { ["uiZoom"] = MathF.Round(UiZoom * 100f) / 100f, ["assetList"] = AssetList, ["recent"] = _recent };
            File.WriteAllText(_path, JsonSerializer.Serialize(json, IndentedJson) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Editor: could not save preferences to {Path}: {Message}", _path, e.Message);
        }
    }
}
