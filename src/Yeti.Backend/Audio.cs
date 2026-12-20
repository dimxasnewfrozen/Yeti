namespace Yeti.Backend;

/// <summary>
/// A backend's audio device (docs/design/backend-abstraction.md 2.7): decoded sounds and their voices, streamed music,
/// and a send bus (a sub-mix fed by chosen voices, processed and added into the final mix). One per <see cref="IPlatform"/>, reached through <see cref="IPlatform.Audio"/>. Every
/// member is main thread only, except <see cref="TryDecodeWave"/> and <see cref="ReleaseWave"/>, which loaders call on
/// workers. Handles are opaque: the client keeps its voices, buses and music decks on top of them.
/// </summary>
/// <remarks>
/// The members map 1:1 onto what Yeti's mixer used from raylib's raudio, so the raylib backend is a thin pass-through.
/// When <see cref="Ready"/> is false (no device), the client doesn't create clips, voices or streams, and plays nothing.
/// </remarks>
internal interface IAudioBackend
{
    /// <summary>A short name for logs.</summary>
    string Name { get; }

    /// <summary>
    /// Whether this backend drives a real audio device. False for <see cref="SilentAudio"/>, which never has one by
    /// design, so the runner doesn't warn that no device could be opened.
    /// </summary>
    bool HasDevice { get; }

    /// <summary>Whether <see cref="Start"/> ran and <see cref="Shutdown"/> hasn't: the window exists, so loads may finish.</summary>
    bool Started { get; }

    /// <summary>Whether the device is open and can play. False before <see cref="Start"/>, without a device, and after <see cref="Shutdown"/>.</summary>
    bool Ready { get; }

    /// <summary>
    /// Called by the runner once the window exists. Opens the device when <paramref name="openDevice"/> is set (it is
    /// cleared by <c>YETI_DEBUG_NO_AUDIO=1</c>); <see cref="Ready"/> then says whether that worked.
    /// </summary>
    void Start(bool openDevice);

    /// <summary>Closes the device, after the app's shutdown freed every clip, voice and stream.</summary>
    void Shutdown();

    // ---------------------------------------------------------------- sounds (decoded fully into memory)

    /// <summary>
    /// Decodes an encoded sound file (<paramref name="extension"/> such as <c>.wav</c>, lower case with the dot) into
    /// samples in memory. Worker-safe, and works without a device. False when the data can't be decoded.
    /// </summary>
    bool TryDecodeWave(byte[] encoded, string extension, out AudioWave wave, out float duration);

    /// <summary>Frees decoded samples that didn't become a clip. Worker-safe.</summary>
    void ReleaseWave(AudioWave wave);

    /// <summary>Creates a playable clip from <paramref name="wave"/> (which stays valid; release it after). Default when it fails.</summary>
    AudioClip CreateClip(AudioWave wave);

    /// <summary>Frees a clip. Release its voices first: they share its samples.</summary>
    void ReleaseClip(AudioClip clip);

    /// <summary>Creates a voice on <paramref name="clip"/>: one instance that plays its samples (raylib: a sound alias).</summary>
    AudioVoice CreateVoice(AudioClip clip);

    /// <summary>Frees a voice.</summary>
    void ReleaseVoice(AudioVoice voice);

    /// <summary>Plays the voice from the start.</summary>
    void Play(AudioVoice voice);

    /// <summary>Stops the voice.</summary>
    void Stop(AudioVoice voice);

    /// <summary>Pauses the voice where it is.</summary>
    void Pause(AudioVoice voice);

    /// <summary>Resumes a paused voice.</summary>
    void Resume(AudioVoice voice);

    /// <summary>Whether the voice is playing (not paused, not finished).</summary>
    bool IsPlaying(AudioVoice voice);

    /// <summary>Sets the voice's volume (1 is the clip's level).</summary>
    void SetVolume(AudioVoice voice, float volume);

    /// <summary>Sets the voice's stereo position, -1 (left) to 1 (right).</summary>
    void SetPan(AudioVoice voice, float pan);

