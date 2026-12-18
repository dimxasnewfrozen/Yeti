using System.Globalization;
using System.Text;
using Yeti.Assets;

namespace Yeti.Dialogue;

/// <summary>What a conversation is waiting for.</summary>
public enum DialogueState
{
    /// <summary>A line is shown (<see cref="DialogueSession.Line"/>); <see cref="DialogueSession.Advance"/> goes on.</summary>
    Line,

    /// <summary>Choices are offered (<see cref="DialogueSession.Choices"/>); <see cref="DialogueSession.Choose"/> picks one.</summary>
    Choices,

    /// <summary>An event node with <see cref="DialogueNode.Wait"/> raised its event; <see cref="DialogueSession.Advance"/> goes on when the game is done.</summary>
    Waiting,

    /// <summary>The conversation is over (<see cref="DialogueSession.EndReason"/> says why).</summary>
    Ended,
}

/// <summary>Why a conversation ended.</summary>
public enum DialogueEndReason
{
    /// <summary>It hasn't ended.</summary>
    None,

    /// <summary>It reached an End node, or a node with no next node.</summary>
    Finished,

    /// <summary><see cref="DialogueSession.Stop"/> was called.</summary>
    Stopped,

    /// <summary>It hit a target that names no node, looped without waiting, or lost its node to a hot reload (<see cref="DialogueSession.LastError"/>).</summary>
    Error,
}

/// <summary>Who takes part in a conversation: role names the asset uses (<c>player</c>, <c>npc</c>) mapped to actor ids (whose actor variables they use) and entities (whose scripts get the events).</summary>
/// <param name="Role">The role name, as the asset writes it in <see cref="DialogueNode.Speaker"/> and <c>role.variable</c>.</param>
/// <param name="Actor">The actor id: the key of the actor's variables in <see cref="DialogueVariables"/>.</param>
/// <param name="Entity">The entity, or the null entity.</param>
public readonly record struct DialogueParticipant(string Role, string Actor, Entity Entity);

/// <summary>The participants of a conversation (see <see cref="DialogueParticipant"/>). Build one per conversation.</summary>
/// <remarks><code>new DialogueParticipants().Add("player", "hero", hero).Add("npc", "robot", robot)</code></remarks>
public sealed class DialogueParticipants
{
    private DialogueParticipant[] _items = new DialogueParticipant[2];

    /// <summary>How many there are.</summary>
    public int Count { get; private set; }

    /// <summary>The participant at <paramref name="index"/>.</summary>
    public DialogueParticipant this[int index] =>
        (uint)index < (uint)Count ? _items[index] : throw new ArgumentOutOfRangeException(nameof(index));

    /// <summary>Adds a participant; <paramref name="actor"/> defaults to the role. Returns this, to chain.</summary>
    /// <exception cref="ArgumentException">The role is empty or already taken.</exception>
    public DialogueParticipants Add(string role, string? actor = null, Entity entity = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(role);
        for (var i = 0; i < Count; i++)
            if (_items[i].Role == role) throw new ArgumentException($"The role '{role}' is already taken.", nameof(role));
        if (Count == _items.Length) Array.Resize(ref _items, Count * 2);
        _items[Count++] = new DialogueParticipant(role, string.IsNullOrEmpty(actor) ? role : actor, entity);
        return this;
    }

    /// <summary>The participant whose role is <paramref name="name"/>, else whose actor id is.</summary>
    public bool TryFind(string? name, out DialogueParticipant participant)
    {
        participant = default;
        if (string.IsNullOrEmpty(name)) return false;
        for (var i = 0; i < Count; i++)
            if (_items[i].Role == name) { participant = _items[i]; return true; }
        for (var i = 0; i < Count; i++)
            if (_items[i].Actor == name) { participant = _items[i]; return true; }
        return false;
    }
}

/// <summary>
/// The line a conversation shows. <see cref="Text"/> is resolved: the localized string of <see cref="Key"/> when the
/// <c>Localizer</c> has it, else the node's text, with <c>{variable}</c> placeholders filled. Rich text markup is kept.
/// </summary>
/// <param name="NodeId">The node the line comes from.</param>
/// <param name="Speaker">The speaker as written: a role or an actor id; null for none (narration).</param>
/// <param name="Actor">The speaker's actor id (from the participants, else <see cref="Speaker"/>).</param>
/// <param name="Entity">The speaker's entity, if a participant has one.</param>
/// <param name="Text">The text to show.</param>
/// <param name="Key">The localization key, if any.</param>
/// <param name="Audio">The audio clip path, for the game to play.</param>
/// <param name="Portrait">The portrait hint, as written.</param>
/// <param name="Animation">The animation hint, as written.</param>
public readonly record struct DialogueLine(string NodeId, string? Speaker, string? Actor, Entity Entity, string Text, string? Key,
    string? Audio, string? Portrait, string? Animation);

