namespace Yeti.Audio;

/// <summary>
/// A mixer bus: a group of sounds with a shared volume, mute and pause behaviour. Buses form a tree under
/// <see cref="Master"/>; a voice's effective volume is its own volume times every bus volume up the chain.
/// </summary>
/// <remarks>
/// The built-in buses are <see cref="Master"/>, <see cref="Music"/>, <see cref="Sfx"/> and <see cref="UI"/>. Make more
/// with <see cref="AudioPlayer.CreateBus"/>. <c>default(AudioBus)</c> means "the default bus": <see cref="Sfx"/> for sounds.
/// Custom bus ids are given out in creation order, so a scene that saves one is only meaningful if the game creates
/// its buses in the same order each run.
/// </remarks>
public readonly struct AudioBus : IEquatable<AudioBus>
{
    /// <summary>The bus id: 1 to 4 for the built-ins, higher for custom buses, 0 for the default bus.</summary>
    public readonly int Id;

    internal AudioBus(int id) => Id = id;

    /// <summary>The root bus every other bus feeds into.</summary>
    public static AudioBus Master => new(1);

    /// <summary>The bus music plays on. It keeps playing while the game is paused.</summary>
    public static AudioBus Music => new(2);

    /// <summary>Game sound effects; the default for <see cref="AudioPlayer.Play"/> and <see cref="AudioSource"/>. Pauses with the game.</summary>
    public static AudioBus Sfx => new(3);

    /// <summary>Interface sounds (clicks, menus). Keeps playing while the game is paused.</summary>
    public static AudioBus UI => new(4);

    /// <summary>True for <c>default(AudioBus)</c>, which stands for the default bus.</summary>
    public bool IsDefault => Id == 0;

    /// <inheritdoc />
    public bool Equals(AudioBus other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is AudioBus other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two buses are the same.</summary>
    public static bool operator ==(AudioBus left, AudioBus right) => left.Id == right.Id;

    /// <summary>Whether two buses differ.</summary>
    public static bool operator !=(AudioBus left, AudioBus right) => left.Id != right.Id;

    /// <inheritdoc />
    public override string ToString() => $"AudioBus({Id})";
}

/// <summary>
/// One playing instance of a <see cref="Sound"/>, returned by <see cref="AudioPlayer.Play"/>. Copy it freely; once the
/// sound ends, is stopped or is stolen by the voice limit, the handle goes stale and every call with it does nothing.
/// <c>default</c> is invalid.
/// </summary>
public readonly struct Voice : IEquatable<Voice>
{
    internal readonly int Slot;       // slot index + 1; 0 = invalid
    internal readonly int Generation;

    internal Voice(int slot, int generation)
    {
        Slot = slot;
        Generation = generation;
    }

    /// <summary>True if the handle came from <see cref="AudioPlayer.Play"/> (it may have finished since).</summary>
    public bool IsValid => Slot != 0;

    /// <inheritdoc />
    public bool Equals(Voice other) => Slot == other.Slot && Generation == other.Generation;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Voice other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Slot, Generation);

    /// <summary>Whether two handles are the same voice.</summary>
    public static bool operator ==(Voice left, Voice right) => left.Equals(right);

    /// <summary>Whether two handles are different voices.</summary>
    public static bool operator !=(Voice left, Voice right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"Voice({Slot - 1}#{Generation})" : "Voice(invalid)";
}

/// <summary>Which voice <see cref="AudioPlayer.Play"/> stops when <see cref="AudioPlayer.MaxVoices"/> are already playing.</summary>
public enum VoiceStealing
{
    /// <summary>The voice that started longest ago. The default.</summary>
    Oldest,

    /// <summary>The voice with the lowest effective volume (bus and distance included); the oldest of equals.</summary>
    Quietest,
}

/// <summary>How a spatial <see cref="AudioSource"/> gets quieter with distance from the listener.</summary>
public enum AudioAttenuation
{
    /// <summary>Full volume up to <see cref="AudioSource.MinDistance"/>, falling linearly to silence at <see cref="AudioSource.MaxDistance"/>. The default.</summary>
    Linear,

    /// <summary>
    /// Inverse distance, <c>min / distance</c>, clamped: full volume up to <see cref="AudioSource.MinDistance"/>, and
    /// the distance stops growing at <see cref="AudioSource.MaxDistance"/> (it never goes fully silent), like OpenAL's
    /// clamped inverse model. Sounds more natural for 3D.
    /// </summary>
    Inverse,
}

/// <summary>
/// Plays a <see cref="Sound"/> from an entity. With <see cref="Spatial"/> set, its volume and pan follow the entity's
/// position relative to the listener (<see cref="AudioListener"/>, else the main camera).
/// </summary>
/// <remarks>
/// <para><b>Lifetime.</b> With <see cref="PlayOnSpawn"/> (the default) the sound starts the first frame the entity has
/// this component and the sound is loaded. A <see cref="Loop"/>ing source plays until the component or the entity is
/// removed; deleting the entity or removing the component always stops its voice. Changing <see cref="Sound"/>
/// stops the old voice and treats the source as new. Start or restart a source by hand with
/// <see cref="AudioPlayer.PlaySource"/>, and stop it with <see cref="AudioPlayer.StopSource"/>.</para>
/// <para><b>Spatial.</b> Needs a transform. Against a 2D listener (a 2D camera, or a listener without a
/// <c>Transform3D</c>), distance is measured in X/Y and the pan follows the X offset, reaching full left or right at
/// <see cref="MaxDistance"/>. Against a 3D listener, distance is 3D and the pan follows the listener's right vector.
/// The falloff curve is <see cref="AudioPlayer.Attenuation"/>. With no listener and no camera there is no attenuation.</para>
/// <para>Volume, pitch, bus and spatial changes apply to the playing voice every frame. A looping source whose voice
/// was stolen by the voice limit (or dropped by a hot reload) starts again after half a second.</para>
/// <para>Create it with <c>new AudioSource(sound)</c> or <c>new AudioSource { ... }</c>, which set the defaults.
/// <c>default(AudioSource)</c> has volume 0 and pitch 0.</para>
/// </remarks>
public struct AudioSource : IComponent
{
    /// <summary>The sound to play.</summary>
    public Sound Sound;

    /// <summary>Volume, 0..1. Default 1.</summary>
    [Range(0, 1)]
    public float Volume;

    /// <summary>Pitch multiplier: 1 is normal, 2 an octave up. Default 1.</summary>
    public float Pitch;

    /// <summary>Restart the sound whenever it ends, until the source is removed.</summary>
    public bool Loop;

    /// <summary>Start playing as soon as the source exists and its sound is loaded. Default true.</summary>
    public bool PlayOnSpawn;

    /// <summary>The bus to play on; <c>default</c> is <see cref="AudioBus.Sfx"/>.</summary>
    public AudioBus Bus;

    /// <summary>Attenuate and pan by position relative to the listener.</summary>
    public bool Spatial;

    /// <summary>Distance (world units) within which the sound is at full volume. Default 1.</summary>
    [Range(0)]
    public float MinDistance;

    /// <summary>Distance (world units) at which linear attenuation reaches silence and the 2D pan is full. Default 30.</summary>
    [Range(0)]
    public float MaxDistance;

    /// <summary>Creates a source with volume 1, pitch 1, play on spawn, the Sfx bus and distances 1..30.</summary>
    public AudioSource()
    {
        Volume = 1f;
        Pitch = 1f;
        PlayOnSpawn = true;
        Bus = AudioBus.Sfx;
        MinDistance = 1f;
        MaxDistance = 30f;
    }

    /// <summary>Creates a source for <paramref name="sound"/> with the defaults.</summary>
    public AudioSource(Sound sound) : this() => Sound = sound;
}

/// <summary>
/// Marks the entity spatial <see cref="AudioSource"/>s are heard from. It needs a transform. With several, the
/// first one found is used. Without one, the main camera listens: the active scene's
/// <see cref="Scenes.SceneSettings.DefaultCamera"/> if it is a live camera, else the lowest-order <c>Camera3D</c>, else
/// <c>Camera2D</c>.
/// </summary>
public struct AudioListener : ITag
{
}