    /// <summary>Sets the voice's pitch multiplier.</summary>
    void SetPitch(AudioVoice voice, float pitch);

    /// <summary>
    /// Sets how much of the voice feeds the send bus (<see cref="AttachSendProcessor"/>), on top of its volume: 0 (the
    /// default) none, 1 all of it. The voice's dry signal is unchanged. A backend may cap how many voices feed the bus
    /// at once (the rest stay dry). Releasing the voice removes its send.
    /// </summary>
    void SetSend(AudioVoice voice, float level);

    // ---------------------------------------------------------------- music (streamed while it plays)

    /// <summary>
    /// Opens a stream over an encoded music file. The backend keeps the data as long as the stream, since it decodes
    /// from it while playing. Default when the data can't be opened.
    /// </summary>
    AudioStream OpenStream(byte[] encoded, string extension);

    /// <summary>Closes a stream and frees its data.</summary>
    void ReleaseStream(AudioStream stream);

    /// <summary>The stream's length in seconds.</summary>
    float GetLength(AudioStream stream);

    /// <summary>Sets whether the stream starts again at its end.</summary>
    void SetLooping(AudioStream stream, bool looping);

    /// <summary>Plays the stream from where it is (the start, after <see cref="Stop(AudioStream)"/>).</summary>
    void Play(AudioStream stream);

    /// <summary>Stops the stream and rewinds it.</summary>
    void Stop(AudioStream stream);

    /// <summary>Pauses the stream.</summary>
    void Pause(AudioStream stream);

    /// <summary>Resumes a paused stream.</summary>
    void Resume(AudioStream stream);

    /// <summary>Feeds the stream's buffers; called every frame while it plays.</summary>
    void Update(AudioStream stream);

    /// <summary>Whether the stream is playing.</summary>
    bool IsPlaying(AudioStream stream);

    /// <summary>Sets the stream's volume.</summary>
    void SetVolume(AudioStream stream, float volume);

    /// <summary>Seconds played.</summary>
    float GetTimePlayed(AudioStream stream);

    // ---------------------------------------------------------------- send bus (M21)

    /// <summary>
    /// Hooks <paramref name="process"/> on the send bus. Once per device block, on the audio thread, after every voice is
    /// mixed, it gets the send sub-mix (what the voices with a <see cref="SetSend"/> level fed, already scaled by their
    /// volume and level), the final mix, both interleaved stereo floats, and the frame count. It adds its output (a
    /// reverb's tail, say) into the mix and must not keep the pointers. The send buffer is cleared after. One processor
    /// at a time; the device is shared by every App in the process, so callers count users.
    /// </summary>
    unsafe void AttachSendProcessor(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process);

    /// <summary>Removes a hook added by <see cref="AttachSendProcessor"/>.</summary>
    unsafe void DetachSendProcessor(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process);
}

/// <summary>Decoded sound samples in memory (CPU only). <c>default</c> is invalid.</summary>
/// <param name="Id">The backend's id; 0 for invalid.</param>
internal readonly record struct AudioWave(int Id)
{
    /// <summary>Whether it refers to something.</summary>
    public bool IsValid => Id > 0;
}

/// <summary>A sound's samples on the device. <c>default</c> is invalid.</summary>
/// <param name="Id">The backend's id; 0 for invalid.</param>
internal readonly record struct AudioClip(int Id)
{
    /// <summary>Whether it refers to something.</summary>
    public bool IsValid => Id > 0;
}

/// <summary>One playing instance of a clip. <c>default</c> is invalid.</summary>
/// <param name="Id">The backend's id; 0 for invalid.</param>
internal readonly record struct AudioVoice(int Id)
{
    /// <summary>Whether it refers to something.</summary>
    public bool IsValid => Id > 0;
}

/// <summary>A streamed music track. <c>default</c> is invalid.</summary>
/// <param name="Id">The backend's id; 0 for invalid.</param>
internal readonly record struct AudioStream(int Id)
{
    /// <summary>Whether it refers to something.</summary>
    public bool IsValid => Id > 0;
}
