using System.Globalization;
using System.Numerics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.AI;

/// <summary>What a behaviour tree node (or a game action) reports when ticked.</summary>
public enum BtStatus
{
    /// <summary>Still working: tick it again.</summary>
    Running,

    /// <summary>Done, and it worked.</summary>
    Success,

    /// <summary>Done, and it didn't.</summary>
    Failure,
}

/// <summary>Why an action stopped (<see cref="IBehaviourAction.OnExit"/>).</summary>
public enum ExitReason
{
    /// <summary>Its tick returned <see cref="BtStatus.Success"/>.</summary>
    Success,

    /// <summary>Its tick returned <see cref="BtStatus.Failure"/> (or threw).</summary>
    Failure,

    /// <summary>The tree stopped it while it was running: a conditional abort, a time limit, a parallel finishing, a hot reload, or the runner going away.</summary>
    Aborted,
}

/// <summary>
/// A game action a behaviour tree leaf (or a utility option) runs, registered by name with
/// <see cref="BehaviourRegistry.RegisterAction{T}(string?)"/> or found by type name through <see cref="GameTypes"/>. This is
/// where behaviour lives: game code.
/// </summary>
/// <remarks>
/// <para><b>Lifecycle:</b> one instance per agent and node, created when the agent's tree is built (a public
/// parameterless constructor is needed unless registered with a factory). <see cref="OnEnter"/> runs when the node
/// starts, <see cref="OnTick"/> on that tick and every tick after while it returns <see cref="BtStatus.Running"/>, and
/// <see cref="OnExit"/> once when it finishes or is aborted, deepest node first.</para>
/// <para><b>Parameters:</b> public fields of type <c>bool</c>, <c>int</c>, <c>float</c>, <c>double</c>,
/// <c>string</c>, an enum, <see cref="Vector2"/>, <see cref="Vector3"/> or <see cref="BlackboardKeyRef"/> are set from
/// the node's <c>Params</c> (by field name) before the first tick; field initializers are the defaults.</para>
/// <para>Ticks run in <see cref="Phase.FixedUpdate"/> on the main thread: don't allocate per tick, don't read the wall
/// clock (use <see cref="AIContext.Time"/>), and use <see cref="AIContext.Random"/> for randomness (rule 9).</para>
/// </remarks>
public interface IBehaviourAction
{
    /// <summary>The node starts (before its first <see cref="OnTick"/>).</summary>
    void OnEnter(AIContext context) { }

    /// <summary>One tick: do some work and report.</summary>
    BtStatus OnTick(AIContext context);

    /// <summary>The node stopped: clean up (stop moving, release a reservation).</summary>
    void OnExit(AIContext context, ExitReason reason) { }
}

/// <summary>
/// A game condition a behaviour tree checks, as a leaf (success when true) or a decorator guarding its child, possibly
/// with a conditional abort. Registered and parameterized like <see cref="IBehaviourAction"/>.
/// </summary>
public interface ICondition
{
    /// <summary>Whether the condition holds now. Called on entry and, with an abort, on every tick while observed.</summary>
    bool Evaluate(AIContext context);
}

/// <summary>
/// A number a utility consideration scores (distance to a threat, ammo left, health): the game supplies these.
/// Registered and parameterized like <see cref="IBehaviourAction"/>.
/// </summary>
public interface IUtilityInput
{
    /// <summary>The input's raw value now; the consideration maps it from its <c>Min</c>..<c>Max</c> to 0..1.</summary>
    float Evaluate(AIContext context);
}

/// <summary>
/// A small deterministic random generator (xorshift64*), one per agent, seeded from the runner (rule 9): the same seed
/// and the same calls give the same numbers on every platform. Doesn't allocate.
/// </summary>
public sealed class AIRandom
{
    private ulong _state;

    /// <summary>Creates a generator; seed 0 is replaced by a fixed non-zero constant.</summary>
    public AIRandom(ulong seed) => Reseed(seed);

