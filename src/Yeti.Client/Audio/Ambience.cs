using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Audio;

/// <summary>The shape of an audio zone (<see cref="AmbienceZone"/>, <see cref="ReverbZone"/>).</summary>
public enum AudioZoneShape
{
    /// <summary>A box of <c>Size</c> (full size, local space) centered on the entity.</summary>
    Box,

    /// <summary>A sphere of <c>Radius</c> centered on the entity (scaled by its largest scale).</summary>
    Sphere,
}

/// <summary>Up to four one-shot sounds an <see cref="AmbienceZone"/> sprinkles in. A fixed block, so the zone stays plain data.</summary>
public struct AmbienceSounds
{
    /// <summary>The most sounds.</summary>
    public const int Capacity = 4;

    /// <summary>How many of the slots are used, 0..4.</summary>
    public int Count;

    /// <summary>Slot 0.</summary>
    public Sound Sound0;

    /// <summary>Slot 1.</summary>
    public Sound Sound1;

    /// <summary>Slot 2.</summary>
    public Sound Sound2;

    /// <summary>Slot 3.</summary>
    public Sound Sound3;

    /// <summary>Sound <paramref name="i"/> (0..3).</summary>
    public readonly Sound this[int i] => i switch { 0 => Sound0, 1 => Sound1, 2 => Sound2, _ => Sound3 };

    /// <summary>A list of up to four sounds.</summary>
    public static AmbienceSounds Of(params ReadOnlySpan<Sound> sounds)
    {
        var s = new AmbienceSounds { Count = Math.Min(sounds.Length, Capacity) };
        if (sounds.Length > 0) s.Sound0 = sounds[0];
        if (sounds.Length > 1) s.Sound1 = sounds[1];
        if (sounds.Length > 2) s.Sound2 = sounds[2];
        if (sounds.Length > 3) s.Sound3 = sounds[3];
        return s;
    }
}

/// <summary>
/// A volume of background sound: a <see cref="Loop"/> that fades in as the listener enters the zone (and over
/// <see cref="BlendDistance"/> meters around it), plus random one-shot <see cref="Sprinkles"/> (birds, creaks, drips)
/// played now and then at a random pan. Zones with a higher <see cref="Priority"/> cover lower ones: inside a cave
/// (priority 1) the forest around it (priority 0) goes quiet.
/// </summary>
/// <remarks>
/// <para>Put it on an entity with a <c>Transform3D</c> (or <c>Transform2D</c>); the zone follows its render matrix. The
/// listener is <see cref="AudioPlayer"/>'s (the <see cref="AudioListener"/> entity or the main camera). Volumes crossfade
/// over <see cref="Ambience.CrossfadeTime"/>. Loops and sprinkles are ordinary voices on <see cref="Bus"/>, so they
/// count against <see cref="AudioPlayer.MaxVoices"/>, and pause with the game on a pausing bus.</para>
/// <para>Sprinkle timing and choices come from a generator seeded by <see cref="Seed"/> (or the entity id): the same seed
/// gives the same sequence. <c>new AmbienceZone()</c> is a 20 m box with the defaults listed on each field.</para>
/// </remarks>
public struct AmbienceZone : IComponent
{
    /// <summary>Box (default) or sphere.</summary>
    public AudioZoneShape Shape;

    /// <summary>The box's full size, local space. Default 20 × 20 × 20 m.</summary>
    [ShowIf(nameof(Shape), AudioZoneShape.Box), Unit(FieldUnit.Meters)]
    public Vector3 Size;

    /// <summary>The sphere's radius in meters. Default 10.</summary>
    [ShowIf(nameof(Shape), AudioZoneShape.Sphere), Range(0), Unit(FieldUnit.Meters)]
    public float Radius;

    /// <summary>How far outside the zone its sound fades out, in meters (full volume inside, silent this far out). Default 5.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float BlendDistance;

    /// <summary>Higher priorities cover lower ones where they overlap. Default 0.</summary>
    public int Priority;

    /// <summary>The looping bed. Default none.</summary>
    public Sound Loop;

    /// <summary>The loop's volume at full weight. Default 1.</summary>
    [Range(0)]
    public float Volume;

    /// <summary>The bus loops and sprinkles play on; <c>default</c> is <see cref="AudioBus.Sfx"/>.</summary>
    public AudioBus Bus;

    /// <summary>One-shot sounds played at random intervals while the zone is heard.</summary>
    public AmbienceSounds Sprinkles;

