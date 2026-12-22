using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Crowd;
using Yeti.Transforms;

namespace Yeti.Navigation;

/// <summary>
/// The agents resource: per-agent paths, query filters and debug data. The navigation system fills it in
/// <see cref="Phase.FixedUpdate"/>; read it from any system.
/// </summary>
/// <remarks>
/// <para>
/// <b>Planning</b> is budgeted: at most <see cref="NavigationConfig.MaxPathRequestsPerStep"/> paths are found per fixed
/// step, oldest request first; waiting agents report <see cref="NavAgentStatus.PathPending"/> (and keep following their
/// old path, if any). Agents re-plan when their destination moves, when the navmesh or grid changes, and every
/// <see cref="NavigationConfig.RepathInterval"/> seconds while moving.
/// </para>
/// <para>
/// <b>Avoidance</b> is Detour's velocity-obstacle sampler (the one DotRecast's crowd uses), run per agent against its
/// nearest neighbours, for 2D and 3D alike. It avoids agents, not walls: the path keeps agents off walls, and in 3D a
/// <see cref="NavAgent.MovesTransform"/> agent is clamped to the navmesh polygons its <see cref="NavAgent.Filter"/> allows.
/// </para>
/// <para>Steering is deterministic for the same inputs and allocation-free in steady state.</para>
/// </remarks>
public sealed class NavAgents
{
    /// <summary>An agent's state between steps; <c>Generation</c> tells a reused slot apart.</summary>
    internal struct Slot
    {
        public Entity Entity;
        public bool Active;
        public bool Is3D;
        public int Seen;
        public int Generation;
        public Vector3 Position;
        public Vector3 Velocity;
        public Vector3 NewVelocity;
        public float Radius;
        public int Priority;
        public int Filter;
        // Path state.
        public bool Planned;
        public bool Queued;
        public Vector3 PlannedDestination;
        public Vector3 RequestedDestination;
        public int PlannedVersion;
        public float RepathTimer;
        public NavPathStatus PathStatus;
        public Vector3[] Corners;
        public byte[] Flags;
        public int CornerCount;
        public int CornerIndex;
        public float Facing;
        public bool FacingSet;
        public NavAgentStatus Status;
        public Vector3 SteeringTarget;
    }

    private readonly NavigationConfig _config;
    internal Slot[] Slots = new Slot[16];
    internal int SlotCount;
    private readonly Stack<int> _free = new();
    private readonly Dictionary<int, int> _byEntity = new();
    private int[] _queue = new int[16];
    private int _queueHead, _queueCount;
    private readonly Vector2[] _scratch2D;

    internal NavAgents(NavigationConfig config)
    {
        _config = config;
        _scratch2D = new Vector2[config.MaxCorners];
    }

    /// <summary>
    /// Query filters agents can use for the 3D navmesh, by <see cref="NavAgent.Filter"/> index. An index without an
    /// entry (or a null entry) uses the default filter.
    /// </summary>
    public List<NavQueryFilter?> Filters { get; } = [];

    /// <summary>The number of agents being steered.</summary>
    public int Count => _byEntity.Count;

    /// <summary>
    /// Copies an agent's remaining path (its position, then the corners still ahead) into <paramref name="corners"/>.
    /// </summary>
    /// <returns>The number of points written; 0 if the entity isn't an agent or has no path.</returns>
    public int GetPath(Entity agent, Span<Vector3> corners)
    {
        if (!_byEntity.TryGetValue(agent.Id, out var i) || corners.IsEmpty) return 0;
        ref var s = ref Slots[i];
        if (!s.Planned || s.CornerCount == 0) return 0;
        var n = 0;
        corners[n++] = s.Position;
        for (var k = s.CornerIndex; k < s.CornerCount && n < corners.Length; k++) corners[n++] = s.Corners[k];
        return n;
    }