/// <summary>A choice a conversation offers.</summary>
/// <param name="Option">The option's index in its node's <see cref="DialogueNode.Options"/>.</param>
/// <param name="Text">The resolved text (as <see cref="DialogueLine.Text"/>).</param>
/// <param name="Key">The localization key, if any.</param>
/// <param name="IsAvailable">False for an option shown although its condition fails (<see cref="DialogueOption.ShowUnavailable"/>); it can't be chosen.</param>
public readonly record struct DialogueChoice(int Option, string Text, string? Key, bool IsAvailable);

/// <summary>
/// Where a conversation is, as plain data (JSON-friendly): for saving a conversation, or for a server to send to the
/// client that shows it. <see cref="DialogueRunner.Resume(DialogueAsset, DialogueSessionState, DialogueParticipants?)"/>
/// puts a session there without running anything.
/// </summary>
public sealed class DialogueSessionState
{
    /// <summary>The current node.</summary>
    public string? Node;

    /// <summary>The state at that node.</summary>
    public DialogueState State;

    /// <summary>The node whose line is shown (the current line, a choice's prompt, or the line before the choices).</summary>
    public string? LineNode;

    /// <summary>In <see cref="DialogueState.Choices"/>: the offered options' indices, in order.</summary>
    public int[]? Options;

    /// <summary>In <see cref="DialogueState.Choices"/>: which of <see cref="Options"/> are available (same order).</summary>
    public bool[]? Available;

    /// <summary>The conversation-local variables.</summary>
    public Dictionary<string, DialogueValue>? Locals;

    /// <summary>How many times each node was entered.</summary>
    public Dictionary<string, int>? Visits;

    /// <summary>The random generator's state.</summary>
    public uint Random;
}

/// <summary>
/// One running conversation, started by <see cref="DialogueRunner.Start(DataAsset{DialogueAsset}, string?, DialogueParticipants?, int)"/>.
/// It waits at lines (<see cref="Advance"/>), choices (<see cref="Choose"/>) and waiting events, and runs everything in
/// between at once. Several can run side by side (barks next to a main conversation); each has its own local
/// variables and random generator, so a conversation driven by the same calls always goes the same way.
/// </summary>
/// <remarks>
/// <para>Calls return false instead of throwing when they don't fit the state (<see cref="Advance"/> while choosing,
/// <see cref="Choose"/> an unavailable option, anything after the end), so input handling can call them freely.</para>
/// <para>Expression errors (a type error, an unknown function) don't stop a conversation: a failing condition is false,
/// a failing assignment is skipped, and the message is in <see cref="LastError"/> and the log. A target that names no
/// node, or <see cref="DialogueConfig.MaxStepsPerAdvance"/> steps without waiting, ends it with
/// <see cref="DialogueEndReason.Error"/>.</para>
/// </remarks>
public sealed class DialogueSession : IDialogueScope
{
    private readonly DialogueRunner _runner;
    private readonly Dictionary<string, DialogueValue> _locals = new(StringComparer.Ordinal);
    private DialogueGraph _graph;
    private int[] _visits;
    private DialogueValue[] _stack;
    private DialogueChoice[] _choices = new DialogueChoice[4];
    private int _choiceCount;
    private DialogueLine _line;
    private int _lineNode = -1;
    private int _current = -1;
    private int _textVersion = -1;
    private uint _random;
    private bool _running;

    internal DialogueSession(DialogueRunner runner, int id, DialogueGraph graph, DataAsset<DialogueAsset> handle, DialogueParticipants? participants, int seed)
    {
        _runner = runner;
        Id = id;
        _graph = graph;
        Handle = handle;
        Participants = participants ?? new DialogueParticipants();
        _visits = new int[graph.Nodes.Length];
        _stack = new DialogueValue[Math.Max(8, graph.MaxStack)];
        _random = Mix((uint)seed);
        _line = new DialogueLine("", null, null, default, "", null, null, null, null);
    }