    /// <summary>The shortest wait between sprinkles, in seconds. Default 3.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float SprinkleMinInterval;

    /// <summary>The longest wait between sprinkles, in seconds. Default 9.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float SprinkleMaxInterval;

    /// <summary>The quietest sprinkle (times the zone's weight). Default 0.4.</summary>
    [Range(0)]
    public float SprinkleMinVolume;

    /// <summary>The loudest sprinkle (times the zone's weight). Default 0.9.</summary>
    [Range(0)]
    public float SprinkleMaxVolume;

    /// <summary>Random pitch range around 1 for sprinkles (0.1 gives 0.9..1.1). Default 0.1.</summary>
    public float SprinklePitchVariation;

    /// <summary>How far sprinkles pan to the sides, 0 (centered) to 1 (anywhere). Default 0.8.</summary>
    [Range(0, 1)]
    public float SprinkleSpread;

    /// <summary>The sprinkle generator's seed; 0 (the default) derives one from the entity id.</summary>
    public int Seed;

    /// <summary>A 20 m box zone with the defaults listed on each field and no sounds.</summary>
    public AmbienceZone()
    {
        Size = new Vector3(20f);
        Radius = 10f;
        BlendDistance = 5f;
        Volume = 1f;
        SprinkleMinInterval = 3f;
        SprinkleMaxInterval = 9f;
        SprinkleMinVolume = 0.4f;
        SprinkleMaxVolume = 0.9f;
        SprinklePitchVariation = 0.1f;
        SprinkleSpread = 0.8f;
    }
}

/// <summary>Settings for every <see cref="AmbienceZone"/>. A resource added with audio (<see cref="Client.ClientFeatures.Audio"/>).</summary>
public sealed class Ambience
{
    internal Ambience() { }

    /// <summary>Whether ambience zones play. Turning it off fades them out. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds a zone takes to fade fully in or out when the listener's weights change. Default 1.5; 0 jumps.</summary>
    public float CrossfadeTime { get; set; } = 1.5f;

    /// <summary>Zones quieter than this weight don't sprinkle, and their loops stop once faded out. Default 0.01.</summary>
    public float Threshold { get; set; } = 0.01f;

    /// <summary>The current gain (0..1, after priorities and the crossfade) of <paramref name="zone"/>.</summary>
    public float GainOf(Entity zone) => ZoneGains.TryGetValue(zone.Id, out var g) && g.Owner == zone ? g.Gain : 0f;

    internal readonly Dictionary<int, (Entity Owner, float Gain)> ZoneGains = new();
}

/// <summary>One sprinkle to play: which sound, how loud, pitch and pan.</summary>
internal readonly record struct Sprinkle(int Index, float Volume, float Pitch, float Pan);

/// <summary>A zone's seeded sprinkle schedule: when the next one-shot plays and what it is. Deterministic; no allocation.</summary>
internal struct SprinkleScheduler
{
    public uint Rng;
    public float Wait;
    public bool Started;

    public SprinkleScheduler(int seed)
    {
        Rng = seed == 0 ? 0x9E3779B9u : (uint)seed;
        Wait = 0f;
        Started = false;
    }

    public float Next()
    {
        var x = Rng;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        Rng = x;
        return (x >> 8) * (1f / 16777216f);
    }

    private float Delay(in AmbienceZone zone)
    {
        var min = MathF.Max(zone.SprinkleMinInterval, 0.05f);
        var max = MathF.Max(zone.SprinkleMaxInterval, min);
        return min + (max - min) * Next();
    }

    /// <summary>
    /// Advances the schedule by <paramref name="dt"/>; when a sprinkle is due, returns true with it (the first wait is
    /// a full random delay, so zones entered together don't all sprinkle at once).
    /// </summary>
    public bool Advance(in AmbienceZone zone, float dt, out Sprinkle sprinkle)
    {
        sprinkle = default;
        var count = Math.Min(zone.Sprinkles.Count, AmbienceSounds.Capacity);
        if (count <= 0) return false;
        if (!Started)
        {
            Started = true;
            Wait = Delay(zone);
        }
        Wait -= dt;
        if (Wait > 0f) return false;
        var index = Math.Min((int)(Next() * count), count - 1);
        var volume = zone.SprinkleMinVolume + (MathF.Max(zone.SprinkleMaxVolume, zone.SprinkleMinVolume) - zone.SprinkleMinVolume) * Next();
        var pitch = 1f + (Next() * 2f - 1f) * Math.Clamp(zone.SprinklePitchVariation, 0f, 0.95f);
        var pan = (Next() * 2f - 1f) * Math.Clamp(zone.SprinkleSpread, 0f, 1f);
        sprinkle = new Sprinkle(index, MathF.Max(volume, 0f), pitch, pan);
        Wait += Delay(zone);
        if (Wait < 0f) Wait = Delay(zone); // a huge step: don't fire a backlog
        return true;
    }
}

