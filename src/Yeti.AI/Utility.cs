using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.AI;

/// <summary>The shape of a <see cref="ResponseCurve"/>.</summary>
public enum CurveType
{
    /// <summary><c>y = m(x − c) + b</c>.</summary>
    Linear,

    /// <summary><c>y = m(x − c)^k + b</c>.</summary>
    Polynomial,

    /// <summary><c>y = k / (1 + e^(−m(x − c))) + b</c>: an S-curve centred on <c>c</c>.</summary>
    Logistic,

    /// <summary><c>y = (x ≥ c ? m : 0) + b</c>: a threshold.</summary>
    Step,
}

/// <summary>
/// Maps a consideration's normalized input (0..1) to a score (clamped to 0..1). <c>new ResponseCurve()</c> is the
/// identity: linear, slope 1.
/// </summary>
public struct ResponseCurve
{
    /// <summary>The curve's shape: linear, polynomial or logistic.</summary>
    public CurveType Type;

    /// <summary>m: the slope (linear, polynomial, step height) or steepness (logistic). 1 by default.</summary>
    public float Slope;

    /// <summary>k: the exponent (polynomial) or height (logistic). 1 by default.</summary>
    public float Exponent;

    /// <summary>c: shifts the curve along x (the logistic's midpoint, the step's threshold).</summary>
    [OmitDefault] public float XShift;

    /// <summary>b: shifts the curve up.</summary>
    [OmitDefault] public float YShift;

    /// <summary>The identity curve.</summary>
    public ResponseCurve()
    {
        Slope = 1f;
        Exponent = 1f;
    }

    /// <summary>A curve.</summary>
    public ResponseCurve(CurveType type, float slope = 1f, float exponent = 1f, float xShift = 0f, float yShift = 0f)
    {
        Type = type;
        Slope = slope;
        Exponent = exponent;
        XShift = xShift;
        YShift = yShift;
    }

    /// <summary>The score for <paramref name="x"/>, clamped to 0..1 (NaN gives 0).</summary>
    public readonly float Evaluate(float x)
    {
        var d = x - XShift;
        var y = Type switch
        {
            CurveType.Polynomial => Slope * MathF.Pow(MathF.Max(d, 0f), Exponent) + YShift,
            CurveType.Logistic => Exponent / (1f + MathF.Exp(-Slope * d)) + YShift,
            CurveType.Step => (x >= XShift ? Slope : 0f) + YShift,
            _ => Slope * d + YShift,
        };
        return float.IsNaN(y) ? 0f : Math.Clamp(y, 0f, 1f);
    }
}

/// <summary>One factor of a <see cref="UtilityOption"/>'s score: an input mapped through a curve.</summary>
public struct UtilityConsideration
{
    /// <summary>A label for tools.</summary>
    [OmitDefault] public string? Name;

    /// <summary>A blackboard key read as a number (<see cref="Blackboard.GetNumber"/>); used when set.</summary>
    [OmitDefault] public string? Key;

    /// <summary>Otherwise, the game's <see cref="IUtilityInput"/> by name (<see cref="BehaviourRegistry.RegisterInput{T}(string?)"/>).</summary>
    [OmitDefault] public string? Input;

    /// <summary>The input's parameters.</summary>
    [OmitDefault] public BtParam[]? Params;

    /// <summary>The input value that maps to 0. 0 by default.</summary>
    [OmitDefault] public float Min;

    /// <summary>The input value that maps to 1. 1 by default.</summary>
    public float Max;

    /// <summary>How the normalized input becomes a score.</summary>
    public ResponseCurve Curve;

    /// <summary>A consideration over 0..1 with the identity curve.</summary>
    public UtilityConsideration()
    {
        Max = 1f;
        Curve = new ResponseCurve();
    }
}

/// <summary>Something a <see cref="UtilityBrain"/> can choose: what it runs, and how it is scored.</summary>
public struct UtilityOption
{
    /// <summary>The option's name (for tools and <see cref="UtilityBrainInstance.CurrentName"/>).</summary>
    public string? Name;

    /// <summary>Multiplies the score: the option's base priority. 1 by default.</summary>
    public float Weight;

    /// <summary>The factors multiplied into the score (with a compensation for their count). None: the score is the weight.</summary>
    [OmitDefault] public UtilityConsideration[]? Considerations;

    /// <summary>A behaviour tree to run while chosen (restarted each time the option is chosen anew).</summary>
    [OmitDefault] public DataAsset<BehaviourTree> Tree;

    /// <summary>Otherwise, the game's <see cref="IBehaviourAction"/> by name to run while chosen.</summary>
    [OmitDefault] public string? Action;