    /// <summary>A number unique among the runner's sessions, in start order.</summary>
    public int Id { get; }

    /// <summary>The asset the session runs (the current version, after hot reloads).</summary>
    public DialogueAsset Asset => _graph.Asset;

    /// <summary>The asset handle it was started with (followed across hot reloads), or invalid for an asset started directly.</summary>
    public DataAsset<DialogueAsset> Handle { get; }

    /// <summary>Who takes part.</summary>
    public DialogueParticipants Participants { get; }

    /// <summary>Game data to tell sessions apart (a bark, the main conversation); the dialogue package never reads it.</summary>
    public object? Tag { get; set; }

    /// <summary>What the conversation waits for.</summary>
    public DialogueState State { get; private set; } = DialogueState.Line;

    /// <summary>Whether it hasn't ended.</summary>
    public bool IsActive => State != DialogueState.Ended;

    /// <summary>Why it ended, or <see cref="DialogueEndReason.None"/>.</summary>
    public DialogueEndReason EndReason { get; private set; }

    /// <summary>The last expression or graph error, or null.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Grows whenever what the session shows changes: a new line or choices, a hot reload, a locale switch. UIs compare it
    /// to know when to rebuild.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>The current node's id (the last one, once ended).</summary>
    public string? NodeId => (uint)_current < (uint)_graph.Nodes.Length ? _graph.Nodes[_current].Id : null;

    /// <summary>
    /// The line shown: in <see cref="DialogueState.Line"/> the current line; in <see cref="DialogueState.Choices"/> the
    /// choice node's prompt if it has text, else the line before the choices; otherwise the last line shown. Empty
    /// (no node id) before any line.
    /// </summary>
    public ref readonly DialogueLine Line
    {
        get
        {
            RefreshIfLocaleChanged();
            return ref _line;
        }
    }

    /// <summary>The choices offered in <see cref="DialogueState.Choices"/> (empty otherwise). Valid until the session moves on.</summary>
    public ReadOnlySpan<DialogueChoice> Choices
    {
        get
        {
            RefreshIfLocaleChanged();
            return State == DialogueState.Choices ? _choices.AsSpan(0, _choiceCount) : default;
        }
    }

    /// <summary>The name of the event a <see cref="DialogueState.Waiting"/> session waits on, else null.</summary>
    public string? WaitingEvent => State == DialogueState.Waiting && (uint)_current < (uint)Asset.Nodes!.Length ? Asset.Nodes[_current].Event : null;

    /// <summary>Goes on from a line or a waiting event. False (nothing happens) in any other state.</summary>
    public bool Advance()
    {
        if (_running || State is not (DialogueState.Line or DialogueState.Waiting) || _current < 0) return false;
        RunFrom(_graph.Nodes[_current].Next, _graph.Nodes[_current].NextName);
        return true;
    }

    /// <summary>Picks <see cref="Choices"/>[<paramref name="index"/>]: runs its assignments and goes to its target. False if not choosing, out of range or unavailable.</summary>
    public bool Choose(int index)
    {
        if (_running || State != DialogueState.Choices || (uint)index >= (uint)_choiceCount || !_choices[index].IsAvailable) return false;
        ref readonly var node = ref _graph.Nodes[_current];
        ref readonly var option = ref node.Options[_choices[index].Option];
        if (option.Set != null) Execute(option.Set);
        if (option.TargetName == null) RunFrom(node.Next, node.NextName);
        else RunFrom(option.Target, option.TargetName);
        return true;
    }

    /// <summary>Ends the conversation now (<see cref="DialogueEndReason.Stopped"/>). False if it had ended.</summary>
    public bool Stop()
    {
        if (State == DialogueState.Ended) return false;
        End(DialogueEndReason.Stopped);
        return true;
    }

    /// <summary>A conversation-local variable, or its declared default, or none.</summary>
    public DialogueValue GetLocal(string name) =>
        _locals.TryGetValue(name, out var v) ? v : _graph.LocalDefaults.TryGetValue(name, out v) ? v : DialogueValue.None;

    /// <summary>Sets a conversation-local variable (none removes it).</summary>
    public void SetLocal(string name, DialogueValue value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (value.IsNone) _locals.Remove(name);
        else _locals[name] = value;
    }