    /// <summary>Fills <paramref name="results"/> (cleared first) with every agent's state, for debug drawing.</summary>
    /// <returns>The number of agents.</returns>
    public int GetDebugAgents(List<NavAgentDebugInfo> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        results.Clear();
        for (var i = 0; i < SlotCount; i++)
        {
            ref var s = ref Slots[i];
            if (!s.Active) continue;
            results.Add(new NavAgentDebugInfo
            {
                Entity = s.Entity, Is3D = s.Is3D, Position = s.Position, Radius = s.Radius, DesiredVelocity = s.Velocity,
                SteeringTarget = s.SteeringTarget, Status = s.Status,
            });
        }
        return results.Count;
    }

    // ---------------------------------------------------------------- slots and requests

    // The agent's slot, made on first sight. A reused slot keeps its corner arrays (no garbage) and gets a new generation,
    // so whoever remembers the old one can tell. Stamping it keeps Sweep from releasing it this step.
    internal int Acquire(Entity e, bool is3D, int stamp)
    {
        if (_byEntity.TryGetValue(e.Id, out var i))
        {
            ref var existing = ref Slots[i];
            if (existing.Entity == e && existing.Is3D == is3D)
            {
                existing.Seen = stamp;
                return i;
            }
            Release(i);
        }
        if (_free.Count > 0) i = _free.Pop();
        else
        {
            if (SlotCount == Slots.Length) Array.Resize(ref Slots, Slots.Length * 2);
            i = SlotCount++;
        }
        ref var s = ref Slots[i];
        var corners = s.Corners ?? new Vector3[_config.MaxCorners];
        var flags = s.Flags ?? new byte[_config.MaxCorners];
        var generation = s.Generation + 1;
        s = default;
        s.Corners = corners;
        s.Flags = flags;
        s.Generation = generation;
        s.Entity = e;
        s.Is3D = is3D;
        s.Active = true;
        s.Seen = stamp;
        _byEntity[e.Id] = i;
        return i;
    }

    internal void Sweep(int stamp)
    {
        for (var i = 0; i < SlotCount; i++)
            if (Slots[i].Active && Slots[i].Seen != stamp) Release(i);
    }

    private void Release(int i)
    {
        ref var s = ref Slots[i];
        _byEntity.Remove(s.Entity.Id);
        s.Active = false;
        s.Queued = false;
        s.Generation++;
        _free.Push(i);
    }

    internal bool TryGetSlot(Entity e, out int index) => _byEntity.TryGetValue(e.Id, out index) && Slots[index].Entity == e;

    internal void Enqueue(int i)
    {
        ref var s = ref Slots[i];
        if (s.Queued) return;
        s.Queued = true;
        if (_queueCount == _queue.Length)
        {
            var bigger = new int[_queue.Length * 2];
            for (var k = 0; k < _queueCount; k++) bigger[k] = _queue[(_queueHead + k) % _queue.Length];
            _queue = bigger;
            _queueHead = 0;
        }
        _queue[(_queueHead + _queueCount) % _queue.Length] = i;
        _queueCount++;
    }

    // Skips entries whose agent was released (or already planned) after it was queued.
    internal bool TryDequeue(out int slot)
    {
        while (_queueCount > 0)
        {
            slot = _queue[_queueHead];
            _queueHead = (_queueHead + 1) % _queue.Length;
            _queueCount--;
            if (Slots[slot].Active && Slots[slot].Queued) return true;
        }
        slot = -1;
        return false;
    }

