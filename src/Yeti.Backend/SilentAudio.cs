namespace Yeti.Backend;

/// <summary>
/// Audio that plays nothing: the null backend's, and a probe for tests.
/// </summary>
/// <remarks>
/// <para>By default it is a missing device: <see cref="Ready"/> stays false, so sounds and music load silent and play
/// nothing, exactly as on a machine without audio output. <see cref="HasDevice"/> is false, so the runner doesn't warn.</para>
/// <para>With <c>simulateDevice</c> it acts as an open device that outputs nothing but remembers what it was told: each
/// voice's and stream's volume, pan, pitch, send and play state, and the send-bus hook. Tests run Yeti's mixer (buses, pausing,
/// voice stealing, music fades, sources) against it. Voices and streams play until stopped or until a test calls
/// <see cref="Finish(AudioVoice)"/>; decoding accepts any non-empty data with a length of 0 seconds.</para>
/// <para>Not thread-safe beyond what <see cref="IAudioBackend"/> asks: decoding from workers is.</para>
/// </remarks>
internal sealed class SilentAudio(bool simulateDevice = false) : IAudioBackend
{
    private readonly Lock _waveGate = new();
    private readonly HashSet<int> _waves = [];
    private readonly Dictionary<int, AudioClip> _clips = [];
    private readonly Dictionary<int, VoiceState> _voices = [];
    private readonly Dictionary<int, StreamState> _streams = [];
    private int _nextWave, _nextId;
    private bool _open;

    /// <inheritdoc />
    public string Name => simulateDevice ? "silent (simulated device)" : "silent";

    /// <inheritdoc />
    public bool HasDevice => false;

    /// <inheritdoc />
    public bool Started { get; private set; }

    /// <inheritdoc />
    public bool Ready => _open;

    /// <summary>Waves decoded and not yet released.</summary>
    public int LiveWaves
    {
        get
        {
            lock (_waveGate) return _waves.Count;
        }
    }

    /// <summary>Clips created and not yet released.</summary>
    public int LiveClips => _clips.Count;

    /// <summary>Voices created and not yet released.</summary>
    public int LiveVoices => _voices.Count;

    /// <summary>Streams opened and not yet released.</summary>
    public int LiveStreams => _streams.Count;

    /// <summary>How many send-bus processors are hooked now.</summary>
    public int SendProcessors { get; private set; }

    /// <summary>Every live voice's state, for tests.</summary>
    public IEnumerable<VoiceState> Voices => _voices.Values;

    /// <summary>Every live stream's state, for tests.</summary>
    public IEnumerable<StreamState> Streams => _streams.Values;

    /// <inheritdoc />
    public void Start(bool openDevice)
    {
        Started = true;
        _open = simulateDevice && openDevice;
    }

    /// <inheritdoc />
    public void Shutdown()
    {
        Started = false;
        _open = false;
    }

    /// <summary>A voice's state; throws for one that was released.</summary>
    public VoiceState Get(AudioVoice voice) => _voices[voice.Id];

    /// <summary>A stream's state; throws for one that was released.</summary>
    public StreamState Get(AudioStream stream) => _streams[stream.Id];

    /// <summary>Ends a voice as if its clip played to the end.</summary>
    public void Finish(AudioVoice voice) => _voices[voice.Id].Playing = false;

    /// <summary>Ends a stream as if it played to the end without looping.</summary>
    public void Finish(AudioStream stream) => _streams[stream.Id].Playing = false;

    // ---------------------------------------------------------------- sounds

    /// <inheritdoc />
    public bool TryDecodeWave(byte[] encoded, string extension, out AudioWave wave, out float duration)
    {
        duration = 0f;
        if (encoded.Length == 0)
        {
            wave = default;
            return false;
        }
        lock (_waveGate)
        {
            wave = new AudioWave(++_nextWave);
            _waves.Add(wave.Id);
        }
        return true;
    }

    /// <inheritdoc />
    public void ReleaseWave(AudioWave wave)
    {
        lock (_waveGate) _waves.Remove(wave.Id);
    }

    /// <inheritdoc />
    public AudioClip CreateClip(AudioWave wave)
    {
        lock (_waveGate)
            if (!_waves.Contains(wave.Id)) return default;
        var clip = new AudioClip(++_nextId);
        _clips.Add(clip.Id, clip);
        return clip;
    }

    /// <inheritdoc />
    public void ReleaseClip(AudioClip clip) => _clips.Remove(clip.Id);

    /// <inheritdoc />
    public AudioVoice CreateVoice(AudioClip clip)
    {
        if (!_clips.ContainsKey(clip.Id)) return default;
        var voice = new AudioVoice(++_nextId);
        _voices.Add(voice.Id, new VoiceState(voice, clip));
        return voice;
    }

    /// <inheritdoc />
    public void ReleaseVoice(AudioVoice voice) => _voices.Remove(voice.Id);

    /// <inheritdoc />
    public void Play(AudioVoice voice)
    {
        if (!_voices.TryGetValue(voice.Id, out var v)) return;
        v.Playing = true;
        v.Paused = false;
        v.Plays++;
    }

    /// <inheritdoc />
    public void Stop(AudioVoice voice)
    {
        if (!_voices.TryGetValue(voice.Id, out var v)) return;
        v.Playing = false;
        v.Paused = false;
    }

