using System.Globalization;

namespace Yeti.Dialogue;

/// <summary>What an expression reads, writes and calls while it runs.</summary>
internal interface IDialogueScope
{
    DialogueFunctions? Functions { get; }
    DialogueSession? Session { get; }
    bool Read(in DialogueVariableRef v, out DialogueValue value, out string? error);
    bool Write(in DialogueVariableRef v, DialogueValue value, out string? error);
}

/// <summary>Runs <see cref="DialogueExpression"/> programs.</summary>
internal static class Evaluator
{
    /// <summary>Runs <paramref name="e"/>; false with <paramref name="error"/> on an evaluation error. <paramref name="stack"/> needs <see cref="DialogueExpression.MaxStack"/> slots.</summary>
    public static bool Run(DialogueExpression e, IDialogueScope scope, DialogueValue[] stack, out DialogueValue result, out string? error)
    {
        result = DialogueValue.None;
        error = null;
        var code = e.Code;
        var sp = 0;
        for (var pc = 0; pc < code.Length; pc++)
        {
            var ins = code[pc];
            switch (ins.Op)
            {
                case DialogueExpression.Op.Const:
                    stack[sp++] = e.Constants[ins.Arg];
                    break;
                case DialogueExpression.Op.Load:
                    if (!scope.Read(in e.Vars[ins.Arg], out stack[sp], out error)) return Fail(ref error, e, ins);
                    sp++;
                    break;
                case DialogueExpression.Op.Store:
                    if (!scope.Write(in e.Vars[ins.Arg], stack[--sp], out error)) return Fail(ref error, e, ins);
                    stack[sp] = default;
                    break;
                case DialogueExpression.Op.Not:
                    stack[sp - 1] = DialogueValue.Bool(!stack[sp - 1].IsTruthy);
                    break;
                case DialogueExpression.Op.ToBool:
                    stack[sp - 1] = DialogueValue.Bool(stack[sp - 1].IsTruthy);
                    break;
                case DialogueExpression.Op.Neg:
                {
                    var v = stack[sp - 1];
                    if (v.Type == DialogueValueType.Int) stack[sp - 1] = DialogueValue.Int(unchecked(-v.AsInt));
                    else if (v.Type == DialogueValueType.Float) stack[sp - 1] = DialogueValue.Float(-v.AsFloat);
                    else
                    {
                        error = $"'-' needs a number, not {Name(v)}.";
                        return Fail(ref error, e, ins);
                    }
                    break;
                }
                // Short circuit: a falsy left side is the result (as false) and jumps past the right side; else it's dropped.
                // The jump target is one less because the loop adds one.
                case DialogueExpression.Op.AndJump:
                    if (!stack[sp - 1].IsTruthy)
                    {
                        stack[sp - 1] = DialogueValue.Bool(false);
                        pc = ins.Arg - 1;
                    }
                    else sp--;
                    break;
                case DialogueExpression.Op.OrJump:
                    if (stack[sp - 1].IsTruthy)
                    {
                        stack[sp - 1] = DialogueValue.Bool(true);
                        pc = ins.Arg - 1;
                    }
                    else sp--;
                    break;
                case DialogueExpression.Op.Call:
                {
                    var name = e.FunctionNames[ins.Arg];
                    var argc = ins.Arg2;
                    if (scope.Functions == null || !scope.Functions.TryGet(name, out var entry))
                    {
                        error = $"Unknown function '{name}'.";
                        return Fail(ref error, e, ins);
                    }
                    if (argc < entry.MinArgs || argc > entry.MaxArgs)
                    {
                        error = entry.MinArgs == entry.MaxArgs
                            ? $"{name} takes {entry.MinArgs} argument(s), not {argc}."
                            : $"{name} takes {entry.MinArgs} to {entry.MaxArgs} arguments, not {argc}.";
                        return Fail(ref error, e, ins);
                    }
                    DialogueValue value;
                    try
                    {
                        value = entry.Function(new ReadOnlySpan<DialogueValue>(stack, sp - argc, argc), scope.Session);
                    }
                    catch (Exception x) when (x is ArgumentException or InvalidOperationException or ArithmeticException or FormatException)
                    {
                        error = $"{name}: {x.Message}";
                        return Fail(ref error, e, ins);
                    }
                    for (var i = 1; i < argc; i++) stack[sp - i] = default;
                    sp -= argc;
                    stack[sp++] = value;
                    break;
                }
                case DialogueExpression.Op.Pop:
                    stack[--sp] = default;
                    break;
                default:
                {
                    var b = stack[--sp];
                    stack[sp] = default;
                    if (!Binary(ins.Op, stack[sp - 1], b, out stack[sp - 1], out error)) return Fail(ref error, e, ins);
                    break;
                }
            }
        }
        if (sp > 0)
        {
            result = stack[sp - 1];
            for (var i = 0; i < sp; i++) stack[i] = default; // drop string references
        }
        return true;
    }

