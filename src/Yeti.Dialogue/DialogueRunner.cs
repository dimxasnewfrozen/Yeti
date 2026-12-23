using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Localization;
using Yeti.Scripting;

namespace Yeti.Dialogue;

/// <summary>What happened in a conversation (<see cref="DialogueEvent.Kind"/>).</summary>
public enum DialogueEventKind
{
    /// <summary>A line is shown: read <see cref="DialogueSession.Line"/>.</summary>
    LineShown,

    /// <summary>Choices are offered: read <see cref="DialogueSession.Choices"/>.</summary>
    ChoicesShown,

    /// <summary>An event node raised <see cref="DialogueEvent.Name"/> with <see cref="DialogueEvent.Parameters"/>.</summary>
    Event,

    /// <summary>The conversation ended (<see cref="DialogueEvent.EndReason"/>).</summary>
    Ended,
}

/// <summary>
/// Something that happened in a conversation: in <see cref="DialogueRunner.Events"/> for systems, and raised to the
/// scripts of the participants' entities (<c>IScriptHandler&lt;DialogueEvent&gt;</c>).
/// </summary>
public readonly struct DialogueEvent
{
    private readonly DialogueValue[]? _parameters;
    private readonly int _start, _count;

    internal DialogueEvent(DialogueEventKind kind, DialogueSession session, string? nodeId, string? name,
        DialogueValue[]? parameters, int start, int count, DialogueEndReason reason)
    {
        Kind = kind;
        Session = session;
        NodeId = nodeId;
        Name = name;
        _parameters = parameters;
        _start = start;
        _count = count;
        EndReason = reason;
    }

    /// <summary>What happened.</summary>
    public DialogueEventKind Kind { get; }

    /// <summary>The conversation.</summary>
    public DialogueSession Session { get; }

    /// <summary>The node it happened at.</summary>
    public string? NodeId { get; }

    /// <summary>For <see cref="DialogueEventKind.Event"/>: the event's name.</summary>
    public string? Name { get; }

    /// <summary>
    /// For <see cref="DialogueEventKind.Event"/>: the evaluated parameters. Valid until the runner's second
    /// <see cref="DialogueRunner.Update"/> after the event (as long as the runner keeps it), or <see cref="DialogueRunner.ClearEvents"/>.
    /// </summary>
    public ReadOnlySpan<DialogueValue> Parameters => _parameters == null ? default : _parameters.AsSpan(_start, _count);

    /// <summary>For <see cref="DialogueEventKind.Ended"/>: why.</summary>
    public DialogueEndReason EndReason { get; }

    /// <inheritdoc />
    public override string ToString() => $"DialogueEvent({Kind}, session {Session?.Id}, {NodeId}{(Name != null ? ", " + Name : "")})";
}

/// <summary>
/// A reader's place in a <see cref="DialogueRunner"/>'s events, for <see cref="DialogueRunner.ReadEvents"/>. Start at
/// <c>default</c>; keep one per reader (a field of the system that reads).
/// </summary>
public struct DialogueEventCursor
{
    /// <summary>The sequence number of the first event not read yet.</summary>
    internal long Next;
}

/// <summary>Settings for <see cref="DialoguePlugin"/> and <see cref="DialogueRunner"/>. Every value has a documented default.</summary>
public sealed class DialogueConfig
{
    /// <summary>
    /// The most nodes one <see cref="DialogueSession.Advance"/> (or start, or choice) may run before it reaches a line,
    /// choice or waiting event; more ends the conversation with an error (a loop of jumps and branches). Defaults to 1000.
    /// </summary>
    [Range(1)]
    public int MaxStepsPerAdvance { get; set; } = 1000;

    /// <summary>Whether events are raised to the participants' scripts through <c>ScriptRunner.Raise</c>. Defaults to true.</summary>
    public bool RaiseToScripts { get; set; } = true;