    /// <inheritdoc />
    public void Pause(AudioVoice voice)
    {
        if (_voices.TryGetValue(voice.Id, out var v)) v.Paused = true; // as raudio: the flag, whatever the state
    }

    /// <inheritdoc />
    public void Resume(AudioVoice voice)
    {
        if (_voices.TryGetValue(voice.Id, out var v)) v.Paused = false;
    }

    /// <inheritdoc />
    public bool IsPlaying(AudioVoice voice) => _voices.TryGetValue(voice.Id, out var v) && v.Playing && !v.Paused;

    /// <inheritdoc />
    public void SetVolume(AudioVoice voice, float volume)
    {
        if (_voices.TryGetValue(voice.Id, out var v)) v.Volume = volume;
    }

    /// <inheritdoc />
    public void SetPan(AudioVoice voice, float pan)
    {
        if (_voices.TryGetValue(voice.Id, out var v)) v.Pan = pan;
    }

    /// <inheritdoc />
    public void SetPitch(AudioVoice voice, float pitch)
    {
        if (_voices.TryGetValue(voice.Id, out var v)) v.Pitch = pitch;
    }

    /// <inheritdoc />
    public void SetSend(AudioVoice voice, float level)
    {
        if (_voices.TryGetValue(voice.Id, out var v)) v.Send = level;
    }

    // ---------------------------------------------------------------- music

    /// <inheritdoc />
    public AudioStream OpenStream(byte[] encoded, string extension)
    {
        if (encoded.Length == 0) return default;
        var stream = new AudioStream(++_nextId);
        _streams.Add(stream.Id, new StreamState(stream));
        return stream;
    }

    /// <inheritdoc />
    public void ReleaseStream(AudioStream stream) => _streams.Remove(stream.Id);

    /// <inheritdoc />
    public float GetLength(AudioStream stream) => 0f;

    /// <inheritdoc />
    public void SetLooping(AudioStream stream, bool looping)
    {
        if (_streams.TryGetValue(stream.Id, out var s)) s.Looping = looping;
    }

    /// <inheritdoc />
    public void Play(AudioStream stream)
    {
        if (!_streams.TryGetValue(stream.Id, out var s)) return;
        s.Playing = true;
        s.Paused = false;
    }

    /// <inheritdoc />
    public void Stop(AudioStream stream)
    {
        if (!_streams.TryGetValue(stream.Id, out var s)) return;
        s.Playing = false;
        s.Paused = false;
    }

    /// <inheritdoc />
    public void Pause(AudioStream stream)
    {
        if (_streams.TryGetValue(stream.Id, out var s)) s.Paused = true;
    }

    /// <inheritdoc />
    public void Resume(AudioStream stream)
    {
        if (_streams.TryGetValue(stream.Id, out var s)) s.Paused = false;
    }

    /// <inheritdoc />
    public void Update(AudioStream stream)
    {
        if (_streams.TryGetValue(stream.Id, out var s)) s.Updates++;
    }

    /// <inheritdoc />
    public bool IsPlaying(AudioStream stream) => _streams.TryGetValue(stream.Id, out var s) && s.Playing && !s.Paused;

    /// <inheritdoc />
    public void SetVolume(AudioStream stream, float volume)
    {
        if (_streams.TryGetValue(stream.Id, out var s)) s.Volume = volume;
    }

    /// <inheritdoc />
    public float GetTimePlayed(AudioStream stream) => 0f;

    // ---------------------------------------------------------------- send bus

    /// <inheritdoc />
    public unsafe void AttachSendProcessor(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process) => SendProcessors++;

    /// <inheritdoc />
    public unsafe void DetachSendProcessor(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process) => SendProcessors = Math.Max(0, SendProcessors - 1);

    /// <summary>What a simulated voice was told.</summary>
    internal sealed class VoiceState(AudioVoice voice, AudioClip clip)
    {
        /// <summary>The voice.</summary>
        public AudioVoice Voice { get; } = voice;

        /// <summary>The clip it plays.</summary>
        public AudioClip Clip { get; } = clip;

        /// <summary>Started and not stopped or finished.</summary>
        public bool Playing { get; set; }

        /// <summary>Paused while playing.</summary>
        public bool Paused { get; set; }

        /// <summary>How many times <c>Play</c> started it.</summary>
        public int Plays { get; set; }

        /// <summary>The last volume set (1 until set).</summary>
        public float Volume { get; set; } = 1f;

        /// <summary>The last pan set.</summary>
        public float Pan { get; set; }

        /// <summary>The last pitch set (1 until set).</summary>
        public float Pitch { get; set; } = 1f;

        /// <summary>The last send level set (0 until set).</summary>
        public float Send { get; set; }
    }

    /// <summary>What a simulated stream was told.</summary>
    internal sealed class StreamState(AudioStream stream)
    {
        /// <summary>The stream.</summary>
        public AudioStream Stream { get; } = stream;

        /// <summary>Started and not stopped or finished.</summary>
        public bool Playing { get; set; }

        /// <summary>Paused while playing.</summary>
        public bool Paused { get; set; }

        /// <summary>Whether it loops.</summary>
        public bool Looping { get; set; } = true;

        /// <summary>The last volume set (1 until set).</summary>
        public float Volume { get; set; } = 1f;

        /// <summary>How many times it was updated (fed).</summary>
        public int Updates { get; set; }
    }
}
