using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Persistence;

/// <summary>
/// The player's settings, stored as plain JSON in <c>&lt;DataDirectory&gt;/settings.json</c> by <c>Settings&lt;T&gt;</c>
/// (<c>app.AddSettings&lt;GameSettings&gt;()</c>). Public fields, so the file is easy to edit by hand.
/// </summary>
internal sealed class GameSettings
{
    public float MasterVolume = 1f;
    public float MusicVolume = 0.6f;
    public float SfxVolume = 0.8f;
    public bool Fullscreen;
    public bool VSync = true;

    /// <summary>
    /// Pushes the settings into the audio buses and the window. Runs at startup and on every
    /// <see cref="Settings{T}.Changed"/>, so a slider applies while it moves. UI sounds follow the Sfx volume.
    /// </summary>
    public static void Bind(Settings<GameSettings> settings, AudioPlayer audio, Window window)
    {
        void Apply(GameSettings s)
        {
            audio.SetBusVolume(AudioBus.Master, s.MasterVolume);
            audio.SetBusVolume(AudioBus.Music, s.MusicVolume);
            audio.SetBusVolume(AudioBus.Sfx, s.SfxVolume);
            audio.SetBusVolume(AudioBus.UI, s.SfxVolume);
            window.Fullscreen = s.Fullscreen;
            window.VSync = s.VSync;
        }
        Apply(settings.Value);
        settings.Changed += Apply;
    }
}