    /// <summary>Whether running sessions follow hot reloads of their asset (see <see cref="DialogueRunner"/>). Defaults to true.</summary>
    public bool FollowHotReload { get; set; } = true;

    /// <summary>Where the runner's update runs in <see cref="Phase.First"/>. Defaults to <c>SystemOrder.Engine + 60</c> (after the localizer's reload check).</summary>
    public int UpdateOrder { get; set; } = SystemOrder.Engine + 60;

    internal DialogueConfig Copy() => (DialogueConfig)MemberwiseClone();

    internal void Validate()
    {
        if (MaxStepsPerAdvance < 1) throw new ArgumentOutOfRangeException(nameof(MaxStepsPerAdvance), "MaxStepsPerAdvance must be at least 1.");
    }
}

/// <summary>
/// Runs conversations: starts <see cref="DialogueSession"/>s on <see cref="DialogueAsset"/>s, collects their events,
/// follows hot reloads and locale switches. A headless resource added by <see cref="DialoguePlugin"/>; servers run it
/// too. How lines look and what events do are the game's.
/// </summary>
/// <remarks>
/// <para><b>Events</b> are reported twice: in the runner's event list, and to the scripts of every participant entity
/// (<c>IScriptHandler&lt;DialogueEvent&gt;</c>), both at the moment they happen, inside the call that caused them.</para>
/// <para><b>Reading the list:</b> <see cref="Events"/> holds this frame's events (from <see cref="Update"/> in
/// <see cref="Phase.First"/> on). A system that reads it sees only what happened before it ran this frame, so an
/// advance made later in the frame (in <see cref="Phase.PostUpdate"/>, <see cref="Phase.Render"/> or
/// <see cref="Phase.RenderUI"/>, e.g. by a UI click) never reaches a reader in <see cref="Phase.Update"/>. Systems that
/// must see every event exactly once, wherever it was raised, keep a <see cref="DialogueEventCursor"/> and call
/// <see cref="ReadEvents"/> once per frame: the runner keeps last frame's events until the next <see cref="Update"/>,
/// so a cursor read once per frame, in any phase, misses nothing and sees nothing twice.</para>
/// <para><b>Hot reload:</b> when a session's asset file is saved (or the editor changes it), the session keeps its place
/// by node id: the current line or choices are re-read from the new version at once (conditions re-evaluated; its
/// <see cref="DialogueSession.Version"/> grows), and the next <see cref="DialogueSession.Advance"/> follows the new
/// links. If the current node was removed, the session ends with <see cref="DialogueEndReason.Error"/>; if it changed
/// kind, it runs again as its new kind.</para>
/// <para><b>Determinism:</b> sessions move only when the game calls them, never read the clock, and have their own
/// seeded generator, so the same calls give the same conversation on every machine.</para>
/// </remarks>
public sealed class DialogueRunner
{
    private readonly ConditionalWeakTable<DialogueAsset, DialogueGraph> _graphs = new();
    private readonly List<DialogueSession> _sessions = [];
    private readonly DataAssets? _data;
    private readonly ILogger _log;
    // _events[0.._previousCount) are last frame's events (kept for cursors), [_previousCount.._eventCount) this frame's.
    private DialogueEvent[] _events = new DialogueEvent[16];
    private int _eventCount, _previousCount;
    private long _firstSequence; // the sequence number of _events[0]
    private DialogueValue[] _parameters = new DialogueValue[16];
    private int _parameterCount;
    private DialogueValue[] _previousParameters = new DialogueValue[16]; // last frame's, behind its events
    private int _previousParameterCount;
    private int _nextId = 1;
    private int _localeVersion = -1;

