using System.Numerics;
using Yeti.Interaction;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.AI;

/// <summary>Which teams a <see cref="Perception"/> notices.</summary>
public enum PerceptionTeams
{
    /// <summary>Sources whose team differs from the perceiver's. The default.</summary>
    Others,

    /// <summary>Sources on the perceiver's team.</summary>
    Same,

    /// <summary>Every source.</summary>
    All,
}

/// <summary>
/// Lets an agent sense <see cref="PerceptionSource"/>s: sight in a cone with an optional line-of-sight test
/// (<see cref="AIPerception.LineOfSight"/>), hearing of noises (<see cref="AIPerception.EmitNoise"/>), and a memory of
/// what it sensed. Results land in <see cref="AIPerception.GetKnownTargets"/> and the agent's blackboard.
/// </summary>
/// <remarks>
/// <c>new Perception()</c>: 15-unit sight range, a 120° cone along +Z, hearing radius 10, notices other teams, remembers
/// for 5 s, updates every 0.2 s. Positions and directions are in the entity's space, so it works for 2D (set
/// <see cref="Forward"/> to +X, say) and 3D alike.
/// </remarks>
[SceneName("yeti.perception")]
public struct Perception : IComponent
{
    /// <summary>How far it sees, in world units. 15 by default; 0 is blind.</summary>
    [Range(0)]
    public float SightRange;

    /// <summary>The sight cone's full angle, in degrees (360: all around). 120 by default.</summary>
    [Range(0, 360), Unit(FieldUnit.Degrees)]
    public float SightAngle;

    /// <summary>Where it sees from, in its own space (eye height). Zero by default.</summary>
    public Vector3 EyeOffset;

    /// <summary>The direction it looks, in its own space. +Z (glTF's forward) by default.</summary>
    public Vector3 Forward;

    /// <summary>How far it hears a noise of loudness 1, in world units (scaled by the loudness). 10 by default; 0 is deaf.</summary>
    [Range(0)]
    public float HearingRadius;

    /// <summary>Its team.</summary>
    public int Team;

    /// <summary>Which teams it notices. <see cref="PerceptionTeams.Others"/> by default.</summary>
    public PerceptionTeams Teams;

    /// <summary>Seconds it remembers a target after last sensing it. 5 by default.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float MemorySeconds;

    /// <summary>Seconds between its updates (spreads the cost). 0.2 by default; 0 updates every step (within the budget).</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float UpdateInterval;

    /// <summary>Whether it senses. True by default.</summary>
    public bool Enabled;

    /// <summary>The defaults above.</summary>
    public Perception()
    {
        SightRange = 15f;
        SightAngle = 120f;
        Forward = Vector3.UnitZ;
        HearingRadius = 10f;
        MemorySeconds = 5f;
        UpdateInterval = 0.2f;
        Enabled = true;
    }
}

/// <summary>Something <see cref="Perception"/> can see (and whose noises name it): the player, an NPC, a thrown torch.</summary>
[SceneName("yeti.perception-source")]
public struct PerceptionSource : IComponent
{
    /// <summary>Its team (see <see cref="Perception.Teams"/>).</summary>
    public int Team;

    /// <summary>The point that is looked at, in its own space (the chest). Zero by default.</summary>
    public Vector3 Offset;

    /// <summary>Whether it can be seen. True by default.</summary>
    public bool Enabled;

    /// <summary>Team 0, enabled.</summary>
    public PerceptionSource() => Enabled = true;

    /// <summary>A source of <paramref name="team"/>, looked at <paramref name="offset"/> (its own space).</summary>
    public PerceptionSource(int team, Vector3 offset = default) : this()
    {
        Team = team;
        Offset = offset;
    }
}

/// <summary>A target an agent knows about.</summary>
public struct KnownTarget
{
    /// <summary>The target.</summary>
    public Entity Entity;

    /// <summary>Where it was last sensed (seen at, or the noise it made).</summary>
    public Vector3 LastPosition;

    /// <summary>The AI time it was last sensed.</summary>
    public double LastSensed;

