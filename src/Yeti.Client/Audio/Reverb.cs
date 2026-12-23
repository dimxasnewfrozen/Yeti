using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Yeti.Backend;
using Yeti.Transforms;

namespace Yeti.Audio;

/// <summary>The sound of a space, for <see cref="ReverbZone"/>s and <see cref="AudioReverb"/>.</summary>
public struct ReverbSettings
{
    /// <summary>How long the tail rings, 0 (a closet) to 1 (a cathedral). Default 0.6.</summary>
    [Range(0, 1)]
    public float RoomSize;

    /// <summary>How much the walls soak up highs, 0 (bright tile) to 1 (dull carpet). Default 0.4.</summary>
    [Range(0, 1)]
    public float Damping;

    /// <summary>How loud the reverb is next to the dry sound, 0..1. Default 0.3.</summary>
    [Range(0, 1)]
    public float Wet;

    /// <summary>Stereo width of the tail, 0 (mono) to 1. Default 1.</summary>
    [Range(0, 1)]
    public float Width;

    /// <summary>A medium room.</summary>
    public ReverbSettings()
    {
        RoomSize = 0.6f;
        Damping = 0.4f;
        Wet = 0.3f;
        Width = 1f;
    }
}

/// <summary>
/// A space with its own reverb (a cave, a hall, a tunnel): sounds inside it get <see cref="Settings"/>; over
/// <see cref="BlendDistance"/> meters outside it fades out, and overlapping zones blend by weight
/// (<see cref="AudioZoneMath.Blend"/>). On an entity with a transform, like <see cref="AmbienceZone"/>.
/// </summary>
/// <remarks>See <see cref="AudioReverb"/> for which sounds the reverb applies to.</remarks>
public struct ReverbZone : IComponent
{
    /// <summary>Box (default) or sphere.</summary>
    public AudioZoneShape Shape;

    /// <summary>The box's full size, local space. Default 10 × 10 × 10 m.</summary>
    [ShowIf(nameof(Shape), AudioZoneShape.Box), Unit(FieldUnit.Meters)]
    public Vector3 Size;

    /// <summary>The sphere's radius in meters. Default 5.</summary>
    [ShowIf(nameof(Shape), AudioZoneShape.Sphere), Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>How far outside the zone its reverb fades out, in meters. Default 3.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float BlendDistance;

    /// <summary>The reverb inside.</summary>
    public ReverbSettings Settings;

    /// <summary>A 10 m box of medium-room reverb.</summary>
    public ReverbZone()
    {
        Size = new Vector3(10f);
        Radius = 5f;
        BlendDistance = 3f;
        Settings = new ReverbSettings();
    }
}

/// <summary>
/// The reverb that <see cref="ReverbZone"/>s drive: a small Schroeder/Freeverb-style reverb (eight comb and four allpass
/// filters per channel) run by Yeti on the audio thread, on a send bus that only the sounds in reverb zones feed. A
/// resource added with audio (<see cref="Client.ClientFeatures.Audio"/>).
/// </summary>
/// <remarks>
/// <para><b>What is reverberated.</b> Each voice sends to the reverb by where it is: an <see cref="AudioSource"/>
/// with <see cref="AudioSource.Spatial"/> by its own position, any other voice (<see cref="AudioPlayer.Play"/>, ambience)
/// by the listener's, since it is heard where the listener is. Its send level is the blended
/// <see cref="ReverbSettings.Wet"/> of the zones at that position (0 outside every zone), times its bus's reverb send
/// (<see cref="AudioPlayer.SetBusReverbSend"/>: 1 by default, 0 on <see cref="AudioBus.Music"/> and
/// <see cref="AudioBus.UI"/>, so music and menus stay dry), capped by <see cref="MaxWet"/>. A sound in a cave is
/// reverberated even when the listener stands outside; a sound outside isn't, even when the listener stands inside.</para>
/// <para><b>One reverb.</b> All sends share one reverb, whose character (<see cref="ReverbSettings.RoomSize"/>,
/// <see cref="ReverbSettings.Damping"/>, <see cref="ReverbSettings.Width"/>) is the blend of the zones around the
/// listener, or, while the listener is in none, of the zones that are sending, weighted by how much they send. It glides
/// over <see cref="GlideTime"/>.</para>
/// <para><b>Why Yeti's own.</b> raylib's audio layer (miniaudio underneath) offers no reverb, so the audio backend gives
/// Yeti a send bus (on raylib, per-voice taps into a sub-mix that is processed and added to the final mix) and Yeti runs
/// the reverb on it. A backend may cap how many voices send at once (raylib: 64); beyond that, voices stay dry. The
/// processor is attached only while some voice sends (or its tail still rings) and costs nothing otherwise.</para>
/// <para><b>Several Apps in one process</b> (tests, an editor beside a game) share the audio device, so they share this
/// reverb: the hook stays attached while any App needs it, and the settings applied last win.</para>
/// </remarks>
public sealed class AudioReverb
{
    private readonly IAudioBackend _backend;
    private bool _attached;