    /// <summary>Creates a runner. Games get it from <c>app.Resources</c> instead (<see cref="DialoguePlugin"/>).</summary>
    /// <param name="variables">Global and actor variables; null for a new store.</param>
    /// <param name="functions">The functions expressions may call; null for the built-ins.</param>
    /// <param name="config">Settings; null for defaults.</param>
    /// <param name="data">Data assets, to start sessions from handles and follow hot reloads; null to start from assets only.</param>
    /// <param name="log">Where expression and graph errors are logged; null discards them.</param>
    public DialogueRunner(DialogueVariables? variables = null, DialogueFunctions? functions = null, DialogueConfig? config = null,
        DataAssets? data = null, ILogger? log = null)
    {
        Variables = variables ?? new DialogueVariables();
        Functions = functions ?? new DialogueFunctions();
        Config = (config ?? new DialogueConfig()).Copy();
        Config.Validate();
        _data = data;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>The settings (a copy of the ones given).</summary>
    public DialogueConfig Config { get; }

    /// <summary>Global and actor variables.</summary>
    public DialogueVariables Variables { get; }

    /// <summary>The functions expressions may call.</summary>
    public DialogueFunctions Functions { get; }

    /// <summary>Resolves <see cref="DialogueNode.Key"/>s; found by the plugin when the app has <c>LocalizationPlugin</c>. Null shows the written text.</summary>
    public Localizer? Localizer { get; set; }

    /// <summary>Where events go to scripts; found by the plugin when the app has scripts. Null raises to no script.</summary>
    public ScriptRunner? Scripts { get; set; }

    /// <summary>The sessions that are running, plus those that ended since the last <see cref="Update"/>, in start order.</summary>
    public ReadOnlySpan<DialogueSession> Sessions => CollectionsMarshal.AsSpan(_sessions);

    /// <summary>
    /// This frame's events, in order (from <see cref="Update"/> on). It misses events raised after the reader ran in the
    /// previous frame; use <see cref="ReadEvents"/> to see each event exactly once wherever it was raised.
    /// </summary>
    public ReadOnlySpan<DialogueEvent> Events => _events.AsSpan(_previousCount, _eventCount - _previousCount);

    /// <summary>
    /// The events <paramref name="cursor"/> hasn't seen yet, in order, and moves it past them. Called once per frame,
    /// in any phase, a cursor sees every event exactly once: the runner keeps last frame's events until the next
    /// <see cref="Update"/>. A new (<c>default</c>) cursor first sees last frame's events and this frame's; one read less
    /// often than every frame may miss events (older ones are gone). Allocates nothing.
    /// </summary>
    /// <param name="cursor">The reader's position; keep one per reader, starting at <c>default</c>.</param>
    public ReadOnlySpan<DialogueEvent> ReadEvents(ref DialogueEventCursor cursor)
    {
        var start = (int)Math.Clamp(cursor.Next - _firstSequence, 0, _eventCount);
        cursor.Next = _firstSequence + _eventCount;
        return _events.AsSpan(start, _eventCount - start);
    }

    /// <summary>Starts a conversation on a loaded dialogue asset, at <paramref name="startNode"/> (null: the asset's start). It runs to its first line or choice at once.</summary>
    /// <param name="asset">The asset (loaded through <c>DataAssets</c>); the session follows its hot reloads.</param>
    /// <param name="startNode">The node to start at; null for <see cref="DialogueAsset.Start"/> (or the first node).</param>
    /// <param name="participants">Who takes part; null for nobody (speakers are then actor ids).</param>
    /// <param name="seed">Seeds the session's generator (<c>random()</c>).</param>
    /// <exception cref="InvalidOperationException">The runner has no <c>DataAssets</c>, or the asset isn't loaded.</exception>
    public DialogueSession Start(DataAsset<DialogueAsset> asset, string? startNode = null, DialogueParticipants? participants = null, int seed = 0)
    {
        if (_data == null) throw new InvalidOperationException("This DialogueRunner has no DataAssets: start from a DialogueAsset instead.");
        if (!_data.TryGet(asset, out var data)) throw new InvalidOperationException($"Dialogue asset {asset.Id} isn't loaded (yet): load it with DataAssets.LoadNow, or wait.");
        return StartSession(Compile(data), asset, startNode, participants, seed);
    }

    /// <summary>Starts a conversation on an asset made or held in code (it doesn't follow hot reloads). See <see cref="Start(DataAsset{DialogueAsset}, string?, DialogueParticipants?, int)"/>.</summary>
    public DialogueSession Start(DialogueAsset asset, string? startNode = null, DialogueParticipants? participants = null, int seed = 0)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return StartSession(Compile(asset), default, startNode, participants, seed);
    }

