using Yeti.Audio;

namespace Yeti.Client.Tests;

/// <summary>The basics snippet of docs/guides/audio.md, compiled so the guide stays correct (it needs sound files, so it isn't run).</summary>
internal static class AudioGuideExamples
{
    internal static void SoundsAndMusic(App app) =>
        app.OnStartup(a =>
        {
            var audio = a.Resources.Get<AudioPlayer>();
            var coin = a.Resources.Get<Sounds>().Load("coin.wav");
            audio.Play(coin, volume: 0.8f, pitch: 1.1f);                          // a sound effect, on the Sfx bus
            audio.PlayMusic(a.Resources.Get<Musics>().Load("theme.ogg"), fadeIn: 1f);
            audio.SetBusVolume(AudioBus.Music, 0.6f);                             // a volume slider
        });
}
