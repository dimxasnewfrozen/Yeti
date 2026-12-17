using Yeti.Assets;
using Rl = Raylib_cs.Raylib;
using RlMusic = Raylib_cs.Music;
using RlSound = Raylib_cs.Sound;
using RlWave = Raylib_cs.Wave;

namespace Yeti.Audio;

/// <summary>
/// A handle to a fully loaded (decoded in memory) sound effect, managed by <see cref="Sounds"/>. Play it with
/// <see cref="AudioPlayer.Play"/> or an <see cref="AudioSource"/>. Copy it freely; <c>default</c> is invalid.
/// </summary>
/// <remarks>It wraps the <see cref="AssetServer"/> id, so a hot reload swaps the new audio in under the same handle and scenes save it as its path.</remarks>
public readonly struct Sound : IEquatable<Sound>, IAssetHandle<Sound>
{
    internal Sound(int id) => Id = id;

    /// <summary>The <see cref="AssetServer"/> id; 0 for invalid handles.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Sounds"/> (it may not be loaded).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <summary>The asset type sounds are registered under.</summary>
    public static Type AssetType => typeof(SoundAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>.</summary>
    public static Sound FromAssetId(int id) => new(id > 0 ? id : 0);

    /// <inheritdoc />
    public bool Equals(Sound other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Sound other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same sound.</summary>
    public static bool operator ==(Sound left, Sound right) => left.Id == right.Id;

    /// <summary>Whether two handles refer to different sounds.</summary>
    public static bool operator !=(Sound left, Sound right) => left.Id != right.Id;

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"Sound({Id})" : "Sound(invalid)";
}

/// <summary>
/// A handle to a streamed music track, managed by <see cref="Musics"/>. Play it with <see cref="AudioPlayer.PlayMusic"/>.
/// Copy it freely; <c>default</c> is invalid.
/// </summary>
/// <remarks>It wraps the <see cref="AssetServer"/> id, so a hot reload swaps the new file in under the same handle (a playing track restarts) and scenes save it as its path.</remarks>
public readonly struct Music : IEquatable<Music>, IAssetHandle<Music>
{
    internal Music(int id) => Id = id;

    /// <summary>The <see cref="AssetServer"/> id; 0 for invalid handles.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Musics"/> (it may not be loaded).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <summary>The asset type music is registered under.</summary>
    public static Type AssetType => typeof(MusicAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>.</summary>
    public static Music FromAssetId(int id) => new(id > 0 ? id : 0);

    /// <inheritdoc />
    public bool Equals(Music other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Music other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same track.</summary>
    public static bool operator ==(Music left, Music right) => left.Id == right.Id;

    /// <summary>Whether two handles refer to different tracks.</summary>
    public static bool operator !=(Music left, Music right) => left.Id != right.Id;

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"Music({Id})" : "Music(invalid)";
}

/// <summary>A sound asset: a wave decoded on a worker, then the base sound plus its pool of aliases (one per concurrent voice).</summary>
internal sealed class SoundAsset
{
    public RlWave Wave;
    public RlSound Base;
    public float Duration;
    public bool HasBase;
    /// <summary>Aliases sharing <see cref="Base"/>'s samples; each plays one voice at a time.</summary>
    public readonly List<RlSound> Aliases = [];
    /// <summary>The voice slot using each alias, or -1 if free.</summary>
    public readonly List<int> AliasOwner = [];
}

/// <summary>
/// A music asset: the file's bytes in native memory, read on a worker through the file provider, and the raylib stream
/// opened over them on the main thread. raylib decodes from that memory while the music plays, so it lives as long as
/// the asset.
/// </summary>
internal sealed unsafe class MusicAsset
{
    public RlMusic Stream;
    public bool HasStream;
    public float Duration;
    public byte* Data;
    public int Size;

    public void FreeData()
    {
        if (Data != null) System.Runtime.InteropServices.NativeMemory.Free(Data);
        Data = null;
        Size = 0;
    }
}

/// <summary>Audio-device checks shared by the sound and music loaders.</summary>
internal static class AudioDevice
{
    /// <summary>
    /// Whether the audio device can take this load. False when the app runs without one, in which case the asset
    /// finishes silent. Throws only for real misuse: finishing a load before the window (and so the device) was opened.
    /// </summary>
    public static bool Ready(AssetLoadContext context)
    {
        if (Rl.IsAudioDeviceReady()) return true;
        if (!Rl.IsWindowReady())
            throw new InvalidOperationException(
                $"'{context.Path}' was loaded before the app started: load sounds and music in app.OnStartup or in a system, " +
                "not while building the app.");
        return false;
    }
}

/// <summary>Decodes sound files on a worker and creates the playable sound on the main thread.</summary>
internal sealed class SoundLoader(AudioPlayer audio) : IAssetLoader<SoundAsset>
{
    public IReadOnlyList<string> Extensions { get; } = [".wav", ".ogg", ".mp3", ".flac", ".qoa"];

    public SoundAsset LoadOnWorker(AssetLoadContext context)
    {
        var bytes = context.ReadAllBytes();
        var ext = Path.GetExtension(context.Path).ToLowerInvariant();
        var wave = Rl.LoadWaveFromMemory(ext, bytes);
        if (!Rl.IsWaveValid(wave))
        {
            if (wave.FrameCount != 0) Rl.UnloadWave(wave);
            throw new InvalidDataException($"Could not decode the sound '{context.Path}'" +
                (ext == ".flac" ? " (this raylib build may not include FLAC support)." : "."));
        }
        return new SoundAsset
        {
            Wave = wave,
            Duration = wave.SampleRate > 0 ? (float)wave.FrameCount / wave.SampleRate : 0f,
        };
    }

    public bool FinishOnMainThread(SoundAsset asset, AssetLoadContext context)
    {
        if (!AudioDevice.Ready(context))
        {
            // No audio device (headless box, no output, driver failure): keep the asset as a silent one. The runner
            // logged the single warning; Play on it returns an invalid voice and sources skip it.
            Rl.UnloadWave(asset.Wave);
            asset.Wave = default;
            return true;
        }
        var sound = Rl.LoadSoundFromWave(asset.Wave);
        Rl.UnloadWave(asset.Wave);
        asset.Wave = default;
        if (!Rl.IsSoundValid(sound)) throw new InvalidDataException($"Could not create the sound '{context.Path}'.");
        asset.Base = sound;
        asset.HasBase = true;
        return true;
    }

    public void Unload(SoundAsset asset)
    {
        audio.ReleaseVoicesOf(asset); // aliases must go before the samples they share
        for (var i = 0; i < asset.Aliases.Count; i++)
        {
            Rl.StopSound(asset.Aliases[i]);
            Rl.UnloadSoundAlias(asset.Aliases[i]);
        }
        asset.Aliases.Clear();
        asset.AliasOwner.Clear();
        if (asset.HasBase) Rl.UnloadSound(asset.Base);
        if (asset.Wave.FrameCount != 0) Rl.UnloadWave(asset.Wave);
        asset.Base = default;
        asset.HasBase = false;
        asset.Wave = default;
    }
}

/// <summary>
/// Reads music files on a worker (through the file provider, into native memory) and opens the stream over that memory
/// on the main thread; raylib decodes from it while playing.
/// </summary>
internal sealed unsafe class MusicLoader(AudioPlayer audio) : IAssetLoader<MusicAsset>
{
    public IReadOnlyList<string> Extensions { get; } = [".wav", ".ogg", ".mp3", ".flac", ".qoa", ".xm", ".mod"];

    public MusicAsset LoadOnWorker(AssetLoadContext context)
    {
        if (context.IsVirtual || !context.Exists(context.Path))
            throw new FileNotFoundException($"Music file not found: '{context.Path}'.", context.Path);
        var bytes = context.ReadAllBytes();
        var asset = new MusicAsset { Size = bytes.Length };
        asset.Data = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));
        bytes.AsSpan().CopyTo(new Span<byte>(asset.Data, bytes.Length));
        return asset;
    }

    public bool FinishOnMainThread(MusicAsset asset, AssetLoadContext context)
    {
        if (!AudioDevice.Ready(context))
        {
            asset.FreeData(); // silent: no audio device (see SoundLoader)
            return true;
        }
        var ext = Path.GetExtension(context.Path).ToLowerInvariant();
        RlMusic stream;
        var extBytes = new byte[ext.Length + 1]; // NUL-terminated for raylib
        System.Text.Encoding.ASCII.GetBytes(ext, extBytes);
        fixed (byte* e = extBytes)
            stream = Rl.LoadMusicStreamFromMemory((sbyte*)e, asset.Data, asset.Size);
        if (!Rl.IsMusicValid(stream))
            throw new InvalidDataException($"Could not open the music '{context.Path}'.");
        asset.Stream = stream;
        asset.HasStream = true;
        asset.Duration = Rl.GetMusicTimeLength(stream);
        return true;
    }

    public void Unload(MusicAsset asset)
    {
        audio.ReleaseMusic(asset);
        if (asset.HasStream)
        {
            Rl.StopMusicStream(asset.Stream);
            Rl.UnloadMusicStream(asset.Stream);
        }
        asset.Stream = default;
        asset.HasStream = false;
        asset.FreeData(); // after the stream: it decodes from this memory
    }
}

/// <summary>
/// Loads sound effects (WAV, OGG, MP3, FLAC, QOA) through the app's <see cref="AssetServer"/>. A resource added by
/// <see cref="Client.ClientPlugin"/>. Sounds are decoded fully into memory; use <see cref="Musics"/> for long tracks.
/// </summary>
/// <remarks>
/// <para>Paths resolve against <see cref="AssetServer.Root"/>. Each load adds a reference; <see cref="Release"/> drops
/// one, and the last release stops the sound's voices and frees it. Everything is freed at shutdown.</para>
/// <para>Decoding happens on a worker; creating the playable sound needs the audio device, so call <see cref="Load"/> in
/// <c>app.OnStartup</c> or in systems, not while building the app. Call from the main thread.</para>
/// <para><b>Hot reload.</b> Saving the file stops the sound's playing voices and swaps the new audio in under the same handle.</para>
/// </remarks>
public sealed class Sounds
{
    private readonly AssetServer _assets;

    internal Sounds(AssetServer assets, AudioPlayer audio)
    {
        _assets = assets;
        assets.Register(new SoundLoader(audio));
    }

    /// <summary>Loads a sound now, or returns the handle of the same file if already loaded. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be decoded.</exception>
    /// <exception cref="NotSupportedException">The extension isn't a supported audio format.</exception>
    /// <exception cref="InvalidOperationException">Called before the app started (the window isn't open yet). Without an audio device the load still succeeds, silent.</exception>
    public Sound Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new Sound(_assets.LoadNow<SoundAsset>(path));
    }

    /// <summary>Starts loading a sound in the background and returns its handle at once. Adds a reference. Playing it before it is loaded does nothing.</summary>
    public Sound LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new Sound(_assets.Load<SoundAsset>(path));
    }

    /// <summary>The sound's load state.</summary>
    public LoadState GetState(Sound sound) => _assets.GetState(sound.Id);

    /// <summary>Whether the sound is loaded and can play. False for a sound loaded silent because there is no audio device.</summary>
    public bool IsLoaded(Sound sound) => _assets.TryGet<SoundAsset>(sound.Id, out var a) && a.HasBase;

    /// <summary>The sound's length in seconds; 0 while it isn't loaded.</summary>
    public float Duration(Sound sound) => _assets.TryGet<SoundAsset>(sound.Id, out var a) ? a.Duration : 0f;

    /// <summary>Drops a reference added by <see cref="Load"/> or <see cref="LoadAsync"/>. The last one stops its voices and frees it.</summary>
    public void Release(Sound sound)
    {
        if (sound.Id > 0) _assets.Release(sound.Id);
    }

    /// <summary>Frees the sound now, whatever its references, stopping its voices. Unloading twice is harmless.</summary>
    public void Unload(Sound sound)
    {
        if (sound.Id <= 0 || _assets.GetPath(sound.Id) == null) return;
        while (_assets.GetRefCount(sound.Id) > 0) _assets.Release(sound.Id);
        _assets.Unpin(sound.Id);
    }

    /// <summary>Frees every sound. Called at shutdown, before the audio device closes.</summary>
    internal void UnloadAll() => _assets.UnloadAll<SoundAsset>();
}