    internal void Plan(int i, NavMesh3D? mesh, NavGrid2D? grid)
    {
        ref var s = ref Slots[i];
        var destination = s.RequestedDestination;
        s.Queued = false;
        s.Planned = true;
        s.PlannedDestination = destination;
        s.RepathTimer = 0;
        s.CornerIndex = 1; // corner 0 is the start
        int n;
        if (s.Is3D)
        {
            s.PlannedVersion = mesh?.Version ?? -1;
            var filter = (uint)s.Filter < (uint)Filters.Count ? Filters[s.Filter] : null;
            n = 0;
            s.PathStatus = mesh is not { IsReady: true } ? NavPathStatus.Failed
                : mesh.FindPath(s.Position, destination, s.Corners, s.Flags, out n, filter);
        }
        else
        {
            s.PlannedVersion = grid?.Version ?? -1;
            if (grid == null)
            {
                s.PathStatus = NavPathStatus.Failed;
                n = 0;
            }
            else
            {
                s.PathStatus = grid.FindPath(new Vector2(s.Position.X, s.Position.Y), new Vector2(destination.X, destination.Y), _scratch2D, out n);
                for (var k = 0; k < n; k++)
                {
                    s.Corners[k] = new Vector3(_scratch2D[k], 0);
                    s.Flags[k] = 0;
                }
            }
        }
        s.CornerCount = s.PathStatus == NavPathStatus.Failed ? 0 : n;
        if (s.CornerCount < 2) s.CornerIndex = Math.Max(0, s.CornerCount - 1);
    }
}

/// <summary>Plans, steers and (optionally) moves <see cref="NavAgent"/>s once per fixed step.</summary>
internal sealed class NavAgentSystem : GameSystem
{
    private readonly NavAgents _agents;
    private readonly NavMesh3D _mesh;
    private readonly NavGrid2D _grid;
    private readonly NavigationConfig _config;
    private readonly DtObstacleAvoidanceQuery _avoid;
    private readonly DtObstacleAvoidanceParams _avoidParams;
    private Query<NavAgent, Transform3D>? _q3;
    private Query<NavAgent, Transform2D>? _q2;
    private int _stamp;

    // Spatial hash of agent slots for neighbour queries.
    private const int Buckets = 1024;
    private readonly int[] _head = new int[Buckets];
    private int[] _next = new int[16];
    private float _cell = 1;

    // The nearest neighbours of the agent being steered, nearest first (AvoidanceMaxNeighbours of them).
    private readonly int[] _nearIndex;
    private readonly float[] _nearDistance;

    public NavAgentSystem(NavAgents agents, NavMesh3D mesh, NavGrid2D grid, NavigationConfig config)
    {
        _agents = agents;
        _mesh = mesh;
        _grid = grid;
        _config = config;
        _avoid = new DtObstacleAvoidanceQuery(config.AvoidanceMaxNeighbours, 0);
        _nearIndex = new int[config.AvoidanceMaxNeighbours];
        _nearDistance = new float[config.AvoidanceMaxNeighbours];
        _avoidParams = new DtObstacleAvoidanceParams { horizTime = config.AvoidanceTimeHorizon };
    }

    protected override void OnAttach()
    {
        _q3 = World.Query<NavAgent, Transform3D>();
        _q2 = World.Query<NavAgent, Transform2D>().Without<Transform3D>();
    }

    protected override void OnUpdate()
    {
        var dt = Delta;
        var stamp = ++_stamp;
        Gather(stamp, dt);
        _agents.Sweep(stamp);
        var budget = _config.MaxPathRequestsPerStep;
        while (budget-- > 0 && _agents.TryDequeue(out var slot))
            _agents.Plan(slot, _mesh, _grid);
        BuildHash();
        Steer(dt);
        for (var i = 0; i < _agents.SlotCount; i++)
            if (_agents.Slots[i].Active) _agents.Slots[i].Velocity = _agents.Slots[i].NewVelocity;
    }

    private void Gather(int stamp, float dt)
    {
        foreach (var chunk in _q3!.Chunks)
        {
            var agents = chunk.Span1;
            var transforms = chunk.Span2;
            var entities = chunk.Entities;
            for (var k = 0; k < agents.Length; k++)
                GatherOne(ref agents[k], WorldOf(entities[k], transforms[k].Position), entities[k], true, stamp, dt);
        }
        foreach (var chunk in _q2!.Chunks)
        {
            var agents = chunk.Span1;
            var transforms = chunk.Span2;
            var entities = chunk.Entities;
            for (var k = 0; k < agents.Length; k++)
                GatherOne(ref agents[k], WorldOf(entities[k], new Vector3(transforms[k].Position, 0)), entities[k], false, stamp, dt);
        }
    }

