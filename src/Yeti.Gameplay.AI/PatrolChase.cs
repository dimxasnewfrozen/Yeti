using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.AI;
using Yeti.Assets;
using Yeti.Navigation;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>What a <see cref="PatrolChase"/> character is doing.</summary>
public enum ChaseMode
{
    /// <summary>Walking its route, or standing guard without one.</summary>
    Patrol,

    /// <summary>After somebody it sees.</summary>
    Chase,

    /// <summary>Going to where it last saw or heard somebody, and looking around there.</summary>
    Search,

    /// <summary>On its way back after giving up.</summary>
    Return,
}

/// <summary>
/// An enemy, a guard or an animal: walks a <see cref="Route"/>, notices characters of other teams by sight and hearing (its
/// <see cref="Perception"/>, added when missing), chases and attacks them, gives up when it lost them, and goes back.
/// </summary>
/// <remarks>
/// It decides; a Character Mover on the same object moves it, and a <see cref="MeleeAttack"/> or <see cref="ProjectileAttack"/>
/// attacks. It walks around things with a navigation mesh or grid, and straight ahead without one. Announces
/// <see cref="TargetSpotted"/> and <see cref="TargetLost"/>. Change whom it goes for with your own <see cref="ChaseRules"/>.
/// </remarks>
[SceneName("yeti.gameplay.patrol-chase")]
public struct PatrolChase : IComponent
{
    /// <summary>Whether it thinks. Off, it stands still.</summary>
    public bool Enabled;

    /// <summary>An object with a <see cref="Gameplay.Route"/> whose points it walks. Without one it stands guard where it is.</summary>
    [Header("Patrol")]
    public Entity Route;

    /// <summary>Seconds it waits at each point.</summary>
    [Range(0, SoftMax = 10), Unit(FieldUnit.Seconds)]
    public float Wait;

    /// <summary>Whether it chases whom it notices. Off, it only patrols.</summary>
    [Header("Chase")]
    public bool Chases;

    /// <summary>How far from its post it goes after somebody before it turns back; 0 for any distance.</summary>
    [ShowIf(nameof(Chases)), Range(0, SoftMax = 100)]
    public float Leash;

    /// <summary>Seconds it looks around where it lost somebody before it gives up.</summary>
    [ShowIf(nameof(Chases)), Range(0, SoftMax = 20), Unit(FieldUnit.Seconds)]
    public float SearchTime;

    /// <summary>How near it comes before it attacks. For shooting, make it large.</summary>
    [Header("Attack")]
    [ShowIf(nameof(Chases)), Range(0, SoftMax = 30)]
    public float AttackDistance;

    /// <summary>Seconds between its attacks.</summary>
    [ShowIf(nameof(Chases)), Range(0, SoftMax = 10), Unit(FieldUnit.Seconds)]
    public float AttackEvery;

    /// <summary>A guard for a 3D game: waits 1 s at each point, searches for 4 s, attacks from 1.6 m every 1.2 s.</summary>
    public PatrolChase()
    {
        Enabled = true;
        Wait = 1f;
        Chases = true;
        SearchTime = 4f;
        AttackDistance = 1.6f;
        AttackEvery = 1.2f;
    }
}

/// <summary>What a <see cref="PatrolChase"/> character has in mind. Added by itself.</summary>
[SceneName("yeti.gameplay.patrol-chase-state")]
public struct PatrolChaseState : IComponent
{
    /// <summary>What it is doing.</summary>
    public ChaseMode Mode;

    /// <summary>Whom it is after.</summary>
    public Entity Target;

    /// <summary>Where it last knew the target to be.</summary>
    public Vector3 LastKnown;

    /// <summary>Its post: where it started.</summary>
    public Vector3 Post;

    /// <summary>The way it faced there.</summary>
    public Vector3 PostFacing;

    /// <summary>The route's point it is at or going to.</summary>
    public int Point;