    /// <summary>The AI time it was last seen (negative infinity: only heard).</summary>
    public double LastSeen;

    /// <summary>Whether it was in sight at the agent's latest update.</summary>
    public bool Visible;

    /// <summary>Whether the latest stimulus was a noise.</summary>
    public bool Heard;
}

/// <summary>A noise made with <see cref="AIPerception.EmitNoise"/>.</summary>
public readonly record struct NoiseEvent(Vector3 Position, float Loudness, Entity Source, int Team, double Time);

/// <summary>Settings for <see cref="AIPerception"/>, part of <see cref="AIConfig"/>. Every value has a documented default.</summary>
public sealed class PerceptionSettings
{
    /// <summary>The spatial grid's cell size, in world units: about a typical sight range or a little less. 8 by default.</summary>
    [Range(0.01), Step(0.5)]
    public float CellSize { get; set; } = 8f;

    /// <summary>The most perceivers updated per fixed step; the rest wait their turn (round robin). 64 by default.</summary>
    [Range(1)]
    public int MaxUpdatesPerStep { get; set; } = 64;

    /// <summary>Seconds a noise can still be heard by perceivers that update late. 0.5 by default.</summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public float NoiseLifetime { get; set; } = 0.5f;

    /// <summary>The most targets one agent remembers (the oldest is forgotten first). 8 by default.</summary>
    [Range(1)]
    public int MaxKnownTargets { get; set; } = 8;

    /// <summary>Whether perception writes the keys below into each perceiver's blackboard. True by default.</summary>
    public bool WriteBlackboard { get; set; } = true;

    /// <summary>The Entity key for the primary target (visible and nearest, else most recently sensed). <c>"target"</c> by default; empty skips it.</summary>
    [ShowIf(nameof(WriteBlackboard))]
    public string TargetKey { get; set; } = "target";

    /// <summary>The Bool key: whether the primary target is in sight. <c>"targetVisible"</c> by default; empty skips it.</summary>
    [ShowIf(nameof(WriteBlackboard))]
    public string TargetVisibleKey { get; set; } = "targetVisible";

    /// <summary>The Vector3 key: where the primary target is (in sight) or was last sensed. <c>"targetPosition"</c> by default; empty skips it.</summary>
    [ShowIf(nameof(WriteBlackboard))]
    public string TargetPositionKey { get; set; } = "targetPosition";

    /// <summary>The Vector3 key: the last noise heard (any source), until forgotten. <c>"noisePosition"</c> by default; empty skips it.</summary>
    [ShowIf(nameof(WriteBlackboard))]
    public string NoiseKey { get; set; } = "noisePosition";

    internal PerceptionSettings Copy() => (PerceptionSettings)MemberwiseClone();

    internal void Validate()
    {
        if (!(CellSize > 0) || !float.IsFinite(CellSize)) throw new ArgumentOutOfRangeException(nameof(CellSize), "CellSize must be positive.");
        if (MaxUpdatesPerStep < 1) throw new ArgumentOutOfRangeException(nameof(MaxUpdatesPerStep), "MaxUpdatesPerStep must be at least 1.");
        if (!(NoiseLifetime >= 0)) throw new ArgumentOutOfRangeException(nameof(NoiseLifetime), "NoiseLifetime must be non-negative.");
        if (MaxKnownTargets < 1) throw new ArgumentOutOfRangeException(nameof(MaxKnownTargets), "MaxKnownTargets must be at least 1.");
    }
}

/// <summary>
/// Headless perception: updates every <see cref="Perception"/> agent against the <see cref="PerceptionSource"/>s and
/// noises, keeps each agent's memory, and writes the results into its blackboard. A resource added by
/// <see cref="AIPlugin"/>; its system runs in <see cref="Phase.FixedUpdate"/> before the behaviour runners.
/// </summary>
/// <remarks>
/// <para><b>Scale:</b> sources go into a spatial hash grid (<see cref="PerceptionSettings.CellSize"/>) once per step,
/// and each agent only visits the cells its sight range covers. At most <see cref="PerceptionSettings.MaxUpdatesPerStep"/>
/// agents update per step, round robin, each no more often than its <see cref="Perception.UpdateInterval"/>.
/// Allocation-free once warm.</para>
/// <para><b>Line of sight</b> is the game's: Yeti.AI can't see colliders. Set <see cref="LineOfSight"/> to a physics
/// raycast (the same delegate type as <c>InteractionFinder.LineOfSight</c>); null sees through everything.</para>
/// </remarks>
public sealed class AIPerception
{
    private const int BucketCount = 1024;

