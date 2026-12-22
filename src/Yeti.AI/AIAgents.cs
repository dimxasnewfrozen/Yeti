using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.AI;

/// <summary>
/// Runs a <see cref="BehaviourTree"/> asset on this entity, ticked by <see cref="AIPlugin"/>'s system in
/// <see cref="Phase.FixedUpdate"/>. The runtime state lives in <see cref="AIAgents"/>.
/// </summary>
/// <remarks><c>new BehaviourTreeRunner()</c> is enabled, ticks at <see cref="AIConfig.TreeTickRate"/>, has no group,
/// a derived seed, and loops.</remarks>
[SceneName("yeti.behaviour-tree-runner")]
public struct BehaviourTreeRunner : IComponent
{
    /// <summary>The tree (a <c>.bt.data.json</c> asset). Scenes save it as the file's path.</summary>
    public DataAsset<BehaviourTree> Tree;

    /// <summary>Whether it runs. Turning it off aborts the tree; turning it back on restarts it. True by default.</summary>
    public bool Enabled;

    /// <summary>Ticks per second; 0 (the default) uses <see cref="AIConfig.TreeTickRate"/>.</summary>
    public float TickRate;

    /// <summary>The group whose shared blackboard its shared keys use (<see cref="AIAgents.GetSharedBlackboard"/>); 0 (the default) for none.</summary>
    public int Group;

    /// <summary>
    /// The agent's random seed; 0 (the default) derives one from <see cref="AIConfig.Seed"/> and the entity's id. The tree
    /// draws from its own stream of it (the seed mixed with a tree salt), separate from a brain's on the same agent.
    /// </summary>
    public uint Seed;

    /// <summary>Whether the tree stops once its root finishes, instead of restarting. False by default.</summary>
    public bool RunOnce;

    /// <summary>Enabled, default settings.</summary>
    public BehaviourTreeRunner() => Enabled = true;

    /// <summary>Runs <paramref name="tree"/>.</summary>
    public BehaviourTreeRunner(DataAsset<BehaviourTree> tree) : this() => Tree = tree;
}

/// <summary>
/// Runs a <see cref="UtilityBrain"/> asset on this entity, ticked by <see cref="AIPlugin"/>'s system in
/// <see cref="Phase.FixedUpdate"/>. Use it instead of a <see cref="BehaviourTreeRunner"/> (its options can run trees).
/// </summary>
[SceneName("yeti.utility-brain-runner")]
public struct UtilityBrainRunner : IComponent
{
    /// <summary>The brain (a <c>.utility.data.json</c> asset).</summary>
    public DataAsset<UtilityBrain> Brain;

    /// <summary>Whether it runs. True by default.</summary>
    public bool Enabled;

    /// <summary>Ticks (re-scores) per second; 0 (the default) uses <see cref="AIConfig.BrainTickRate"/>.</summary>
    public float TickRate;

    /// <summary>The shared blackboard group; 0 (the default) for none.</summary>
    public int Group;

    /// <summary>The agent's random seed; 0 (the default) derives one. The brain (and the trees its options run) draws from its own stream of it, separate from a tree runner's.</summary>
    public uint Seed;

    /// <summary>Enabled, default settings.</summary>
    public UtilityBrainRunner() => Enabled = true;

    /// <summary>Runs <paramref name="brain"/>.</summary>
    public UtilityBrainRunner(DataAsset<UtilityBrain> brain) : this() => Brain = brain;
}

/// <summary>Settings for <see cref="AIPlugin"/>. Every value has a documented default.</summary>
public sealed class AIConfig
{
    /// <summary>Behaviour tree ticks per second for runners without their own rate; 0 (the default) ticks every fixed step.</summary>
    [Range(0, SoftMax = 60), Unit(FieldUnit.Hertz)]
    public float TreeTickRate { get; set; }

    /// <summary>Utility brain ticks per second for runners without their own rate. 10 by default.</summary>
    [Range(0, SoftMax = 60), Unit(FieldUnit.Hertz)]
    public float BrainTickRate { get; set; } = 10f;

    /// <summary>Mixed with each entity's id into its random seed when the runner gives none (rule 9). 0 by default.</summary>
    public ulong Seed { get; set; }

    /// <summary>Where the runners' system runs in <see cref="Phase.FixedUpdate"/>. <c>SystemOrder.BeforePhysics - 200</c> by default: after game input, before navigation agents plan (<c>BeforePhysics - 100</c>).</summary>
    public int SystemOrder { get; set; } = Yeti.SystemOrder.BeforePhysics - 200;

    /// <summary>Whether perception runs (just before the runners). True by default.</summary>
    public bool AddPerception { get; set; } = true;

    /// <summary>Perception settings.</summary>
    public PerceptionSettings Perception { get; set; } = new();