    private DialogueSession StartSession(DialogueGraph graph, DataAsset<DialogueAsset> handle, string? startNode, DialogueParticipants? participants, int seed)
    {
        var session = new DialogueSession(this, _nextId++, graph, handle, participants, seed);
        _sessions.Add(session);
        session.Begin(startNode);
        return session;
    }

    /// <summary>
    /// Creates a session at the place <paramref name="state"/> describes (from <see cref="DialogueSession.Capture"/>),
    /// without running any node or raising events: to load a saved conversation, or on a client that shows a
    /// conversation a server runs.
    /// </summary>
    public DialogueSession Resume(DialogueAsset asset, DialogueSessionState state, DialogueParticipants? participants = null) =>
        Resume(Compile(asset ?? throw new ArgumentNullException(nameof(asset))), default, state, participants);

    /// <summary>
    /// <see cref="Resume(DialogueAsset, DialogueSessionState, DialogueParticipants?)"/> on a loaded asset, following its hot reloads.
    /// </summary>
    /// <exception cref="InvalidOperationException">The runner has no <c>DataAssets</c>, or the asset isn't loaded.</exception>
    public DialogueSession Resume(DataAsset<DialogueAsset> asset, DialogueSessionState state, DialogueParticipants? participants = null)
    {
        if (_data == null || !_data.TryGet(asset, out var data)) throw new InvalidOperationException($"Dialogue asset {asset.Id} isn't loaded.");
        return Resume(Compile(data), asset, state, participants);
    }

    private DialogueSession Resume(DialogueGraph graph, DataAsset<DialogueAsset> handle, DialogueSessionState state, DialogueParticipants? participants)
    {
        ArgumentNullException.ThrowIfNull(state);
        var session = new DialogueSession(this, _nextId++, graph, handle, participants, 0);
        _sessions.Add(session);
        session.Apply(state);
        return session;
    }

    /// <summary>Stops every running session.</summary>
    public void StopAll()
    {
        for (var i = 0; i < _sessions.Count; i++) _sessions[i].Stop();
    }

    /// <summary>
    /// Once per frame (the plugin calls it in <see cref="Phase.First"/>): starts a new <see cref="Events"/> (last frame's
    /// stay readable through <see cref="ReadEvents"/> until the next call), drops sessions that ended, applies hot
    /// reloads of the sessions' assets, and refreshes shown text after a locale switch.
    /// </summary>
    public void Update()
    {
        NextFrame();
        _sessions.RemoveAll(static s => !s.IsActive);
        var localeChanged = Localizer != null && Localizer.Version != _localeVersion;
        if (localeChanged) _localeVersion = Localizer!.Version;
        foreach (var session in _sessions)
        {
            if (Config.FollowHotReload && _data != null && session.Handle.IsValid
                && _data.TryGet(session.Handle, out var now) && !ReferenceEquals(now, session.Asset))
                session.Reload(Compile(now));
            else if (localeChanged && session.IsActive) session.RefreshText();
        }
    }

    /// <summary>
    /// Clears every event the runner keeps, this frame's (<see cref="Events"/>) and last frame's, and the parameter
    /// buffers behind them. Cursors then see only events raised afterwards.
    /// </summary>
    public void ClearEvents()
    {
        _firstSequence += _eventCount;
        Array.Clear(_events, 0, _eventCount);
        _eventCount = _previousCount = 0;
        Array.Clear(_parameters, 0, _parameterCount);
        _parameterCount = 0;
        Array.Clear(_previousParameters, 0, _previousParameterCount);
        _previousParameterCount = 0;
    }

