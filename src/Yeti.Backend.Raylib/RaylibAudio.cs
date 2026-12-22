using System.Runtime.InteropServices;
using Rl = Raylib_cs.Raylib;
using RlMusic = Raylib_cs.Music;
using RlSound = Raylib_cs.Sound;
using RlWave = Raylib_cs.Wave;

namespace Yeti.Backend.Raylib;

/// <summary>
/// raylib's audio (raudio, miniaudio underneath) behind <see cref="IAudioBackend"/>: waves decoded on workers, sounds
/// and their aliases as clips and voices, music streams over native copies of the file, and the send bus
/// (<see cref="RaylibSendBus"/>: per-voice stream processors that feed a sub-mix, and the mixed-audio processor).
/// </summary>
/// <remarks>
/// raudio's device is global to the process, so <see cref="Ready"/> is raylib's, shared by every App, as before. Handles
/// index tables of raylib structs; a released or invalid handle reads a zeroed struct, which raudio ignores.
/// </remarks>
internal sealed unsafe class RaylibAudio : IAudioBackend
{
    private readonly Lock _waveGate = new();
    private readonly HandleTable<RlWave> _waves = new();
    private readonly HandleTable<RlSound> _clips = new();
    private readonly HandleTable<RlSound> _voices = new();
    private readonly HandleTable<StreamEntry> _streams = new();
    private readonly Dictionary<int, float> _volumes = []; // each voice's last volume, for its send

    /// <inheritdoc />
    public bool HasDevice => true;

    /// <inheritdoc />
    public bool Started { get; private set; }

    /// <inheritdoc />
    public bool Ready => Rl.IsAudioDeviceReady();

    /// <inheritdoc />
    public void Start(bool openDevice)
    {
        Started = true;
        if (openDevice) Rl.InitAudioDevice();
    }

    /// <inheritdoc />
    public void Shutdown()
    {
        Started = false;
        if (Rl.IsAudioDeviceReady()) Rl.CloseAudioDevice();
    }

    // ---------------------------------------------------------------- sounds

    /// <inheritdoc />
    public bool TryDecodeWave(byte[] encoded, string extension, out AudioWave wave, out float duration)
    {
        var w = Rl.LoadWaveFromMemory(extension, encoded);
        if (!Rl.IsWaveValid(w))
        {
            if (w.FrameCount != 0) Rl.UnloadWave(w);
            wave = default;
            duration = 0f;
            return false;
        }
        duration = w.SampleRate > 0 ? (float)w.FrameCount / w.SampleRate : 0f;
        lock (_waveGate) wave = new AudioWave(_waves.Add(w));
        return true;
    }

    /// <inheritdoc />
    public void ReleaseWave(AudioWave wave)
    {
        RlWave w;
        lock (_waveGate)
            if (!_waves.Remove(wave.Id, out w)) return;
        if (w.FrameCount != 0) Rl.UnloadWave(w);
    }

    /// <inheritdoc />
    public AudioClip CreateClip(AudioWave wave)
    {
        RlWave w;
        lock (_waveGate) w = _waves.Get(wave.Id);
        var sound = Rl.LoadSoundFromWave(w);
        if (!Rl.IsSoundValid(sound)) return default;
        return new AudioClip(_clips.Add(sound));
    }

    /// <inheritdoc />
    public void ReleaseClip(AudioClip clip)
    {
        if (_clips.Remove(clip.Id, out var sound)) Rl.UnloadSound(sound);
    }

    /// <inheritdoc />
    public AudioVoice CreateVoice(AudioClip clip) =>
        _clips.Contains(clip.Id) ? new AudioVoice(_voices.Add(Rl.LoadSoundAlias(_clips.Get(clip.Id)))) : default;

    /// <inheritdoc />
    public void ReleaseVoice(AudioVoice voice)
    {
        if (!_voices.Contains(voice.Id)) return;
        RaylibSendBus.Release(_voices.Get(voice.Id)); // its tap first: it reads the alias's buffer
        _volumes.Remove(voice.Id);
        if (_voices.Remove(voice.Id, out var alias)) Rl.UnloadSoundAlias(alias);
    }

    /// <inheritdoc />
    public void Play(AudioVoice voice) => Rl.PlaySound(_voices.Get(voice.Id));

    /// <inheritdoc />
    public void Stop(AudioVoice voice) => Rl.StopSound(_voices.Get(voice.Id));

    /// <inheritdoc />
    public void Pause(AudioVoice voice) => Rl.PauseSound(_voices.Get(voice.Id));

    /// <inheritdoc />
    public void Resume(AudioVoice voice) => Rl.ResumeSound(_voices.Get(voice.Id));

    /// <inheritdoc />
    public bool IsPlaying(AudioVoice voice) => Rl.IsSoundPlaying(_voices.Get(voice.Id));

    /// <inheritdoc />
    public void SetVolume(AudioVoice voice, float volume)
    {
        Rl.SetSoundVolume(_voices.Get(voice.Id), volume);
        if (!_voices.Contains(voice.Id)) return;
        _volumes[voice.Id] = volume;
        RaylibSendBus.SetVolume(_voices.Get(voice.Id), volume);
    }

    /// <inheritdoc />
    public void SetPan(AudioVoice voice, float pan) => Rl.SetSoundPan(_voices.Get(voice.Id), pan);