    /// <summary>
    /// The deepest behaviour tree that runs, in levels (the root is level 1); deeper trees are reported as invalid and
    /// don't run. Copied to <see cref="BehaviourRegistry.MaxTreeDepth"/>. 128 (<see cref="BehaviourRegistry.DefaultMaxTreeDepth"/>)
    /// by default; 1 to 4096.
    /// </summary>
    [Range(1, 4096)]
    public int MaxTreeDepth { get; set; } = BehaviourRegistry.DefaultMaxTreeDepth;

    internal AIConfig Copy()
    {
        var c = (AIConfig)MemberwiseClone();
        c.Perception = Perception.Copy();
        return c;
    }

    internal void Validate()
    {
        if (!(TreeTickRate >= 0) || !float.IsFinite(TreeTickRate)) throw new ArgumentOutOfRangeException(nameof(TreeTickRate), "TreeTickRate must be finite and non-negative.");
        if (!(BrainTickRate >= 0) || !float.IsFinite(BrainTickRate)) throw new ArgumentOutOfRangeException(nameof(BrainTickRate), "BrainTickRate must be finite and non-negative.");
        if (MaxTreeDepth is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(MaxTreeDepth), "MaxTreeDepth must be 1 to 4096.");
        ArgumentNullException.ThrowIfNull(Perception);
        Perception.Validate();
    }
}

/// <summary>
/// Every AI agent's runtime state: blackboards (per agent and per group), the behaviour tree and utility brain
/// instances of the runners, and the AI clock. A resource added by <see cref="AIPlugin"/>.
/// </summary>
/// <remarks>
/// <para><b>Hot reload:</b> when a runner's asset reloads (or the editor changes it), the agent's running nodes are
/// aborted and it starts the new version, keeping its blackboard values.</para>
/// <para><b>Ticking:</b> runners with a tick rate are spread over time by entity id, so a hundred agents at 10 Hz don't
/// all tick on the same step. Ticks don't allocate once every agent's instance is built.</para>
/// </remarks>
public sealed class AIAgents
{
    private static readonly Action<ILogger, string, string, Exception?> LogInvalid =
        LoggerMessage.Define<string, string>(LogLevel.Error, new EventId(10, "AIAssetInvalid"), "AI asset {Path} can't run: {Errors}");

    /// <summary>One agent's running state: its context, and the tree and brain instances built from the assets it named last.</summary>
    internal sealed class AgentState(Entity entity, AIContext context)
    {
        public Entity Entity = entity;
        public readonly AIContext Context = context;
        public BehaviourTree? TreeAsset;
        public BehaviourTreeInstance? Tree;
        public double NextTreeTick;
        public long TreeSeen = -1;
        public UtilityBrain? BrainAsset;
        public UtilityBrainInstance? Brain;
        public double NextBrainTick;
        public long BrainSeen = -1;
        public AIContext? BrainContext; // the brain's own context: same blackboard, its own random stream and clock
        public bool TreeSeeded, BrainSeeded;
    }

    private readonly AIConfig _config;
    private readonly Resources _resources;
    private readonly ILogger _log;
    private readonly Query<BehaviourTreeRunner> _trees;
    private readonly Query<UtilityBrainRunner> _brains;
    private readonly Dictionary<int, AgentState> _agents = new();
    private readonly Dictionary<int, Blackboard> _groups = new();
    private readonly List<int> _dead = [];
    private readonly ConditionalWeakTable<object, object> _reported = new();
    private readonly Func<DataAsset<BehaviourTree>, BehaviourTree?> _resolveTree;
    private Entity[] _batch = new Entity[64];
    private DataAssets? _data;
    private long _step;

    internal AIAgents(AIConfig config, BehaviourRegistry registry, Resources resources, World world, ILogger log)
    {
        _config = config;
        Registry = registry;
        _resources = resources;
        _log = log;
        _trees = world.Query<BehaviourTreeRunner>();
        _brains = world.Query<UtilityBrainRunner>();
        _resolveTree = handle => Data is { } d && d.TryGet(handle, out var t) ? t : null;
    }

    /// <summary>Where action, condition and input names resolve.</summary>
    public BehaviourRegistry Registry { get; }

    /// <summary>What <see cref="MoveTo"/> moves agents with (the navigation bridge sets it); null fails every move.</summary>
    public IMover? Mover { get; set; }

    /// <summary>The AI clock: seconds of fixed steps since the plugin started (deterministic; never the wall clock).</summary>
    public double Time { get; private set; }

    /// <summary>The number of agents with state (a blackboard, a runner or perception).</summary>
    public int Count => _agents.Count;

    private DataAssets? Data => _data ??= _resources.TryGet<DataAssets>(out var d) ? d : null;