    /// <summary>What one perceiver knows, kept between updates.</summary>
    private sealed class PerceiverState
    {
        public Entity Entity;
        public KnownTarget[] Known = [];
        public int KnownCount;
        public double NextUpdate = double.NegativeInfinity;
        public long LastNoise; // the newest noise sequence number it has heard
        public Vector3 NoisePosition;
        public double NoiseTime = double.NegativeInfinity;
    }

    private readonly PerceptionSettings _settings;
    private readonly AIAgents _agents;
    private readonly Query<Perception> _perceivers;
    private readonly Query<PerceptionSource> _sources;
    private readonly Dictionary<int, PerceiverState> _states = new();
    private readonly List<int> _dead = [];
    private readonly int[] _buckets = new int[BucketCount];
    private Entity[] _srcEntity = new Entity[64];
    private Vector3[] _srcPos = new Vector3[64];
    private int[] _srcTeam = new int[64];
    private int[] _srcNext = new int[64];
    private int[] _srcStamp = new int[64];
    private int _srcCount, _stamp;
    private Entity[] _batch = new Entity[64];
    private int _cursor;
    private NoiseEvent[] _noises = new NoiseEvent[16];
    private long[] _noiseSeq = new long[16];
    private int _noiseCount;
    private long _noiseSequence;

    internal AIPerception(World world, AIAgents agents, PerceptionSettings settings)
    {
        _agents = agents;
        _settings = settings;
        _perceivers = world.Query<Perception>();
        _sources = world.Query<PerceptionSource>();
    }

    /// <summary>The settings (read-only at run time; set them in <see cref="AIConfig.Perception"/>).</summary>
    public PerceptionSettings Settings => _settings;

    /// <summary>The visibility test for sight, typically a physics raycast that ignores the target. Null (the default) sees through everything.</summary>
    public LineOfSightTest? LineOfSight { get; set; }

    /// <summary>How many agents the last step updated.</summary>
    public int UpdatedLastStep { get; private set; }

    /// <summary>The noises still audible (made within <see cref="PerceptionSettings.NoiseLifetime"/>).</summary>
    public ReadOnlySpan<NoiseEvent> Noises => _noises.AsSpan(0, _noiseCount);

    /// <summary>
    /// Makes a noise at <paramref name="position"/>: agents within their <see cref="Perception.HearingRadius"/> ×
    /// <paramref name="loudness"/> hear it at their next update. With a <paramref name="source"/>, they learn about that
    /// entity; <paramref name="team"/> (−1: any) lets team filters apply to the noise.
    /// </summary>
    public void EmitNoise(Vector3 position, float loudness = 1f, Entity source = default, int team = -1)
    {
        if (!(loudness > 0) || !float.IsFinite(loudness)) return;
        if (_noiseCount == _noises.Length)
        {
            Array.Resize(ref _noises, _noiseCount * 2);
            Array.Resize(ref _noiseSeq, _noiseCount * 2);
        }
        _noiseSeq[_noiseCount] = ++_noiseSequence;
        _noises[_noiseCount++] = new NoiseEvent(position, loudness, source, team, _agents.Time);
    }

    /// <summary>What <paramref name="agent"/> knows about now (empty for non-perceivers).</summary>
    public ReadOnlySpan<KnownTarget> GetKnownTargets(Entity agent) =>
        _states.TryGetValue(agent.Id, out var s) && s.Entity == agent ? s.Known.AsSpan(0, s.KnownCount) : default;

