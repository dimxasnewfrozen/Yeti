using System.Text;

namespace Yeti.Dialogue;

/// <summary>A line of a dialogue script that can't be imported.</summary>
public sealed class DialogueScriptException(string message, int line) : FormatException($"Line {line}: {message}")
{
    /// <summary>The 1-based line number.</summary>
    public int LineNumber { get; } = line;
}

/// <summary>
/// Imports a simple writer-friendly text format (Yarn-like) into a <see cref="DialogueAsset"/>, for writers who'd rather
/// type than click. One-way: save the result as a <c>.dialogue.data.json</c> and edit it from there, or keep the text
/// as the source and import it in a build step.
/// </summary>
/// <remarks>
/// <code>
/// # A comment.
/// &lt;&lt;declare global.met_robot = false&gt;&gt;
/// == start
/// robot: Hello there! #robot.hello
/// robot: You're new here, aren't you?
/// * Who are you? -> who
/// * I can help. -> help &lt;&lt;if !global.met_robot&gt;&gt; &lt;&lt;set global.met_robot = true&gt;&gt;
/// * Bye.
/// robot: Safe travels.
/// &lt;&lt;end&gt;&gt;
/// == who
/// robot: A robot. Obviously.
/// -> start
/// == help entry
/// &lt;&lt;event give_quest "gear", 1&gt;&gt;
/// &lt;&lt;if global.gold &gt; 10 -> rich&gt;&gt;
/// &lt;&lt;else -> poor&gt;&gt;
/// </code>
/// <list type="bullet">
/// <item><c>== id</c> starts a section; its first statement's node gets that id, the following ones <c>id.2</c>,
/// <c>id.3</c>... Add <c>entry</c> after the id to mark it an entry point. Statements in a section run in order; the
/// last one ends the conversation unless it jumps.</item>
/// <item><c>speaker: text</c> is a line (any other text is narration with no speaker). A trailing <c>#key</c> sets the
/// localization key (<c>\#</c> is a literal <c>#</c>).</item>
/// <item>Consecutive <c>* text</c> lines are one choice; <c>-> id</c> is the option's target (none: the statement after
/// the choice), then optional <c>&lt;&lt;if condition&gt;&gt;</c> and <c>&lt;&lt;set assignments&gt;&gt;</c>, and a <c>#key</c>.</item>
/// <item><c>-> id</c> on its own jumps. <c>&lt;&lt;set â€¦&gt;&gt;</c> assigns, <c>&lt;&lt;event name p1, p2&gt;&gt;</c> raises
/// an event (<c>&lt;&lt;wait name â€¦&gt;&gt;</c> also waits for Advance), <c>&lt;&lt;end&gt;&gt;</c> ends.</item>
/// <item>Consecutive <c>&lt;&lt;if condition -> id&gt;&gt;</c> lines are one branch; <c>&lt;&lt;else -> id&gt;&gt;</c> is where it
/// goes when none holds (none: the next statement).</item>
/// <item><c>&lt;&lt;declare scope.name = literal&gt;&gt;</c> declares a variable (scope <c>global</c>, <c>local</c> or <c>actor</c>).</item>
/// </list>
/// </remarks>
public static class DialogueScript
{
    /// <summary>Imports <paramref name="text"/>.</summary>
    /// <exception cref="DialogueScriptException">A line can't be imported; the message says which and why.</exception>
    public static DialogueAsset Import(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var nodes = new List<DialogueNode>();
        var variables = new List<DialogueVariable>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        string? section = null;
        var sectionCount = 0;
        var sectionEntry = false;
        var pending = new List<int>(); // nodes whose Next is the next statement in the section

        string NextId()
        {
            if (section == null) section = "start";
            sectionCount++;
            return sectionCount == 1 ? section : section + "." + sectionCount;
        }

        int Add(DialogueNode node)
        {
            node.Id = NextId();
            if (sectionCount == 1) node.Entry = sectionEntry;
            foreach (var p in pending)
            {
                var n = nodes[p];
                n.Next = node.Id;
                nodes[p] = n;
            }
            pending.Clear();
            nodes.Add(node);
            return nodes.Count - 1;
        }

        for (var li = 0; li < lines.Length; li++)
        {
            var raw = lines[li].Trim();
            var lineNo = li + 1;
            if (raw.Length == 0 || raw.StartsWith('#')) continue;

            if (raw.StartsWith("==", StringComparison.Ordinal))
            {
                var header = raw.TrimStart('=').Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (header.Length == 0) throw new DialogueScriptException("A section needs an id: == id", lineNo);
                section = header[0];
                sectionEntry = header.Length > 1 && header[1] == "entry";
                if (header.Length > 2 || header.Length == 2 && !sectionEntry) throw new DialogueScriptException($"Unexpected '{string.Join(' ', header[1..])}' after the section id.", lineNo);
                sectionCount = 0;
                pending.Clear();
                continue;
            }

            if (raw.StartsWith('*'))
            {
                // A choice: this and the following option lines.
                var choice = new DialogueNode { Kind = DialogueNodeKind.Choice };
                var options = new List<DialogueOption>();
                for (; li < lines.Length && lines[li].Trim().StartsWith('*'); li++)
                    options.Add(Option(lines[li].Trim()[1..].Trim(), li + 1));
                li--;
                choice.Options = options.ToArray();
                var index = Add(choice);
                pending.Add(index); // target-less options go to the next statement
                continue;
            }

            if (raw.StartsWith("->", StringComparison.Ordinal))
            {
                var target = raw[2..].Trim();
                if (target.Length == 0) throw new DialogueScriptException("'->' needs a target id.", lineNo);
                Add(new DialogueNode { Kind = DialogueNodeKind.Jump, Next = target });
                continue;
            }

            if (raw.StartsWith("<<", StringComparison.Ordinal))
            {
                var command = Command(raw, lineNo, out var rest);
                switch (command)
                {
                    case "declare":
                        variables.Add(Declare(rest, lineNo));
                        continue;
                    case "set":
                        pending.Add(Add(new DialogueNode { Kind = DialogueNodeKind.SetVariable, Set = Check(rest, DialogueExpressionKind.Assignments, lineNo) }));
                        continue;
                    case "event":
                    case "wait":
                    {
                        var (name, args) = SplitFirstWord(rest);
                        if (name.Length == 0) throw new DialogueScriptException($"<<{command}>> needs an event name.", lineNo);
                        var parameters = SplitArguments(args, lineNo);
                        foreach (var p in parameters) Check(p, DialogueExpressionKind.Value, lineNo);
                        pending.Add(Add(new DialogueNode
                        {
                            Kind = DialogueNodeKind.Event, Event = name, Wait = command == "wait",
                            Parameters = parameters.Length > 0 ? parameters : null,
                        }));
                        continue;
                    }
                    case "end":
                        Add(new DialogueNode { Kind = DialogueNodeKind.End });
                        continue;
                    case "if":
                    {
                        var branch = new DialogueNode { Kind = DialogueNodeKind.Branch };
                        var cases = new List<DialogueCase>();
                        string? otherwise = null;
                        for (; li < lines.Length; li++)
                        {
                            var l = lines[li].Trim();
                            if (!l.StartsWith("<<", StringComparison.Ordinal)) break;
                            var c = Command(l, li + 1, out var body);
                            if (c == "if")
                            {
                                if (otherwise != null) throw new DialogueScriptException("<<if>> after <<else>> in one branch.", li + 1);
                                var (cond, target) = Arrow(body, li + 1, required: true);
                                cases.Add(new DialogueCase { Condition = Check(cond, DialogueExpressionKind.Value, li + 1), Target = target });
                            }
                            else if (c == "else")
                            {
                                var (_, target) = Arrow(body, li + 1, required: true);
                                otherwise = target;
                            }
                            else break;
                        }
                        li--;
                        branch.Cases = cases.ToArray();
                        branch.Next = otherwise;
                        var index = Add(branch);
                        if (otherwise == null) pending.Add(index);
                        continue;
                    }
                    case "else":
                        throw new DialogueScriptException("<<else>> without <<if>> right before it.", lineNo);
                    default:
                        throw new DialogueScriptException($"Unknown command <<{command}>> (declare, set, event, wait, if, else, end).", lineNo);
                }
            }

            // A line: "speaker: text #key", or narration.
            var (body2, key) = Key(raw);
            string? speaker = null;
            var colon = body2.IndexOf(':');
            if (colon > 0 && DialogueFunctions.IsIdentifier(body2[..colon].Trim()))
            {
                speaker = body2[..colon].Trim();
                body2 = body2[(colon + 1)..].Trim();
            }
            pending.Add(Add(new DialogueNode { Kind = DialogueNodeKind.Line, Speaker = speaker, Text = body2, Key = key }));
        }
        return new DialogueAsset
        {
            Start = nodes.Count > 0 ? nodes[0].Id : null,
            Variables = variables.Count > 0 ? variables.ToArray() : null,
            Nodes = nodes.ToArray(),
        };
    }

