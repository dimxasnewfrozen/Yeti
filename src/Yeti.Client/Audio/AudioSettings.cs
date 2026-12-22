using Microsoft.Extensions.Logging;
using Yeti.Persistence;

namespace Yeti.Audio;

/// <summary>
/// The player's audio settings: a volume and a mute per bus, by bus name (<c>"Master"</c>, <c>"Music"</c>,
/// <c>"Sfx"</c>, <c>"UI"</c> and any bus the game creates). Saved with <see cref="Settings{T}"/> under
/// <see cref="DefaultKey"/> by <see cref="AudioSettingsPlugin"/>, keeping only the values the player changed.
/// </summary>
public sealed class AudioSettings
{
    /// <summary>The storage key <see cref="AudioSettingsPlugin"/> uses by default: <c>settings/audio.json</c>.</summary>
    public const string DefaultKey = "settings/audio.json";

    /// <summary>Bus volumes, 0..1, by bus name. Defaults: 1 for Master, Music, Sfx and UI.</summary>
    public Dictionary<string, float> Volume = new() { ["Master"] = 1, ["Music"] = 1, ["Sfx"] = 1, ["UI"] = 1 };

    /// <summary>Bus mutes, by bus name. Buses not listed keep their own state. Default empty.</summary>
    public Dictionary<string, bool> Muted = new();

    /// <summary>The volume of <paramref name="bus"/>, 1 when the settings don't list it.</summary>
    public float GetVolume(string bus) => Volume.TryGetValue(bus, out var v) ? v : 1f;

    /// <summary>Whether <paramref name="bus"/> is muted (false when not listed).</summary>
    public bool IsMuted(string bus) => Muted.TryGetValue(bus, out var m) && m;
}

/// <summary>
/// Saves and applies the player's <see cref="AudioSettings"/> (opt-in): adds <see cref="Settings{T}"/> of
/// <see cref="AudioSettings"/> under <see cref="Key"/>, applies it to <see cref="AudioPlayer"/> at the first frame
/// (after the game's startup has created its buses) and again live whenever the settings change
/// (<see cref="Settings{T}.Version"/>: a slider can call <see cref="Settings{T}.NotifyChanged"/> to preview without
/// saving). Names of buses that don't exist are kept in the file and skipped.
/// </summary>
public sealed class AudioSettingsPlugin : IPlugin
{
    /// <summary>Where the settings are stored in <see cref="SaveGames.Storage"/>. Default <see cref="AudioSettings.DefaultKey"/>.</summary>
    public string Key { get; init; } = AudioSettings.DefaultKey;

    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddSettings<AudioSettings>(Key, changesOnly: true);
        var settings = app.Resources.Get<Settings<AudioSettings>>();
        var log = app.CreateLogger<AudioSettingsPlugin>();
        app.OnStartup(a =>
        {
            if (!a.Resources.TryGet<AudioPlayer>(out var audio))
            {
                log.LogWarning("AudioSettingsPlugin: there is no AudioPlayer (ClientFeatures.Audio is off); audio settings are saved but not applied");
                return;
            }
            a.AddSystem(Phase.PostUpdate, new ApplySystem(settings, audio), SystemOrder.Late);
        });
    }

    /// <summary>Applies <paramref name="settings"/> to the matching buses of <paramref name="audio"/>.</summary>
    public static void Apply(AudioSettings settings, AudioPlayer audio)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(audio);
        foreach (var (name, volume) in settings.Volume)
            if (audio.TryGetBus(name, out var bus)) audio.SetBusVolume(bus, volume);
        foreach (var (name, muted) in settings.Muted)
            if (audio.TryGetBus(name, out var bus)) audio.SetBusMuted(bus, muted);
    }

    /// <summary>Applies the saved audio settings whenever they change.</summary>
    private sealed class ApplySystem(Settings<AudioSettings> settings, AudioPlayer audio) : GameSystem
    {
        private int _version = -1;

        protected override void OnUpdate()
        {
            if (settings.Version == _version) return;
            _version = settings.Version;
            Apply(settings.Value, audio);
        }
    }
}