    // The zones, refreshed by ReverbSystem each frame and read when the player applies its voices' sends.
    private Zone[] _zones = new Zone[8];
    private int _zoneCount;
    private bool _sending;

    internal AudioReverb(IAudioBackend backend) => _backend = backend;

    /// <summary>Whether reverb zones apply. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A cap on each sound's send (its wet level) from zones, 0..1 (e.g. lower it in menus). Default 1.</summary>
    public float MaxWet { get; set; } = 1f;

    /// <summary>Seconds the reverb's character takes to glide to new settings as the listener moves. Default 0.5.</summary>
    public float GlideTime { get; set; } = 0.5f;

    /// <summary>
    /// Settings to use instead of the zones' (a flashback, an underwater effect): every voice whose bus sends
    /// (<see cref="AudioPlayer.SetBusReverbSend"/>) gets its <see cref="ReverbSettings.Wet"/>, wherever it is. Null (the
    /// default) uses the zones.
    /// </summary>
    public ReverbSettings? Override { get; set; }

    /// <summary>
    /// The reverb's character now (after blending and gliding). Its <see cref="ReverbSettings.Wet"/> is the send of a
    /// sound at the listener (a non-positional sound on a bus with send 1).
    /// </summary>
    public ReverbSettings Current { get; internal set; } = new() { Wet = 0f };

    /// <summary>Whether the processor is attached to the audio device now.</summary>
    public bool Active => _attached;

    /// <summary>
    /// The send level of a sound at <paramref name="position"/> on a bus whose effective reverb send is 1: the blended
    /// wet level of the zones there (or the <see cref="Override"/>'s), capped by <see cref="MaxWet"/>; 0 while disabled.
    /// </summary>
    public float SendAt(Vector3 position)
    {
        if (!Enabled) return 0f;
        var cap = Math.Clamp(MaxWet, 0f, 1f);
        if (Override is { } o) return Math.Clamp(o.Wet, 0f, cap);
        float total = 0f, wet = 0f;
        for (var i = 0; i < _zoneCount; i++)
        {
            ref readonly var z = ref _zones[i];
            var w = AudioZoneMath.Weight(AudioZoneMath.Distance(z.Shape, z.Size, z.Radius, z.World, position), z.BlendDistance);
            if (!(w > 0f)) continue;
            total += w;
            wet += w * z.Settings.Wet;
        }
        return total > 0f ? Math.Clamp(wet / Math.Max(1f, total), 0f, cap) : 0f;
    }

    /// <summary>A voice sends <paramref name="level"/> from <paramref name="position"/>: counted for the character while the listener is in no zone.</summary>
    internal void Heard(Vector3 position, float level)
    {
        if (!(level > 0f)) return;
        _sending = true;
        for (var i = 0; i < _zoneCount; i++)
        {
            ref var z = ref _zones[i];
            z.Heard += level * AudioZoneMath.Weight(AudioZoneMath.Distance(z.Shape, z.Size, z.Radius, z.World, position), z.BlendDistance);
        }
    }