    /// <summary>The internal state (save and restore it for replays).</summary>
    public ulong State
    {
        get => _state;
        set => _state = value == 0 ? 0x9E3779B97F4A7C15UL : value;
    }

    /// <summary>Restarts the sequence from <paramref name="seed"/>.</summary>
    public void Reseed(ulong seed)
    {
        // SplitMix64 the seed so nearby seeds give unrelated sequences.
        var z = seed + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        State = z ^ (z >> 31);
    }

    /// <summary>The next 64 random bits.</summary>
    public ulong NextULong()
    {
        var x = _state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _state = x;
        return x * 0x2545F4914F6CDD1DUL;
    }

    /// <summary>A float in [0, 1).</summary>
    public float NextFloat() => (NextULong() >> 40) * (1f / (1 << 24));

    /// <summary>A float in [<paramref name="min"/>, <paramref name="max"/>).</summary>
    public float Range(float min, float max) => min + (max - min) * NextFloat();

    /// <summary>An int in [0, <paramref name="max"/>); 0 when <paramref name="max"/> is 1 or less.</summary>
    public int Next(int max) => max <= 1 ? 0 : (int)((NextULong() >> 33) % (ulong)max);
}

/// <summary>
/// What a behaviour gets on every call: its agent, the agent's blackboard, the AI clock and the agent's random
/// generator. One per agent, reused for every call (don't keep it beyond the call's agent).
/// </summary>
public sealed class AIContext
{
    /// <summary>Creates a context; <see cref="AIAgents"/> makes one per agent. Tests can make their own.</summary>
    /// <param name="entity">The agent (the null entity for a standalone tree).</param>
    /// <param name="blackboard">The agent's blackboard.</param>
    /// <param name="seed">Its random seed.</param>
    /// <param name="resources">The app's resources, or null.</param>
    /// <param name="log">Where nodes log; null discards.</param>
    public AIContext(Entity entity, Blackboard blackboard, ulong seed = 1, Resources? resources = null, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(blackboard);
        Entity = entity;
        Blackboard = blackboard;
        Random = new AIRandom(seed);
        Resources = resources;
        Log = log ?? NullLogger.Instance;
    }

    /// <summary>The agent.</summary>
    public Entity Entity { get; }

    /// <summary>The agent's blackboard.</summary>
    public Blackboard Blackboard { get; }

    /// <summary>The agent's deterministic random generator (rule 9).</summary>
    public AIRandom Random { get; }

    /// <summary>The app's resources (null for a standalone tree).</summary>
    public Resources? Resources { get; }

    /// <summary>Where nodes log.</summary>
    public ILogger Log { get; }

    /// <summary>What <see cref="MoveTo"/> moves the agent with (<see cref="AIAgents.Mover"/>), or null.</summary>
    public IMover? Mover { get; set; }

    /// <summary>The AI clock now, in seconds: the sum of fixed steps since the AI plugin started (never the wall clock).</summary>
    public double Time { get; internal set; }

    /// <summary>Seconds since this agent's previous tick (its tick interval, at a reduced tick rate).</summary>
    public float Delta { get; internal set; }

    /// <summary>A resource of the app.</summary>
    /// <exception cref="InvalidOperationException">The context has no resources (a standalone tree).</exception>
    /// <exception cref="KeyNotFoundException">There is no such resource.</exception>
    public T Get<T>() where T : class =>
        (Resources ?? throw new InvalidOperationException("This AI context has no app resources.")).Get<T>();
}

/// <summary>What a behaviour type's parameter is, for tools (<see cref="BehaviourRegistry.ParametersOf"/>).</summary>
/// <param name="Name">The field's name (the key in a node's <c>Params</c>).</param>
/// <param name="Type">The field's type.</param>
/// <param name="Default">The value a new instance has, as text.</param>
public readonly record struct BehaviourParameter(string Name, Type Type, string Default)
{
    /// <summary>Whether the parameter names a blackboard key.</summary>
    public bool IsKey => Type == typeof(BlackboardKeyRef);
}