    private static DialogueOption Option(string body, int line)
    {
        var option = new DialogueOption();
        while (true)
        {
            // Trailing <<if ...>> / <<set ...>> clauses, last first.
            var trimmed = body.TrimEnd();
            if (!trimmed.EndsWith(">>", StringComparison.Ordinal)) break;
            var open = trimmed.LastIndexOf("<<", StringComparison.Ordinal);
            if (open < 0) throw new DialogueScriptException("'>>' without '<<'.", line);
            var command = Command(trimmed[open..], line, out var rest);
            if (command == "if") option.Condition = Check(rest, DialogueExpressionKind.Value, line);
            else if (command == "set") option.Set = Check(rest, DialogueExpressionKind.Assignments, line);
            else throw new DialogueScriptException($"An option takes <<if>> and <<set>>, not <<{command}>>.", line);
            body = trimmed[..open];
        }
        var (text, key) = Key(body.Trim());
        var (label, target) = Arrow(text, line, required: false);
        option.Text = label;
        option.Key = key;
        option.Target = target;
        return option;
    }

    private static string Command(string raw, int line, out string rest)
    {
        if (!raw.EndsWith(">>", StringComparison.Ordinal)) throw new DialogueScriptException("A command must end with '>>'.", line);
        var inner = raw[2..^2].Trim();
        var (word, tail) = SplitFirstWord(inner);
        rest = tail;
        return word;
    }