    /// <summary>The zones from this frame on (ReverbSystem); returns whether any voice sent since the last call, and the heard weights.</summary>
    internal bool TakeZones(ReadOnlySpan<Zone> zones, Span<float> heard)
    {
        for (var i = 0; i < _zoneCount && i < heard.Length; i++) heard[i] = _zones[i].Heard;
        if (_zones.Length < zones.Length) _zones = new Zone[Math.Max(zones.Length, _zones.Length * 2)];
        zones.CopyTo(_zones);
        for (var i = 0; i < zones.Length; i++) _zones[i].Heard = 0f;
        _zoneCount = zones.Length;
        var sending = _sending;
        _sending = false;
        return sending;
    }

    internal void Apply(in ReverbSettings settings, bool sending)
    {
        Current = settings;
        var wanted = sending && _backend.Ready;
        if (wanted && !_attached)
        {
            ReverbProcessor.Attach(_backend);
            _attached = true;
        }
        // The sends carry each sound's wet level; the reverb itself runs at full level while enabled.
        ReverbProcessor.Set(settings with { Wet = Enabled ? 1f : 0f });
        if (!wanted && _attached && ReverbProcessor.Silent)
        {
            ReverbProcessor.Detach();
            _attached = false;
        }
    }

    internal void Detach()
    {
        if (!_attached) return;
        ReverbProcessor.Detach();
        _attached = false;
    }

    /// <summary>One reverb zone this frame, in world space.</summary>
    internal struct Zone
    {
        public AudioZoneShape Shape;
        public Vector3 Size;
        public float Radius;
        public float BlendDistance;
        public Matrix4x4 World;
        public ReverbSettings Settings;
        public float Heard;
    }
}

/// <summary>
/// Gathers the <see cref="ReverbZone"/>s into <see cref="AudioReverb"/> each frame (for the voices' sends) and blends the
/// reverb's character from the zones around the listener, or the zones that sent while the listener is in none.
/// </summary>
internal sealed class ReverbSystem(AudioPlayer audio, AudioReverb reverb) : QuerySystem<ReverbZone, RenderMatrix>
{
    private float[] _weights = new float[8];
    private float[] _heard = new float[8];
    private ReverbSettings[] _settings = new ReverbSettings[8];
    private AudioReverb.Zone[] _zones = new AudioReverb.Zone[8];
    private ReverbSettings _current = new() { Wet = 0f };

    protected override void OnUpdate()
    {
        var count = Query.Count;
        if (_weights.Length < count)
        {
            var size = Math.Max(count, _weights.Length * 2);
            _weights = new float[size];
            _heard = new float[size];
            _settings = new ReverbSettings[size];
            _zones = new AudioReverb.Zone[size];
        }
        var n = 0;
        var hasListener = audio.TryGetListener(out var listener, out _);
        foreach (var chunk in Query.Chunks)
        {
            var zones = chunk.Span1;
            var matrices = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var z = ref zones[i];
                _zones[n] = new AudioReverb.Zone
                {
                    Shape = z.Shape, Size = z.Size, Radius = z.Radius, BlendDistance = z.BlendDistance, World = matrices[i].Value, Settings = z.Settings,
                };
                _weights[n] = hasListener ? AudioZoneMath.Weight(AudioZoneMath.Distance(z.Shape, z.Size, z.Radius, matrices[i].Value, listener), z.BlendDistance) : 0f;
                _settings[n] = z.Settings;
                n++;
            }
        }
        Array.Clear(_heard);
        var sending = reverb.TakeZones(_zones.AsSpan(0, n), _heard); // what the voices sent from the zones last frame
        if (count == 0 && reverb.Override == null && !reverb.Active) return;