    /// <summary>A local position in world space: through the parent chain for a child (linked prefab content), as is for a root.</summary>
    private static Vector3 WorldOf(Entity e, Vector3 local) => e.Parent.IsAlive ? Vector3.Transform(local, e.ParentWorldMatrix()) : local;

    /// <summary>
    /// Turns a world position into a child's local one and gives the parent chain's rotation (to turn a world facing
    /// local); false for a root, which uses world values directly.
    /// </summary>
    private static bool TryToLocal(Entity e, ref Vector3 position, out Quaternion parentRotation)
    {
        parentRotation = Quaternion.Identity;
        if (!e.Parent.IsAlive) return false;
        var parent = e.ParentWorldMatrix();
        if (!Matrix4x4.Invert(parent, out var inverse)) return false; // a zero-scale parent: leave it where it is
        position = Vector3.Transform(position, inverse);
        if (Matrix4x4.Decompose(parent, out _, out var r, out _)) parentRotation = r;
        return true;
    }

    private void GatherOne(ref NavAgent a, Vector3 position, Entity e, bool is3D, int stamp, float dt)
    {
        var i = _agents.Acquire(e, is3D, stamp);
        ref var s = ref _agents.Slots[i];
        s.Position = position;
        s.Radius = MathF.Max(0, a.Radius);
        s.Priority = a.AvoidancePriority;
        s.Filter = a.Filter;
        if (!a.HasDestination)
        {
            s.Planned = false;
            s.Queued = false;
            s.CornerCount = 0;
            return;
        }
        s.RequestedDestination = a.Destination;
        var version = is3D ? _mesh.Version : _grid.Version;
        var eps = MathF.Max(1e-3f, s.Radius * 0.01f);
        var moved = !s.Planned || Vector3.DistanceSquared(s.PlannedDestination, a.Destination) > eps * eps;
        // Mid-link the agent is off the navmesh: finish the link before re-planning for a navmesh change or the timer.
        var onLink = (s.Status & NavAgentStatus.OnOffMeshLink) != 0;
        var repath = moved || (s.PlannedVersion != version && !onLink);
        if (s.Planned && !repath && !onLink && _config.RepathInterval > 0 && (s.Status & NavAgentStatus.Arrived) == 0)
        {
            s.RepathTimer += dt;
            if (s.RepathTimer >= _config.RepathInterval) repath = true;
        }
        if (repath) _agents.Enqueue(i);
    }

    private static long Key(int x, int y, bool is3D) => ((long)x * 73856093) ^ ((long)y * 19349663) ^ (is3D ? 83492791L : 0L);

    private int Bucket(Vector3 p, bool is3D) =>
        (int)((ulong)Key((int)MathF.Floor(p.X / _cell), (int)MathF.Floor((is3D ? p.Z : p.Y) / _cell), is3D) & (Buckets - 1));

    private void BuildHash()
    {
        var slots = _agents.Slots;
        var n = _agents.SlotCount;
        if (_next.Length < n) _next = new int[Math.Max(n, _next.Length * 2)];
        Array.Fill(_head, -1);
        var maxRange = 0f;
        for (var i = 0; i < n; i++)
            if (slots[i].Active) maxRange = MathF.Max(maxRange, Range(slots[i].Radius));
        _cell = MathF.Max(maxRange, 1e-3f);
        // Every active agent is an obstacle to the others, including ones that don't avoid (Avoidance = false only
        // skips that agent's own avoidance).
        for (var i = 0; i < n; i++)
        {
            if (!slots[i].Active) continue;
            var b = Bucket(slots[i].Position, slots[i].Is3D);
            _next[i] = _head[b];
            _head[b] = i;
        }
    }