    private static (string Word, string Tail) SplitFirstWord(string s)
    {
        s = s.Trim();
        var space = s.IndexOfAny([' ', '\t']);
        return space < 0 ? (s, "") : (s[..space], s[(space + 1)..].Trim());
    }

    /// <summary>"text -> target": the text and the target (null without an arrow).</summary>
    private static (string Text, string? Target) Arrow(string s, int line, bool required)
    {
        var arrow = s.LastIndexOf("->", StringComparison.Ordinal);
        if (arrow < 0)
        {
            if (required) throw new DialogueScriptException("Expected '-> target'.", line);
            return (s.Trim(), null);
        }
        var target = s[(arrow + 2)..].Trim();
        if (target.Length == 0 || target.Contains(' ')) throw new DialogueScriptException("'->' needs one target id.", line);
        return (s[..arrow].Trim(), target);
    }

    /// <summary>A trailing " #key" (an unescaped '#' after a space); "\#" is a literal '#'.</summary>
    private static (string Text, string? Key) Key(string s)
    {
        string? key = null;
        for (var i = s.Length - 1; i > 0; i--)
        {
            if (s[i] != '#' || s[i - 1] == '\\' || !char.IsWhiteSpace(s[i - 1])) continue;
            var candidate = s[(i + 1)..].Trim();
            if (candidate.Length == 0 || candidate.Contains(' ')) break;
            key = candidate;
            s = s[..i].TrimEnd();
            break;
        }
        return (s.Replace("\\#", "#"), key);
    }

    private static DialogueVariable Declare(string rest, int line)
    {
        var eq = rest.IndexOf('=');
        var name = (eq < 0 ? rest : rest[..eq]).Trim();
        var literal = eq < 0 ? null : rest[(eq + 1)..].Trim();
        var dot = name.IndexOf('.');
        if (dot <= 0) throw new DialogueScriptException("Declare as scope.name (global, local or actor), e.g. <<declare global.met = false>>.", line);
        var scope = name[..dot] switch
        {
            "global" => DialogueVariableScope.Global,
            "local" or "conversation" => DialogueVariableScope.Conversation,
            "actor" => DialogueVariableScope.Actor,
            var other => throw new DialogueScriptException($"Unknown scope '{other}' (global, local or actor).", line),
        };
        var bare = name[(dot + 1)..];
        if (!DialogueFunctions.IsIdentifier(bare)) throw new DialogueScriptException($"'{bare}' isn't a variable name.", line);
        if (literal != null) Check(literal, DialogueExpressionKind.Value, line);
        return new DialogueVariable { Name = bare, Scope = scope, Default = string.IsNullOrEmpty(literal) ? null : literal };
    }

    private static string Check(string expression, DialogueExpressionKind kind, int line)
    {
        if (!DialogueExpression.TryParse(expression, kind, out _, out var error))
            throw new DialogueScriptException($"{error.Message} In '{expression}'.", line);
        return expression;
    }

    /// <summary>Splits at commas outside strings and parentheses.</summary>
    private static string[] SplitArguments(string s, int line)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(s)) return [];
        var sb = new StringBuilder();
        var depth = 0;
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0')
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < s.Length) sb.Append(s[++i]);
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ',' && depth == 0)
            {
                result.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }
            sb.Append(c);
        }
        if (quote != '\0') throw new DialogueScriptException("A string isn't closed.", line);
        result.Add(sb.ToString().Trim());
        return result.ToArray();
    }
}
