using System.Text;
using System.Text.Json;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Dialogue;

/// <summary>What a <see cref="DialogueNode"/> does.</summary>
public enum DialogueNodeKind
{
    /// <summary>A line someone says: <see cref="DialogueNode.Speaker"/>, <see cref="DialogueNode.Text"/> or <see cref="DialogueNode.Key"/>. Waits for <see cref="DialogueSession.Advance"/>, then goes to <see cref="DialogueNode.Next"/>.</summary>
    Line,

    /// <summary>A choice between <see cref="DialogueNode.Options"/>. Waits for <see cref="DialogueSession.Choose"/>.</summary>
    Choice,

    /// <summary>Goes to the target of the first of <see cref="DialogueNode.Cases"/> whose condition holds, else to <see cref="DialogueNode.Next"/>.</summary>
    Branch,

    /// <summary>Raises <see cref="DialogueNode.Event"/> with <see cref="DialogueNode.Parameters"/> to game code, then goes on (or waits, with <see cref="DialogueNode.Wait"/>).</summary>
    Event,

    /// <summary>Runs the assignments in <see cref="DialogueNode.Set"/>, then goes to <see cref="DialogueNode.Next"/>.</summary>
    SetVariable,

    /// <summary>Goes to <see cref="DialogueNode.Next"/>.</summary>
    Jump,

    /// <summary>Ends the conversation.</summary>
    End,
}

/// <summary>Where a dialogue variable lives.</summary>
public enum DialogueVariableScope
{
    /// <summary>Local to one conversation (one <see cref="DialogueSession"/>); written <c>local.name</c>. Gone when it ends.</summary>
    Conversation,

    /// <summary>Per actor (a speaker or entity id); written <c>speaker.name</c>, <c>role.name</c> or <c>actorId.name</c>.</summary>
    Actor,

    /// <summary>Game-wide (quest-like flags); written <c>global.name</c>. Saved with <see cref="DialogueVariables.Capture"/>.</summary>
    Global,
}

/// <summary>A variable declared by a <see cref="DialogueAsset"/>: its scope, default and a note for writers.</summary>
public struct DialogueVariable
{
    /// <summary>The name, without a scope prefix (<c>met_robot</c>).</summary>
    public string? Name;

    /// <summary>Where it lives. An unprefixed name in this asset's expressions means this scope.</summary>
    public DialogueVariableScope Scope;

    /// <summary>The value read while it is unset, as a literal: <c>false</c>, <c>0</c>, <c>1.5</c>, <c>"none"</c>. Null: unset reads as none.</summary>
    public string? Default;

    /// <summary>A note for writers (shown in the editor).</summary>
    public string? Description;
}

/// <summary>One option of a <see cref="DialogueNodeKind.Choice"/> node.</summary>
public struct DialogueOption
{
    /// <summary>The option's text (rich text markup allowed).</summary>
    public string? Text;

    /// <summary>A localization key; when the <c>Localizer</c> has it, its string replaces <see cref="Text"/>.</summary>
    public string? Key;

    /// <summary>An expression that must hold for the option to be offered; null or empty: always.</summary>
    public string? Condition;

    /// <summary>Assignments run when the option is chosen (<c>global.helped = true; gold -= 5</c>).</summary>
    public string? Set;

    /// <summary>The node to go to when chosen; null goes to the choice node's <see cref="DialogueNode.Next"/>, or ends.</summary>
    public string? Target;

    /// <summary>Offer the option even when its condition fails, as unavailable (<see cref="DialogueChoice.IsAvailable"/> false), so the game can show it greyed out.</summary>
    public bool ShowUnavailable;
}

/// <summary>One case of a <see cref="DialogueNodeKind.Branch"/> node.</summary>
public struct DialogueCase
{
    /// <summary>The condition; null or empty always holds.</summary>
    public string? Condition;

    /// <summary>The node to go to when it holds.</summary>
    public string? Target;
}

/// <summary>
/// One node of a <see cref="DialogueAsset"/>. One struct for every kind: each kind uses the fields its
/// <see cref="DialogueNodeKind"/> names and ignores the rest.
/// </summary>
public struct DialogueNode
{
    /// <summary>The node's id, unique in the asset; other nodes name it as their target.</summary>
    public string? Id;

    /// <summary>What it does.</summary>
    public DialogueNodeKind Kind;

    /// <summary>Line (and a choice's prompt): who speaks, a role of the conversation (<c>npc</c>) or an actor id. Plain data for the game.</summary>
    public string? Speaker;