    /// <summary>The conversation-local variables that are set.</summary>
    public IReadOnlyDictionary<string, DialogueValue> Locals => _locals;

    /// <summary>How many times this conversation entered the node <paramref name="nodeId"/> (0 for an unknown id).</summary>
    public int Visits(string nodeId) => _graph.Index.TryGetValue(nodeId, out var i) ? _visits[i] : 0;

    /// <summary>
    /// Evaluates <paramref name="expression"/> in this conversation (its locals, participants and speaker). Parse it with
    /// <see cref="DialogueExpression.Parse"/>; unprefixed names are conversation-local there.
    /// </summary>
    /// <exception cref="DialogueEvaluationException">The expression failed.</exception>
    public DialogueValue Evaluate(DialogueExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (_stack.Length < expression.MaxStack) _stack = new DialogueValue[expression.MaxStack];
        return Evaluator.Run(expression, this, _stack, out var value, out var error) ? value : throw new DialogueEvaluationException(error!);
    }

    /// <summary>The next int from <paramref name="min"/> to <paramref name="max"/> inclusive from this conversation's generator (xorshift, seeded at start).</summary>
    public int NextRandom(int min, int max)
    {
        if (max < min) (min, max) = (max, min);
        _random ^= _random << 13;
        _random ^= _random >> 17;
        _random ^= _random << 5;
        var range = (ulong)((long)max - min + 1);
        return (int)(min + (long)(_random % range));
    }

    /// <summary>Where the conversation is, as data (see <see cref="DialogueSessionState"/>).</summary>
    public DialogueSessionState Capture()
    {
        var state = new DialogueSessionState
        {
            Node = NodeId,
            State = State,
            LineNode = (uint)_lineNode < (uint)_graph.Nodes.Length ? _graph.Nodes[_lineNode].Id : null,
            Locals = new Dictionary<string, DialogueValue>(_locals, StringComparer.Ordinal),
            Visits = new Dictionary<string, int>(StringComparer.Ordinal),
            Random = _random,
        };
        for (var i = 0; i < _visits.Length; i++)
            if (_visits[i] > 0 && _graph.Nodes[i].Id.Length > 0) state.Visits[_graph.Nodes[i].Id] = _visits[i];
        if (State == DialogueState.Choices)
        {
            state.Options = new int[_choiceCount];
            state.Available = new bool[_choiceCount];
            for (var i = 0; i < _choiceCount; i++)
            {
                state.Options[i] = _choices[i].Option;
                state.Available[i] = _choices[i].IsAvailable;
            }
        }
        return state;
    }

    // ================================================================ running

    internal void Begin(string? startNode)
    {
        if (startNode == null) RunFrom(_graph.Start, Asset.Start);
        else RunFrom(_graph.Resolve(startNode), startNode);
    }

    /// <summary>
    /// Moves the session to where <paramref name="state"/> (from <see cref="Capture"/>) says, without running any node or
    /// raising events: a client showing a conversation its server runs applies each state the server sends to one
    /// mirror session (its <see cref="Version"/> grows, so a dialogue box redraws).
    /// </summary>
    public void Apply(DialogueSessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _locals.Clear();
        if (state.Locals != null)
            foreach (var (k, v) in state.Locals)
                if (!v.IsNone) _locals[k] = v;
        Array.Clear(_visits);
        if (state.Visits != null)
            foreach (var (k, v) in state.Visits)
                if (_graph.Index.TryGetValue(k, out var i)) _visits[i] = v;
        _random = state.Random != 0 ? state.Random : _random;
        _current = _graph.Resolve(state.Node);
        if (state.State == DialogueState.Ended || _current < 0)
        {
            State = DialogueState.Ended;
            EndReason = state.State == DialogueState.Ended ? DialogueEndReason.Finished : DialogueEndReason.Error;
            if (_current < 0 && state.State != DialogueState.Ended) LastError = $"Apply: no node '{state.Node}'.";
            _choiceCount = 0;
            Version++;
            return;
        }
        _lineNode = _graph.Resolve(state.LineNode);
        State = state.State;
        _choiceCount = 0;
        if (State == DialogueState.Choices && state.Options != null)
        {
            var options = _graph.Nodes[_current].Options;
            for (var i = 0; i < state.Options.Length; i++)
                if ((uint)state.Options[i] < (uint)options.Length)
                    AddChoice(state.Options[i], state.Available == null || i >= state.Available.Length || state.Available[i]);
        }
        BuildLine();
        Version++;
    }

