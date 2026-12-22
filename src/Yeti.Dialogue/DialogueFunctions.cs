using System.Diagnostics.CodeAnalysis;

namespace Yeti.Dialogue;

/// <summary>
/// A function dialogue expressions can call by name. Throw <see cref="ArgumentException"/> (or
/// <see cref="InvalidOperationException"/>) for bad arguments: the call becomes an evaluation error.
/// </summary>
/// <param name="args">The arguments, evaluated left to right. Valid only during the call.</param>
/// <param name="session">The conversation evaluating the expression, or null outside one.</param>
public delegate DialogueValue DialogueFunction(ReadOnlySpan<DialogueValue> args, DialogueSession? session);

/// <summary>
/// The functions dialogue expressions may call: the only way an expression reaches game code. A resource added by
/// <see cref="DialoguePlugin"/>; register game functions by name (<c>has_item("key")</c>, <c>gold()</c>).
/// </summary>
/// <remarks>
/// <para>Built in (replace or remove any of them):</para>
/// <list type="table">
/// <item><term><c>min(a, b, ...)</c>, <c>max(a, b, ...)</c></term><description>The smallest or largest number.</description></item>
/// <item><term><c>abs(x)</c></term><description>The absolute value.</description></item>
/// <item><term><c>floor(x)</c>, <c>round(x)</c></term><description>A number as an int (rounding halves away from zero).</description></item>
/// <item><term><c>random(min, max)</c></term><description>An int from min to max inclusive, from the conversation's seeded generator (deterministic).</description></item>
/// <item><term><c>visited("node")</c></term><description>How many times this conversation has entered the node.</description></item>
/// </list>
/// <para>Functions run on the thread that advances conversations (the main thread). They should be quick and, for
/// deterministic dialogue, depend only on game state.</para>
/// </remarks>
public sealed class DialogueFunctions
{
    /// <summary>A registered function and how many arguments it takes.</summary>
    internal readonly record struct Entry(DialogueFunction Function, int MinArgs, int MaxArgs);

    private readonly Dictionary<string, Entry> _functions = new(StringComparer.Ordinal);

    /// <summary>Creates a registry, with the built-in functions unless <paramref name="builtIns"/> is false.</summary>
    public DialogueFunctions(bool builtIns = true)
    {
        if (!builtIns) return;
        Register("min", MinMax(min: true), 1, DialogueExpression.MaxArguments);
        Register("max", MinMax(min: false), 1, DialogueExpression.MaxArguments);
        Register("abs", static (args, _) => args[0].Type switch
        {
            DialogueValueType.Int => DialogueValue.Int(Math.Abs(args[0].AsInt == int.MinValue ? int.MaxValue : args[0].AsInt)),
            DialogueValueType.Float => DialogueValue.Float(MathF.Abs(args[0].AsFloat)),
            _ => throw new ArgumentException($"needs a number, not {Evaluator.Name(args[0])}."),
        }, 1, 1);
        Register("floor", static (args, _) => DialogueValue.Int((int)Math.Clamp(MathF.Floor(Number(args[0])), int.MinValue, int.MaxValue)), 1, 1);
        Register("round", static (args, _) => DialogueValue.Int((int)Math.Clamp(MathF.Round(Number(args[0]), MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue)), 1, 1);
        Register("random", static (args, session) =>
        {
            if (session == null) throw new InvalidOperationException("random() needs a conversation (its seeded generator).");
            if (args[0].Type != DialogueValueType.Int || args[1].Type != DialogueValueType.Int)
                throw new ArgumentException("takes two ints.");
            return DialogueValue.Int(session.NextRandom(args[0].AsInt, args[1].AsInt));
        }, 2, 2);
        Register("visited", static (args, session) =>
        {
            if (session == null) throw new InvalidOperationException("visited() needs a conversation.");
            if (args[0].AsString is not { } node) throw new ArgumentException("takes a node id string.");
            return DialogueValue.Int(session.Visits(node));
        }, 1, 1);
    }

    private static float Number(DialogueValue v) =>
        v.IsNumber ? v.AsFloat : throw new ArgumentException($"needs a number, not {Evaluator.Name(v)}.");

    private static DialogueFunction MinMax(bool min) => (args, _) =>
    {
        var best = args[0];
        if (!best.IsNumber) throw new ArgumentException($"needs numbers, not {Evaluator.Name(best)}.");
        for (var i = 1; i < args.Length; i++)
        {
            var v = args[i];
            if (!v.IsNumber) throw new ArgumentException($"needs numbers, not {Evaluator.Name(v)}.");
            if (min ? v.AsDouble < best.AsDouble : v.AsDouble > best.AsDouble) best = v;
        }
        return best;
    };

    /// <summary>The registered names.</summary>
    public IEnumerable<string> Names => _functions.Keys;

    /// <summary>The number of registered functions.</summary>
    public int Count => _functions.Count;

    /// <summary>
    /// Registers (or replaces) <paramref name="name"/>. Calls with fewer than <paramref name="minArgs"/> or more than
    /// <paramref name="maxArgs"/> arguments are evaluation errors.
    /// </summary>
    /// <exception cref="ArgumentException">The name isn't an identifier (letters, digits, <c>_</c>; not starting with a digit), or the counts are inconsistent.</exception>
    public void Register(string name, DialogueFunction function, int minArgs = 0, int maxArgs = DialogueExpression.MaxArguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (!IsIdentifier(name)) throw new ArgumentException($"'{name}' isn't a function name (letters, digits and '_', not starting with a digit).", nameof(name));
        if (minArgs < 0 || maxArgs < minArgs) throw new ArgumentException("Need 0 <= minArgs <= maxArgs.", nameof(maxArgs));
        _functions[name] = new Entry(function, minArgs, Math.Min(maxArgs, DialogueExpression.MaxArguments));
    }

    /// <summary>Removes <paramref name="name"/>.</summary>
    public bool Remove(string name) => _functions.Remove(name);

    /// <summary>Whether <paramref name="name"/> is registered.</summary>
    public bool Contains(string name) => _functions.ContainsKey(name);

    internal bool TryGet(string name, [MaybeNullWhen(false)] out Entry entry) => _functions.TryGetValue(name, out entry);

    internal static bool IsIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        foreach (var c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return name is not ("true" or "false" or "none" or "and" or "or" or "not");
    }
}