        ReverbSettings target;
        if (reverb.Override is { } o) target = o;
        else
        {
            var atListener = AudioZoneMath.Blend(_weights.AsSpan(0, n), _settings.AsSpan(0, n));
            target = atListener;
            if (!(atListener.Wet > 0f) && sending)
            {
                // The listener is in no zone, but sounds in zones send: the character of the zones they are in.
                var heard = AudioZoneMath.Blend(Normalized(_heard.AsSpan(0, n)), _settings.AsSpan(0, n));
                target = heard with { Wet = 0f };
            }
        }
        target.Wet = reverb.Enabled ? Math.Clamp(target.Wet, 0f, Math.Clamp(reverb.MaxWet, 0f, 1f)) : 0f;
        var dt = (float)App.Time.RealDelta;
        var k = reverb.GlideTime > 0f ? Math.Clamp(dt / reverb.GlideTime, 0f, 1f) : 1f;
        _current.RoomSize += (target.RoomSize - _current.RoomSize) * k;
        _current.Damping += (target.Damping - _current.Damping) * k;
        _current.Width += (target.Width - _current.Width) * k;
        _current.Wet = target.Wet; // a sound at the listener's send; the voices' sends glide on the audio thread
        reverb.Apply(_current, sending && reverb.Enabled);
    }

    /// <summary>Scales heard weights so the largest is 1 (only their ratios matter for the character).</summary>
    private static Span<float> Normalized(Span<float> heard)
    {
        var max = 0f;
        foreach (var h in heard) max = Math.Max(max, h);
        if (max > 0f)
            for (var i = 0; i < heard.Length; i++) heard[i] /= max;
        return heard;
    }
}