    /// <summary>The action's parameters.</summary>
    [OmitDefault] public BtParam[]? Params;

    /// <summary>An option with weight 1.</summary>
    public UtilityOption() => Weight = 1f;
}

/// <summary>How a <see cref="UtilityBrain"/> picks among scored options.</summary>
public enum UtilitySelection
{
    /// <summary>The highest score (the earlier option on a tie). The default.</summary>
    Best,

    /// <summary>At random, in proportion to score, among options scoring at least <see cref="UtilityBrain.WeightedThreshold"/> × the best.</summary>
    WeightedRandom,
}

/// <summary>
/// A utility brain: a data asset (<c>&lt;name&gt;.utility.data.json</c>) of options scored by considerations, run per
/// agent by a <see cref="UtilityBrainRunner"/>. The chosen option runs a behaviour tree or a game action; momentum and a
/// commit time keep it from flickering between options that score alike.
/// </summary>
/// <remarks>
/// Score = <c>Weight × Π curve((input − Min) / (Max − Min))</c>, each factor raised by Dave Mark's compensation
/// <c>y + y(1 − y)(1 − 1/n)</c> so options with many considerations aren't punished for their count. The running
/// option's score is multiplied by <c>1 + Momentum</c>. Options are re-scored every tick of the runner, unless the
/// current one was chosen less than <see cref="MinCommitSeconds"/> ago and is still running.
/// </remarks>
[DataAsset, SceneName("yeti.utility-brain")]
public sealed class UtilityBrain
{
    /// <summary>The file suffix utility brains use.</summary>
    public const string Suffix = ".utility.data.json";

    /// <summary>The options the brain scores and chooses between (<see cref="Selection"/>).</summary>
    public UtilityOption[]? Options;

    /// <summary>How the option is picked. <see cref="UtilitySelection.Best"/> by default.</summary>
    public UtilitySelection Selection;

    /// <summary>The running option's score is multiplied by 1 + this (hysteresis). 0.25 by default.</summary>
    public float Momentum = 0.25f;

    /// <summary>Seconds an option keeps running before options are re-scored (unless it finishes). 0 by default.</summary>
    public float MinCommitSeconds;

    /// <summary>Weighted selection only considers options scoring at least this fraction of the best. 0.5 by default.</summary>
    public float WeightedThreshold = 0.5f;

    /// <summary>Blackboard keys the brain declares (added to the agent's blackboard, with defaults).</summary>
    [OmitDefault] public BlackboardKeyDef[]? Keys;

    /// <summary>What's wrong with the brain (unknown actions or inputs, bad parameters, empty options); empty when it can run.</summary>
    public IReadOnlyList<string> Validate(BehaviourRegistry? registry = null)
    {
        registry ??= new BehaviourRegistry();
        var errors = new List<string>();
        var options = Options ?? [];
        if (options.Length == 0) errors.Add("The brain has no options.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in Keys ?? []) if (k.Name != null) keys.Add(k.Name);
        for (var i = 0; i < options.Length; i++)
        {
            ref readonly var o = ref options[i];
            var where = $"Option '{o.Name ?? i.ToString(System.Globalization.CultureInfo.InvariantCulture)}'";
            if (!float.IsFinite(o.Weight) || o.Weight < 0) errors.Add($"{where}: Weight must be finite and non-negative.");
            if (!string.IsNullOrEmpty(o.Action))
            {
                var type = registry.Resolve(BehaviourKind.Action, o.Action);
                if (type == null) errors.Add($"{where}: no action named '{o.Action}'.");
                else ParamBinder.For(type).Validate(o.Params, where, _ => true, errors);
            }
            else if (!o.Tree.IsValid) errors.Add($"{where}: runs neither a tree nor an action.");
            foreach (var c in o.Considerations ?? [])
            {
                if (!string.IsNullOrEmpty(c.Key)) continue;
                var type = registry.Resolve(BehaviourKind.Input, c.Input);
                if (type == null) errors.Add($"{where}: consideration '{c.Name}' has no key and no input named '{c.Input}'.");
                else ParamBinder.For(type).Validate(c.Params, where, _ => true, errors);
                if (!(c.Max != c.Min) || !float.IsFinite(c.Min) || !float.IsFinite(c.Max)) errors.Add($"{where}: consideration '{c.Name}' needs finite Min and Max that differ.");
            }
        }
        return errors;
    }
}

/// <summary>
/// One agent running one <see cref="UtilityBrain"/>: its option scores, the running option and that option's tree or
/// action. <see cref="AIAgents"/> makes one per <see cref="UtilityBrainRunner"/>; tests can drive <see cref="Tick"/>.
/// Ticking doesn't allocate once every option's tree has been built.
/// </summary>
public sealed class UtilityBrainInstance
{
    private static readonly Action<ILogger, string, Exception?> LogThrew =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(3, "UtilityThrew"), "Utility option {Option} threw; it fails");