    /// <summary>1 or -1: which way it goes along the route.</summary>
    public int Step;

    /// <summary>Seconds it has been waiting or searching.</summary>
    [Unit(FieldUnit.Seconds)]
    public float Waited;

    /// <summary>Seconds until it can attack again.</summary>
    [Unit(FieldUnit.Seconds)]
    public float AttackLeft;
}

/// <summary>
/// Makes a character heard when it runs: enemies within their hearing radius learn where it is. Walking is silent.
/// </summary>
[SceneName("yeti.gameplay.noisy-steps")]
public struct NoisySteps : IComponent
{
    /// <summary>How loud its steps are: 1 is heard at an enemy's whole hearing radius, 0.5 at half of it.</summary>
    [Range(0, SoftMax = 3)]
    public float Loudness;

    /// <summary>The speed above which it is heard, in units per second.</summary>
    [Range(0, SoftMax = 20)]
    public float FromSpeed;

    /// <summary>Seconds until its next step sounds.</summary>
    [Transient] public float Left;

    /// <summary>Loudness 1 above 3 m/s.</summary>
    public NoisySteps()
    {
        Loudness = 1f;
        FromSpeed = 3f;
    }
}

/// <summary>Whom <see cref="PatrolChase"/> characters go for. Replace it with a subclass in the resources.</summary>
public class ChaseRules
{
    /// <summary>
    /// Whether <paramref name="who"/> goes after <paramref name="target"/>, whom it noticed. By default the living who have
    /// <see cref="Health"/> or a <see cref="PlayerControl"/> and aren't its allies.
    /// </summary>
    public virtual bool IsTarget(Entity who, Entity target) =>
        target.IsAlive && target != who && !target.HasTag<Dead>() && (target.Has<Health>() || target.Has<PlayerControl>()) && !Team.AreAllies(who, target);

    /// <summary>Whether it attacks now: near enough, and its last attack is long enough ago.</summary>
    public virtual bool Attacks(Entity who, Entity target, float distance, in PatrolChase settings, in PatrolChaseState state) =>
        distance <= settings.AttackDistance && state.AttackLeft <= 0f;
}

