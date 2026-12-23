using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Audio;
using Yeti.Backend;
using Yeti.Backend.Raylib;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// Audio behind <see cref="IAudioBackend"/>. <see cref="SilentAudio"/> on its own, the null backend
/// running the audio systems headlessly (silent, without the no-device warning), and Yeti's mixer (buses, pausing,
/// voice reuse and stealing, music fades, reverb, cleanup) against a simulated device.
/// </summary>
[Collection(ReverbProcessorCollection.Name)] // ReverbProcessor's hook count is process-wide
public class AudioBackendTests
{
    private const double Step = 0.1;

    // ---------------------------------------------------------------- SilentAudio

    [Fact]
    public void SilentAudio_is_a_missing_device_by_default()
    {
        var audio = new SilentAudio();
        Assert.False(audio.HasDevice);
        Assert.False(audio.Started);
        audio.Start(openDevice: true);
        Assert.True(audio.Started);
        Assert.False(audio.Ready); // no device: loads finish silent

        Assert.True(audio.TryDecodeWave([1, 2, 3], ".wav", out var wave, out var duration));
        Assert.True(wave.IsValid);
        Assert.Equal(0f, duration);
        Assert.False(audio.TryDecodeWave([], ".wav", out var bad, out _));
        Assert.False(bad.IsValid);
        Assert.Equal(1, audio.LiveWaves);
        audio.ReleaseWave(wave);
        Assert.Equal(0, audio.LiveWaves);

        audio.Shutdown();
        Assert.False(audio.Started);
    }

    [Fact]
    public void SilentAudio_simulated_device_remembers_voices_and_streams()
    {
        var audio = new SilentAudio(simulateDevice: true);
        audio.Start(openDevice: false); // YETI_DEBUG_NO_AUDIO: even a simulated device stays closed
        Assert.False(audio.Ready);
        audio.Start(openDevice: true);
        Assert.True(audio.Ready);

        audio.TryDecodeWave([1], ".ogg", out var wave, out _);
        var clip = audio.CreateClip(wave);
        audio.ReleaseWave(wave);
        var voice = audio.CreateVoice(clip);
        Assert.False(audio.CreateVoice(default).IsValid);
        audio.SetVolume(voice, 0.25f);
        audio.SetPan(voice, -0.5f);
        audio.SetPitch(voice, 2f);
        audio.Play(voice);
        Assert.True(audio.IsPlaying(voice));
        audio.Pause(voice);
        Assert.False(audio.IsPlaying(voice));
        audio.Resume(voice);
        audio.Finish(voice);
        Assert.False(audio.IsPlaying(voice));
        var state = audio.Get(voice);
        Assert.Equal((0.25f, -0.5f, 2f, 1), (state.Volume, state.Pan, state.Pitch, state.Plays));

        var stream = audio.OpenStream([1, 2], ".ogg");
        Assert.False(audio.OpenStream([], ".ogg").IsValid);
        audio.SetLooping(stream, false);
        audio.Play(stream);
        audio.Update(stream);
        audio.SetVolume(stream, 0.5f);
        Assert.True(audio.IsPlaying(stream));
        Assert.Equal((false, 0.5f, 1), (audio.Get(stream).Looping, audio.Get(stream).Volume, audio.Get(stream).Updates));

        audio.ReleaseVoice(voice);
        audio.ReleaseClip(clip);
        audio.ReleaseStream(stream);
        Assert.Equal((0, 0, 0), (audio.LiveVoices, audio.LiveClips, audio.LiveStreams));
    }

    // ---------------------------------------------------------------- null backend, no device