    private float Range(float radius) => radius * _config.AvoidanceRangeScale;

    private void Steer(float dt)
    {
        foreach (var chunk in _q3!.Chunks)
        {
            var agents = chunk.Span1;
            var transforms = chunk.Span2;
            var entities = chunk.Entities;
            for (var k = 0; k < agents.Length; k++)
            {
                if (!_agents.TryGetSlot(entities[k], out var i)) continue;
                SteerOne(ref agents[k], i, dt);
                if (agents[k].MovesTransform) Move3D(ref agents[k], ref transforms[k], entities[k], i, dt);
            }
        }
        foreach (var chunk in _q2!.Chunks)
        {
            var agents = chunk.Span1;
            var transforms = chunk.Span2;
            var entities = chunk.Entities;
            for (var k = 0; k < agents.Length; k++)
            {
                if (!_agents.TryGetSlot(entities[k], out var i)) continue;
                SteerOne(ref agents[k], i, dt);
                if (agents[k].MovesTransform) Move2D(ref agents[k], ref transforms[k], entities[k], i, dt);
            }
        }
    }

    private static float Planar(Vector3 v, bool is3D) => is3D ? MathF.Sqrt(v.X * v.X + v.Z * v.Z) : MathF.Sqrt(v.X * v.X + v.Y * v.Y);