/// <summary>A character noticed somebody and goes after them.</summary>
/// <param name="Subject">The character.</param>
/// <param name="Other">Whom it noticed.</param>
public readonly record struct TargetSpotted(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>A character gave up on somebody.</summary>
/// <param name="Subject">The character.</param>
/// <param name="Other">Whom it was after; a null entity when they are gone.</param>
public readonly record struct TargetLost(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>Runs every <see cref="PatrolChase"/>, between perception and navigation.</summary>
internal sealed class PatrolChaseSystem(GameplayEvents events, AIPerception perception, NavMesh3D mesh, NavGrid2D grid) : QuerySystem<PatrolChase, PatrolChaseState, CharacterInput>
{
    private readonly List<Entity> _new = [];
    private Query<PatrolChase> _fresh = null!;

    protected override void OnAttach() => _fresh = World.Query<PatrolChase>().Without<PatrolChaseState>();

    protected override void OnUpdate()
    {
        SetUp();
        if (Query.Count == 0) return;
        var rules = Resources.Get<ChaseRules>();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                Think(chunk.Entities[i], chunk.Span1[i], ref chunk.Span2[i], ref chunk.Span3[i], rules);
    }

    private void SetUp()
    {
        if (_fresh.Count == 0) return;
        foreach (var chunk in _fresh.Chunks)
            foreach (var entity in chunk.Entities) _new.Add(entity);
        foreach (var entity in _new)
        {
            var is2D = entity.Has<Transform2D>();
            entity.Add(new PatrolChaseState { Post = entity.WorldPosition(), PostFacing = Facing.Of(entity), Step = 1 });
            if (!entity.Has<CharacterInput>()) entity.Add(new CharacterInput());
            if (!entity.Has<Perception>())
                entity.Add(is2D ? new Perception { Forward = Vector3.UnitX, SightRange = 400f, HearingRadius = 300f } : new Perception { EyeOffset = new Vector3(0, 1.6f, 0) });
            if (!entity.Has<NavAgent>()) entity.Add(is2D ? new NavAgent(200f, 16f) { StoppingDistance = 4f } : new NavAgent());
        }
        _new.Clear();
    }

    /// <summary>Being hurt tells a character who did it, even from behind.</summary>
    public void Alert()
    {
        foreach (ref readonly var hurt in events.Step<Damaged>())
        {
            var who = hurt.Subject;
            if (!who.IsAlive || !who.TryGet<PatrolChase>(out var settings) || !settings.Chases || !settings.Enabled || !who.Has<PatrolChaseState>()) continue;
            if (!Resources.Get<ChaseRules>().IsTarget(who, hurt.Other)) continue;
            ref var state = ref who.Get<PatrolChaseState>();
            if (state.Mode == ChaseMode.Chase || state.Target == hurt.Other) continue;
            Notice(who, ref state, hurt.Other, hurt.Other.WorldPosition(), ChaseMode.Search);
        }
    }

    private void Notice(Entity who, ref PatrolChaseState state, Entity target, Vector3 at, ChaseMode mode)
    {
        if (state.Target != target) events.Raise(new TargetSpotted(who, target));
        state.Target = target;
        state.LastKnown = at;
        state.Mode = mode;
        state.Waited = 0f;
    }

    private void Think(Entity entity, in PatrolChase settings, ref PatrolChaseState state, ref CharacterInput input, ChaseRules rules)
    {
        state.AttackLeft = MathF.Max(0f, state.AttackLeft - Delta);
        input.Move = Vector2.Zero;
        input.Run = false;
        input.Aim = Vector3.Zero;
        if (!settings.Enabled || entity.HasTag<Dead>())
        {
            Halt(entity);
            return;
        }
        var at = entity.WorldPosition();
        if (settings.Chases) Sense(entity, settings, ref state, at, rules);

        switch (state.Mode)
        {
            case ChaseMode.Chase:
                var distance = Vector3.Distance(at, state.LastKnown);
                if (distance <= settings.AttackDistance)
                {
                    Halt(entity);
                    var aim = state.LastKnown - at;
                    if (!entity.Has<Transform2D>()) Facing.Turn(entity, aim, 720f * Delta);
                    if (rules.Attacks(entity, state.Target, distance, settings, state))
                    {
                        input.Aim = aim;
                        input.Attack = true;
                        state.AttackLeft = settings.AttackEvery;
                    }
                }
                else Go(entity, state.LastKnown, at, run: true, ref input, settings.AttackDistance * 0.8f);
                break;
            case ChaseMode.Search:
                if ((!Go(entity, state.LastKnown, at, run: true, ref input) || IsStuck(entity)) && (state.Waited += Delta) >= settings.SearchTime) GiveUp(entity, ref state);
                break;
            case ChaseMode.Return:
                // Where it can't get back (off a ledge, say) it settles for where it is.
                if (Go(entity, state.Post, at, run: false, ref input) && !(IsStuck(entity) && (state.Waited += Delta) >= 3f)) break;
                if (Route.CountOf(settings.Route) == 0) Facing.Turn(entity, state.PostFacing);
                state.Mode = ChaseMode.Patrol;
                state.Waited = 0f;
                break;
            default:
                Patrol(entity, settings, ref state, ref input, at);
                break;
        }
    }

    /// <summary>What it sees and hears: whether to start, go on or stop chasing.</summary>
    private void Sense(Entity entity, in PatrolChase settings, ref PatrolChaseState state, Vector3 at, ChaseRules rules)
    {
        if (state.Target != default && !rules.IsTarget(entity, state.Target))
        {
            GiveUp(entity, ref state); // dead, gone or changed sides
            return;
        }
        if (settings.Leash > 0f && state.Mode is ChaseMode.Chase or ChaseMode.Search && Vector3.Distance(at, state.Post) > settings.Leash)
        {
            GiveUp(entity, ref state);
            perception.Forget(entity);
            return;
        }
        var best = -1;
        var known = perception.GetKnownTargets(entity);
        for (var i = 0; i < known.Length; i++)
        {
            if (!rules.IsTarget(entity, known[i].Entity) || (settings.Leash > 0f && Vector3.Distance(known[i].LastPosition, state.Post) > settings.Leash)) continue;
            if (best < 0 || (known[i].Visible && !known[best].Visible)
                || (known[i].Visible == known[best].Visible && Vector3.DistanceSquared(known[i].LastPosition, at) < Vector3.DistanceSquared(known[best].LastPosition, at))) best = i;
        }
        if (best < 0) return;
        ref readonly var target = ref known[best];
        if (target.Visible)
        {
            if (state.Mode != ChaseMode.Chase || state.Target != target.Entity) Notice(entity, ref state, target.Entity, target.Entity.WorldPosition(), ChaseMode.Chase);
            state.LastKnown = target.Entity.WorldPosition();
        }
        else if (state.Mode == ChaseMode.Chase) (state.Mode, state.Waited) = (ChaseMode.Search, 0f); // out of sight: to where it was last seen
        else if (target.Heard && (state.Mode != ChaseMode.Search || Vector3.DistanceSquared(target.LastPosition, state.LastKnown) > 1f) && Fresh(target))
            Notice(entity, ref state, target.Entity, target.LastPosition, ChaseMode.Search);
    }

    /// <summary>Whether a noise was made just now, rather than remembered: a remembered one doesn't restart a search that ended.</summary>
    private bool Fresh(in KnownTarget target) => Resources.Get<AIAgents>().Time - target.LastSensed < 0.5;

    private void GiveUp(Entity entity, ref PatrolChaseState state)
    {
        events.Raise(new TargetLost(entity, state.Target.IsAlive ? state.Target : default));
        state.Target = default;
        state.Mode = ChaseMode.Return;
        state.Waited = 0f;
    }

    private void Patrol(Entity entity, in PatrolChase settings, ref PatrolChaseState state, ref CharacterInput input, Vector3 at)
    {
        var points = Route.CountOf(settings.Route);
        if (points == 0)
        {
            Halt(entity);
            return;
        }
        state.Point = Math.Clamp(state.Point, 0, points - 1);
        if (Go(entity, Route.PointOf(settings.Route, state.Point), at, run: false, ref input) && !(IsStuck(entity) && (state.Waited += Delta) >= settings.Wait + 2f)) return; // a point it can't reach is skipped
        state.Post = at; // where to come back to after a chase
        if ((state.Waited += Delta) < settings.Wait) return;
        state.Waited = 0f;
        state.Point = Route.Next(settings.Route, state.Point, ref state.Step);
    }

    /// <summary>Whether it doesn't get anywhere: something is in the way.</summary>
    private static bool IsStuck(Entity entity) => entity.TryGet<CharacterSpeed>(out var speed) && speed.Value < (entity.Has<Transform2D>() ? 5f : 0.2f);

    /// <summary>Walks or runs towards a place, around things when it can. False once it is there, or can't get nearer.</summary>
    private bool Go(Entity entity, Vector3 to, Vector3 at, bool run, ref CharacterInput input, float near = 0f)
    {
        var is2D = entity.Has<Transform2D>();
        ref var agent = ref entity.Get<NavAgent>();
        var way = to - at;
        if (is2D && entity.TryGet<CharacterSpeed>(out var speed) && speed.Sideways) way.Y = 0f; // it can't climb
        var flat = is2D ? new Vector2(way.X, way.Y) : new Vector2(way.X, way.Z);
        near = MathF.Max(near, agent.StoppingDistance + (is2D ? 4f : 0.15f));
        if (flat.Length() <= near)
        {
            agent.Stop();
            return false;
        }
        var direction = Vector2.Normalize(flat);
        if (is2D ? grid.Width > 0 : mesh.IsReady)
        {
            if (!agent.HasDestination || Vector3.DistanceSquared(agent.Destination, to) > (is2D ? 64f : 0.04f)) agent.SetDestination(to);
            else if (agent.Is(NavAgentStatus.Arrived)) return false; // as near as it can get
            else if (!agent.Is(NavAgentStatus.PathFailed)) // off the mesh, straight ahead is all there is
            {
                var wanted = is2D ? new Vector2(agent.DesiredVelocity.X, agent.DesiredVelocity.Y) : new Vector2(agent.DesiredVelocity.X, agent.DesiredVelocity.Z);
                direction = agent.Speed > 0f ? wanted / agent.Speed : direction;
            }
        }
        input.Move = direction;
        input.Run = run;
        return true;
    }

    private static void Halt(Entity entity)
    {
        if (entity.Has<NavAgent>() && entity.Get<NavAgent>().HasDestination) entity.Get<NavAgent>().Stop();
    }
}

/// <summary>Tells characters who hurt them, right after the step's damage.</summary>
internal sealed class AlertSystem(PatrolChaseSystem brains) : GameSystem
{
    protected override void OnUpdate() => brains.Alert();
}

/// <summary>Lets enemies perceive the players and whoever has <see cref="NoisySteps"/>, and passes teams on to perception.</summary>
internal sealed class SensesSystem(AIPerception perception) : GameSystem
{
    private readonly List<Entity> _new = [];
    private Query<PlayerControl> _unseen = null!;
    private Query<Team, Perception> _perceivers = null!;
    private Query<Team, PerceptionSource> _sources = null!;
    private Query<NoisySteps> _steps = null!;

    protected override void OnAttach()
    {
        _unseen = World.Query<PlayerControl>().Without<PerceptionSource>();
        _perceivers = World.Query<Team, Perception>();
        _sources = World.Query<Team, PerceptionSource>();
        _steps = World.Query<NoisySteps>();
    }

    protected override void OnUpdate()
    {
        if (_unseen.Count > 0)
        {
            foreach (var chunk in _unseen.Chunks)
                foreach (var entity in chunk.Entities) _new.Add(entity);
            foreach (var entity in _new) entity.Add(new PerceptionSource(Team.Of(entity), entity.Has<Transform2D>() ? default : new Vector3(0, 1f, 0)));
            _new.Clear();
        }
        foreach (var chunk in _perceivers.Chunks)
            for (var i = 0; i < chunk.Length; i++) chunk.Span2[i].Team = chunk.Span1[i].Id;
        foreach (var chunk in _sources.Chunks)
            for (var i = 0; i < chunk.Length; i++) chunk.Span2[i].Team = chunk.Span1[i].Id;
        foreach (var chunk in _steps.Chunks)
            for (var i = 0; i < chunk.Length; i++) Step(chunk.Entities[i], ref chunk.Span1[i]);
    }

    private void Step(Entity entity, ref NoisySteps steps)
    {
        const float every = 0.4f;
        steps.Left -= Delta;
        if (steps.Left > 0f || !entity.TryGet<CharacterSpeed>(out var speed) || !speed.OnGround || speed.Value < steps.FromSpeed || entity.HasTag<Dead>()) return;
        steps.Left = every;
        perception.EmitNoise(entity.WorldPosition(), steps.Loudness, entity, Team.Of(entity));
    }
}

/// <summary>
/// Finds a navigation mesh for the level when the game doesn't: the scene's own <c>.navmesh</c> beside it (the Navigation panel's
/// Bake saves one), else one baked when the level starts.
/// </summary>
internal sealed class LevelMeshSystem(NavMesh3D mesh) : GameSystem
{
    private Query<PatrolChase, Transform3D> _walkers = null!;
    private bool _done, _ours;
    private string _scene = "";

    protected override void OnAttach()
    {
        _walkers = World.Query<PatrolChase, Transform3D>();
        App.WorldRestored += _ => _done = false; // the editor's Stop: the level may change before the next Play
    }

    protected override void OnUpdate()
    {
        if (Resources.TryGet<SceneManager>(out var scenes))
            foreach (ref readonly var e in scenes.Events)
                if (e.Kind == SceneEventKind.Loaded) (_done, _scene) = (false, e.Path);
        if (_done || App.Time.Paused || _walkers.Count == 0) return; // paused: an editor's edit mode
        if (mesh.CurrentBake is { IsCompleted: false }) return;
        _done = true;
        if (mesh.IsReady && !_ours) return; // the game has its own
        _ours = true;
        var saved = _scene.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase) ? _scene[..^".scene.json".Length] + ".navmesh" : null;
        if (saved != null && Resources.TryGet<AssetServer>(out var assets) && assets.Files.Exists(Path.Combine(assets.Root, saved)))
        {
            mesh.Use(NavMeshAsset.Load(assets, saved), assets);
            App.Log.LogInformation("Navigation: using {Path}", saved);
            return;
        }
        mesh.BakeAsync();
        App.Log.LogInformation("Navigation: baking the level for its characters (Bake in the Navigation panel saves this time)");
    }
}

/// <summary>Settings for <see cref="GameplayAIPlugin"/>.</summary>
public sealed class GameplayAIConfig
{
    /// <summary>
    /// Whether levels with <see cref="PatrolChase"/> characters get a navigation mesh by themselves in 3D: the scene's saved
    /// <c>.navmesh</c>, else one baked as it starts. On by default; it does nothing when the game loads or bakes its own.
    /// </summary>
    public bool FindsNavMesh { get; set; } = true;
}

/// <summary>
/// The AI part of <see cref="GameplayPlugin"/>: <see cref="PatrolChase"/> and <see cref="NoisySteps"/>. Add it after
/// <see cref="GameplayPlugin"/>, <see cref="AIPlugin"/> and <see cref="NavigationPlugin"/>.
/// </summary>
/// <param name="config">Settings; null for the project's, else the defaults.</param>
public sealed class GameplayAIPlugin(GameplayAIConfig? config) : IPlugin
{
    /// <summary>Creates the plugin with the project's settings, else the defaults.</summary>
    public GameplayAIPlugin() : this(null) { }

    /// <inheritdoc />
    public void Build(App app)
    {
        var settings = ProjectPackages.Settings(app, config, static () => new GameplayAIConfig());
        var events = app.Resources.Require<GameplayEvents>(nameof(GameplayAIPlugin), "Add GameplayPlugin before it.");
        var perception = app.Resources.Require<AIPerception>(nameof(GameplayAIPlugin), "Add AIPlugin before it, with AIConfig.AddPerception on.");
        var mesh = app.Resources.Require<NavMesh3D>(nameof(GameplayAIPlugin), "Add NavigationPlugin before it.");
        app.Resources.GetOrInsert(static () => new ChaseRules());
        var space = app.Resources.Get<GameplaySpace>();
        perception.LineOfSight ??= (from, to, target) => !space.IsBlocked(target.IsAlive && target.Has<Transform2D>(), from, to, target, out _);
        app.AddSystem(Phase.FixedUpdate, new SensesSystem(perception), GameplayOrder.Setup + 2);
        var brains = new PatrolChaseSystem(events, perception, mesh, app.Resources.Get<NavGrid2D>());
        app.AddSystem(Phase.FixedUpdate, brains, GameplayOrder.Brains);
        app.AddSystem(Phase.FixedUpdate, new AlertSystem(brains), GameplayOrder.Health + 2);
        if (settings.FindsNavMesh) app.AddSystem(Phase.PreUpdate, new LevelMeshSystem(mesh));
    }
}