    [Fact]
    public void Null_backend_runs_the_audio_systems_silently_and_without_the_no_device_warning()
    {
        var log = new LogCapture();
        var backend = new NullBackend(new NullPlatformOptions { FrameStep = Step });
        var app = AudioApp(backend, log);
        var sounds = app.Resources.Get<Sounds>();
        var musics = app.Resources.Get<Musics>();
        var player = app.Resources.Get<AudioPlayer>();
        var reverb = app.Resources.Get<AudioReverb>();
        Sound hit = default;
        Music song = default;
        var voices = new List<Voice>();
        (LoadState, bool, LoadState, bool, int, bool)? seen = null;
        app.OnStartup(a =>
        {
            hit = sounds.Load("hit.wav");
            song = musics.Load("song.ogg");
            player.PlayMusic(song, fadeIn: 0.5f);
            a.World.CreateEntity(new Transform3D(), new AudioSource { Sound = hit, PlayOnSpawn = true, Loop = true });
            a.World.CreateEntity(new Transform3D(), new ReverbZone()); // around the listener (the origin)
            a.World.CreateEntity(new Transform3D(), new AmbienceZone { Loop = hit });
            a.World.CreateEntity(new Transform3D()).AddTag<AudioListener>();
        });
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            voices.Add(player.Play(hit));
            if (app.Time.Frame != 6) return;
            seen = (sounds.GetState(hit), sounds.IsLoaded(hit), musics.GetState(song), musics.IsLoaded(song), player.ActiveVoices, reverb.Active);
            app.RequestExit();
        }));

        app.Run();

        // Everything loaded (as silent assets) and nothing played.
        Assert.Equal((LoadState.Loaded, false, LoadState.Loaded, false, 0, false), seen);
        Assert.Equal(6, voices.Count);
        Assert.All(voices, v => Assert.False(v.IsValid));
        Assert.DoesNotContain(log.Messages, m => m.Contains("No audio device", StringComparison.Ordinal));

        // The runner started and shut the audio down, and nothing was left behind.
        var silent = backend.Platform!.SilentAudio;
        Assert.False(silent.Started);
        Assert.Equal((0, 0, 0, 0, 0), (silent.LiveWaves, silent.LiveClips, silent.LiveVoices, silent.LiveStreams, silent.SendProcessors));
    }

    [Fact]
    public void Loading_a_sound_while_building_the_app_still_throws_on_the_null_backend()
    {
        var app = AudioApp(new NullBackend());
        var ex = Assert.Throws<InvalidOperationException>(() => app.Resources.Get<Sounds>().Load("hit.wav"));
        Assert.Contains("before the app started", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Audio_feature_off_leaves_the_backend_audio_unstarted()
    {
        var backend = new NullBackend();
        var app = new App();
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend, Features = ClientFeatures.All & ~ClientFeatures.Audio }));
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(app.RequestExit));
        var started = false;
        app.OnStartup(_ => started = backend.Platform!.Audio.Started);
        app.Run();
        Assert.False(started);
    }

    // ---------------------------------------------------------------- the mixer on a simulated device

    [Fact]
    public void Bus_volumes_and_mutes_reach_the_backend_voices()
    {
        using var rig = new Rig();
        var sfx = rig.Player.Play(rig.Hit, volume: 0.5f);
        var ui = rig.Player.Play(rig.Hit, bus: AudioBus.UI);
        Assert.True(sfx.IsValid && ui.IsValid);
        Assert.Equal(2, rig.Silent.LiveVoices); // one backend voice (raylib alias) each
        Assert.Equal([0.5f, 1f], Volumes(rig.Silent));

        rig.Player.SetBusVolume(AudioBus.Sfx, 0.5f);
        Assert.Equal([0.25f, 1f], Volumes(rig.Silent));
        rig.Player.SetBusMuted(AudioBus.Master, true);
        Assert.Equal([0f, 0f], Volumes(rig.Silent));
        rig.Player.SetBusMuted(AudioBus.Master, false);
        rig.Player.SetPan(ui, 0.75f);
        rig.Player.SetPitch(sfx, 1.5f);
        Assert.Contains(rig.Silent.Voices, v => v.Pan == 0.75f && v.Volume == 1f);
        Assert.Contains(rig.Silent.Voices, v => v.Pitch == 1.5f && v.Volume == 0.25f);
    }

    [Fact]
    public void A_sound_at_a_place_is_quieter_far_away_and_not_played_beyond_its_reach()
    {
        using var rig = new Rig();
        rig.App.World.CreateEntity(new Transform3D()).AddTag<AudioListener>();
        rig.Frame();
        Assert.True(rig.Player.PlayAt(rig.Hit, new Vector3(6, 0, 0), volume: 0.8f, minDistance: 2f, maxDistance: 10f).IsValid);
        var voice = Assert.Single(rig.Silent.Voices);
        Assert.Equal(0.4f, voice.Volume, 0.001f); // half way out
        Assert.Equal(1f, voice.Pan, 0.001f); // to the right
        Assert.False(rig.Player.PlayAt(rig.Hit, new Vector3(0, 0, 11), minDistance: 2f, maxDistance: 10f).IsValid);
    }

    [Fact]
    public void Pausing_the_game_pauses_sfx_voices_but_not_ui_ones()
    {
        using var rig = new Rig();
        var sfx = rig.Player.Play(rig.Hit);
        var ui = rig.Player.Play(rig.Hit, bus: AudioBus.UI);
        rig.App.Time.Paused = true;
        rig.Frame();
        Assert.Single(rig.Silent.Voices, v => v.Paused);
        Assert.True(rig.Player.IsPlaying(sfx)); // paused with the game still counts as playing
        Assert.True(rig.Player.IsPlaying(ui));
        rig.App.Time.Paused = false;
        rig.Frame();
        Assert.DoesNotContain(rig.Silent.Voices, v => v.Paused);
    }

    [Fact]
    public void Finished_voices_free_their_slot_and_their_backend_voice_is_reused()
    {
        using var rig = new Rig();
        var first = rig.Player.Play(rig.Hit);
        var state = Assert.Single(rig.Silent.Voices);
        rig.Silent.Finish(state.Voice);
        rig.Frame();
        Assert.False(rig.Player.IsPlaying(first));
        Assert.Equal(0, rig.Player.ActiveVoices);

        var second = rig.Player.Play(rig.Hit);
        Assert.NotEqual(first, second);
        Assert.Same(state, Assert.Single(rig.Silent.Voices)); // the same alias, played again
        Assert.Equal(2, state.Plays);
    }

    [Fact]
    public void A_full_voice_pool_steals_the_oldest_voice()
    {
        using var rig = new Rig();
        rig.Player.MaxVoices = 2;
        var a = rig.Player.Play(rig.Hit);
        var b = rig.Player.Play(rig.Hit);
        var c = rig.Player.Play(rig.Hit);
        Assert.False(rig.Player.IsPlaying(a));
        Assert.True(rig.Player.IsPlaying(b));
        Assert.True(rig.Player.IsPlaying(c));
        Assert.Equal(2, rig.Silent.Voices.Count(v => v.Playing));
    }

    [Fact]
    public void Music_fades_in_on_the_music_bus_and_crossfades_between_streams()
    {
        using var rig = new Rig();
        rig.Player.PlayMusic(rig.Song, fadeIn: 0.4f); // 4 frames of 0.1 s
        rig.Frame();
        var first = Assert.Single(rig.Silent.Streams, s => s.Playing);
        Assert.True(first.Playing);
        Assert.Equal(0.25f, first.Volume, 4);
        rig.Player.SetBusVolume(AudioBus.Music, 0.5f);
        for (var i = 0; i < 5; i++) rig.Frame();
        Assert.Equal(0.5f, first.Volume, 4);
        Assert.Equal(1f, rig.Player.MusicFade);
        Assert.True(first.Updates >= 6); // fed every frame

        rig.Player.CrossfadeTo(rig.Other, 0.2f);
        rig.Frame();
        Assert.Equal(2, rig.Silent.Streams.Count(s => s.Playing));
        rig.Frame();
        rig.Frame();
        Assert.False(first.Playing); // faded out and stopped
        Assert.Equal(new Music(rig.Other.Id), rig.Player.CurrentMusic);

        rig.Player.PauseMusic();
        rig.Frame();
        Assert.Contains(rig.Silent.Streams, s => s.Paused);
        rig.Player.StopMusic();
        Assert.DoesNotContain(rig.Silent.Streams, s => s.Playing);
    }

    [Fact]
    public void A_reverb_zone_hooks_the_mix_and_shutdown_unhooks_it()
    {
        using var rig = new Rig();
        rig.App.World.CreateEntity(new Transform3D(), new ReverbZone());
        rig.App.World.CreateEntity(new Transform3D(new Vector3(1, 0, 0))).AddTag<AudioListener>();
        rig.Frame();
        var reverbNow = rig.App.Resources.Get<AudioReverb>();
        Assert.False(reverbNow.Active); // a zone with nothing sounding in it: no hook
        rig.Player.Play(rig.Hit); // heard at the listener, inside the zone
        rig.Frame();
        rig.Frame();
        var reverb = rig.App.Resources.Get<AudioReverb>();
        Assert.True(reverb.Active);
        Assert.Equal(1, rig.Silent.SendProcessors);
        rig.Dispose();
        Assert.Equal(0, rig.Silent.SendProcessors);
    }

    [Fact]
    public void Reverb_zones_reverberate_only_the_sounds_inside_them()
    {
        using var rig = new Rig();
        var reverb = rig.App.Resources.Get<AudioReverb>();
        var world = rig.App.World;
        world.CreateEntity(new Transform3D(), new ReverbZone { Settings = new ReverbSettings { Wet = 0.5f } }); // a 10 m box, 3 m blend
        var listener = world.CreateEntity(new Transform3D(new Vector3(50, 0, 0)));
        listener.AddTag<AudioListener>();
        world.CreateEntity(new Transform3D(new Vector3(1, 0, 0)), new AudioSource { Sound = rig.Hit, Loop = true, Spatial = true, MaxDistance = 100 });
        world.CreateEntity(new Transform3D(new Vector3(30, 0, 0)), new AudioSource { Sound = rig.Hit, Loop = true, Spatial = true, MaxDistance = 100 });
        rig.Frame();
        rig.Frame(); // the zones are gathered after the first voices start
        float[] Sends() => [.. rig.Silent.Voices.Select(v => v.Send).Order()];

        // The listener stands outside: the source in the zone sends, the one outside doesn't.
        Assert.Equal([0f, 0.5f], Sends());
        Assert.True(reverb.Active);
        Assert.Equal(0f, reverb.Current.Wet); // a sound at the listener would be dry

        // Sounds without a position are heard at the listener (outside: dry); UI sounds never send.
        rig.Player.Play(rig.Hit, bus: AudioBus.UI);
        rig.Player.Play(rig.Hit);
        rig.Frame();
        Assert.Equal([0f, 0f, 0f, 0.5f], Sends());

        // The listener walks in: the plain sfx sends now; UI stays dry, and the source outside too.
        listener.Get<Transform3D>().Position = Vector3.Zero;
        rig.Frame();
        rig.Frame();
        Assert.Equal([0f, 0f, 0.5f, 0.5f], Sends());

        // A bus's reverb send scales its voices'; Music and UI default to 0.
        Assert.Equal((1f, 0f, 0f), (rig.Player.GetBusReverbSend(AudioBus.Sfx), rig.Player.GetBusReverbSend(AudioBus.Music), rig.Player.GetBusReverbSend(AudioBus.UI)));
        rig.Player.SetBusReverbSend(AudioBus.Sfx, 0.5f);
        Assert.Equal([0f, 0f, 0.25f, 0.25f], Sends());
        reverb.Enabled = false;
        rig.Frame();
        Assert.All(Sends(), s => Assert.Equal(0f, s));
    }

    [Fact]
    public void The_reverb_reads_the_send_bus_and_leaves_the_dry_mix_alone()
    {
        var reverb = new ReverbProcessor.Reverb();
        reverb.SetParameters(new ReverbSettings { RoomSize = 0.7f, Wet = 1f });
        var mix = new float[2 * 4096];
        for (var i = 0; i < mix.Length; i++) mix[i] = MathF.Sin(i * 0.3f); // music, UI: not sent
        var dry = (float[])mix.Clone();
        reverb.Process(new float[mix.Length], mix); // nothing on the send bus
        Assert.Equal(dry, mix);
        var send = new float[mix.Length];
        send[0] = send[1] = 1f; // an impulse from a sound in a zone
        reverb.Process(send, mix);
        Assert.NotEqual(dry, mix); // its tail is added to the mix
        Assert.Equal(1f, send[0]); // the send bus is only read
    }

    [Fact]
    public void Shutdown_frees_every_clip_voice_and_stream()
    {
        var rig = new Rig();
        rig.Player.Play(rig.Hit);
        rig.Player.Play(rig.Hit);
        rig.Player.PlayMusic(rig.Song);
        rig.Frame();
        Assert.Equal((1, 2, 2), (rig.Silent.LiveClips, rig.Silent.LiveVoices, rig.Silent.LiveStreams));
        rig.Dispose();
        Assert.Equal((0, 0, 0, 0), (rig.Silent.LiveWaves, rig.Silent.LiveClips, rig.Silent.LiveVoices, rig.Silent.LiveStreams));
    }

    [Fact]
    public void Releasing_a_sound_stops_and_frees_its_voices()
    {
        using var rig = new Rig();
        var voice = rig.Player.Play(rig.Hit);
        rig.App.Resources.Get<Sounds>().Unload(rig.Hit);
        Assert.False(rig.Player.IsPlaying(voice));
        Assert.Equal((0, 0), (rig.Silent.LiveClips, rig.Silent.LiveVoices));
    }

    // ---------------------------------------------------------------- raylib backend, without a device

    [Fact]
    public void Raylib_handle_table_reuses_slots_and_reads_zero_for_stale_handles()
    {
        var table = new HandleTable<long>();
        var a = table.Add(10);
        var b = table.Add(20);
        Assert.Equal((1, 2), (a, b));
        Assert.True(table.Remove(a, out var removed));
        Assert.Equal(10, removed);
        Assert.False(table.Remove(a, out _));
        Assert.False(table.Contains(a));
        Assert.Equal(0, table.Get(a)); // stale: zeroed scratch, not someone else's value
        table.Get(a) = 99;              // writing through a stale handle touches only the scratch
        Assert.Equal(0, table.Get(0));
        Assert.Equal(a, table.Add(30)); // the freed slot comes back
        Assert.Equal(30, table.Get(a));
        table.Get(b) = 21;
        Assert.Equal(21, table.Get(b));
        for (var i = 0; i < 40; i++) table.Add(i); // grows past its first capacity
        Assert.Equal(42, table.Count);
    }

    [Fact]
    public void Raylib_platform_audio_is_raylib_and_unstarted_before_the_runner()
    {
        var app = new App();
        app.AddPlugin(new ClientPlugin());
        var audio = app.Resources.Get<IPlatform>().Audio;
        Assert.IsType<RaylibAudio>(audio);
        Assert.True(audio.HasDevice);
        Assert.False(audio.Started);
    }

    // ---------------------------------------------------------------- helpers

    private static float[] Volumes(SilentAudio audio) => [.. audio.Voices.Select(v => v.Volume).Order()];

    private static App AudioApp(NullBackend backend, LogCapture? log = null, MemoryFileProvider? files = null)
    {
        files ??= Files();
        var app = new App(new AppConfig
        {
            Name = "Audio",
            Assets = new AssetConfig { Root = files.Root, Files = files, HotReload = false },
            ConfigureLogging = log == null ? null : b => b.AddProvider(log),
        });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = backend }));
        return app;
    }

    private static MemoryFileProvider Files() =>
        new MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-audio-backend"))
            .Write("hit.wav", [1, 2, 3])
            .Write("song.ogg", [4, 5, 6])
            .Write("other.ogg", [7, 8, 9]);

    /// <summary>A client app on the null backend with a simulated device, started by hand and stepped frame by frame.</summary>
    private sealed class Rig : IDisposable
    {
        private bool _disposed;

        public Rig()
        {
            var backend = new NullBackend(new NullPlatformOptions { SimulateAudioDevice = true });
            App = AudioApp(backend);
            var platform = (NullPlatform)App.Resources.Get<IPlatform>();
            Silent = platform.SilentAudio;
            Silent.Start(openDevice: true); // as the runner does once the window exists
            App.Startup();
            Player = App.Resources.Get<AudioPlayer>();
            Hit = App.Resources.Get<Sounds>().Load("hit.wav");
            Song = App.Resources.Get<Musics>().Load("song.ogg");
            Other = App.Resources.Get<Musics>().Load("other.ogg");
        }

        public App App { get; }

        public SilentAudio Silent { get; }

        public AudioPlayer Player { get; }

        public Sound Hit { get; }

        public Music Song { get; }

        public Music Other { get; }

        public void Frame() => App.Update(Step);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            App.Shutdown();
            Silent.Shutdown();
        }
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages) return [.. _messages];
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(LogCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._messages) owner._messages.Add(formatter(state, exception));
            }
        }
    }
}

/// <summary>Serializes the test classes that hook <see cref="ReverbProcessor"/>, whose user count is process-wide.</summary>
[CollectionDefinition(Name)]
public sealed class ReverbProcessorCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "ReverbProcessor";
}