/// <summary>
/// Loads streamed music (OGG, MP3, WAV, FLAC, QOA, XM, MOD) through the app's <see cref="AssetServer"/>. A resource
/// added by <see cref="Client.ClientPlugin"/>. Play tracks with <see cref="AudioPlayer.PlayMusic"/>.
/// </summary>
/// <remarks>
/// <para>A track is streamed from its file while it plays, so opening it is cheap and happens on the main thread.
/// Each load adds a reference; <see cref="Release"/> drops one, and the last release stops it if it is playing.
/// One track can play in only one place at a time. Call from the main thread, after the app has started.</para>
/// <para><b>Hot reload.</b> Saving the file reopens it under the same handle; if it was playing, it restarts.</para>
/// </remarks>
public sealed class Musics
{
    private readonly AssetServer _assets;

    internal Musics(AssetServer assets, AudioPlayer audio)
    {
        _assets = assets;
        assets.Register(new MusicLoader(audio));
    }

    /// <summary>Opens a music file now, or returns the handle of the same file if already open. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file could not be opened as music.</exception>
    /// <exception cref="NotSupportedException">The extension isn't a supported music format.</exception>
    /// <exception cref="InvalidOperationException">Called before the app started (the window isn't open yet). Without an audio device the load still succeeds, silent.</exception>
    public Music Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new Music(_assets.LoadNow<MusicAsset>(path));
    }

    /// <summary>Starts opening a music file and returns its handle at once. Adds a reference. <see cref="AudioPlayer.PlayMusic"/> may be called before it is ready; it starts once loaded.</summary>
    public Music LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new Music(_assets.Load<MusicAsset>(path));
    }

    /// <summary>The track's load state.</summary>
    public LoadState GetState(Music music) => _assets.GetState(music.Id);

    /// <summary>Whether the track is open and can play. False for a track loaded silent because there is no audio device.</summary>
    public bool IsLoaded(Music music) => _assets.TryGet<MusicAsset>(music.Id, out var a) && a.HasStream;

    /// <summary>The track's length in seconds; 0 while it isn't loaded.</summary>
    public float Duration(Music music) => _assets.TryGet<MusicAsset>(music.Id, out var a) ? a.Duration : 0f;

    /// <summary>Drops a reference added by <see cref="Load"/> or <see cref="LoadAsync"/>. The last one stops and closes it.</summary>
    public void Release(Music music)
    {
        if (music.Id > 0) _assets.Release(music.Id);
    }

    /// <summary>Closes the track now, whatever its references. Unloading twice is harmless.</summary>
    public void Unload(Music music)
    {
        if (music.Id <= 0 || _assets.GetPath(music.Id) == null) return;
        while (_assets.GetRefCount(music.Id) > 0) _assets.Release(music.Id);
        _assets.Unpin(music.Id);
    }

    /// <summary>Closes every track. Called at shutdown, before the audio device closes.</summary>
    internal void UnloadAll() => _assets.UnloadAll<MusicAsset>();
}