    private static bool Fail(ref string? error, DialogueExpression e, DialogueExpression.Instr ins)
    {
        error = $"{error} In '{e.Source}' at {ins.Position}.";
        return false;
    }

    internal static string Name(DialogueValue v) => v.Type switch
    {
        DialogueValueType.None => "none (an unset variable?)",
        DialogueValueType.Bool => "a bool",
        DialogueValueType.Int => "an int",
        DialogueValueType.Float => "a float",
        _ => "a string",
    };

    private static string Symbol(DialogueExpression.Op op) => op switch
    {
        DialogueExpression.Op.Add => "+",
        DialogueExpression.Op.Sub => "-",
        DialogueExpression.Op.Mul => "*",
        DialogueExpression.Op.Div => "/",
        DialogueExpression.Op.Mod => "%",
        DialogueExpression.Op.Lt => "<",
        DialogueExpression.Op.Le => "<=",
        DialogueExpression.Op.Gt => ">",
        _ => ">=",
    };

    public static bool Binary(DialogueExpression.Op op, DialogueValue a, DialogueValue b, out DialogueValue result, out string? error)
    {
        error = null;
        result = default;
        switch (op)
        {
            case DialogueExpression.Op.Eq:
                result = DialogueValue.Bool(a.Equals(b));
                return true;
            case DialogueExpression.Op.Ne:
                result = DialogueValue.Bool(!a.Equals(b));
                return true;
            case DialogueExpression.Op.Add when a.Type == DialogueValueType.String || b.Type == DialogueValueType.String:
                if (a.IsNone || b.IsNone) break;
                result = DialogueValue.String(string.Concat(a.ToString(CultureInfo.InvariantCulture), b.ToString(CultureInfo.InvariantCulture)));
                return true;
            case DialogueExpression.Op.Lt or DialogueExpression.Op.Le or DialogueExpression.Op.Gt or DialogueExpression.Op.Ge
                when a.Type == DialogueValueType.String && b.Type == DialogueValueType.String:
            {
                var c = string.CompareOrdinal(a.AsString, b.AsString);
                result = DialogueValue.Bool(op switch
                {
                    DialogueExpression.Op.Lt => c < 0,
                    DialogueExpression.Op.Le => c <= 0,
                    DialogueExpression.Op.Gt => c > 0,
                    _ => c >= 0,
                });
                return true;
            }
        }
        if (!a.IsNumber || !b.IsNumber)
        {
            error = $"'{Symbol(op)}' needs numbers, not {Name(a)} and {Name(b)}.";
            return false;
        }
        if (a.Type == DialogueValueType.Int && b.Type == DialogueValueType.Int)
        {
            int x = a.AsInt, y = b.AsInt;
            switch (op)
            {
                case DialogueExpression.Op.Add: result = DialogueValue.Int(unchecked(x + y)); return true;
                case DialogueExpression.Op.Sub: result = DialogueValue.Int(unchecked(x - y)); return true;
                case DialogueExpression.Op.Mul: result = DialogueValue.Int(unchecked(x * y)); return true;
                case DialogueExpression.Op.Div or DialogueExpression.Op.Mod:
                    if (y == 0)
                    {
                        error = "Division by zero.";
                        return false;
                    }
                    result = DialogueValue.Int(x == int.MinValue && y == -1 ? (op == DialogueExpression.Op.Div ? int.MinValue : 0)
                        : op == DialogueExpression.Op.Div ? x / y : x % y);
                    return true;
                case DialogueExpression.Op.Lt: result = DialogueValue.Bool(x < y); return true;
                case DialogueExpression.Op.Le: result = DialogueValue.Bool(x <= y); return true;
                case DialogueExpression.Op.Gt: result = DialogueValue.Bool(x > y); return true;
                default: result = DialogueValue.Bool(x >= y); return true;
            }
        }
        float fx = a.AsFloat, fy = b.AsFloat;
        switch (op)
        {
            case DialogueExpression.Op.Add: result = DialogueValue.Float(fx + fy); return true;
            case DialogueExpression.Op.Sub: result = DialogueValue.Float(fx - fy); return true;
            case DialogueExpression.Op.Mul: result = DialogueValue.Float(fx * fy); return true;
            case DialogueExpression.Op.Div or DialogueExpression.Op.Mod:
                if (fy == 0)
                {
                    error = "Division by zero.";
                    return false;
                }
                result = DialogueValue.Float(op == DialogueExpression.Op.Div ? fx / fy : fx % fy);
                return true;
            case DialogueExpression.Op.Lt: result = DialogueValue.Bool(fx < fy); return true;
            case DialogueExpression.Op.Le: result = DialogueValue.Bool(fx <= fy); return true;
            case DialogueExpression.Op.Gt: result = DialogueValue.Bool(fx > fy); return true;
            default: result = DialogueValue.Bool(fx >= fy); return true;
        }
    }
}