/// <summary>
/// The reverb DSP: Freeverb's structure (eight parallel lowpass-feedback combs into four series allpasses per channel,
/// the right channel's delays offset by a stereo spread). Managed and allocation-free per block; its state is static
/// because the backend's send-bus hook is a plain function pointer with no user data. It reads the send sub-mix and adds
/// its tail into the final mix; the dry sounds pass untouched.
/// </summary>
internal static unsafe class ReverbProcessor
{
    private static readonly int[] CombTuning = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] AllpassTuning = [556, 441, 341, 225];
    private const int StereoSpread = 23;
    private const float FixedGain = 0.015f;

    private static readonly Reverb Instance = new();
    private static readonly Lock Gate = new();
    private static volatile bool _silent = true;
    private static int _users;
    private static IAudioBackend? _hooked;

    /// <summary>Whether the tail has died out (safe to detach without a click).</summary>
    public static bool Silent => _silent;

    /// <summary>How many <see cref="AudioReverb"/>s (one per App) hold the processor attached now.</summary>
    public static int Users
    {
        get
        {
            lock (Gate) return _users;
        }
    }

    public static void Set(in ReverbSettings settings) => Instance.SetParameters(settings);

    /// <summary>
    /// Adds a user: the first one hooks the send bus through <paramref name="backend"/>. The audio device, and so its one
    /// send bus, is shared by every App in the process, so the hook is reference-counted: one App detaching doesn't
    /// remove another's reverb. The last user unhooks it through the backend that hooked it.
    /// </summary>
    public static void Attach(IAudioBackend backend)
    {
        lock (Gate)
        {
            if (_users++ > 0) return;
            Instance.Clear();
            _hooked = backend;
            backend.AttachSendProcessor(&Process);
        }
    }

    /// <summary>Removes a user: the last one unhooks the send bus.</summary>
    public static void Detach()
    {
        lock (Gate)
        {
            if (_users == 0 || --_users > 0) return;
            _hooked?.DetachSendProcessor(&Process);
            _hooked = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Process(float* send, float* mix, uint frames)
    {
        try
        {
            Instance.Process(new ReadOnlySpan<float>(send, (int)frames * 2), new Span<float>(mix, (int)frames * 2));
            _silent = Instance.TailEnergy < 1e-7f;
        }
        catch
        {
            // Never let an exception cross into native code.
        }
    }

    /// <summary>One stereo reverb, testable without a device.</summary>
    internal sealed class Reverb
    {
        private readonly float[][] _combL = new float[8][], _combR = new float[8][];
        private readonly float[][] _allL = new float[4][], _allR = new float[4][];
        private readonly int[] _combIndexL = new int[8], _combIndexR = new int[8], _allIndexL = new int[4], _allIndexR = new int[4];
        private readonly float[] _filterL = new float[8], _filterR = new float[8];
        // Parameters written by the main thread, read by the audio thread (single floats: atomic).
        private volatile float _feedback = 0.84f, _damp = 0.2f, _wet = 0f, _width = 1f;
        private float _wetNow;

        /// <summary>A rough measure of the energy left in the tail after the last block.</summary>
        public float TailEnergy { get; private set; }

        public Reverb(int sampleRate = 44100)
        {
            var scale = sampleRate / 44100f;
            for (var i = 0; i < 8; i++)
            {
                _combL[i] = new float[Math.Max(1, (int)(CombTuning[i] * scale))];
                _combR[i] = new float[Math.Max(1, (int)((CombTuning[i] + StereoSpread) * scale))];
            }
            for (var i = 0; i < 4; i++)
            {
                _allL[i] = new float[Math.Max(1, (int)(AllpassTuning[i] * scale))];
                _allR[i] = new float[Math.Max(1, (int)((AllpassTuning[i] + StereoSpread) * scale))];
            }
        }

        public void SetParameters(in ReverbSettings s)
        {
            _feedback = 0.7f + Math.Clamp(s.RoomSize, 0f, 1f) * 0.28f;
            _damp = Math.Clamp(s.Damping, 0f, 1f) * 0.4f;
            _wet = Math.Clamp(s.Wet, 0f, 1f) * 3f; // Freeverb's wet scale
            _width = Math.Clamp(s.Width, 0f, 1f);
        }

        public void Clear()
        {
            foreach (var b in _combL) Array.Clear(b);
            foreach (var b in _combR) Array.Clear(b);
            foreach (var b in _allL) Array.Clear(b);
            foreach (var b in _allR) Array.Clear(b);
            Array.Clear(_filterL);
            Array.Clear(_filterR);
            _wetNow = 0f;
            TailEnergy = 0f;
        }

        /// <summary>Adds the reverb of <paramref name="samples"/> (interleaved stereo floats) into them, in place.</summary>
        public void Process(Span<float> samples) => Process(samples, samples);

        /// <summary>
        /// Adds the reverb of <paramref name="input"/> (the send sub-mix) into <paramref name="output"/> (the mix), both
        /// interleaved stereo floats of the same length. They may be the same buffer.
        /// </summary>
        public void Process(ReadOnlySpan<float> input, Span<float> output)
        {
            float feedback = _feedback, damp = _damp, width = _width, wetTarget = _wet;
            var energy = 0f;
            var frames = Math.Min(input.Length, output.Length) / 2;
            for (var f = 0; f < frames; f++)
            {
                // Glide the wet level per sample: no zipper noise when zones change.
                _wetNow += (wetTarget - _wetNow) * 0.0005f;
                var wet1 = _wetNow * (width * 0.5f + 0.5f);
                var wet2 = _wetNow * ((1f - width) * 0.5f);
                var mono = (input[2 * f] + input[2 * f + 1]) * FixedGain;
                float outL = 0, outR = 0;
                for (var c = 0; c < 8; c++)
                {
                    outL += Comb(_combL[c], ref _combIndexL[c], ref _filterL[c], mono, feedback, damp);
                    outR += Comb(_combR[c], ref _combIndexR[c], ref _filterR[c], mono, feedback, damp);
                }
                for (var a = 0; a < 4; a++)
                {
                    outL = Allpass(_allL[a], ref _allIndexL[a], outL);
                    outR = Allpass(_allR[a], ref _allIndexR[a], outR);
                }
                output[2 * f] += outL * wet1 + outR * wet2;
                output[2 * f + 1] += outR * wet1 + outL * wet2;
                energy += outL * outL + outR * outR;
            }
            TailEnergy = frames > 0 ? energy / frames : 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Comb(float[] buffer, ref int index, ref float filter, float input, float feedback, float damp)
        {
            var output = buffer[index];
            filter = output * (1f - damp) + filter * damp;
            buffer[index] = input + filter * feedback;
            if (++index >= buffer.Length) index = 0;
            return output;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Allpass(float[] buffer, ref int index, float input)
        {
            var buffered = buffer[index];
            var output = -input + buffered;
            buffer[index] = input + buffered * 0.5f;
            if (++index >= buffer.Length) index = 0;
            return output;
        }
    }
}