/// <summary>The kinds of game behaviour a <see cref="BehaviourRegistry"/> holds.</summary>
public enum BehaviourKind
{
    /// <summary><see cref="IBehaviourAction"/>.</summary>
    Action,

    /// <summary><see cref="ICondition"/>.</summary>
    Condition,

    /// <summary><see cref="IUtilityInput"/>.</summary>
    Input,
}

/// <summary>
/// The game's actions, conditions and utility inputs by name: what <c>Action</c>/<c>Condition</c> nodes and utility
/// considerations name in assets. A resource added by <see cref="AIPlugin"/>; register at startup.
/// </summary>
/// <remarks>
/// <para><b>Names:</b> a registered name (<c>RegisterAction&lt;Chase&gt;("Chase")</c>) wins; otherwise the name is a type
/// name resolved through <see cref="GameTypes.Resolve"/> (a <c>[SceneName]</c> or the full name), so unregistered game
/// types work too. The built-in <see cref="MoveTo"/> is registered as <c>"MoveTo"</c>.</para>
/// <para><b>Parameters</b> are public fields (see <see cref="IBehaviourAction"/>); <see cref="ParametersOf"/> lists them
/// for editors, and <see cref="FindTypes"/> lists every implementation in the loaded assemblies.</para>
/// </remarks>
public sealed class BehaviourRegistry
{
    private readonly Dictionary<string, Func<object>>[] _factories =
        [new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
    private readonly Dictionary<string, Type>[] _types = [new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal)];

    /// <summary>The default <see cref="MaxTreeDepth"/>: 128 levels.</summary>
    public const int DefaultMaxTreeDepth = 128;

    private int _maxTreeDepth = DefaultMaxTreeDepth;

    /// <summary>A registry with the built-in actions (<see cref="MoveTo"/>).</summary>
    public BehaviourRegistry() => RegisterAction<MoveTo>("MoveTo");

