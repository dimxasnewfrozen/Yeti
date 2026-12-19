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
    public float RoomSize;

    /// <summary>How much the walls soak up highs, 0 (bright tile) to 1 (dull carpet). Default 0.4.</summary>
    public float Damping;

    /// <summary>How loud the reverb is next to the dry sound, 0..1. Default 0.3.</summary>
    public float Wet;

    /// <summary>Stereo width of the tail, 0 (mono) to 1. Default 1.</summary>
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
/// A space with its own reverb (a cave, a hall, a tunnel): while the listener is inside, the mix gets
/// <see cref="Settings"/>; over <see cref="BlendDistance"/> meters outside it fades out, and overlapping zones blend by
/// weight (<see cref="AudioZoneMath.Blend"/>). On an entity with a transform, like <see cref="AmbienceZone"/>.
/// </summary>
/// <remarks>See <see cref="AudioReverb"/> for what the reverb applies to and its limits.</remarks>
public struct ReverbZone : IComponent
{
    /// <summary>Box (default) or sphere.</summary>
    public AudioZoneShape Shape;

    /// <summary>The box's full size, local space. Default 10 × 10 × 10 m.</summary>
    public Vector3 Size;

    /// <summary>The sphere's radius in meters. Default 5.</summary>
    public float Radius;

    /// <summary>How far outside the zone its reverb fades out, in meters. Default 3.</summary>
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
/// filters per channel) run by Yeti on the audio thread. A resource added with audio (<see cref="Client.ClientFeatures.Audio"/>).
/// </summary>
/// <remarks>
/// <para><b>Why Yeti's own.</b> raylib's audio layer (miniaudio underneath) offers no reverb, so Yeti processes the mix
/// itself through the audio backend's mix hook (raylib's mixed-audio processor).</para>
/// <para><b>Limitation: it reverbs the whole mix.</b> raylib's processor hooks either see the final mix or one stream
/// before its volume and pan, with no way to tell which stream called, so there is no per-bus send: music and UI sounds
/// in a reverb zone are reverberated too. Keep zone <see cref="ReverbSettings.Wet"/> levels modest, or lower
/// <see cref="MaxWet"/> while menus are up. The processor is attached only while some zone is heard (or
/// <see cref="Override"/> is set) and costs nothing otherwise.</para>
/// <para><b>Several Apps in one process</b> (tests, an editor beside a game) share the audio device, so they share this
/// reverb: the hook stays attached while any App needs it, and the settings applied last win.</para>
/// </remarks>
public sealed class AudioReverb
{
    private readonly IAudioBackend _backend;
    private bool _attached;

    internal AudioReverb(IAudioBackend backend) => _backend = backend;

    /// <summary>Whether reverb zones apply. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>A cap on the wet level from zones, 0..1 (e.g. lower it in menus). Default 1.</summary>
    public float MaxWet { get; set; } = 1f;

    /// <summary>Seconds the reverb takes to glide to new settings as the listener moves. Default 0.5.</summary>
    public float GlideTime { get; set; } = 0.5f;

    /// <summary>Settings to use instead of the zones' (a flashback, an underwater effect); null (the default) uses the zones.</summary>
    public ReverbSettings? Override { get; set; }

    /// <summary>The settings the mix gets now (after blending and gliding).</summary>
    public ReverbSettings Current { get; internal set; } = new() { Wet = 0f };

    /// <summary>Whether the processor is attached to the audio device now.</summary>
    public bool Active => _attached;

    internal void Apply(in ReverbSettings settings)
    {
        Current = settings;
        var wanted = settings.Wet > 1e-4f && _backend.Ready;
        if (wanted && !_attached)
        {
            ReverbProcessor.Attach(_backend);
            _attached = true;
        }
        ReverbProcessor.Set(settings);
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
}

/// <summary>Blends the <see cref="ReverbZone"/>s around the listener into <see cref="AudioReverb"/> each frame.</summary>
internal sealed class ReverbSystem(AudioPlayer audio, AudioReverb reverb) : QuerySystem<ReverbZone, RenderMatrix>
{
    private float[] _weights = new float[8];
    private ReverbSettings[] _settings = new ReverbSettings[8];
    private ReverbSettings _current = new() { Wet = 0f };

