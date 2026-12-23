using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Audio;

/// <summary>
/// Plays sounds and music, and mixes them through buses. A resource added by <see cref="Client.ClientPlugin"/>; get
/// it with <c>app.Resources.Get&lt;AudioPlayer&gt;()</c>. Call it from the main thread (any phase, but not from workers).
/// </summary>
/// <remarks>
/// <para><b>Voices.</b> <see cref="Play"/> starts one instance of a <see cref="Sound"/> and returns a <see cref="Voice"/>
/// to control it. A sound can play many times at once (each voice uses its own alias of the sample data). At most
/// <see cref="MaxVoices"/> voices play together; beyond that, <see cref="Play"/> stops one chosen by
/// <see cref="Stealing"/>.</para>
/// <para><b>Buses.</b> Every voice plays on a bus (<see cref="AudioBus"/>). A bus has a volume and a mute, and the
/// effective volume multiplies down the chain to <see cref="AudioBus.Master"/>. Bus changes apply at once.</para>
/// <para><b>Pausing.</b> While <see cref="Time.Paused"/>, voices on buses that pause with the game are paused and
/// resume afterwards. By default <see cref="AudioBus.Sfx"/> (and custom buses under Master or Sfx) pause, while
/// <see cref="AudioBus.Music"/> and <see cref="AudioBus.UI"/> keep playing; change it with
/// <see cref="SetBusPausesWithGame"/>. Only a bus's own setting counts, not its parent's.</para>
/// <para><b>Music</b> streams from its file on the <see cref="AudioBus.Music"/> bus, one track at a time, with fades and
/// crossfades timed in real (unscaled) seconds. The engine updates the streams every frame.</para>
/// <para>The per-frame work (music streaming, pause, voice upkeep and <see cref="AudioSource"/>s) runs last in
/// <see cref="Phase.PostUpdate"/>, after transforms are propagated.</para>
/// </remarks>
public sealed class AudioPlayer
{
    private const float LoopRetrySeconds = 0.5f;

    private readonly Time _time;
    private readonly AssetServer _assets;
    private readonly IAudioBackend _audio;

    // Buses; index = AudioBus.Id, 0 unused.
    private readonly List<BusData> _buses = [null!];

    // Voices.
    private VoiceSlot[] _slots = new VoiceSlot[32];
    private int _active;
    private long _started;
    private int _maxVoices = 32;

    // Music: the current track, and the one fading out during a crossfade or stop.
    private Deck _current = new();
    private Deck _outgoing = new();
    private bool _musicPaused;

    // Sources, by entity id.
    private readonly Dictionary<int, SourceEntry> _sources = [];
    private readonly Query<AudioSource> _sourceQuery;
    private readonly Query<RenderMatrix> _listenerQuery;
    private readonly Query<Camera3D, RenderMatrix> _camera3D;
    private readonly Query<Camera2D, RenderMatrix> _camera2D;
    private long _frame;
    private bool _hasListener;
    private bool _listener3D;
    private Vector3 _listenerPos;
    private Vector3 _listenerRight = Vector3.UnitX;

    private readonly Scenes.ActiveSceneSettings? _sceneSettings;

    internal AudioPlayer(World world, Time time, AssetServer assets, Scenes.ActiveSceneSettings? sceneSettings = null,
        IAudioBackend? backend = null)
    {
        _sceneSettings = sceneSettings;
        _audio = backend ?? new SilentAudio();
        _time = time;
        _assets = assets;
        AddBus("Master", 0, pauses: false);
        AddBus("Music", 1, pauses: false);
        AddBus("Sfx", 1, pauses: true);
        AddBus("UI", 1, pauses: false);
        _buses[AudioBus.Music.Id].ReverbSend = _buses[AudioBus.Music.Id].EffectiveSend = 0f; // not in the world: dry
        _buses[AudioBus.UI.Id].ReverbSend = _buses[AudioBus.UI.Id].EffectiveSend = 0f;
        _sourceQuery = world.Query<AudioSource>();
        _listenerQuery = world.Query<RenderMatrix>().WithTag<AudioListener>();
        _camera3D = world.Query<Camera3D, RenderMatrix>();
        _camera2D = world.Query<Camera2D, RenderMatrix>();
    }

    /// <summary>The backend's audio device that everything plays on (<see cref="SilentAudio"/> when none was given).</summary>
    internal IAudioBackend Backend => _audio;

    /// <summary>The zone reverb the voices send to, by where they are; null for none (every voice dry).</summary>
    internal AudioReverb? Reverb { get; set; }

    // ================================================================ voices