    /// <summary>The target perception writes to the blackboard: visible and nearest, else the most recently sensed.</summary>
    public bool TryGetPrimaryTarget(Entity agent, out KnownTarget target)
    {
        target = default;
        if (!_states.TryGetValue(agent.Id, out var s) || s.Entity != agent) return false;
        var best = Primary(s, agent);
        if (best < 0) return false;
        target = s.Known[best];
        return true;
    }

    /// <summary>Forgets everything <paramref name="agent"/> knows (and clears its perception keys at the next update).</summary>
    public void Forget(Entity agent)
    {
        if (_states.TryGetValue(agent.Id, out var s) && s.Entity == agent)
        {
            s.KnownCount = 0;
            s.NoiseTime = double.NegativeInfinity;
        }
    }

    /// <summary>Whether a perceiver of <paramref name="team"/> filtering by <paramref name="teams"/> notices a source of <paramref name="sourceTeam"/>.</summary>
    public static bool TeamPasses(PerceptionTeams teams, int team, int sourceTeam) => teams switch
    {
        PerceptionTeams.Same => sourceTeam == team,
        PerceptionTeams.All => true,
        _ => sourceTeam != team,
    };

    /// <summary>Runs one perception step at the current AI time (the plugin's system calls it every fixed step).</summary>
    public void Update()
    {
        var now = _agents.Time;
        DropOldNoises(now);
        BuildGrid();

        var count = 0;
        foreach (var chunk in _perceivers.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                if (count == _batch.Length) Array.Resize(ref _batch, count * 2);
                _batch[count++] = chunk.Entities[i];
            }
        var updated = 0;
        if (count > 0)
        {
            if (_cursor >= count) _cursor = 0;
            for (var visited = 0; visited < count && updated < _settings.MaxUpdatesPerStep; visited++)
            {
                var e = _batch[_cursor];
                _cursor = (_cursor + 1) % count;
                if (!e.IsAlive) continue;
                ref readonly var p = ref e.Get<Perception>();
                var state = StateOf(e);
                if (now < state.NextUpdate) continue;
                state.NextUpdate = now + Math.Max(0f, p.UpdateInterval);
                UpdateAgent(e, p, state, now);
                updated++;
            }
        }
        UpdatedLastStep = updated;
        Array.Clear(_batch, 0, count);

        // Agents that went away (or lost their Perception).
        foreach (var (id, s) in _states)
            if (!s.Entity.IsAlive || !s.Entity.Has<Perception>()) _dead.Add(id);
        foreach (var id in _dead) _states.Remove(id);
        _dead.Clear();
    }

    private PerceiverState StateOf(Entity e)
    {
        if (_states.TryGetValue(e.Id, out var s) && s.Entity == e) return s;
        s = new PerceiverState { Entity = e, Known = new KnownTarget[_settings.MaxKnownTargets] };
        _states[e.Id] = s;
        return s;
    }

    private void DropOldNoises(double now)
    {
        var keep = 0;
        for (var i = 0; i < _noiseCount; i++)
            if (now - _noises[i].Time <= _settings.NoiseLifetime)
            {
                _noiseSeq[keep] = _noiseSeq[i];
                _noises[keep++] = _noises[i];
            }
        Array.Clear(_noises, keep, _noiseCount - keep);
        _noiseCount = keep;
    }