    /// <summary>Drops last frame's events and keeps this frame's as last frame's; swaps the parameter buffers.</summary>
    private void NextFrame()
    {
        Array.Clear(_events, 0, _previousCount);
        var current = _eventCount - _previousCount;
        Array.Copy(_events, _previousCount, _events, 0, current);
        Array.Clear(_events, current, _previousCount);
        _firstSequence += _previousCount;
        _eventCount = _previousCount = current;

        Array.Clear(_previousParameters, 0, _previousParameterCount); // nothing refers to it any more
        (_parameters, _previousParameters) = (_previousParameters, _parameters);
        _previousParameterCount = _parameterCount;
        _parameterCount = 0;
    }

    /// <summary>
    /// What shows a conversation to the player: <see cref="Present"/> calls it. The dialogue box puts itself here when nothing else
    /// did (<c>DialogueUiPlugin</c>); null on a server.
    /// </summary>
    public Action<DialogueSession>? Presenter { get; set; }

    /// <summary>Shows <paramref name="session"/> with the <see cref="Presenter"/>, so code without a screen can start conversations. False when there is none.</summary>
    public bool Present(DialogueSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (Presenter == null) return false;
        Presenter(session);
        return true;
    }

    /// <summary>A condition asked outside a conversation, ready to run; no expression when it doesn't parse.</summary>
    private readonly record struct Asked(DialogueExpression? Expression, DialogueValue[] Stack);

    private readonly Dictionary<string, Asked> _asked = new(StringComparer.Ordinal);
    private DialogueExpression.GameScope? _scope;

    /// <summary>
    /// Whether <paramref name="condition"/> holds in the game now, outside a conversation: <c>quest == 1 &amp;&amp; has("golden gear")</c>.
    /// So objects, screens and scripts can ask what conversations ask. A name without a prefix is a global variable, and one that
    /// was never set counts as 0. A mistake in it is logged once, and doesn't hold.
    /// </summary>
    /// <remarks>Each text is parsed once. Asking allocates nothing after that, so it can be asked every frame.</remarks>
    public bool Holds(string condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (!_asked.TryGetValue(condition, out var asked))
        {
            if (!DialogueExpression.TryParse(condition, DialogueExpressionKind.Value, out var parsed, out var problem))
                _log.LogError("The condition \"{Condition}\" can't be read: {Problem}", condition, problem);
            _asked[condition] = asked = new Asked(parsed, new DialogueValue[Math.Max(1, parsed?.MaxStack ?? 0)]);
        }
        if (asked.Expression == null) return false;
        _scope ??= new DialogueExpression.GameScope(this);
        if (Evaluator.Run(asked.Expression, _scope, asked.Stack, out var value, out var error)) return value.IsTruthy;
        _log.LogError("The condition \"{Condition}\" can't be worked out: {Problem}", condition, error);
        _asked[condition] = default; // once is enough
        return false;
    }

    /// <summary>Forgets the compiled form of <paramref name="asset"/>, after changing it in place; sessions already running keep the old one.</summary>
    public void Invalidate(DialogueAsset asset) => _graphs.Remove(asset);

    /// <summary>Checks <paramref name="asset"/> with this runner's functions, variables and localizer (see <see cref="DialogueValidator"/>).</summary>
    public IReadOnlyList<DialogueIssue> Validate(DialogueAsset asset) =>
        DialogueValidator.Validate(asset, new DialogueValidationOptions { Functions = Functions, Variables = Variables, Localizer = Localizer });

    internal DialogueGraph Compile(DialogueAsset asset)
    {
        if (_graphs.TryGetValue(asset, out var graph)) return graph;
        graph = new DialogueGraph(asset);
        foreach (var e in graph.Errors)
            _log.LogWarning("Dialogue: node {Node} {Field}: {Error} in '{Source}'", e.NodeId ?? "(variables)", e.Field, e.Error.Message, e.Source);
        _graphs.AddOrUpdate(asset, graph);
        return graph;
    }