    /// <summary>
    /// How many voices may play at once (default 32, at least 1). When full, <see cref="Play"/> stops a voice chosen
    /// by <see cref="Stealing"/>. Lowering it stops voices at once to fit.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxVoices
    {
        get => _maxVoices;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxVoices = value;
            ReclaimFinished();
            while (_active > _maxVoices) Steal();
        }
    }

    /// <summary>Which voice to stop when <see cref="MaxVoices"/> is reached. Default <see cref="VoiceStealing.Oldest"/>.</summary>
    public VoiceStealing Stealing { get; set; }

    /// <summary>How spatial <see cref="AudioSource"/>s fall off with distance. Default <see cref="AudioAttenuation.Linear"/>.</summary>
    public AudioAttenuation Attenuation { get; set; }

    /// <summary>The number of voices currently playing (paused ones included).</summary>
    public int ActiveVoices
    {
        get
        {
            var n = 0;
            for (var i = 0; i < _slots.Length; i++)
                if (_slots[i].Active && IsAudible(ref _slots[i])) n++;
            return n;
        }
    }

    /// <summary>
    /// Plays <paramref name="sound"/> once and returns its voice. Returns an invalid voice (and plays nothing) if the
    /// sound isn't loaded yet or the audio device isn't available.
    /// </summary>
    /// <param name="sound">The sound.</param>
    /// <param name="volume">Volume, 0..1 (higher values amplify and may clip).</param>
    /// <param name="pitch">Pitch multiplier; 1 is normal.</param>
    /// <param name="pan">Stereo position, -1 (left) to 1 (right); 0 is centered.</param>
    /// <param name="bus">The bus; <c>default</c> is <see cref="AudioBus.Sfx"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="bus"/> doesn't exist.</exception>
    public Voice Play(Sound sound, float volume = 1f, float pitch = 1f, float pan = 0f, AudioBus bus = default)
    {
        var busId = BusIndex(bus, AudioBus.Sfx);
        if (!_assets.TryGet<SoundAsset>(sound.Id, out var asset) || !asset.HasBase) return default;
        return PlayVoice(asset, volume, pitch, pan, busId, loop: false, 1f, 0f);
    }

    /// <summary>
    /// Plays a sound once at a place in the world: quieter with distance from the listener and panned to its side, as a spatial
    /// <see cref="AudioSource"/> there would be when it starts. The place stays where it was: for something that moves with its
    /// sound, use a source.
    /// </summary>
    /// <param name="sound">The sound.</param>
    /// <param name="position">Where, in world space.</param>
    /// <param name="volume">0..1, before the distance and the bus.</param>
    /// <param name="pitch">1 is normal, 2 an octave up.</param>
    /// <param name="minDistance">Full volume up to here.</param>
    /// <param name="maxDistance">Silent from here on (<see cref="Attenuation"/>).</param>
    /// <param name="bus">The bus; <c>default</c> is <see cref="AudioBus.Sfx"/>.</param>
    /// <returns>The voice; invalid when nothing plays, also when it is too far away to be heard.</returns>
    public Voice PlayAt(Sound sound, Vector3 position, float volume = 1f, float pitch = 1f, float minDistance = 1f, float maxDistance = 30f, AudioBus bus = default)
    {
        var busId = BusIndex(bus, AudioBus.Sfx);
        if (!_assets.TryGet<SoundAsset>(sound.Id, out var asset) || !asset.HasBase) return default;
        var (gain, pan) = (1f, 0f);
        if (TryGetListener(out _, out _)) Spatialize(position, minDistance, maxDistance, out gain, out pan);
        return gain > 0f ? PlayVoice(asset, volume, pitch, 0f, busId, loop: false, gain, pan, positioned: true, position) : default;
    }

    /// <summary>Stops the voice. Does nothing for stale or invalid voices.</summary>
    public void Stop(Voice voice)
    {
        if (!TryResolve(voice, out var index)) return;
        ref var s = ref _slots[index];
        _audio.Stop(s.Asset!.Aliases[s.Alias]);
        Free(index);
    }

    /// <summary>Stops every voice (music is unaffected).</summary>
    public void StopAll()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var s = ref _slots[i];
            if (!s.Active) continue;
            _audio.Stop(s.Asset!.Aliases[s.Alias]);
            Free(i);
        }
    }

    /// <summary>Whether the voice is still playing. A voice paused with the game counts as playing.</summary>
    public bool IsPlaying(Voice voice) => TryResolve(voice, out var index) && IsAudible(ref _slots[index]);

    /// <summary>Sets a playing voice's volume (0..1, before bus and distance).</summary>
    public void SetVolume(Voice voice, float volume)
    {
        if (!TryResolve(voice, out var index)) return;
        ref var s = ref _slots[index];
        s.Volume = Math.Max(0f, volume);
        Apply(ref s);
    }

    /// <summary>Sets a playing voice's pitch multiplier.</summary>
    public void SetPitch(Voice voice, float pitch)
    {
        if (!TryResolve(voice, out var index)) return;
        ref var s = ref _slots[index];
        s.Pitch = pitch;
        _audio.SetPitch(s.Asset!.Aliases[s.Alias], pitch);
    }

    /// <summary>Sets a playing voice's stereo position, -1 (left) to 1 (right).</summary>
    public void SetPan(Voice voice, float pan)
    {
        if (!TryResolve(voice, out var index)) return;
        ref var s = ref _slots[index];
        s.Pan = Math.Clamp(pan, -1f, 1f);
        Apply(ref s);
    }

    // ================================================================ buses

    /// <summary>
    /// Creates a bus feeding into <paramref name="parent"/> (default <see cref="AudioBus.Master"/>), with volume 1,
    /// unmuted, and pausing with the game like its parent (a child of Master pauses).
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty or already used, or the parent doesn't exist.</exception>
    public AudioBus CreateBus(string name, AudioBus parent = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (TryGetBus(name, out _)) throw new ArgumentException($"There is already a bus named '{name}'.", nameof(name));
        var p = BusIndex(parent, AudioBus.Master);
        var id = AddBus(name, p, pauses: p == AudioBus.Master.Id || _buses[p].Pauses);
        Recompute();
        return new AudioBus(id);
    }

    /// <summary>Finds a bus by name (case-sensitive), built-ins included ("Master", "Music", "Sfx", "UI").</summary>
    public bool TryGetBus(string name, out AudioBus bus)
    {
        for (var i = 1; i < _buses.Count; i++)
        {
            if (_buses[i].Name != name) continue;
            bus = new AudioBus(i);
            return true;
        }
        bus = default;
        return false;
    }

    /// <summary>The bus's name.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public string GetBusName(AudioBus bus) => _buses[BusIndex(bus, AudioBus.Sfx)].Name;

    /// <summary>The bus it feeds into; <c>default</c> for <see cref="AudioBus.Master"/>.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public AudioBus GetBusParent(AudioBus bus) => new(_buses[BusIndex(bus, AudioBus.Sfx)].Parent);

    /// <summary>Sets the bus's own volume, clamped to 0..1. Applies at once to everything playing under it.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public void SetBusVolume(AudioBus bus, float volume)
    {
        _buses[BusIndex(bus, AudioBus.Sfx)].Volume = float.IsNaN(volume) ? 0f : Math.Clamp(volume, 0f, 1f);
        Recompute();
    }

    /// <summary>The bus's own volume (not multiplied by its parents).</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public float GetBusVolume(AudioBus bus) => _buses[BusIndex(bus, AudioBus.Sfx)].Volume;

    /// <summary>Mutes or unmutes the bus, and so everything under it. Muted voices keep playing silently.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public void SetBusMuted(AudioBus bus, bool muted)
    {
        _buses[BusIndex(bus, AudioBus.Sfx)].Muted = muted;
        Recompute();
    }

    /// <summary>Whether the bus itself is muted (not its parents).</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public bool IsBusMuted(AudioBus bus) => _buses[BusIndex(bus, AudioBus.Sfx)].Muted;

    /// <summary>The volume the bus actually plays at: its volume times its parents', 0 if it or a parent is muted.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public float GetEffectiveVolume(AudioBus bus) => _buses[BusIndex(bus, AudioBus.Sfx)].Effective;

    /// <summary>Sets whether voices on this bus pause while <see cref="Time.Paused"/>. For <see cref="AudioBus.Music"/> it applies to the music.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public void SetBusPausesWithGame(AudioBus bus, bool pauses) => _buses[BusIndex(bus, AudioBus.Sfx)].Pauses = pauses;

    /// <summary>Whether voices on this bus pause while <see cref="Time.Paused"/>.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public bool GetBusPausesWithGame(AudioBus bus) => _buses[BusIndex(bus, AudioBus.Sfx)].Pauses;

    /// <summary>
    /// Sets how much the bus's voices send to the zone reverb (<see cref="AudioReverb"/>), 0..1: it multiplies the wet
    /// level of the zones a voice is in, and multiplies down the chain like volume. Defaults: 1 for
    /// <see cref="AudioBus.Master"/>, <see cref="AudioBus.Sfx"/> and new buses; 0 for <see cref="AudioBus.Music"/> and
    /// <see cref="AudioBus.UI"/>, which aren't in the world. Applies at once.
    /// </summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public void SetBusReverbSend(AudioBus bus, float send)
    {
        _buses[BusIndex(bus, AudioBus.Sfx)].ReverbSend = float.IsNaN(send) ? 0f : Math.Clamp(send, 0f, 1f);
        Recompute();
    }

    /// <summary>The bus's own reverb send (not multiplied by its parents'), see <see cref="SetBusReverbSend"/>.</summary>
    /// <exception cref="ArgumentException">The bus doesn't exist.</exception>
    public float GetBusReverbSend(AudioBus bus) => _buses[BusIndex(bus, AudioBus.Sfx)].ReverbSend;

    // ================================================================ music

    /// <summary>The track playing or fading in, or <c>default</c> if none.</summary>
    public Music CurrentMusic => _current.Active ? new Music(_current.Id) : default;

    /// <summary>Whether a track is playing, fading or waiting to finish loading (paused counts as playing).</summary>
    public bool IsMusicPlaying => _current.Active || _outgoing.Active;

    /// <summary>Whether the music was paused with <see cref="PauseMusic"/>.</summary>
    public bool IsMusicPaused => _musicPaused;

    /// <summary>Seconds played of <see cref="CurrentMusic"/>; 0 if none is streaming.</summary>
    public float MusicPosition => _current is { Active: true, Asset: { HasStream: true } a } ? _audio.GetTimePlayed(a.Stream) : 0f;

    /// <summary>The current track's fade level, 0..1 (before the Music bus volume); 0 if none.</summary>
    public float MusicFade => _current.Active ? _current.Gain : 0f;

    /// <summary>
    /// Plays <paramref name="music"/> from the start on the <see cref="AudioBus.Music"/> bus, replacing whatever is
    /// playing at once. If the track is still loading it starts when ready.
    /// </summary>
    /// <param name="music">The track.</param>
    /// <param name="loop">Start again at the end.</param>
    /// <param name="fadeIn">Seconds to fade in from silence; 0 starts at full volume.</param>
    /// <exception cref="ArgumentException">The handle is invalid.</exception>
    public void PlayMusic(Music music, bool loop = true, float fadeIn = 0f)
    {
        if (!music.IsValid) throw new ArgumentException("The music handle is invalid.", nameof(music));
        StopDeck(_outgoing);
        StopDeck(_current);
        StartDeck(_current, music.Id, loop, fadeIn);
        _musicPaused = false;
    }

    /// <summary>Stops the music, fading out over <paramref name="fadeOut"/> seconds (0 stops at once).</summary>
    public void StopMusic(float fadeOut = 0f)
    {
        StopDeck(_outgoing);
        if (!_current.Active) return;
        (_current, _outgoing) = (_outgoing, _current);
        FadeOut(_outgoing, fadeOut);
    }

    /// <summary>
    /// Fades the current track out while <paramref name="music"/> fades in, both over <paramref name="seconds"/>.
    /// With nothing playing it just fades in. Crossfading to the track already playing does nothing; to the track
    /// still fading out, it fades back in. Called during another fade, it continues from the current volumes: the
    /// louder of the two playing tracks fades out from where it is, and only the quieter one (two tracks can sound at
    /// once) is dropped.
    /// </summary>
    /// <exception cref="ArgumentException">The handle is invalid.</exception>
    public void CrossfadeTo(Music music, float seconds, bool loop = true)
    {
        if (!music.IsValid) throw new ArgumentException("The music handle is invalid.", nameof(music));
        if (seconds <= 0f || !_current.Active && !_outgoing.Active)
        {
            if (_current.Active && _current.Id == music.Id) return;
            if (seconds <= 0f) PlayMusic(music, loop);
            else PlayMusic(music, loop, seconds);
            return;
        }
        _musicPaused = false;
        if (_current.Active && _current.Id == music.Id)
        {
            FadeTo(_current, 1f, seconds);
            return;
        }
        if (_outgoing.Active && _outgoing.Id == music.Id)
        {
            (_current, _outgoing) = (_outgoing, _current);
            _current.Loop = loop;
            if (_current.Asset is { HasStream: true } a) _audio.SetLooping(a.Stream, loop);
            FadeTo(_current, 1f, seconds);
            FadeOut(_outgoing, seconds);
            return;
        }
        // Keep the louder track fading out from its current gain; drop the quieter one to free its deck.
        if (_outgoing.Active && (!_current.Active || _outgoing.Gain > _current.Gain))
            StopDeck(_current);
        else
        {
            StopDeck(_outgoing);
            (_current, _outgoing) = (_outgoing, _current);
        }
        FadeOut(_outgoing, seconds);
        StartDeck(_current, music.Id, loop, seconds);
    }

    /// <summary>Pauses the music (fades included) until <see cref="ResumeMusic"/>.</summary>
    public void PauseMusic() => _musicPaused = true;

    /// <summary>Resumes music paused with <see cref="PauseMusic"/>.</summary>
    public void ResumeMusic() => _musicPaused = false;

    // ================================================================ sources

    /// <summary>
    /// Starts (or restarts) the entity's <see cref="AudioSource"/> from the beginning, whatever its
    /// <see cref="AudioSource.PlayOnSpawn"/>. It starts in this frame's audio update, once its sound is loaded.
    /// </summary>
    /// <exception cref="ArgumentException">The entity is dead or has no <see cref="AudioSource"/>.</exception>
    public void PlaySource(Entity entity)
    {
        if (!entity.IsAlive || !entity.Has<AudioSource>())
            throw new ArgumentException("The entity has no AudioSource.", nameof(entity));
        ref var e = ref CollectionsMarshal.GetValueRefOrAddDefault(_sources, entity.Id, out var exists);
        if (exists && e.Entity == entity) StopVoice(e.Voice);
        else e = new SourceEntry { Entity = entity, Sound = entity.Get<AudioSource>().Sound, Seen = _frame };
        e.Voice = default;
        e.Requested = true;
        e.Stopped = false;
    }

    /// <summary>Stops the entity's <see cref="AudioSource"/>; it stays silent until <see cref="PlaySource"/>. Does nothing if it isn't playing.</summary>
    public void StopSource(Entity entity)
    {
        ref var e = ref CollectionsMarshal.GetValueRefOrNullRef(_sources, entity.Id);
        if (System.Runtime.CompilerServices.Unsafe.IsNullRef(ref e) || e.Entity != entity) return;
        StopVoice(e.Voice);
        e.Voice = default;
        e.Started = true;
        e.Stopped = true;
        e.Requested = false;
    }

    /// <summary>The voice the entity's <see cref="AudioSource"/> is playing, or an invalid voice.</summary>
    public Voice GetSourceVoice(Entity entity) =>
        _sources.TryGetValue(entity.Id, out var e) && e.Entity == entity && TryResolve(e.Voice, out _) ? e.Voice : default;

    // ================================================================ zones

    /// <summary>Starts <paramref name="sound"/> looping on <paramref name="bus"/> (ambience loops); invalid while not loaded or without a device.</summary>
    internal Voice PlayLoop(Sound sound, float volume, AudioBus bus)
    {
        var busId = BusIndex(bus, AudioBus.Sfx);
        if (!_assets.TryGet<SoundAsset>(sound.Id, out var asset) || !asset.HasBase) return default;
        return PlayVoice(asset, volume, 1f, 0f, busId, loop: true, 1f, 0f);
    }

    /// <summary>The listener now (as <see cref="Update"/> finds it): its position and right axis.</summary>
    internal bool TryGetListener(out Vector3 position, out Vector3 right)
    {
        FindListener(); // also without an audio device (the upkeep skips it then), so zone weights stay right
        position = _listenerPos;
        right = _listenerRight;
        return _hasListener;
    }

    // ================================================================ per frame

    /// <summary>The per-frame upkeep: music streams and fades, sources and spatialization, pause, finished voices.</summary>
    internal void Update()
    {
        if (!_audio.Ready) return;
        var dt = (float)_time.RealDelta;
        UpdateDeck(_current, dt);
        UpdateDeck(_outgoing, dt);
        UpdateSources();

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var s = ref _slots[i];
            if (!s.Active) continue;
            var sound = s.Asset!.Aliases[s.Alias];
            var pause = ShouldPause(s.Bus);
            if (pause != s.Paused)
            {
                if (pause) _audio.Pause(sound);
                else _audio.Resume(sound);
                s.Paused = pause;
            }
            if (!s.Paused && !_audio.IsPlaying(sound))
            {
                if (!s.Loop)
                {
                    Free(i);
                    continue;
                }
                _audio.Play(sound);
            }
            Apply(ref s);
        }
    }

    /// <summary>Stops everything before the sounds and music are unloaded at shutdown.</summary>
    internal void Shutdown()
    {
        StopAll();
        StopDeck(_outgoing);
        StopDeck(_current);
        _sources.Clear();
    }

    /// <summary>Called by the sound loader before a sound is freed (release or hot reload): its voices end.</summary>
    internal void ReleaseVoicesOf(SoundAsset asset)
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var s = ref _slots[i];
            if (!s.Active || s.Asset != asset) continue;
            _audio.Stop(asset.Aliases[s.Alias]);
            Free(i);
        }
    }

    /// <summary>Called by the music loader before a stream is closed: a deck playing it waits for the asset to come back (hot reload) or ends.</summary>
    internal void ReleaseMusic(MusicAsset asset)
    {
        Detach(_current, asset);
        Detach(_outgoing, asset);

        void Detach(Deck deck, MusicAsset asset)
        {
            if (deck.Asset != asset) return;
            if (asset.HasStream) _audio.Stop(asset.Stream);
            deck.Asset = null;
        }
    }

    // ================================================================ voice internals

    private Voice PlayVoice(SoundAsset asset, float volume, float pitch, float pan, int bus, bool loop, float gain, float spatialPan,
        bool positioned = false, Vector3 position = default)
    {
        if (!_audio.Ready) return default;
        var index = AcquireSlot();
        var alias = AcquireAlias(asset, index);
        ref var s = ref _slots[index];
        s.Active = true;
        s.Asset = asset;
        s.Alias = alias;
        s.Volume = Math.Max(0f, volume);
        s.Pitch = pitch;
        s.Pan = Math.Clamp(pan, -1f, 1f);
        s.Bus = bus;
        s.Loop = loop;
        s.SpatialGain = gain;
        s.SpatialPan = spatialPan;
        s.Started = ++_started;
        s.Paused = false;
        s.AppliedVolume = -1f;
        s.AppliedPan = float.NaN;
        s.AppliedSend = 0f; // a new or reused alias starts dry (Free removed its last send)
        s.Positioned = positioned;
        s.Position = position;
        _active++;
        var sound = asset.Aliases[alias];
        _audio.SetPitch(sound, pitch);
        Apply(ref s);
        _audio.Play(sound);
        if (ShouldPause(bus))
        {
            _audio.Pause(sound);
            s.Paused = true;
        }
        return new Voice(index + 1, s.Generation);
    }

    private int AcquireSlot()
    {
        if (_active >= _maxVoices) ReclaimFinished();
        while (_active >= _maxVoices) Steal();
        for (var i = 0; i < _slots.Length; i++)
            if (!_slots[i].Active) return i;
        var index = _slots.Length;
        Array.Resize(ref _slots, _slots.Length * 2);
        return index;
    }

    private int AcquireAlias(SoundAsset asset, int slot)
    {
        for (var k = 0; k < asset.AliasOwner.Count; k++)
        {
            if (asset.AliasOwner[k] >= 0) continue;
            asset.AliasOwner[k] = slot;
            return k;
        }
        asset.Aliases.Add(_audio.CreateVoice(asset.Clip));
        asset.AliasOwner.Add(slot);
        return asset.Aliases.Count - 1;
    }

    /// <summary>Frees voices that have ended but haven't been collected by the frame update yet.</summary>
    private void ReclaimFinished()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var s = ref _slots[i];
            if (s.Active && !IsAudible(ref s)) Free(i);
        }
    }

    private void Steal()
    {
        var victim = -1;
        for (var i = 0; i < _slots.Length; i++)
        {
            ref var s = ref _slots[i];
            if (!s.Active) continue;
            if (victim < 0) { victim = i; continue; }
            ref var v = ref _slots[victim];
            var better = Stealing == VoiceStealing.Quietest
                ? s.AppliedVolume < v.AppliedVolume || (s.AppliedVolume == v.AppliedVolume && s.Started < v.Started)
                : s.Started < v.Started;
            if (better) victim = i;
        }
        if (victim < 0) return;
        ref var x = ref _slots[victim];
        _audio.Stop(x.Asset!.Aliases[x.Alias]);
        Free(victim);
    }

    private void Free(int index)
    {
        ref var s = ref _slots[index];
        if (!s.Active) return;
        if (s.Asset is { } asset && s.Alias < asset.AliasOwner.Count)
        {
            asset.AliasOwner[s.Alias] = -1;
            if (s.AppliedSend != 0f) _audio.SetSend(asset.Aliases[s.Alias], 0f); // the alias goes back to the pool dry
        }
        s.AppliedSend = 0f;
        s.Active = false;
        s.Asset = null;
        s.Generation++;
        _active--;
    }

    private bool TryResolve(Voice voice, out int index)
    {
        index = voice.Slot - 1;
        return index >= 0 && index < _slots.Length && _slots[index].Active && _slots[index].Generation == voice.Generation;
    }

    private bool IsAudible(ref VoiceSlot s) => s.Paused || s.Loop || _audio.IsPlaying(s.Asset!.Aliases[s.Alias]);

    private void StopVoice(Voice voice) => Stop(voice);

    private bool ShouldPause(int bus) => _time.Paused && _buses[bus].Pauses;

    private void Apply(ref VoiceSlot s)
    {
        var sound = s.Asset!.Aliases[s.Alias];
        var volume = s.Volume * s.SpatialGain * _buses[s.Bus].Effective;
        if (volume != s.AppliedVolume)
        {
            _audio.SetVolume(sound, volume);
            s.AppliedVolume = volume;
        }
        var pan = Math.Clamp(s.Pan + s.SpatialPan, -1f, 1f);
        if (pan != s.AppliedPan)
        {
            _audio.SetPan(sound, pan);
            s.AppliedPan = pan;
        }
        var send = ReverbSend(ref s, volume);
        if (send != s.AppliedSend && (MathF.Abs(send - s.AppliedSend) > 1e-3f || send == 0f))
        {
            _audio.SetSend(sound, send);
            s.AppliedSend = send;
        }
    }

    /// <summary>
    /// The voice's send to the zone reverb: the wet level of the zones where it is (its source's position, or the
    /// listener's for a voice without one) times its bus's effective send.
    /// </summary>
    private float ReverbSend(ref VoiceSlot s, float volume)
    {
        var busSend = _buses[s.Bus].EffectiveSend;
        if (Reverb == null || !(busSend > 0f) || (!s.Positioned && !_hasListener)) return 0f;
        var at = s.Positioned ? s.Position : _listenerPos;
        var send = Reverb.SendAt(at) * busSend;
        if (volume > 0f) Reverb.Heard(at, send * volume);
        return send;
    }

    // ================================================================ bus internals

    private int AddBus(string name, int parent, bool pauses)
    {
        _buses.Add(new BusData { Name = name, Parent = parent, Pauses = pauses });
        return _buses.Count - 1;
    }

    private int BusIndex(AudioBus bus, AudioBus fallback)
    {
        var id = bus.IsDefault ? fallback.Id : bus.Id;
        if (id < 1 || id >= _buses.Count) throw new ArgumentException($"{bus} doesn't exist.", nameof(bus));
        return id;
    }

    /// <summary>Recomputes effective bus volumes (parents always have lower ids) and applies them to voices and music.</summary>
    private void Recompute()
    {
        for (var i = 1; i < _buses.Count; i++)
        {
            var b = _buses[i];
            var own = b.Muted ? 0f : b.Volume;
            b.Effective = b.Parent == 0 ? own : own * _buses[b.Parent].Effective;
            b.EffectiveSend = b.Parent == 0 ? b.ReverbSend : b.ReverbSend * _buses[b.Parent].EffectiveSend;
        }
        for (var i = 0; i < _slots.Length; i++)
            if (_slots[i].Active) Apply(ref _slots[i]);
        ApplyMusicVolume(_current);
        ApplyMusicVolume(_outgoing);
    }

    // ================================================================ music internals

    private static void StartDeck(Deck deck, int id, bool loop, float fadeIn)
    {
        deck.Id = id;
        deck.Asset = null;
        deck.Active = true;
        deck.Loop = loop;
        deck.Paused = false;
        deck.Gain = fadeIn > 0f ? 0f : 1f;
        deck.Target = 1f;
        deck.Rate = fadeIn > 0f ? 1f / fadeIn : float.PositiveInfinity;
    }

    private void StopDeck(Deck deck)
    {
        if (deck.Asset is { HasStream: true } a) _audio.Stop(a.Stream);
        deck.Asset = null;
        deck.Active = false;
        deck.Id = 0;
    }

    private void FadeOut(Deck deck, float seconds)
    {
        if (seconds <= 0f || deck.Gain <= 0f) StopDeck(deck);
        else FadeTo(deck, 0f, seconds);
    }

    private static void FadeTo(Deck deck, float target, float seconds)
    {
        deck.Target = target;
        deck.Rate = seconds > 0f ? 1f / seconds : float.PositiveInfinity;
    }

    // One frame of a music deck: start it once its asset has loaded, follow pauses, refill the stream, move the fade, and
    // free the deck when it has faded out or a non-looping track has ended.
    private void UpdateDeck(Deck deck, float dt)
    {
        if (!deck.Active) return;
        if (deck.Asset == null)
        {
            if (_assets.TryGet<MusicAsset>(deck.Id, out var asset) && asset.HasStream)
            {
                deck.Asset = asset;
                _audio.SetLooping(asset.Stream, deck.Loop);
                _audio.Stop(asset.Stream);
                _audio.Play(asset.Stream);
                deck.Paused = false;
            }
            else
            {
                if (_assets.GetState(deck.Id) is LoadState.NotLoaded or LoadState.Failed) StopDeck(deck);
                return;
            }
        }
        var stream = deck.Asset.Stream;
        var pause = _musicPaused || ShouldPause(AudioBus.Music.Id);
        if (pause != deck.Paused)
        {
            if (pause) _audio.Pause(stream);
            else _audio.Resume(stream);
            deck.Paused = pause;
        }
        if (pause) return;
        _audio.Update(stream);
        if (deck.Gain != deck.Target)
        {
            var step = float.IsPositiveInfinity(deck.Rate) ? 1f : deck.Rate * dt;
            deck.Gain = deck.Gain < deck.Target ? Math.Min(deck.Target, deck.Gain + step) : Math.Max(deck.Target, deck.Gain - step);
        }
        if (deck.Target <= 0f && deck.Gain <= 0f || !deck.Loop && !_audio.IsPlaying(stream))
        {
            StopDeck(deck);
            return;
        }
        ApplyMusicVolume(deck);
    }

    private void ApplyMusicVolume(Deck deck)
    {
        if (deck is { Active: true, Asset: { HasStream: true } a })
            _audio.SetVolume(a.Stream, deck.Gain * _buses[AudioBus.Music.Id].Effective);
    }

    // ================================================================ source internals

    private void UpdateSources()
    {
        _frame++;
        FindListener();
        var now = _time.RealElapsed;
        foreach (var chunk in _sourceQuery.Chunks)
        {
            var sources = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < sources.Length; i++)
            {
                ref readonly var src = ref sources[i];
                var entity = entities[i];
                ref var e = ref CollectionsMarshal.GetValueRefOrAddDefault(_sources, entity.Id, out var exists);
                if (!exists || e.Entity != entity || e.Sound != src.Sound)
                {
                    if (exists) Stop(e.Voice);
                    e = new SourceEntry { Entity = entity, Sound = src.Sound };
                }
                e.Seen = _frame;

                var gain = 1f;
                var pan = 0f;
                var position = default(Vector3);
                var positioned = false;
                if (src.Spatial && entity.TryGet<RenderMatrix>(out var m))
                {
                    positioned = true;
                    position = m.Value.Translation;
                }
                if (positioned && _hasListener) Spatialize(position, src.MinDistance, src.MaxDistance, out gain, out pan);
                var bus = src.Bus.IsDefault || src.Bus.Id >= _buses.Count ? AudioBus.Sfx.Id : src.Bus.Id;

                if (TryResolve(e.Voice, out var index))
                {
                    ref var s = ref _slots[index];
                    s.Volume = Math.Max(0f, src.Volume);
                    if (s.Pitch != src.Pitch)
                    {
                        s.Pitch = src.Pitch;
                        _audio.SetPitch(s.Asset!.Aliases[s.Alias], src.Pitch);
                    }
                    s.Bus = bus;
                    s.Loop = src.Loop;
                    s.SpatialGain = gain;
                    s.SpatialPan = pan;
                    s.Positioned = positioned;
                    s.Position = position;
                    continue;
                }

                var start = e.Requested
                    || !e.Started && src.PlayOnSpawn
                    || e.Started && src.Loop && !e.Stopped && now >= e.RetryAt;
                if (!start || !_assets.TryGet<SoundAsset>(src.Sound.Id, out var asset) || !asset.HasBase) continue;
                e.Voice = PlayVoice(asset, src.Volume, src.Pitch, 0f, bus, src.Loop, gain, pan, positioned, position);
                e.Started = true;
                e.Requested = false;
                e.RetryAt = now + LoopRetrySeconds;
            }
        }

        // Entities deleted, or whose AudioSource was removed, weren't seen this frame: stop their voices.
        foreach (var (id, entry) in _sources)
        {
            if (entry.Seen == _frame) continue;
            Stop(entry.Voice);
            _sources.Remove(id); // allowed while enumerating
        }
    }

    private void FindListener()
    {
        _hasListener = false;
        foreach (var chunk in _listenerQuery.Chunks)
        {
            if (chunk.Span1.Length == 0) continue;
            SetListener(chunk.Span1[0].Value, chunk.Entities[0].Has<Transform3D>());
            return;
        }
        // The active scene's default camera, if it is a live camera.
        if (_sceneSettings is { HasValue: true } settings && settings.Value.DefaultCamera is { IsAlive: true } scene
            && scene.TryGet<RenderMatrix>(out var sceneMat))
        {
            var is3D = scene.Has<Camera3D>();
            if (is3D || scene.Has<Camera2D>())
            {
                SetListener(sceneMat.Value, is3D);
                return;
            }
        }
        var bestOrder = int.MaxValue;
        foreach (var chunk in _camera3D.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            for (var i = 0; i < cams.Length; i++)
            {
                if (_hasListener && cams[i].Order >= bestOrder) continue;
                bestOrder = cams[i].Order;
                SetListener(mats[i].Value, true);
            }
        }
        if (_hasListener) return;
        foreach (var chunk in _camera2D.Chunks)
        {
            var cams = chunk.Span1;
            var mats = chunk.Span2;
            for (var i = 0; i < cams.Length; i++)
            {
                if (_hasListener && cams[i].Order >= bestOrder) continue;
                bestOrder = cams[i].Order;
                SetListener(mats[i].Value, false);
            }
        }
    }

    private void SetListener(in Matrix4x4 m, bool is3D)
    {
        _hasListener = true;
        _listener3D = is3D;
        _listenerPos = m.Translation;
        var right = new Vector3(m.M11, m.M12, m.M13);
        var len = right.Length();
        _listenerRight = len > 1e-6f ? right / len : Vector3.UnitX;
    }

    private void Spatialize(Vector3 position, float min, float max, out float gain, out float pan)
    {
        min = Math.Max(0f, min);
        max = Math.Max(min, max);
        float distance;
        if (_listener3D)
        {
            var offset = position - _listenerPos;
            distance = offset.Length();
            pan = distance > 1e-5f ? Vector3.Dot(offset / distance, _listenerRight) : 0f;
            if (distance < min && min > 0f) pan *= distance / min; // no jump when passing through the listener
        }
        else
        {
            var dx = position.X - _listenerPos.X;
            var dy = position.Y - _listenerPos.Y;
            distance = MathF.Sqrt(dx * dx + dy * dy);
            pan = max > 0f ? dx / max : 0f;
        }
        pan = Math.Clamp(pan, -1f, 1f);
        gain = Attenuate(distance, min, max);
    }

    private float Attenuate(float distance, float min, float max)
    {
        if (distance <= min) return 1f;
        if (Attenuation == AudioAttenuation.Inverse)
            return min > 0f ? min / Math.Min(distance, max) : 1f;
        return distance >= max ? 0f : 1f - (distance - min) / (max - min);
    }

    // ================================================================ data

    /// <summary>A bus: its own settings, and <c>Effective</c>, the volume with its parents' applied.</summary>
    private sealed class BusData
    {
        public string Name = "";
        public int Parent;
        public float Volume = 1f;
        public bool Muted;
        public bool Pauses;
        public float Effective = 1f;
        public float ReverbSend = 1f;
        public float EffectiveSend = 1f;
    }

    /// <summary>A playing voice: which of the sound's aliases it uses and the values last asked for.</summary>
    private struct VoiceSlot
    {
        public int Generation;
        public bool Active;
        public SoundAsset? Asset;
        public int Alias;
        public float Volume, Pitch, Pan, SpatialGain, SpatialPan;
        public int Bus;
        public bool Loop;
        public bool Paused;
        public long Started;
        public float AppliedVolume, AppliedPan, AppliedSend;
        public bool Positioned;
        public Vector3 Position;
    }

    /// <summary>One of the music players a crossfade runs between.</summary>
    private sealed class Deck
    {
        public int Id;
        public MusicAsset? Asset;
        public bool Active, Loop, Paused;
        public float Gain, Target, Rate;
    }

    /// <summary>An <see cref="AudioSource"/> entity's voice, and whether it has been started.</summary>
    private struct SourceEntry
    {
        public Entity Entity;
        public Sound Sound;
        public Voice Voice;
        public long Seen;
        public bool Started, Requested, Stopped;
        public double RetryAt;
    }
}