    /// <summary>Follows a new version of the asset (hot reload): keeps the current node by id and re-reads what it shows.</summary>
    internal void Reload(DialogueGraph graph)
    {
        var id = NodeId;
        var lineId = (uint)_lineNode < (uint)_graph.Nodes.Length ? _graph.Nodes[_lineNode].Id : null;
        var visits = new int[graph.Nodes.Length];
        for (var i = 0; i < _visits.Length; i++)
            if (_visits[i] > 0 && graph.Index.TryGetValue(_graph.Nodes[i].Id, out var j)) visits[j] = _visits[i];
        _graph = graph;
        _visits = visits;
        if (_stack.Length < graph.MaxStack) _stack = new DialogueValue[graph.MaxStack];
        if (State == DialogueState.Ended) return;
        _current = graph.Resolve(id);
        if (_current < 0)
        {
            Fail($"A reload of the dialogue removed the current node '{id}'.");
            return;
        }
        _lineNode = graph.Resolve(lineId);
        ref readonly var node = ref graph.Nodes[_current];
        var expected = State switch { DialogueState.Line => DialogueNodeKind.Line, DialogueState.Choices => DialogueNodeKind.Choice, _ => DialogueNodeKind.Event };
        if (node.Kind != expected)
        {
            // The node changed kind: run it as it is now.
            _visits[_current]--;
            RunFrom(_current, id);
            return;
        }
        if (State == DialogueState.Choices)
        {
            // Options may have been added or edited: offer them again (conditions re-evaluated).
            BuildChoices(in node);
            if (!HasAvailableChoice())
            {
                RunFrom(node.Next, node.NextName);
                return;
            }
        }
        BuildLine();
        Version++;
    }

    /// <summary>Re-resolves the shown text after a locale switch or a string table reload.</summary>
    internal void RefreshText()
    {
        if (State == DialogueState.Ended && _lineNode < 0) return;
        _textVersion = _runner.Localizer?.Version ?? 0;
        BuildLine();
        for (var i = 0; i < _choiceCount; i++)
        {
            ref readonly var o = ref Asset.Nodes![_current].Options![_choices[i].Option];
            _choices[i] = _choices[i] with { Text = ResolveText(o.Text, o.Key) };
        }
        Version++;
    }

    private void RefreshIfLocaleChanged()
    {
        var loc = _runner.Localizer;
        if (loc != null && loc.Version != _textVersion && _textVersion >= 0 && !_running) RefreshText();
    }

    private void RunFrom(int index, string? name)
    {
        _running = true;
        _choiceCount = 0;
        try
        {
            var steps = 0;
            var max = _runner.Config.MaxStepsPerAdvance;
            while (true)
            {
                if (index == DialogueGraph.None)
                {
                    End(DialogueEndReason.Finished);
                    return;
                }
                if (index == DialogueGraph.Dangling)
                {
                    Fail($"No node '{name}' (from '{NodeId ?? "the start"}').");
                    return;
                }
                if (++steps > max)
                {
                    Fail($"{max} steps without a line, choice or waiting event at '{NodeId}': a loop?");
                    return;
                }
                _current = index;
                _visits[index]++;
                ref readonly var node = ref _graph.Nodes[index];
                switch (node.Kind)
                {
                    case DialogueNodeKind.Line:
                        _lineNode = index;
                        _choiceCount = 0;
                        State = DialogueState.Line;
                        BuildLine();
                        Version++;
                        _runner.Emit(DialogueEventKind.LineShown, this, node.Id, null, null, 0, 0, DialogueEndReason.None);
                        return;
                    case DialogueNodeKind.Choice:
                        BuildChoices(in node);
                        if (!HasAvailableChoice())
                        {
                            (index, name) = (node.Next, node.NextName);
                            continue;
                        }
                        if (HasPrompt(index)) _lineNode = index;
                        State = DialogueState.Choices;
                        BuildLine();
                        Version++;
                        _runner.Emit(DialogueEventKind.ChoicesShown, this, node.Id, null, null, 0, 0, DialogueEndReason.None);
                        return;
                    case DialogueNodeKind.Branch:
                        (index, name) = (node.Next, node.NextName);
                        foreach (ref readonly var c in node.Cases.AsSpan())
                            if (!c.ConditionBroken && (c.Condition == null || Condition(c.Condition)))
                            {
                                (index, name) = (c.Target, c.TargetName);
                                break;
                            }
                        continue;
                    case DialogueNodeKind.Event:
                    {
                        var count = node.Parameters.Length;
                        // The buffer is the one reserved here: a function below may start another session whose events grow the runner's.
                        var start = _runner.ReserveParameters(count, out var buffer);
                        for (var p = 0; p < count; p++)
                        {
                            var e = node.Parameters[p];
                            buffer[start + p] = e != null && Value(e, out var v) ? v : DialogueValue.None;
                        }
                        var wait = Asset.Nodes![index].Wait;
                        if (wait) State = DialogueState.Waiting;
                        _runner.Emit(DialogueEventKind.Event, this, node.Id, Asset.Nodes[index].Event, buffer, start, count, DialogueEndReason.None);
                        if (State == DialogueState.Ended) return; // a handler stopped it
                        if (wait)
                        {
                            Version++;
                            return;
                        }
                        (index, name) = (node.Next, node.NextName);
                        continue;
                    }
                    case DialogueNodeKind.SetVariable:
                        if (node.Set != null) Execute(node.Set);
                        (index, name) = (node.Next, node.NextName);
                        continue;
                    case DialogueNodeKind.Jump:
                        (index, name) = (node.Next, node.NextName);
                        continue;
                    default:
                        End(DialogueEndReason.Finished);
                        return;
                }
            }
        }
        finally
        {
            _running = false;
        }
    }