    protected override void OnUpdate()
    {
        var count = Query.Count;
        if (count == 0 && reverb.Override == null && !reverb.Active) return;
        if (_weights.Length < count)
        {
            _weights = new float[Math.Max(count, _weights.Length * 2)];
            _settings = new ReverbSettings[_weights.Length];
        }
        var n = 0;
        if (reverb.Enabled && audio.TryGetListener(out var listener, out _))
            foreach (var chunk in Query.Chunks)
            {
                var zones = chunk.Span1;
                var matrices = chunk.Span2;
                for (var i = 0; i < chunk.Length; i++)
                {
                    ref readonly var z = ref zones[i];
                    _weights[n] = AudioZoneMath.Weight(AudioZoneMath.Distance(z.Shape, z.Size, z.Radius, matrices[i].Value, listener), z.BlendDistance);
                    _settings[n] = z.Settings;
                    n++;
                }
            }
        var target = reverb.Override ?? AudioZoneMath.Blend(_weights.AsSpan(0, n), _settings.AsSpan(0, n));
        target.Wet = Math.Clamp(target.Wet, 0f, Math.Clamp(reverb.MaxWet, 0f, 1f));
        if (!reverb.Enabled) target.Wet = 0f;
        var dt = (float)App.Time.RealDelta;
        var k = reverb.GlideTime > 0f ? Math.Clamp(dt / reverb.GlideTime, 0f, 1f) : 1f;
        _current.RoomSize += (target.RoomSize - _current.RoomSize) * k;
        _current.Damping += (target.Damping - _current.Damping) * k;
        _current.Width += (target.Width - _current.Width) * k;
        _current.Wet += (target.Wet - _current.Wet) * k;
        if (target.Wet <= 0f && _current.Wet < 1e-4f) _current.Wet = 0f;
        reverb.Apply(_current);
    }
}

/// <summary>
/// The reverb DSP: Freeverb's structure (eight parallel lowpass-feedback combs into four series allpasses per channel,
/// the right channel's delays offset by a stereo spread). Managed and allocation-free per block; its state is static
/// because the backend's mix hook (raylib's mixed processor) is a plain function pointer with no user data.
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
    /// Adds a user: the first one hooks the mix through <paramref name="backend"/>. The audio device, and so its one
    /// mix hook, is shared by every App in the process, so the hook is reference-counted: one App detaching doesn't
    /// remove another's reverb. The last user unhooks it through the backend that hooked it.
    /// </summary>
    public static void Attach(IAudioBackend backend)
    {
        lock (Gate)
        {
            if (_users++ > 0) return;
            Instance.Clear();
            _hooked = backend;
            backend.AttachMixProcessor(&Process);
        }
    }

    /// <summary>Removes a user: the last one unhooks the mix.</summary>
    public static void Detach()
    {
        lock (Gate)
        {
            if (_users == 0 || --_users > 0) return;
            _hooked?.DetachMixProcessor(&Process);
            _hooked = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Process(void* buffer, uint frames)
    {
        try
        {
            Instance.Process(new Span<float>(buffer, (int)frames * 2));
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
        public void Process(Span<float> samples)
        {
            float feedback = _feedback, damp = _damp, width = _width, wetTarget = _wet;
            var energy = 0f;
            var frames = samples.Length / 2;
            for (var f = 0; f < frames; f++)
            {
                // Glide the wet level per sample: no zipper noise when zones change.
                _wetNow += (wetTarget - _wetNow) * 0.0005f;
                var wet1 = _wetNow * (width * 0.5f + 0.5f);
                var wet2 = _wetNow * ((1f - width) * 0.5f);
                var left = samples[2 * f];
                var right = samples[2 * f + 1];
                var input = (left + right) * FixedGain;
                float outL = 0, outR = 0;
                for (var c = 0; c < 8; c++)
                {
                    outL += Comb(_combL[c], ref _combIndexL[c], ref _filterL[c], input, feedback, damp);
                    outR += Comb(_combR[c], ref _combIndexR[c], ref _filterR[c], input, feedback, damp);
                }
                for (var a = 0; a < 4; a++)
                {
                    outL = Allpass(_allL[a], ref _allIndexL[a], outL);
                    outR = Allpass(_allR[a], ref _allIndexR[a], outR);
                }
                samples[2 * f] = left + outL * wet1 + outR * wet2;
                samples[2 * f + 1] = right + outR * wet1 + outL * wet2;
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