/// <summary>Pure zone math: distances, weights, priorities and reverb blending. No allocation.</summary>
public static class AudioZoneMath
{
    /// <summary>
    /// How far <paramref name="point"/> (world) is outside a zone of <paramref name="shape"/> placed by
    /// <paramref name="world"/>: 0 inside, otherwise meters to its surface (scaled by the matrix's largest scale).
    /// </summary>
    public static float Distance(AudioZoneShape shape, Vector3 size, float radius, in Matrix4x4 world, Vector3 point)
    {
        var scale = RenderQueue3D.MaxScale(world);
        if (shape == AudioZoneShape.Sphere)
            return MathF.Max(0f, Vector3.Distance(point, world.Translation) - MathF.Max(radius, 0f) * scale);
        if (!Matrix4x4.Invert(world, out var inverse)) return float.PositiveInfinity;
        var local = Vector3.Transform(point, inverse);
        var outside = Vector3.Max(Vector3.Abs(local) - Vector3.Abs(size) * 0.5f, Vector3.Zero);
        return outside.Length() * scale;
    }

    /// <summary>The weight at <paramref name="distance"/> outside a zone: 1 inside, falling linearly to 0 at <paramref name="blend"/> meters (a step when 0).</summary>
    public static float Weight(float distance, float blend)
    {
        if (!(distance > 0f)) return 1f;
        if (!(blend > 0f)) return 0f;
        return Math.Clamp(1f - distance / blend, 0f, 1f);
    }

    /// <summary>
    /// Applies priorities: zones are taken from the highest priority down; each level's zones keep their weight times
    /// what the levels above left uncovered, and a level covers as much as its strongest zone. Writes the gains into
    /// <paramref name="gains"/> (same order as <paramref name="weights"/>).
    /// </summary>
    public static void Resolve(ReadOnlySpan<float> weights, ReadOnlySpan<int> priorities, Span<float> gains)
    {
        var n = Math.Min(weights.Length, Math.Min(priorities.Length, gains.Length));
        var remaining = 1f;
        var done = 0;
        var level = int.MaxValue;
        while (done < n)
        {
            // The next priority level below the last one.
            var next = int.MinValue;
            for (var i = 0; i < n; i++)
                if (priorities[i] < level && priorities[i] > next) next = priorities[i];
            var cover = 0f;
            for (var i = 0; i < n; i++)
            {
                if (priorities[i] != next) continue;
                var w = Math.Clamp(weights[i], 0f, 1f);
                gains[i] = w * remaining;
                cover = MathF.Max(cover, w);
                done++;
            }
            remaining *= 1f - cover;
            level = next;
        }
    }

    /// <summary>
    /// Blends reverb settings by weight: room size, damping and width are the weighted average of the zones that count;
    /// the wet level is the weighted sum divided by the larger of 1 and the total weight, so it fades in over a zone's
    /// blend distance and two full overlapping zones average. No zones (or all weights 0): no reverb (<see cref="ReverbSettings.Wet"/> 0).
    /// </summary>
    public static ReverbSettings Blend(ReadOnlySpan<float> weights, ReadOnlySpan<ReverbSettings> settings)
    {
        var n = Math.Min(weights.Length, settings.Length);
        float total = 0, room = 0, damping = 0, wet = 0, width = 0;
        for (var i = 0; i < n; i++)
        {
            var w = Math.Clamp(weights[i], 0f, 1f);
            if (w <= 0f) continue;
            total += w;
            room += w * settings[i].RoomSize;
            damping += w * settings[i].Damping;
            width += w * settings[i].Width;
            wet += w * settings[i].Wet;
        }
        if (total <= 0f) return new ReverbSettings { RoomSize = 0.5f, Damping = 0.5f, Width = 1f, Wet = 0f };
        return new ReverbSettings
        {
            RoomSize = room / total,
            Damping = damping / total,
            Width = width / total,
            Wet = wet / MathF.Max(1f, total),
        };
    }
}