    private readonly UtilityOption[] _options;
    private readonly float[] _scores;
    private readonly object?[][] _inputs;
    private readonly int[][] _keys;
    private readonly IBehaviourAction?[] _actions;
    private readonly BehaviourTreeInstance?[] _trees;
    private readonly Func<DataAsset<BehaviourTree>, BehaviourTree?>? _resolveTree;
    private double _chosenAt, _lastTime;
    private bool _finished;

    /// <summary>Builds an instance of <paramref name="brain"/> on <paramref name="context"/>'s blackboard.</summary>
    /// <param name="brain">The brain.</param>
    /// <param name="context">The agent's context.</param>
    /// <param name="registry">Where action and input names resolve; null for the built-ins only.</param>
    /// <param name="resolveTree">Turns an option's tree handle into the loaded tree (typically <see cref="DataAssets.TryGet{T}"/>); null when options run only actions.</param>
    public UtilityBrainInstance(UtilityBrain brain, AIContext context, BehaviourRegistry? registry = null, Func<DataAsset<BehaviourTree>, BehaviourTree?>? resolveTree = null)
    {
        ArgumentNullException.ThrowIfNull(brain);
        ArgumentNullException.ThrowIfNull(context);
        Brain = brain;
        Context = context;
        Registry = registry ?? new BehaviourRegistry();
        _resolveTree = resolveTree;
        Errors = brain.Validate(Registry);
        _options = brain.Options ?? [];
        var n = _options.Length;
        _scores = new float[n];
        _inputs = new object?[n][];
        _keys = new int[n][];
        _actions = new IBehaviourAction?[n];
        _trees = new BehaviourTreeInstance?[n];
        if (Errors.Count > 0) return;
        BehaviourTreeInstance.AddKeys(context.Blackboard, brain.Keys ?? []);
        for (var i = 0; i < n; i++)
        {
            ref readonly var o = ref _options[i];
            var cs = o.Considerations ?? [];
            _inputs[i] = new object?[cs.Length];
            _keys[i] = new int[cs.Length];
            for (var c = 0; c < cs.Length; c++)
            {
                _keys[i][c] = string.IsNullOrEmpty(cs[c].Key) ? -1 : context.Blackboard.Find(cs[c].Key);
                if (!string.IsNullOrEmpty(cs[c].Key)) continue;
                var input = Registry.Create(BehaviourKind.Input, cs[c].Input)!;
                ParamBinder.For(input.GetType()).Apply(input, cs[c].Params, context.Blackboard);
                _inputs[i][c] = input;
            }
            if (string.IsNullOrEmpty(o.Action)) continue;
            var action = (IBehaviourAction)Registry.Create(BehaviourKind.Action, o.Action)!;
            ParamBinder.For(action.GetType()).Apply(action, o.Params, context.Blackboard);
            _actions[i] = action;
        }
    }

    /// <summary>The brain asset this instance runs.</summary>
    public UtilityBrain Brain { get; }

    /// <summary>The agent's context.</summary>
    public AIContext Context { get; }

    /// <summary>Where names resolved.</summary>
    public BehaviourRegistry Registry { get; }

    /// <summary>What's wrong with the brain (empty when it runs).</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>The number of options.</summary>
    public int OptionCount => _options.Length;

    /// <summary>The running option's index, or -1.</summary>
    public int Current { get; private set; } = -1;

    /// <summary>The running option's name, or null.</summary>
    public string? CurrentName => Current >= 0 ? _options[Current].Name : null;

    /// <summary>An option's score at the last evaluation (momentum included for the option running then).</summary>
    public float GetScore(int option) => _scores[option];

    /// <summary>The tree instance an option runs (built the first time it is chosen), or null.</summary>
    public BehaviourTreeInstance? GetTree(int option) => _trees[option];

    /// <summary>Runs one tick at AI time <paramref name="now"/>: re-scores when due, switches options, and runs the current one.</summary>
    public void Tick(double now)
    {
        if (Errors.Count > 0 || _options.Length == 0) return;
        Context.Delta = (float)(now - _lastTime);
        Context.Time = now;
        _lastTime = now;
        if (Current < 0 || _finished || now - _chosenAt >= Brain.MinCommitSeconds)
        {
            var next = Choose();
            if (next != Current || _finished)
            {
                Stop();
                if (next >= 0) Start(next, now);
            }
        }
        if (Current >= 0 && !_finished) Run(now);
    }