    /// <summary>Line (and a choice's prompt): the text, rich text markup allowed; <c>{name}</c> shows a variable's value.</summary>
    public string? Text;

    /// <summary>Line (and a choice's prompt): a localization key; when the <c>Localizer</c> has it, its string replaces <see cref="Text"/>.</summary>
    public string? Key;

    /// <summary>Line: an audio clip path for the game to play (voice-over). Not loaded by the dialogue package.</summary>
    [AssetPath] public string? Audio;

    /// <summary>Line: a portrait hint for the game (an expression name, an image path), as written.</summary>
    public string? Portrait;

    /// <summary>Line: an animation hint for the game (a clip or gesture name), as written.</summary>
    public string? Animation;

    /// <summary>Choice: the options, in order.</summary>
    public DialogueOption[]? Options;

    /// <summary>Branch: the cases, tried in order.</summary>
    public DialogueCase[]? Cases;

    /// <summary>Event: the event's name, raised to game code.</summary>
    public string? Event;

    /// <summary>Event: parameters, each an expression evaluated when the event is raised.</summary>
    public string[]? Parameters;

    /// <summary>Event: wait for <see cref="DialogueSession.Advance"/> before going on (a cutscene, a trade window).</summary>
    public bool Wait;

    /// <summary>SetVariable: assignments separated by <c>;</c> (<c>global.met = true; local.tries += 1</c>).</summary>
    public string? Set;

    /// <summary>
    /// The next node. Line, Event, SetVariable and Jump go there (null ends); a Branch goes there when no case holds;
    /// a Choice goes there for options without a target, or when no option is available.
    /// </summary>
    public string? Next;

    /// <summary>Marks the node as an entry point that game code starts conversations at (validation doesn't report it unreachable).</summary>
    public bool Entry;

    /// <summary>A note for writers; ignored at run time.</summary>
    public string? Comment;
}

/// <summary>
/// A dialogue graph: nodes (lines, choices, branches, events, variable sets, jumps, ends) and the variables they
/// declare. A data asset (D-044), stored as <c>&lt;name&gt;.dialogue.data.json</c> and loaded with
/// <c>DataAssets.Load&lt;DialogueAsset&gt;</c>; hot reloads apply to running sessions (see <see cref="DialogueRunner"/>).
/// </summary>
/// <remarks>
/// <para>The asset is plain data: <see cref="DialogueRunner"/> compiles it (parses every expression once) the first time
/// a conversation starts on it. An asset changed in code after that must be replaced by a new instance, or recompiled
/// with <see cref="DialogueRunner.Invalidate"/>.</para>
/// <para>The file is the data asset envelope with one node per line (<see cref="ToJson"/>); the data asset loader reads
/// it, and <c>DataAssets.Save</c> also writes a file that loads (with every field written).</para>
/// </remarks>
[DataAsset, SceneName("yeti.dialogue")]
public sealed class DialogueAsset
{
    /// <summary>The file name suffix of dialogue assets.</summary>
    public const string Suffix = ".dialogue.data.json";

    /// <summary>The data type name written in the file's <c>"type"</c>.</summary>
    public const string TypeName = "yeti.dialogue";

    /// <summary>The node conversations start at when no start node is given; null: the first node.</summary>
    public string? Start;

    /// <summary>The variables the asset declares (scope, default, note). Optional: undeclared names are conversation-local.</summary>
    public DialogueVariable[]? Variables;

    /// <summary>The conversation's nodes (lines, choices, branches, events), each with its id.</summary>
    public DialogueNode[]? Nodes;