    private void SteerOne(ref NavAgent a, int i, float dt)
    {
        ref var s = ref _agents.Slots[i];
        var is3D = s.Is3D;
        var status = NavAgentStatus.None;
        var desired = Vector3.Zero;
        var remaining = 0f;
        var target = s.Position;
        if (a.HasDestination)
        {
            if (s.Queued) status |= NavAgentStatus.PathPending;
            if (s.Planned && s.PathStatus == NavPathStatus.Failed && !s.Queued) status |= NavAgentStatus.PathFailed;
            if (s.Planned && s.CornerCount > 0)
            {
                status |= NavAgentStatus.HasPath;
                if (s.PathStatus == NavPathStatus.Partial) status |= NavAgentStatus.PartialPath;
                var speed = MathF.Max(0, a.Speed);
                var reach = MathF.Max(s.Radius * 0.25f, speed * dt * 1.5f);
                while (s.CornerIndex < s.CornerCount - 1 && Planar(s.Corners[s.CornerIndex] - s.Position, is3D) <= reach) s.CornerIndex++;
                var ci = s.CornerIndex;
                target = s.Corners[ci];
                remaining = Planar(target - s.Position, is3D);
                for (var k = ci + 1; k < s.CornerCount; k++) remaining += Planar(s.Corners[k] - s.Corners[k - 1], is3D);
                var last = ci == s.CornerCount - 1;
                if (is3D && ci > 0 && (s.Flags[ci - 1] & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0)
                    status |= NavAgentStatus.OnOffMeshLink;
                if (last && remaining <= MathF.Max(0, a.StoppingDistance))
                {
                    status |= NavAgentStatus.Arrived;
                    // A path cut short by the corner buffer continues from here.
                    if ((s.Flags[ci] & DtStraightPathFlags.DT_STRAIGHTPATH_END) == 0 && is3D && s.PathStatus == NavPathStatus.Partial
                        && s.CornerCount == s.Corners.Length)
                        _agents.Enqueue(i);
                }
                else
                {
                    var d = target - s.Position;
                    if (is3D) d.Y = 0;
                    var len = d.Length();
                    if (len > 1e-6f)
                    {
                        var v = speed;
                        if (last && a.Acceleration > 0)
                            v = MathF.Min(v, MathF.Sqrt(2 * a.Acceleration * MathF.Max(0, remaining - MathF.Max(0, a.StoppingDistance) * 0.5f)));
                        desired = d / len * v;
                    }
                }
            }
        }

        // Avoidance against neighbours that matter to this agent.
        var nvel = desired;
        var desiredSpeed = desired.Length();
        if (a.Avoidance && desiredSpeed > 1e-6f)
            nvel = Avoid(i, desired, desiredSpeed);

        // Acceleration limit.
        var dv = nvel - s.Velocity;
        var maxDv = MathF.Max(0, a.Acceleration) * dt;
        var dvLen = dv.Length();
        if (dvLen > maxDv && dvLen > 0) dv *= maxDv / dvLen;
        var vel = s.Velocity + dv;
        if (vel.LengthSquared() < 1e-10f) vel = Vector3.Zero;
        s.NewVelocity = vel;

        // Facing.
        var speedNow = Planar(vel, is3D);
        if (!s.FacingSet) { s.Facing = a.Facing; s.FacingSet = true; }
        if (speedNow > 1e-4f)
        {
            var want = is3D ? MathF.Atan2(vel.X, vel.Z) : MathF.Atan2(vel.Y, vel.X);
            var diff = want - s.Facing;
            diff -= MathF.Tau * MathF.Floor((diff + MathF.PI) / MathF.Tau);
            var step = MathF.Max(0, a.AngularSpeed) * dt;
            s.Facing += Math.Clamp(diff, -step, step);
        }

        s.Status = status;
        s.SteeringTarget = target;
        a.Status = status;
        a.DesiredVelocity = vel;
        a.SteeringTarget = target;
        a.RemainingDistance = remaining;
        a.Facing = s.Facing;
    }

    private Vector3 Avoid(int i, Vector3 desired, float desiredSpeed)
    {
        ref var s = ref _agents.Slots[i];
        var slots = _agents.Slots;
        _avoid.Reset();
        var range = Range(s.Radius);
        var cx = (int)MathF.Floor(s.Position.X / _cell);
        var cy = (int)MathF.Floor((s.Is3D ? s.Position.Z : s.Position.Y) / _cell);
        var max = _nearIndex.Length;
        var near = 0;
        for (var oy = -1; oy <= 1; oy++)
            for (var ox = -1; ox <= 1; ox++)
            {
                var b = (int)((ulong)Key(cx + ox, cy + oy, s.Is3D) & (Buckets - 1));
                for (var j = _head[b]; j >= 0; j = _next[j])
                {
                    if (j == i) continue;
                    ref var o = ref slots[j];
                    if (o.Is3D != s.Is3D || o.Priority > s.Priority) continue;
                    var d = Planar(o.Position - s.Position, s.Is3D);
                    if (d > range + o.Radius) continue;
                    if (s.Is3D && MathF.Abs(o.Position.Y - s.Position.Y) > 2f * MathF.Max(s.Radius, o.Radius) + 2f) continue; // another floor
                    near = Keep(j, d - o.Radius, near, max);
                }
            }
        if (near == 0) return desired;
        for (var k = 0; k < near; k++)
        {
            ref var o = ref slots[_nearIndex[k]];
            _avoid.AddCircle(ToRc(o.Position, s.Is3D), o.Radius, ToRc(o.Velocity, s.Is3D), ToRc(o.Velocity, s.Is3D));
        }
        _avoid.SampleVelocityAdaptive(ToRc(s.Position, s.Is3D), s.Radius, desiredSpeed, ToRc(s.Velocity, s.Is3D), ToRc(desired, s.Is3D),
            out var nvel, _avoidParams, null);
        return s.Is3D ? new Vector3(nvel.X, 0, nvel.Z) : new Vector3(nvel.X, nvel.Z, 0);
    }

    /// <summary>
    /// Offers neighbour <paramref name="j"/> at edge distance <paramref name="distance"/> to the nearest-first list of
    /// <paramref name="count"/> (at most <paramref name="max"/>); returns the new count. Ignores a neighbour already listed
    /// (two cells can hash to one bucket). Ties keep the earlier one, so the result doesn't depend on bucket order
    /// beyond them.
    /// </summary>
    private int Keep(int j, float distance, int count, int max)
    {
        for (var k = 0; k < count; k++)
            if (_nearIndex[k] == j) return count;
        var at = count;
        while (at > 0 && (distance < _nearDistance[at - 1] || distance == _nearDistance[at - 1] && j < _nearIndex[at - 1])) at--;
        if (at >= max) return count;
        var last = Math.Min(count, max - 1);
        for (var k = last; k > at; k--)
        {
            _nearIndex[k] = _nearIndex[k - 1];
            _nearDistance[k] = _nearDistance[k - 1];
        }
        _nearIndex[at] = j;
        _nearDistance[at] = distance;
        return Math.Min(count + 1, max);
    }

    private static RcVec3f ToRc(Vector3 v, bool is3D) => is3D ? new RcVec3f(v.X, 0, v.Z) : new RcVec3f(v.X, 0, v.Y);

    // Agents steer in world space; a child agent (linked prefab content) has its result written back relative to its parent.
    private void Move3D(ref NavAgent a, ref Transform3D t, Entity e, int i, float dt)
    {
        ref var s = ref _agents.Slots[i];
        var at = s.Position; // world, gathered this step
        var p = at + s.NewVelocity * dt;
        if ((s.Status & NavAgentStatus.OnOffMeshLink) != 0)
        {
            // Crossing a link: leave the navmesh, and follow the link's height change in step with horizontal progress.
            var left = Planar(s.SteeringTarget - at, true);
            var step = Planar(s.NewVelocity, true) * dt;
            if (left > 1e-4f) p.Y = at.Y + (s.SteeringTarget.Y - at.Y) * MathF.Min(1, step / left);
        }
        else if (_mesh.IsReady)
        {
            var ext = new Vector3(MathF.Max(s.Radius, 0.1f), MathF.Max(a.Height, 0.1f), MathF.Max(s.Radius, 0.1f));
            if (_mesh.Nearest(p, ext, (uint)s.Filter < (uint)_agents.Filters.Count ? _agents.Filters[s.Filter] : null, out var onMesh, out _)) p = onMesh; // the agent's own filter, like its path
        }
        var facing = Quaternion.CreateFromAxisAngle(Vector3.UnitY, s.Facing);
        if (TryToLocal(e, ref p, out var parentRotation))
            facing = Quaternion.Normalize(Quaternion.Concatenate(facing, Quaternion.Conjugate(parentRotation)));
        t.Position = p;
        if (a.RotatesTransform) t.Rotation = facing;
    }

    private void Move2D(ref NavAgent a, ref Transform2D t, Entity e, int i, float dt)
    {
        ref var s = ref _agents.Slots[i];
        var v = new Vector2(s.NewVelocity.X, s.NewVelocity.Y);
        var at = new Vector2(s.Position.X, s.Position.Y); // world, gathered this step
        var p = at + v * dt;
        if (_grid.Width > 0 && !Walkable(p))
        {
            var px = new Vector2(p.X, at.Y);
            var py = new Vector2(at.X, p.Y);
            p = Walkable(px) ? px : Walkable(py) ? py : at;
        }
        var p3 = new Vector3(p, 0);
        var facing = s.Facing;
        if (TryToLocal(e, ref p3, out var parentRotation))
        {
            p = new Vector2(p3.X, p3.Y);
            facing -= 2f * MathF.Atan2(parentRotation.Z, parentRotation.W); // the parent's turn about Z
        }
        t.Position = p;
        if (a.RotatesTransform) t.Rotation = facing;
    }

    private bool Walkable(Vector2 p)
    {
        var (x, y) = _grid.WorldToCell(p);
        return _grid.IsWalkable(x, y);
    }
}