    private bool HasPrompt(int index)
    {
        ref readonly var n = ref Asset.Nodes![index];
        return !string.IsNullOrEmpty(n.Text) || !string.IsNullOrEmpty(n.Key);
    }

    private bool HasAvailableChoice()
    {
        for (var i = 0; i < _choiceCount; i++)
            if (_choices[i].IsAvailable) return true;
        return false;
    }

    private void BuildChoices(in DialogueGraph.Node node)
    {
        _choiceCount = 0;
        for (var i = 0; i < node.Options.Length; i++)
        {
            ref readonly var o = ref node.Options[i];
            var available = !o.ConditionBroken && (o.Condition == null || Condition(o.Condition));
            if (available || Asset.Nodes![_current].Options![i].ShowUnavailable) AddChoice(i, available);
        }
    }

    private void AddChoice(int option, bool available)
    {
        ref readonly var o = ref Asset.Nodes![_current].Options![option];
        if (_choiceCount == _choices.Length) Array.Resize(ref _choices, _choiceCount * 2);
        _choices[_choiceCount++] = new DialogueChoice(option, ResolveText(o.Text, o.Key), o.Key, available);
    }

    private void BuildLine()
    {
        _textVersion = _runner.Localizer?.Version ?? 0;
        if ((uint)_lineNode >= (uint)Asset.Nodes!.Length) return;
        ref readonly var n = ref Asset.Nodes[_lineNode];
        string? actor = n.Speaker;
        Entity entity = default;
        if (Participants.TryFind(n.Speaker, out var p))
        {
            actor = p.Actor;
            entity = p.Entity;
        }
        // The speaker first, so the line's own {speaker.x} placeholders mean this line's speaker.
        _line = new DialogueLine(n.Id ?? "", n.Speaker, actor, entity, "", n.Key, n.Audio, n.Portrait, n.Animation);
        _line = _line with { Text = ResolveText(n.Text, n.Key) };
    }

    private void End(DialogueEndReason reason)
    {
        State = DialogueState.Ended;
        EndReason = reason;
        _choiceCount = 0;
        Version++;
        _runner.Emit(DialogueEventKind.Ended, this, NodeId, null, null, 0, 0, reason);
    }

    private void Fail(string message)
    {
        LastError = message;
        _runner.Report(this, message);
        End(DialogueEndReason.Error);
    }

    private bool Condition(DialogueExpression e) => Value(e, out var v) && v.IsTruthy;

    private bool Value(DialogueExpression e, out DialogueValue value)
    {
        if (Evaluator.Run(e, this, _stack, out value, out var error)) return true;
        LastError = error;
        _runner.Report(this, error!);
        return false;
    }

    private void Execute(DialogueExpression e) => Value(e, out _);

    // ================================================================ text