/// <summary>
/// Plays every <see cref="AmbienceZone"/>: weights by listener distance, priorities, crossfades the loops and schedules
/// the sprinkles. PostUpdate, right after <see cref="AudioPlayer"/>'s upkeep found the listener.
/// </summary>
internal sealed class AmbienceSystem(AudioPlayer audio, Ambience settings) : QuerySystem<AmbienceZone, RenderMatrix>
{
    /// <summary>What a zone is playing now.</summary>
    private struct ZoneState
    {
        public Entity Owner;
        public Voice Loop;
        public Sound LoopSound;
        public float Gain;
        public SprinkleScheduler Sprinkles;
        public long Seen;
    }

    private readonly Dictionary<int, ZoneState> _zones = new();
    private float[] _weights = new float[16], _gains = new float[16];
    private int[] _priorities = new int[16];
    private int[] _ids = new int[16];
    private long _frame;

    protected override void OnUpdate()
    {
        _frame++;
        var count = Query.Count;
        if (count == 0 && _zones.Count == 0) return;
        if (_weights.Length < count)
        {
            var size = Math.Max(count, _weights.Length * 2);
            _weights = new float[size];
            _gains = new float[size];
            _priorities = new int[size];
            _ids = new int[size];
        }
        var hasListener = audio.TryGetListener(out var listener, out _);
        var n = 0;
        foreach (var chunk in Query.Chunks)
        {
            var zones = chunk.Span1;
            var matrices = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var z = ref zones[i];
                _weights[n] = settings.Enabled && hasListener
                    ? AudioZoneMath.Weight(AudioZoneMath.Distance(z.Shape, z.Size, z.Radius, matrices[i].Value, listener), z.BlendDistance)
                    : 0f;
                _priorities[n] = z.Priority;
                _ids[n] = chunk.Entities.Ids[i];
                n++;
            }
        }
        AudioZoneMath.Resolve(_weights.AsSpan(0, n), _priorities.AsSpan(0, n), _gains.AsSpan(0, n));

        // Second pass in the same order as the first, so _gains[k] is this zone's share.
        var dt = Delta;
        var k = 0;
        foreach (var chunk in Query.Chunks)
        {
            var zones = chunk.Span1;
            for (var i = 0; i < chunk.Length; i++, k++)
            {
                var entity = chunk.Entities[i];
                ref readonly var z = ref zones[i];
                ref var s = ref CollectionsMarshal.GetValueRefOrAddDefault(_zones, entity.Id, out var exists);
                if (!exists || s.Owner != entity)
                {
                    if (exists) audio.Stop(s.Loop);
                    s = new ZoneState { Owner = entity, Sprinkles = new SprinkleScheduler(z.Seed != 0 ? z.Seed : entity.Id * 7919 + 1) };
                }
                s.Seen = _frame;
                var target = _gains[k];
                var fade = settings.CrossfadeTime;
                s.Gain = fade > 0f ? Step(s.Gain, target, Math.Abs(dt) / fade) : target;
                settings.ZoneGains[entity.Id] = (entity, s.Gain);
                UpdateLoop(ref s, z);
                if (s.Gain > settings.Threshold && dt > 0f && s.Sprinkles.Advance(z, dt, out var sprinkle))
                {
                    var sound = z.Sprinkles[sprinkle.Index];
                    if (sound.IsValid) audio.Play(sound, sprinkle.Volume * s.Gain, sprinkle.Pitch, sprinkle.Pan, z.Bus);
                }
            }
        }

        // Zones deleted or removed: stop their loops.
        foreach (var (id, state) in _zones)
        {
            if (state.Seen == _frame) continue;
            audio.Stop(state.Loop);
            _zones.Remove(id);
            settings.ZoneGains.Remove(id);
        }
    }

    private void UpdateLoop(ref ZoneState s, in AmbienceZone z)
    {
        if (s.LoopSound != z.Loop)
        {
            audio.Stop(s.Loop);
            s.Loop = default;
            s.LoopSound = z.Loop;
        }
        var volume = MathF.Max(z.Volume, 0f) * s.Gain;
        if (!z.Loop.IsValid) return;
        if (s.Gain <= settings.Threshold * 0.5f)
        {
            if (s.Loop.IsValid)
            {
                audio.Stop(s.Loop);
                s.Loop = default;
            }
            return;
        }
        if (!audio.IsPlaying(s.Loop)) s.Loop = audio.PlayLoop(z.Loop, volume, z.Bus);
        else audio.SetVolume(s.Loop, volume);
    }

    private static float Step(float current, float target, float step) =>
        current < target ? MathF.Min(target, current + step) : MathF.Max(target, current - step);
}