    /// <summary>Adds every agent with state to <paramref name="into"/> (for tools).</summary>
    public void GetAgents(List<Entity> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        foreach (var s in _agents.Values)
            if (s.Entity.IsAlive) into.Add(s.Entity);
    }

    /// <summary>The agent's blackboard, created on first use.</summary>
    public Blackboard GetBlackboard(Entity agent) => StateOf(agent).Context.Blackboard;

    /// <summary>The agent's blackboard, if it has one.</summary>
    public bool TryGetBlackboard(Entity agent, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Blackboard? blackboard)
    {
        blackboard = _agents.TryGetValue(agent.Id, out var s) && s.Entity == agent ? s.Context.Blackboard : null;
        return blackboard != null;
    }

    /// <summary>
    /// The agent's context (its blackboard, random generator and clock), created on first use: the one its
    /// <see cref="BehaviourTreeRunner"/> ticks with. A <see cref="UtilityBrainRunner"/> on the same agent ticks with its own
    /// context (<see cref="UtilityBrainInstance.Context"/>): the same blackboard and mover, but its own random stream, so
    /// adding or removing a brain never changes the tree's random sequence.
    /// </summary>
    public AIContext GetContext(Entity agent) => StateOf(agent).Context;

    /// <summary>The blackboard shared by <paramref name="group"/> (created on first use): where its agents' shared keys live.</summary>
    public Blackboard GetSharedBlackboard(int group)
    {
        if (!_groups.TryGetValue(group, out var board)) _groups[group] = board = new Blackboard();
        return board;
    }

    /// <summary>The agent's running tree instance (null before its first tick, or without a runner).</summary>
    public BehaviourTreeInstance? GetTree(Entity agent) => _agents.TryGetValue(agent.Id, out var s) && s.Entity == agent ? s.Tree : null;

    /// <summary>The agent's running brain instance, or null.</summary>
    public UtilityBrainInstance? GetBrain(Entity agent) => _agents.TryGetValue(agent.Id, out var s) && s.Entity == agent ? s.Brain : null;

    /// <summary>Aborts the agent's tree and brain; they start over at their next tick (the blackboard is kept).</summary>
    public void Restart(Entity agent)
    {
        if (!_agents.TryGetValue(agent.Id, out var s) || s.Entity != agent) return;
        s.Tree?.Abort();
        s.Brain?.Stop();
    }

    private AgentState StateOf(Entity e)
    {
        if (_agents.TryGetValue(e.Id, out var s))
        {
            if (s.Entity == e) return s;
            Drop(s); // an old entity's id, reused
        }
        s = new AgentState(e, new AIContext(e, new Blackboard(), SeedOf(e, 0), _resources, _log) { Mover = Mover });
        _agents[e.Id] = s;
        return s;
    }

    private ulong SeedOf(Entity e, uint seed) => seed != 0 ? seed : _config.Seed * 0x9E3779B97F4A7C15UL ^ (ulong)(uint)e.Id * 0xBF58476D1CE4E5B9UL ^ 0x5851F42D4C957F2DUL;

    // Each runner draws from its own stream: the agent's seed mixed with a per-runner salt (AIRandom.Reseed then
    // SplitMixes it), so one runner's draws never shift another's.
    internal const ulong TreeSalt = 1, BrainSalt = 2;

    internal static ulong StreamSeed(ulong agentSeed, ulong salt) => agentSeed ^ salt * 0xD1B54A32D192ED03UL;

    private static void Drop(AgentState s)
    {
        s.Tree?.Abort();
        s.Brain?.Stop();
        s.Tree = null;
        s.Brain = null;
    }

    // Stagger: where in its tick interval an agent's ticks fall, by id.
    private static double Phase01(Entity e) => (uint)(e.Id * 2654435761u) / 4294967296.0;

    /// <summary>
    /// Advances the AI clock by <paramref name="delta"/> and ticks every runner that is due. The plugin's system does
    /// this every fixed step, running perception in between; call it yourself only without the system.
    /// </summary>
    public void Update(float delta)
    {
        Advance(delta);
        TickRunners();
    }

    internal void Advance(float delta)
    {
        Time += delta;
        _step++;
    }

    internal void TickRunners()
    {
        var count = CollectTrees();
        for (var i = 0; i < count; i++) TickTree(_batch[i]);
        Array.Clear(_batch, 0, count);
        count = CollectBrains();
        for (var i = 0; i < count; i++) TickBrain(_batch[i]);
        Array.Clear(_batch, 0, count);

        foreach (var (id, s) in _agents)
        {
            if (!s.Entity.IsAlive) { _dead.Add(id); continue; }
            if (s.Tree != null && s.TreeSeen != _step) { s.Tree.Abort(); s.Tree = null; s.TreeAsset = null; }
            if (s.Brain != null && s.BrainSeen != _step) { s.Brain.Stop(); s.Brain = null; s.BrainAsset = null; }
        }
        foreach (var id in _dead)
        {
            Drop(_agents[id]);
            _agents.Remove(id);
        }
        _dead.Clear();
    }