    /// <summary>Stops the running option (its action gets <see cref="ExitReason.Aborted"/>, its tree aborts).</summary>
    public void Stop()
    {
        if (Current < 0) return;
        if (!_finished)
        {
            if (_actions[Current] is { } action) Exit(action, ExitReason.Aborted);
            _trees[Current]?.Abort();
        }
        Current = -1;
        _finished = false;
    }

    /// <summary>Scores every option now (without switching); returns the best index or -1.</summary>
    public int Evaluate()
    {
        var best = -1;
        for (var i = 0; i < _options.Length; i++)
        {
            var s = Score(i);
            if (i == Current && !_finished) s *= 1f + Brain.Momentum;
            _scores[i] = s;
            if (s > 0 && (best < 0 || s > _scores[best])) best = i;
        }
        return best;
    }

    private int Choose()
    {
        var best = Evaluate();
        if (best < 0 || Brain.Selection == UtilitySelection.Best) return best;
        var threshold = _scores[best] * Brain.WeightedThreshold;
        var total = 0f;
        for (var i = 0; i < _scores.Length; i++)
            if (_scores[i] > 0 && _scores[i] >= threshold) total += _scores[i];
        var pick = Context.Random.NextFloat() * total;
        for (var i = 0; i < _scores.Length; i++)
        {
            if (!(_scores[i] > 0 && _scores[i] >= threshold)) continue;
            pick -= _scores[i];
            if (pick < 0) return i;
        }
        return best;
    }

    private float Score(int i)
    {
        ref readonly var o = ref _options[i];
        var score = o.Weight;
        var cs = o.Considerations;
        if (cs == null || cs.Length == 0 || score <= 0) return Math.Max(score, 0f);
        var compensation = 1f - 1f / cs.Length;
        for (var c = 0; c < cs.Length && score > 0; c++)
        {
            ref readonly var con = ref cs[c];
            float raw;
            if (_keys[i][c] >= 0) raw = Context.Blackboard.GetNumber(_keys[i][c]);
            else if (_inputs[i][c] is IUtilityInput input)
            {
                try { raw = input.Evaluate(Context); }
                catch (Exception e)
                {
                    LogThrew(Context.Log, o.Name ?? "", e);
                    raw = float.NaN;
                }
            }
            else raw = 0f;
            var x = (raw - con.Min) / (con.Max - con.Min);
            var y = con.Curve.Evaluate(float.IsFinite(x) ? Math.Clamp(x, 0f, 1f) : 0f);
            y += y * (1f - y) * compensation;
            score *= y;
        }
        return score;
    }

    private void Start(int i, double now)
    {
        Current = i;
        _chosenAt = now;
        _finished = false;
        if (_actions[i] is { } action)
        {
            try { action.OnEnter(Context); }
            catch (Exception e) { LogThrew(Context.Log, _options[i].Name ?? "", e); }
            return;
        }
        var tree = _resolveTree?.Invoke(_options[i].Tree);
        if (tree == null)
        {
            _finished = true;
            return;
        }
        if (_trees[i] == null || !ReferenceEquals(_trees[i]!.Tree, tree))
            _trees[i] = new BehaviourTreeInstance(tree, Context, Registry) { Loop = false };
        else _trees[i]!.Abort();
    }

    private void Run(double now)
    {
        if (_actions[Current] is { } action)
        {
            BtStatus r;
            try { r = action.OnTick(Context); }
            catch (Exception e)
            {
                LogThrew(Context.Log, _options[Current].Name ?? "", e);
                r = BtStatus.Failure;
            }
            if (r == BtStatus.Running) return;
            _finished = true;
            Exit(action, r == BtStatus.Success ? ExitReason.Success : ExitReason.Failure);
            return;
        }
        if (_trees[Current] is { } tree)
        {
            // A hot-reloaded tree: start the new version.
            if (_resolveTree?.Invoke(_options[Current].Tree) is { } latest && !ReferenceEquals(latest, tree.Tree))
            {
                tree.Abort();
                tree = _trees[Current] = new BehaviourTreeInstance(latest, Context, Registry) { Loop = false };
            }
            if (tree.Tick(now) != BtStatus.Running) _finished = true;
        }
    }

    private void Exit(IBehaviourAction action, ExitReason reason)
    {
        try { action.OnExit(Context, reason); }
        catch (Exception e) { LogThrew(Context.Log, Current >= 0 ? _options[Current].Name ?? "" : "", e); }
    }
}