    /// <inheritdoc />
    public void SetPitch(AudioVoice voice, float pitch) => Rl.SetSoundPitch(_voices.Get(voice.Id), pitch);

    /// <inheritdoc />
    public void SetSend(AudioVoice voice, float level)
    {
        if (!_voices.Contains(voice.Id)) return;
        RaylibSendBus.SetLevel(_voices.Get(voice.Id), level, _volumes.TryGetValue(voice.Id, out var v) ? v : 1f);
    }

    // ---------------------------------------------------------------- music

    /// <inheritdoc />
    public AudioStream OpenStream(byte[] encoded, string extension)
    {
        // raylib decodes from this memory while the music plays, so it lives as long as the stream.
        var data = (byte*)NativeMemory.Alloc((nuint)Math.Max(encoded.Length, 1));
        encoded.AsSpan().CopyTo(new Span<byte>(data, encoded.Length));
        var ext = new byte[extension.Length + 1]; // NUL-terminated for raylib
        System.Text.Encoding.ASCII.GetBytes(extension, ext);
        RlMusic music;
        fixed (byte* e = ext)
            music = Rl.LoadMusicStreamFromMemory((sbyte*)e, data, encoded.Length);
        if (!Rl.IsMusicValid(music))
        {
            NativeMemory.Free(data);
            return default;
        }
        return new AudioStream(_streams.Add(new StreamEntry { Music = music, Data = data }));
    }

    /// <inheritdoc />
    public void ReleaseStream(AudioStream stream)
    {
        if (!_streams.Remove(stream.Id, out var entry)) return;
        Rl.UnloadMusicStream(entry.Music);
        NativeMemory.Free(entry.Data); // after the stream: it decodes from this memory
    }

    /// <inheritdoc />
    public float GetLength(AudioStream stream) => Rl.GetMusicTimeLength(_streams.Get(stream.Id).Music);

    /// <inheritdoc />
    public void SetLooping(AudioStream stream, bool looping) => _streams.Get(stream.Id).Music.Looping = looping;

    /// <inheritdoc />
    public void Play(AudioStream stream) => Rl.PlayMusicStream(_streams.Get(stream.Id).Music);

    /// <inheritdoc />
    public void Stop(AudioStream stream) => Rl.StopMusicStream(_streams.Get(stream.Id).Music);

    /// <inheritdoc />
    public void Pause(AudioStream stream) => Rl.PauseMusicStream(_streams.Get(stream.Id).Music);

    /// <inheritdoc />
    public void Resume(AudioStream stream) => Rl.ResumeMusicStream(_streams.Get(stream.Id).Music);

    /// <inheritdoc />
    public void Update(AudioStream stream) => Rl.UpdateMusicStream(_streams.Get(stream.Id).Music);

    /// <inheritdoc />
    public bool IsPlaying(AudioStream stream) => Rl.IsMusicStreamPlaying(_streams.Get(stream.Id).Music);

    /// <inheritdoc />
    public void SetVolume(AudioStream stream, float volume) => Rl.SetMusicVolume(_streams.Get(stream.Id).Music, volume);

    /// <inheritdoc />
    public float GetTimePlayed(AudioStream stream) => Rl.GetMusicTimePlayed(_streams.Get(stream.Id).Music);

    // ---------------------------------------------------------------- send bus

    /// <inheritdoc />
    public void AttachSendProcessor(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process) => RaylibSendBus.Attach(process);

    /// <inheritdoc />
    public void DetachSendProcessor(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process) => RaylibSendBus.Detach(process);

    /// <summary>A music stream and the native copy of its file, which raylib reads from while it plays.</summary>
    private struct StreamEntry
    {
        public RlMusic Music;
        public byte* Data;
    }
}

/// <summary>
/// A table of structs behind 1-based int handles, reusing freed slots. Main thread only (callers lock otherwise). Reading
/// a free or invalid handle gives a zeroed scratch value, so a stale handle never reaches someone else's struct.
/// </summary>
internal sealed class HandleTable<T> where T : struct
{
    private T[] _items = new T[16];
    private bool[] _used = new bool[16];
    private readonly Stack<int> _free = new();
    private int _next;
    private T _scratch;

    /// <summary>Handles in use.</summary>
    public int Count { get; private set; }

    /// <summary>Stores <paramref name="item"/> and returns its handle (1 or more).</summary>
    public int Add(in T item)
    {
        if (!_free.TryPop(out var index))
        {
            index = _next++;
            if (index == _items.Length)
            {
                Array.Resize(ref _items, _items.Length * 2);
                Array.Resize(ref _used, _used.Length * 2);
            }
        }
        _items[index] = item;
        _used[index] = true;
        Count++;
        return index + 1;
    }

    /// <summary>Whether <paramref name="id"/> is in use.</summary>
    public bool Contains(int id) => id > 0 && id <= _next && _used[id - 1];

    /// <summary>The item, by reference; a zeroed scratch value for a free or invalid handle.</summary>
    public ref T Get(int id)
    {
        if (Contains(id)) return ref _items[id - 1];
        _scratch = default;
        return ref _scratch;
    }

    /// <summary>Frees the handle and hands back its item. False (and default) if it wasn't in use.</summary>
    public bool Remove(int id, out T item)
    {
        if (!Contains(id))
        {
            item = default;
            return false;
        }
        item = _items[id - 1];
        _items[id - 1] = default;
        _used[id - 1] = false;
        _free.Push(id - 1);
        Count--;
        return true;
    }
}