    private string ResolveText(string? text, string? key)
    {
        var loc = _runner.Localizer;
        string s;
        if (!string.IsNullOrEmpty(key) && loc != null && loc.TryGet(key, out var localized)) s = localized;
        else s = text ?? key ?? "";
        return s.Contains('{') ? Interpolate(s) : s;
    }

    /// <summary>Fills <c>{variable}</c> placeholders (<c>{{</c> and <c>}}</c> are braces); anything else in braces stays as written.</summary>
    private string Interpolate(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        var culture = _runner.Localizer?.Culture ?? CultureInfo.InvariantCulture;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '{' && i + 1 < s.Length && s[i + 1] == '{') { sb.Append('{'); i++; continue; }
            if (c == '}' && i + 1 < s.Length && s[i + 1] == '}') { sb.Append('}'); i++; continue; }
            var close = c == '{' ? s.IndexOf('}', i + 1) : -1;
            if (close < 0 || !TryPlaceholder(s.AsSpan(i + 1, close - i - 1), out var value))
            {
                sb.Append(c);
                continue;
            }
            sb.Append(value.ToString(culture));
            i = close;
        }
        return sb.ToString();
    }

    private bool TryPlaceholder(ReadOnlySpan<char> inner, out DialogueValue value)
    {
        value = default;
        inner = inner.Trim();
        var dot = inner.IndexOf('.');
        var prefix = dot < 0 ? null : inner[..dot].ToString();
        var name = (dot < 0 ? inner : inner[(dot + 1)..]).ToString();
        if (!DialogueFunctions.IsIdentifier(name) || prefix != null && !DialogueFunctions.IsIdentifier(prefix)) return false;
        if (_graph.Resolver(prefix, name, out var v) != null) return false;
        return ((IDialogueScope)this).Read(in v, out value, out _);
    }

    // ================================================================ variables (IDialogueScope)

    DialogueFunctions? IDialogueScope.Functions => _runner.Functions;
    DialogueSession? IDialogueScope.Session => this;

    bool IDialogueScope.Read(in DialogueVariableRef v, out DialogueValue value, out string? error)
    {
        error = null;
        switch (v.Scope)
        {
            case DialogueVariableScope.Conversation:
                value = GetLocal(v.Name);
                return true;
            case DialogueVariableScope.Global:
                if (!_runner.Variables.TryGetGlobal(v.Name, out value) && !_graph.GlobalDefaults.TryGetValue(v.Name, out value))
                    value = DialogueValue.None;
                return true;
            default:
                if (!TryOwner(v.Owner!, out var actor, out error))
                {
                    value = default;
                    return false;
                }
                if (!_runner.Variables.TryGetActor(actor, v.Name, out value) && !_graph.ActorDefaults.TryGetValue(v.Name, out value))
                    value = DialogueValue.None;
                return true;
        }
    }

    bool IDialogueScope.Write(in DialogueVariableRef v, DialogueValue value, out string? error)
    {
        error = null;
        switch (v.Scope)
        {
            case DialogueVariableScope.Conversation:
                SetLocal(v.Name, value);
                return true;
            case DialogueVariableScope.Global:
                _runner.Variables.SetGlobal(v.Name, value);
                return true;
            default:
                if (!TryOwner(v.Owner!, out var actor, out error)) return false;
                _runner.Variables.SetActor(actor, v.Name, value);
                return true;
        }
    }

    /// <summary>The actor a prefix means: <c>speaker</c> is the current line's speaker, a role its participant's actor, anything else an actor id.</summary>
    private bool TryOwner(string owner, out string actor, out string? error)
    {
        error = null;
        if (owner == "speaker")
        {
            actor = _line.Actor ?? "";
            if (actor.Length > 0) return true;
            error = "'speaker' has no actor here: no line with a speaker has been shown yet.";
            return false;
        }
        actor = Participants.TryFind(owner, out var p) ? p.Actor : owner;
        return true;
    }

    private static uint Mix(uint seed)
    {
        // SplitMix-style scramble, never zero (xorshift's dead state).
        var z = seed + 0x9E3779B9u;
        z = (z ^ (z >> 16)) * 0x85EBCA6Bu;
        z = (z ^ (z >> 13)) * 0xC2B2AE35u;
        z ^= z >> 16;
        return z == 0 ? 0x6D2B79F5u : z;
    }
}