    private int CollectTrees()
    {
        var count = 0;
        foreach (var chunk in _trees.Chunks)
            for (var i = 0; i < chunk.Length; i++) Push(ref count, chunk.Entities[i]);
        return count;
    }

    private int CollectBrains()
    {
        var count = 0;
        foreach (var chunk in _brains.Chunks)
            for (var i = 0; i < chunk.Length; i++) Push(ref count, chunk.Entities[i]);
        return count;
    }

    private void Push(ref int count, Entity e)
    {
        if (count == _batch.Length) Array.Resize(ref _batch, count * 2);
        _batch[count++] = e;
    }

    private void TickTree(Entity e)
    {
        if (!e.IsAlive || !e.TryGet<BehaviourTreeRunner>(out var runner) || !runner.Enabled) return;
        if (Data is not { } data || !data.TryGet(runner.Tree, out var tree) || tree == null) return;
        var s = StateOf(e);
        s.TreeSeen = _step;
        var context = s.Context;
        if (!s.TreeSeeded)
        {
            context.Random.Reseed(StreamSeed(SeedOf(e, runner.Seed), TreeSalt));
            s.TreeSeeded = true;
        }
        context.Blackboard.Shared = runner.Group != 0 ? GetSharedBlackboard(runner.Group) : null;
        context.Mover = Mover;
        var rate = runner.TickRate > 0 ? runner.TickRate : _config.TreeTickRate;
        if (!ReferenceEquals(s.TreeAsset, tree))
        {
            s.Tree?.Abort();
            s.TreeAsset = tree;
            s.Tree = new BehaviourTreeInstance(tree, context, Registry) { Loop = !runner.RunOnce };
            if (!s.Tree.IsValid) Report(tree, runner.Tree.Id, s.Tree.Errors);
            s.NextTreeTick = rate > 0 ? Time + Phase01(e) / rate : Time;
        }
        s.Tree!.Loop = !runner.RunOnce;
        if (rate > 0)
        {
            if (Time + 1e-9 < s.NextTreeTick) return;
            var interval = 1.0 / rate;
            s.NextTreeTick = Math.Max(s.NextTreeTick + interval, Time + interval * 0.5);
        }
        s.Tree.Tick(Time);
    }

    private void TickBrain(Entity e)
    {
        if (!e.IsAlive || !e.TryGet<UtilityBrainRunner>(out var runner) || !runner.Enabled) return;
        if (Data is not { } data || !data.TryGet(runner.Brain, out var brain) || brain == null) return;
        var s = StateOf(e);
        s.BrainSeen = _step;
        var context = s.BrainContext ??= new AIContext(e, s.Context.Blackboard, 1, _resources, _log);
        if (!s.BrainSeeded)
        {
            context.Random.Reseed(StreamSeed(SeedOf(e, runner.Seed), BrainSalt));
            s.BrainSeeded = true;
        }
        context.Blackboard.Shared = runner.Group != 0 ? GetSharedBlackboard(runner.Group) : null;
        context.Mover = Mover;
        var rate = runner.TickRate > 0 ? runner.TickRate : _config.BrainTickRate;
        if (!ReferenceEquals(s.BrainAsset, brain))
        {
            s.Brain?.Stop();
            s.BrainAsset = brain;
            s.Brain = new UtilityBrainInstance(brain, context, Registry, _resolveTree);
            if (s.Brain.Errors.Count > 0) Report(brain, runner.Brain.Id, s.Brain.Errors);
            s.NextBrainTick = rate > 0 ? Time + Phase01(e) / rate : Time;
        }
        if (rate > 0)
        {
            if (Time + 1e-9 < s.NextBrainTick) return;
            var interval = 1.0 / rate;
            s.NextBrainTick = Math.Max(s.NextBrainTick + interval, Time + interval * 0.5);
        }
        s.Brain!.Tick(Time);
    }

    // Once per asset object: a broken asset doesn't flood the log, and a fixed (reloaded) one reports afresh.
    private void Report(object asset, int id, IReadOnlyList<string> errors)
    {
        if (_reported.TryGetValue(asset, out _)) return;
        _reported.Add(asset, asset);
        var path = _resources.TryGet<AssetServer>(out var server) ? server.GetPath(id) ?? "?" : "?";
        LogInvalid(_log, path, string.Join("; ", errors), null);
    }
}

/// <summary>Advances the AI clock, runs perception (when added), then ticks the runners.</summary>
internal sealed class AISystem(AIAgents agents, AIPerception? perception) : GameSystem
{
    protected override void OnUpdate()
    {
        agents.Advance(Delta);
        perception?.Update();
        agents.TickRunners();
    }
}