    internal int ReserveParameters(int count, out DialogueValue[] buffer)
    {
        if (_parameterCount + count > _parameters.Length)
            _parameters = new DialogueValue[Math.Max(_parameters.Length * 2, _parameterCount + count)]; // old events keep the old buffer
        var start = _parameterCount;
        _parameterCount += count;
        buffer = _parameters;
        return start;
    }

    // parameters: the buffer ReserveParameters returned (or null), not the runner's current one, which a nested
    // session may have replaced while the parameters were evaluated.
    internal void Emit(DialogueEventKind kind, DialogueSession session, string? nodeId, string? name,
        DialogueValue[]? parameters, int start, int count, DialogueEndReason reason)
    {
        var e = new DialogueEvent(kind, session, nodeId, name, parameters, start, count, reason);
        if (_eventCount == _events.Length) Array.Resize(ref _events, _eventCount * 2);
        _events[_eventCount++] = e;
        if (!Config.RaiseToScripts || Scripts is not { Running: true } scripts || scripts.EntityCount == 0) return;
        var participants = session.Participants;
        for (var i = 0; i < participants.Count; i++)
        {
            var entity = participants[i].Entity;
            if (!entity.IsAlive) continue;
            var repeat = false;
            for (var j = 0; j < i && !repeat; j++) repeat = participants[j].Entity == entity;
            if (!repeat) scripts.Raise(entity, in e);
        }
    }

    internal void Report(DialogueSession session, string message) =>
        _log.LogWarning("Dialogue session {Id} at {Node}: {Message}", session.Id, session.NodeId, message);
}

/// <summary>
/// Adds dialogue: the <see cref="DialogueRunner"/>, <see cref="DialogueVariables"/> and <see cref="DialogueFunctions"/>
/// resources, and the update in <see cref="Phase.First"/>. Opt-in and headless (servers can run conversations). Add
/// <c>LocalizationPlugin</c> for localized lines; scripts receive events when the app has scripts.
/// </summary>
/// <remarks>
/// A game can put its own <see cref="DialogueVariables"/> or <see cref="DialogueFunctions"/> in <c>app.Resources</c>
/// before adding the plugin; the plugin then uses them.
/// </remarks>
public sealed class DialoguePlugin : IPlugin
{
    private readonly DialogueConfig? _config; // null: the project's

    /// <summary>Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public DialoguePlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for the project's, else the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its documented range.</exception>
    public DialoguePlugin(DialogueConfig? config)
    {
        _config = config?.Copy();
        _config?.Validate();
    }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<DialogueRunner>()) throw new InvalidOperationException("DialoguePlugin was already added.");
        var config = ProjectPackages.Settings(app, _config, static () => new DialogueConfig());
        config.Validate();
        var variables = app.Resources.GetOrInsert(() => new DialogueVariables());
        var functions = app.Resources.GetOrInsert(() => new DialogueFunctions());
        app.Resources.TryGet<DataAssets>(out var data);
        var runner = app.Resources.Insert(new DialogueRunner(variables, functions, config, data, app.CreateLogger<DialogueRunner>()));
        app.AddSystem(Phase.First, new DialogueUpdateSystem(runner, app.Resources), config.UpdateOrder);
    }
}

/// <summary>Finds the localizer and the script runner, then updates the runner once per frame.</summary>
internal sealed class DialogueUpdateSystem(DialogueRunner runner, Resources resources) : GameSystem
{
    protected override void OnUpdate()
    {
        if (runner.Localizer == null && resources.TryGet<Localizer>(out var localizer)) runner.Localizer = localizer;
        if (runner.Scripts == null && resources.TryGet<ScriptRunner>(out var scripts)) runner.Scripts = scripts;
        runner.Update();
    }
}