    /// <summary>
    /// The deepest behaviour tree that compiles against this registry, in levels (the root is level 1). A deeper tree is
    /// invalid, with an error naming the limit, and never runs: ticking and aborting recurse once per level, and a stack
    /// overflow can't be caught. <see cref="DefaultMaxTreeDepth"/> (128) by default; <see cref="AIPlugin"/> sets it from
    /// <see cref="AIConfig.MaxTreeDepth"/>. Changing it recompiles trees the next time an instance is built.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 or more than 4096.</exception>
    public int MaxTreeDepth
    {
        get => _maxTreeDepth;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 4096);
            _maxTreeDepth = value;
        }
    }

    /// <summary>The interface a kind implements.</summary>
    public static Type InterfaceOf(BehaviourKind kind) => kind switch
    {
        BehaviourKind.Action => typeof(IBehaviourAction),
        BehaviourKind.Condition => typeof(ICondition),
        _ => typeof(IUtilityInput),
    };

    /// <summary>Registers an action type under <paramref name="name"/> (its <see cref="GameTypes.NameOf"/> when null).</summary>
    public void RegisterAction<T>(string? name = null) where T : class, IBehaviourAction, new() => Register(BehaviourKind.Action, typeof(T), name, static () => new T());

    /// <summary>Registers an action made by <paramref name="factory"/> (parameters are still set from the asset).</summary>
    public void RegisterAction<T>(string name, Func<T> factory) where T : class, IBehaviourAction => Register(BehaviourKind.Action, typeof(T), name, factory);

    /// <summary>Registers a condition type under <paramref name="name"/> (its <see cref="GameTypes.NameOf"/> when null).</summary>
    public void RegisterCondition<T>(string? name = null) where T : class, ICondition, new() => Register(BehaviourKind.Condition, typeof(T), name, static () => new T());

    /// <summary>Registers a condition made by <paramref name="factory"/>.</summary>
    public void RegisterCondition<T>(string name, Func<T> factory) where T : class, ICondition => Register(BehaviourKind.Condition, typeof(T), name, factory);

    /// <summary>Registers a utility input type under <paramref name="name"/> (its <see cref="GameTypes.NameOf"/> when null).</summary>
    public void RegisterInput<T>(string? name = null) where T : class, IUtilityInput, new() => Register(BehaviourKind.Input, typeof(T), name, static () => new T());

    /// <summary>Registers a utility input made by <paramref name="factory"/>.</summary>
    public void RegisterInput<T>(string name, Func<T> factory) where T : class, IUtilityInput => Register(BehaviourKind.Input, typeof(T), name, factory);

    private void Register(BehaviourKind kind, Type type, string? name, Func<object> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        name ??= GameTypes.NameOf(type);
        ArgumentException.ThrowIfNullOrEmpty(name);
        _factories[(int)kind][name] = factory;
        _types[(int)kind][name] = type;
    }

    /// <summary>The registered names of a kind, sorted.</summary>
    public IReadOnlyList<string> Names(BehaviourKind kind)
    {
        var names = new List<string>(_types[(int)kind].Keys);
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>The type <paramref name="name"/> means for <paramref name="kind"/>: registered, else a game type implementing the kind's interface; null if neither.</summary>
    public Type? Resolve(BehaviourKind kind, string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (_types[(int)kind].TryGetValue(name, out var type)) return type;
        var found = GameTypes.Resolve(name);
        return found != null && IsUsable(found, InterfaceOf(kind)) ? found : null;
    }

    /// <summary>A new instance for <paramref name="name"/>; null when it doesn't resolve.</summary>
    public object? Create(BehaviourKind kind, string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (_factories[(int)kind].TryGetValue(name, out var factory)) return factory();
        var type = Resolve(kind, name);
        return type == null ? null : Activator.CreateInstance(type);
    }

    /// <summary>
    /// Every concrete class implementing the kind's interface in the loaded assemblies that use Yeti.AI, newest
    /// assembly first (for an editor's dropdown). Scans on each call; cache the result.
    /// </summary>
    public static IReadOnlyList<Type> FindTypes(BehaviourKind kind)
    {
        var iface = InterfaceOf(kind);
        var result = new List<Type>();
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (var i = assemblies.Length - 1; i >= 0; i--)
        {
            var assembly = assemblies[i];
            if (assembly != typeof(BehaviourRegistry).Assembly && !assembly.GetReferencedAssemblies().Any(a => a.Name == "Yeti.AI")) continue;
            Type?[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            foreach (var t in types)
                if (t != null && IsUsable(t, iface) && t.GetConstructor(Type.EmptyTypes) != null) result.Add(t);
        }
        return result;
    }

    private static bool IsUsable(Type type, Type iface) =>
        type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } && iface.IsAssignableFrom(type);

    // ---------------------------------------------------------------- parameters

    /// <summary>The parameters (settable public fields) of a behaviour type, in declaration order, with their defaults.</summary>
    public static IReadOnlyList<BehaviourParameter> ParametersOf(Type type) => ParamBinder.For(type).Parameters;

    /// <summary>Whether a field of type <paramref name="type"/> can be a parameter.</summary>
    public static bool IsParameterType(Type type) =>
        type == typeof(bool) || type == typeof(int) || type == typeof(float) || type == typeof(double) || type == typeof(string)
        || type.IsEnum || type == typeof(Vector2) || type == typeof(Vector3) || type == typeof(BlackboardKeyRef);

    /// <summary>Parses <paramref name="text"/> as a value of a parameter type (a key reference keeps the name, unresolved).</summary>
    public static bool TryParse(Type type, string? text, out object? value)
    {
        value = null;
        text ??= "";
        if (type == typeof(string)) { value = text; return true; }
        if (type == typeof(BlackboardKeyRef)) { value = new BlackboardKeyRef(text.Length == 0 ? null : text, -1); return true; }
        if (type == typeof(bool)) { var ok = Blackboard.TryParseBool(text, out var b); value = b; return ok; }
        if (type == typeof(int)) { var ok = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n); value = n; return ok; }
        if (type == typeof(float)) { var ok = Blackboard.TryParseFloat(text, out var f); value = f; return ok; }
        if (type == typeof(double)) { var ok = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d); value = d; return ok; }
        if (type == typeof(Vector3)) { var ok = Blackboard.TryParseVector3(text, out var v); value = v; return ok; }
        if (type == typeof(Vector2))
        {
            var parts = text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            value = default(Vector2);
            if (parts.Length != 2 || !Blackboard.TryParseFloat(parts[0], out var x) || !Blackboard.TryParseFloat(parts[1], out var y)) return false;
            value = new Vector2(x, y);
            return true;
        }
        if (type.IsEnum && Enum.TryParse(type, text, ignoreCase: true, out var e) && Enum.IsDefined(type, e!)) { value = e; return true; }
        return false;
    }

    /// <summary>A parameter value as assets write it.</summary>
    public static string Format(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        Vector3 v => Blackboard.FormatVector3(v),
        Vector2 v => string.Create(CultureInfo.InvariantCulture, $"{v.X:0.###}, {v.Y:0.###}"),
        BlackboardKeyRef k => k.Name ?? "",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}