    /// <summary>The index of the node with <paramref name="id"/>, or -1.</summary>
    public int IndexOf(string? id)
    {
        if (id == null || Nodes == null) return -1;
        for (var i = 0; i < Nodes.Length; i++)
            if (string.Equals(Nodes[i].Id, id, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>A deep copy (new arrays all the way down; strings are shared, they're immutable).</summary>
    public DialogueAsset Clone()
    {
        var copy = new DialogueAsset { Start = Start, Variables = Variables?.ToArray() };
        if (Nodes != null)
        {
            copy.Nodes = new DialogueNode[Nodes.Length];
            for (var i = 0; i < Nodes.Length; i++)
            {
                var n = Nodes[i];
                n.Options = n.Options?.ToArray();
                n.Cases = n.Cases?.ToArray();
                n.Parameters = n.Parameters?.ToArray();
                copy.Nodes[i] = n;
            }
        }
        return copy;
    }

    // ---------------------------------------------------------------- file

    private static readonly JsonWriterOptions Compact = new() { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The asset as a <c>.dialogue.data.json</c> file: the data asset envelope, with every variable and node on its own
    /// line and fields left out while they hold their defaults, so files diff and merge well. Same input, same bytes.
    /// </summary>
    public string ToJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"type\": \"").Append(TypeName).Append("\",\n  \"version\": ").Append(DataAssets.FormatVersion).Append(",\n  \"data\": {\n");
        var first = true;
        void Field(string name, string json)
        {
            if (!first) sb.Append(",\n");
            first = false;
            sb.Append("    \"").Append(name).Append("\": ").Append(json);
        }
        if (Start != null) Field("Start", JsonSerializer.Serialize(Start));
        if (Variables is { Length: > 0 })
            Field("Variables", Lines(Variables.Length, i => Object(w =>
            {
                ref readonly var v = ref Variables[i];
                Str(w, "Name", v.Name);
                if (v.Scope != DialogueVariableScope.Conversation) w.WriteString("Scope", v.Scope.ToString());
                Str(w, "Default", v.Default);
                Str(w, "Description", v.Description);
            })));
        if (Nodes is { Length: > 0 })
            Field("Nodes", Lines(Nodes.Length, i => Object(w => WriteNode(w, Nodes[i]))));
        sb.Append("\n  }\n}\n");
        return sb.ToString();
    }

    /// <summary>Writes <see cref="ToJson"/> to <paramref name="path"/> under <paramref name="assets"/>' root (creating the folder).</summary>
    public void Save(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path, assets.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, ToJson(), new UTF8Encoding(false));
    }

    private static void WriteNode(Utf8JsonWriter w, in DialogueNode n)
    {
        Str(w, "Id", n.Id);
        w.WriteString("Kind", n.Kind.ToString());
        Str(w, "Speaker", n.Speaker);
        Str(w, "Text", n.Text);
        Str(w, "Key", n.Key);
        Str(w, "Audio", n.Audio);
        Str(w, "Portrait", n.Portrait);
        Str(w, "Animation", n.Animation);
        if (n.Options is { Length: > 0 })
        {
            w.WriteStartArray("Options");
            foreach (var o in n.Options)
            {
                w.WriteStartObject();
                Str(w, "Text", o.Text);
                Str(w, "Key", o.Key);
                Str(w, "Condition", o.Condition);
                Str(w, "Set", o.Set);
                Str(w, "Target", o.Target);
                if (o.ShowUnavailable) w.WriteBoolean("ShowUnavailable", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        if (n.Cases is { Length: > 0 })
        {
            w.WriteStartArray("Cases");
            foreach (var c in n.Cases)
            {
                w.WriteStartObject();
                Str(w, "Condition", c.Condition);
                Str(w, "Target", c.Target);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        Str(w, "Event", n.Event);
        if (n.Parameters is { Length: > 0 })
        {
            w.WriteStartArray("Parameters");
            foreach (var p in n.Parameters) w.WriteStringValue(p);
            w.WriteEndArray();
        }
        if (n.Wait) w.WriteBoolean("Wait", true);
        Str(w, "Set", n.Set);
        Str(w, "Next", n.Next);
        if (n.Entry) w.WriteBoolean("Entry", true);
        Str(w, "Comment", n.Comment);
    }

    private static void Str(Utf8JsonWriter w, string name, string? value)
    {
        if (value != null) w.WriteString(name, value);
    }

    private static string Object(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, Compact))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        // One line with a space after each separator, like the hand-written files: { "Id": "a", "Kind": "Line" }.
        return Spaced(Encoding.UTF8.GetString(stream.ToArray()));
    }

    private static string Lines(int count, Func<int, string> item)
    {
        var sb = new StringBuilder("[\n");
        for (var i = 0; i < count; i++)
        {
            sb.Append("      ").Append(item(i));
            sb.Append(i + 1 < count ? ",\n" : "\n");
        }
        return sb.Append("    ]").ToString();
    }

    /// <summary>Adds spaces after <c>:</c> and <c>,</c> and inside braces, outside strings, to compact JSON.</summary>
    private static string Spaced(string json)
    {
        var sb = new StringBuilder(json.Length + json.Length / 4);
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; sb.Append(c); break;
                case ':': sb.Append(": "); break;
                case ',': sb.Append(", "); break;
                case '{': sb.Append(i + 1 < json.Length && json[i + 1] == '}' ? "{" : "{ "); break;
                case '}': sb.Append(i > 0 && json[i - 1] == '{' ? "}" : " }"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