/// <summary>Runs <see cref="AudioPlayer"/>'s per-frame upkeep, last in <see cref="Phase.PostUpdate"/>.</summary>
internal sealed class AudioSystem(AudioPlayer audio) : GameSystem
{
    protected override void OnUpdate() => audio.Update();
}

/// <summary>Adds <see cref="AudioPlayer"/>, <see cref="Sounds"/> and <see cref="Musics"/>. Added by <see cref="Client.ClientPlugin"/>.</summary>
internal sealed class AudioPlugin : IPlugin
{
    public void Build(App app)
    {
        var assets = app.Resources.Require<AssetServer>("AudioPlugin (ClientFeatures.Audio)",
            "It comes from Core's AssetsPlugin: keep DefaultPlugins.Assets in AppConfig.DefaultPlugins, or clear ClientFeatures.Audio in WindowConfig.Features.");
        // The backend's audio device (raylib's raudio by default; SilentAudio on the null backend).
        var backend = app.Resources.TryGet<IPlatform>(out var platform) ? platform.Audio : new SilentAudio();
        var audio = app.Resources.Insert(new AudioPlayer(app.World, app.Time, assets,
            app.Resources.TryGet<Scenes.ActiveSceneSettings>(out var sceneSettings) ? sceneSettings : null, backend));
        var sounds = app.Resources.Insert(new Sounds(assets, audio));
        var musics = app.Resources.Insert(new Musics(assets, audio));
        // Ambience zones and reverb areas, right after the player's upkeep has found this frame's listener.
        var ambience = app.Resources.Insert(new Ambience());
        var reverb = app.Resources.Insert(new AudioReverb(backend));
        audio.Reverb = reverb;
        app.OnStartup(a =>
        {
            a.AddSystem(Phase.PostUpdate, new AudioSystem(audio), SystemOrder.Final);
            a.AddSystem(Phase.PostUpdate, new AmbienceSystem(audio, ambience), SystemOrder.Final);
            a.AddSystem(Phase.PostUpdate, new ReverbSystem(audio, reverb), SystemOrder.Final);
        });
        app.OnShutdown(_ => reverb.Detach()); // runs after the shutdown below (reverse order), before the device closes
        // Runs before AssetsPlugin's shutdown (registered earlier) disposes the server, and the runner closes the
        // audio device only after every shutdown callback: voices stop, then aliases, sounds and streams are freed.
        app.OnShutdown(_ =>
        {
            audio.Shutdown();
            musics.UnloadAll();
            sounds.UnloadAll();
        });
    }
}