/// <summary>Sets a behaviour's parameter fields from a node's <see cref="BtParam"/>s. One per type, cached.</summary>
internal sealed class ParamBinder
{
    private static readonly Dictionary<Type, ParamBinder> Cache = new();
    private static readonly object Lock = new();

    public readonly FieldInfo[] Fields;
    public readonly BehaviourParameter[] Parameters;

    private ParamBinder(Type type)
    {
        var fields = new List<FieldInfo>();
        foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            if (!f.IsInitOnly && BehaviourRegistry.IsParameterType(f.FieldType)) fields.Add(f);
        Fields = fields.ToArray();
        object? sample = null;
        try { sample = type.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(type) : null; }
        catch (TargetInvocationException) { }
        Parameters = Array.ConvertAll(Fields, f => new BehaviourParameter(f.Name, f.FieldType, sample == null ? "" : BehaviourRegistry.Format(f.GetValue(sample))));
    }

    public static ParamBinder For(Type type)
    {
        lock (Lock)
        {
            if (!Cache.TryGetValue(type, out var b)) Cache[type] = b = new ParamBinder(type);
            return b;
        }
    }

    public FieldInfo? Find(string? name)
    {
        foreach (var f in Fields)
            if (string.Equals(f.Name, name, StringComparison.Ordinal)) return f;
        return null;
    }

    /// <summary>Checks a node's parameters; adds a message per problem.</summary>
    public void Validate(BtParam[]? ps, string where, Func<string, bool> keyExists, List<string> errors)
    {
        if (ps == null) return;
        foreach (var p in ps)
        {
            var f = Find(p.Name);
            if (f == null) { errors.Add($"{where}: no parameter '{p.Name}'."); continue; }
            if (!BehaviourRegistry.TryParse(f.FieldType, p.Value, out _)) errors.Add($"{where}: parameter {p.Name} can't be '{p.Value}' (a {f.FieldType.Name}).");
            else if (f.FieldType == typeof(BlackboardKeyRef) && !string.IsNullOrEmpty(p.Value) && !keyExists(p.Value!))
                errors.Add($"{where}: parameter {p.Name} names blackboard key '{p.Value}', which the tree doesn't declare.");
        }
    }

    /// <summary>Sets the fields of <paramref name="target"/>; key references resolve against <paramref name="blackboard"/>.</summary>
    public void Apply(object target, BtParam[]? ps, Blackboard blackboard)
    {
        foreach (var f in Fields)
        {
            if (f.FieldType != typeof(BlackboardKeyRef)) continue;
            var current = (BlackboardKeyRef)f.GetValue(target)!;
            if (current.Name != null) f.SetValue(target, blackboard.Ref(current.Name)); // a default key name in the class
        }
        if (ps == null) return;
        foreach (var p in ps)
        {
            var f = Find(p.Name);
            if (f == null || !BehaviourRegistry.TryParse(f.FieldType, p.Value, out var value)) continue;
            if (value is BlackboardKeyRef k) value = blackboard.Ref(k.Name);
            f.SetValue(target, value);
        }
    }
}