    // A spatial hash of the stimulus sources: _buckets holds each bucket's first source and _srcNext the next one, as linked
    // lists in arrays. Different cells can share a bucket, so a lookup still checks distances.
    private void BuildGrid()
    {
        Array.Fill(_buckets, -1);
        _srcCount = 0;
        foreach (var chunk in _sources.Chunks)
        {
            var span = chunk.Span1;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var src = ref span[i];
                if (!src.Enabled) continue;
                var e = chunk.Entities[i];
                if (_srcCount == _srcEntity.Length)
                {
                    var n = _srcCount * 2;
                    Array.Resize(ref _srcEntity, n);
                    Array.Resize(ref _srcPos, n);
                    Array.Resize(ref _srcTeam, n);
                    Array.Resize(ref _srcNext, n);
                    Array.Resize(ref _srcStamp, n);
                }
                var pos = Vector3.Transform(src.Offset, WorldTransforms.WorldOf(e));
                var k = _srcCount++;
                _srcEntity[k] = e;
                _srcPos[k] = pos;
                _srcTeam[k] = src.Team;
                _srcStamp[k] = 0;
                var b = Bucket(Cell(pos.X), Cell(pos.Y), Cell(pos.Z));
                _srcNext[k] = _buckets[b];
                _buckets[b] = k;
            }
        }
    }

    private int Cell(float v) => (int)MathF.Floor(v / _settings.CellSize);

    private static int Bucket(int x, int y, int z) => (int)(((uint)(x * 73856093) ^ (uint)(y * 19349663) ^ (uint)(z * 83492791)) & (BucketCount - 1));

    private void UpdateAgent(Entity e, in Perception p, PerceiverState s, double now)
    {
        GetEye(e, p, out var eye, out var forward);
        var cosHalf = p.SightAngle >= 360f ? -2f : MathF.Cos(Math.Clamp(p.SightAngle, 0f, 360f) * 0.5f * (MathF.PI / 180f));
        for (var i = 0; i < s.KnownCount; i++) s.Known[i].Visible = false;

        var range = p.SightRange;
        if (p.Enabled && range > 0 && _srcCount > 0)
        {
            _stamp++;
            int x0 = Cell(eye.X - range), x1 = Cell(eye.X + range);
            int y0 = Cell(eye.Y - range), y1 = Cell(eye.Y + range);
            int z0 = Cell(eye.Z - range), z1 = Cell(eye.Z + range);
            // A huge range relative to the cell size: walk every source instead of thousands of cells.
            var cells = (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1);
            if (cells > BucketCount)
                for (var k = 0; k < _srcCount; k++) See(e, p, s, eye, forward, cosHalf, range, k, now);
            else
                for (var x = x0; x <= x1; x++)
                    for (var y = y0; y <= y1; y++)
                        for (var z = z0; z <= z1; z++)
                            for (var k = _buckets[Bucket(x, y, z)]; k >= 0; k = _srcNext[k])
                            {
                                if (_srcStamp[k] == _stamp) continue;
                                _srcStamp[k] = _stamp;
                                See(e, p, s, eye, forward, cosHalf, range, k, now);
                            }
        }

        if (p.Enabled && p.HearingRadius > 0)
            for (var i = 0; i < _noiseCount; i++)
            {
                ref readonly var noise = ref _noises[i];
                if (_noiseSeq[i] <= s.LastNoise || noise.Source == e) continue;
                if (noise.Team >= 0 && !TeamPasses(p.Teams, p.Team, noise.Team)) continue;
                var reach = p.HearingRadius * noise.Loudness;
                if (Vector3.DistanceSquared(eye, noise.Position) > reach * reach) continue;
                s.NoisePosition = noise.Position;
                s.NoiseTime = noise.Time;
                if (noise.Source != default && noise.Source.IsAlive) Sense(s, noise.Source, noise.Position, now, visible: false);
            }
        s.LastNoise = _noiseSequence;

        // Forget what is too old or gone.
        for (var i = s.KnownCount - 1; i >= 0; i--)
            if (!s.Known[i].Entity.IsAlive || now - s.Known[i].LastSensed > p.MemorySeconds)
            {
                s.Known[i] = s.Known[--s.KnownCount];
                s.Known[s.KnownCount] = default;
            }
        if (now - s.NoiseTime > p.MemorySeconds) s.NoiseTime = double.NegativeInfinity;
        if (_settings.WriteBlackboard) Write(e, s);
    }

    private void See(Entity e, in Perception p, PerceiverState s, Vector3 eye, Vector3 forward, float cosHalf, float range, int k, double now)
    {
        var target = _srcEntity[k];
        if (target == e || !TeamPasses(p.Teams, p.Team, _srcTeam[k])) return;
        var to = _srcPos[k] - eye;
        var d2 = to.LengthSquared();
        if (d2 > range * range) return;
        if (cosHalf > -1f && d2 > 1e-12f && forward != Vector3.Zero && Vector3.Dot(to / MathF.Sqrt(d2), forward) < cosHalf) return;
        if (LineOfSight != null && !LineOfSight(eye, _srcPos[k], target)) return;
        Sense(s, target, _srcPos[k], now, visible: true);
    }

    private void Sense(PerceiverState s, Entity target, Vector3 position, double now, bool visible)
    {
        var index = -1;
        for (var i = 0; i < s.KnownCount; i++)
            if (s.Known[i].Entity == target) { index = i; break; }
        if (index < 0)
        {
            if (s.KnownCount < s.Known.Length) index = s.KnownCount++;
            else
            {
                index = 0; // full: replace the stalest
                for (var i = 1; i < s.KnownCount; i++)
                    if (s.Known[i].LastSensed < s.Known[index].LastSensed) index = i;
            }
            s.Known[index] = new KnownTarget { Entity = target, LastSeen = double.NegativeInfinity };
        }
        ref var t = ref s.Known[index];
        if (!visible && t.Visible) return; // seen this update: the sight is better information
        t.LastPosition = position;
        t.LastSensed = now;
        t.Heard = !visible;
        if (visible)
        {
            t.Visible = true;
            t.LastSeen = now;
        }
    }

    private static int Primary(PerceiverState s, Entity agent)
    {
        var at = WorldTransforms.WorldOf(agent).Translation;
        var best = -1;
        for (var i = 0; i < s.KnownCount; i++)
        {
            ref readonly var t = ref s.Known[i];
            if (best < 0) { best = i; continue; }
            ref readonly var b = ref s.Known[best];
            if (t.Visible != b.Visible) { if (t.Visible) best = i; continue; }
            if (t.Visible
                    ? Vector3.DistanceSquared(t.LastPosition, at) < Vector3.DistanceSquared(b.LastPosition, at)
                    : t.LastSensed > b.LastSensed)
                best = i;
        }
        return best;
    }

    private void Write(Entity e, PerceiverState s)
    {
        var bb = _agents.GetBlackboard(e);
        var best = Primary(s, e);
        var target = KeyOf(bb, _settings.TargetKey, BlackboardType.Entity);
        var visible = KeyOf(bb, _settings.TargetVisibleKey, BlackboardType.Bool);
        var position = KeyOf(bb, _settings.TargetPositionKey, BlackboardType.Vector3);
        var noise = KeyOf(bb, _settings.NoiseKey, BlackboardType.Vector3);
        if (best >= 0)
        {
            ref readonly var t = ref s.Known[best];
            if (target >= 0) bb.SetEntity(target, t.Entity);
            if (visible >= 0) bb.SetBool(visible, t.Visible);
            if (position >= 0) bb.SetVector3(position, t.LastPosition);
        }
        else
        {
            if (target >= 0) bb.Clear(target);
            if (visible >= 0) bb.SetBool(visible, false);
            if (position >= 0) bb.Clear(position);
        }
        if (noise >= 0)
        {
            if (s.NoiseTime > double.NegativeInfinity) bb.SetVector3(noise, s.NoisePosition);
            else bb.Clear(noise);
        }
    }

    // The key's index, added when missing; -1 when unnamed or the tree declared it with another type.
    private static int KeyOf(Blackboard bb, string? name, BlackboardType type)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        var i = bb.Find(name);
        if (i < 0) return bb.Add(name, type);
        return bb.TypeOf(i) == type ? i : -1;
    }

    /// <summary>
    /// Where <paramref name="agent"/> sees from and the unit direction it looks, in world space, as perception computes
    /// them (for debug drawing). The direction is zero when <see cref="Perception.Forward"/> is.
    /// </summary>
    public static void GetEye(Entity agent, in Perception perception, out Vector3 eye, out Vector3 forward)
    {
        var m = WorldTransforms.WorldOf(agent);
        eye = Vector3.Transform(perception.EyeOffset, m);
        forward = Vector3.TransformNormal(perception.Forward, m);
        forward = forward.LengthSquared() > 1e-12f ? Vector3.Normalize(forward) : Vector3.Zero;
    }
}
