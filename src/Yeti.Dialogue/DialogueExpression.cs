using System.Globalization;

namespace Yeti.Dialogue;

/// <summary>What an expression string holds.</summary>
public enum DialogueExpressionKind
{
    /// <summary>One value: a condition (true when truthy), an event parameter, a variable default.</summary>
    Value,

    /// <summary>Assignments separated by <c>;</c>: <c>global.met = true; local.tries += 1</c>.</summary>
    Assignments,
}

/// <summary>A syntax error in an expression: what's wrong, and where (character offset and length in the source).</summary>
/// <param name="Message">What's wrong, for writers.</param>
/// <param name="Position">The offset of the offending text.</param>
/// <param name="Length">Its length (at least 1, except at the end of the text).</param>
public readonly record struct DialogueSyntaxError(string Message, int Position, int Length)
{
    /// <inheritdoc />
    public override string ToString() => $"{Message} (at {Position})";
}

/// <summary>A variable an expression reads or writes, with its scope resolved.</summary>
/// <param name="Scope">Where the variable lives.</param>
/// <param name="Owner">For <see cref="DialogueVariableScope.Actor"/>: the prefix as written (<c>speaker</c>, a role, or an actor id); null otherwise.</param>
/// <param name="Name">The variable's name without its prefix.</param>
public readonly record struct DialogueVariableRef(DialogueVariableScope Scope, string? Owner, string Name)
{
    /// <summary>The fully qualified name: <c>global.x</c>, <c>local.x</c> or <c>owner.x</c>.</summary>
    public override string ToString() => Scope switch
    {
        DialogueVariableScope.Global => "global." + Name,
        DialogueVariableScope.Conversation => "local." + Name,
        _ => Owner + "." + Name,
    };
}

/// <summary>An expression that couldn't be parsed.</summary>
public sealed class DialogueSyntaxException(DialogueSyntaxError error) : FormatException(error.ToString())
{
    /// <summary>What went wrong and where in the expression.</summary>
    public DialogueSyntaxError Error { get; } = error;
}

/// <summary>An expression failed while running (a type error, division by zero, an unknown function).</summary>
public sealed class DialogueEvaluationException(string message) : InvalidOperationException(message);

/// <summary>
/// A parsed expression of the dialogue expression language: conditions, set-expressions, event parameters. Parsed once
/// into a small stack program; evaluating it allocates nothing (except to join strings with <c>+</c>).
/// </summary>
/// <remarks>
/// <para><b>Safety:</b> the language reads and writes dialogue variables and calls functions the game registered by
/// name (<see cref="DialogueFunctions"/>); nothing else. There is no reflection, member access, indexing, loop or
/// code loading, and parsing is bounded (<see cref="MaxLength"/> characters, <see cref="MaxDepth"/> levels of nesting).</para>
/// <para><b>Grammar</b> (lowest precedence first):</para>
/// <code>
/// assignments := assignment (';' assignment)* [';']
/// assignment  := variable ('=' | '+=' | '-=' | '*=' | '/=') expr
/// expr        := and (('||' | 'or') and)*
/// and         := equality (('&amp;&amp;' | 'and') equality)*
/// equality    := comparison (('==' | '!=') comparison)*
/// comparison  := sum (('&lt;' | '&lt;=' | '&gt;' | '&gt;=') sum)*
/// sum         := product (('+' | '-') product)*
/// product     := unary (('*' | '/' | '%') unary)*
/// unary       := ('!' | 'not' | '-') unary | primary
/// primary     := int | float | string | 'true' | 'false' | 'none' | variable | name '(' [expr (',' expr)*] ')' | '(' expr ')'
/// variable    := name | prefix '.' name        (prefix: global, local, speaker, a role or an actor id)
/// </code>
/// <para><b>Types:</b> int op int is an int (<c>/</c> truncates); with a float it is a float. <c>+</c> with a string joins
/// text. Comparisons work on numbers, and on two strings (ordinal). <c>&amp;&amp;</c>, <c>||</c> and <c>!</c> use
/// truthiness (see <see cref="DialogueValue"/>) and give bools; <c>&amp;&amp;</c> and <c>||</c> short-circuit. Type errors and
/// division by zero are evaluation errors: a condition with an error is false, and the error is reported.</para>
/// </remarks>
public sealed class DialogueExpression
{
    /// <summary>The longest expression accepted, in characters.</summary>
    public const int MaxLength = 4096;

    /// <summary>The deepest nesting accepted (parentheses, unary operators, calls).</summary>
    public const int MaxDepth = 64;

    /// <summary>The most arguments a call may have.</summary>
    public const int MaxArguments = 16;

    internal Instr[] Code = [];
    internal DialogueValue[] Constants = [];
    internal DialogueVariableRef[] Vars = [];
    internal string[] FunctionNames = [];
    internal int MaxStack;
    private DialogueVariableRef[] _reads = [];
    private DialogueVariableRef[] _writes = [];

    private DialogueExpression(string source, DialogueExpressionKind kind)
    {
        Source = source;
        Kind = kind;
    }

    /// <summary>The text it was parsed from.</summary>
    public string Source { get; }

    /// <summary>Whether it is a value or assignments.</summary>
    public DialogueExpressionKind Kind { get; }

    /// <summary>The variables it reads (each once; compound assignments read their target too).</summary>
    public IReadOnlyList<DialogueVariableRef> Reads => _reads;

    /// <summary>The variables it assigns.</summary>
    public IReadOnlyList<DialogueVariableRef> Writes => _writes;

    /// <summary>The functions it calls, by name.</summary>
    public IReadOnlyList<string> Functions => FunctionNames;

    /// <summary>Whether it is a single constant (a literal), so its value is known without variables.</summary>
    public bool IsConstant => Code.Length == 1 && Code[0].Op == Op.Const;

    /// <summary>Parses <paramref name="text"/>. Unprefixed names are conversation-local.</summary>
    /// <exception cref="DialogueSyntaxException">The text isn't a valid expression of <paramref name="kind"/>.</exception>
    public static DialogueExpression Parse(string text, DialogueExpressionKind kind = DialogueExpressionKind.Value) =>
        TryParse(text, kind, out var e, out var error) ? e : throw new DialogueSyntaxException(error);

    /// <summary>Parses <paramref name="text"/>; on failure returns false with the first error.</summary>
    public static bool TryParse(string text, DialogueExpressionKind kind, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DialogueExpression? expression,
        out DialogueSyntaxError error) => TryParse(text, kind, DefaultResolver, out expression, out error);

    /// <summary>Resolves an unprefixed or prefixed name to a variable; null when it is an error (the message says why).</summary>
    internal delegate string? Resolver(string? prefix, string name, out DialogueVariableRef variable);

    internal static string? DefaultResolver(string? prefix, string name, out DialogueVariableRef variable)
    {
        variable = prefix switch
        {
            null or "local" or "conversation" => new DialogueVariableRef(DialogueVariableScope.Conversation, null, name),
            "global" => new DialogueVariableRef(DialogueVariableScope.Global, null, name),
            _ => new DialogueVariableRef(DialogueVariableScope.Actor, prefix, name),
        };
        return null;
    }

    internal static bool TryParse(string text, DialogueExpressionKind kind, Resolver resolver,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DialogueExpression? expression, out DialogueSyntaxError error)
    {
        ArgumentNullException.ThrowIfNull(text);
        expression = null;
        if (text.Length > MaxLength)
        {
            error = new DialogueSyntaxError($"The expression is longer than {MaxLength} characters.", MaxLength, text.Length - MaxLength);
            return false;
        }
        var compiler = new Compiler(text, resolver);
        if (!compiler.Run(kind, out error)) return false;
        expression = compiler.Build(new DialogueExpression(text, kind));
        return true;
    }

    /// <summary>
    /// Evaluates the expression outside a conversation, against <paramref name="variables"/>: global and actor variables
    /// (the prefix taken as the actor id) are read and written there; conversation-local names read as none and can't
    /// be assigned. Allocates its stack; inside a conversation use <see cref="DialogueSession.Evaluate"/>.
    /// </summary>
    /// <exception cref="DialogueEvaluationException">A type error, division by zero or an unknown function.</exception>
    public DialogueValue Evaluate(DialogueVariables variables, DialogueFunctions? functions = null)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var scope = new StandaloneScope(variables, functions);
        var stack = new DialogueValue[Math.Max(1, MaxStack)];
        return Evaluator.Run(this, scope, stack, out var value, out var error) ? value : throw new DialogueEvaluationException(error!);
    }

    /// <inheritdoc />
    public override string ToString() => Source;

    private sealed class StandaloneScope(DialogueVariables variables, DialogueFunctions? functions) : IDialogueScope
    {
        public DialogueFunctions? Functions => functions;
        public DialogueSession? Session => null;

        public bool Read(in DialogueVariableRef v, out DialogueValue value, out string? error)
        {
            error = null;
            value = v.Scope switch
            {
                DialogueVariableScope.Global => variables.GetGlobal(v.Name),
                DialogueVariableScope.Actor => variables.GetActor(v.Owner!, v.Name),
                _ => DialogueValue.None,
            };
            return true;
        }

        public bool Write(in DialogueVariableRef v, DialogueValue value, out string? error)
        {
            error = null;
            switch (v.Scope)
            {
                case DialogueVariableScope.Global: variables.SetGlobal(v.Name, value); return true;
                case DialogueVariableScope.Actor: variables.SetActor(v.Owner!, v.Name, value); return true;
                default:
                    error = $"{v} is conversation-local: there is no conversation here.";
                    return false;
            }
        }
    }

    // ================================================================ program

    internal enum Op : byte
    {
        Const, Load, Store, Neg, Not, ToBool,
        Add, Sub, Mul, Div, Mod, Eq, Ne, Lt, Le, Gt, Ge,
        AndJump, OrJump, Call, Pop,
    }

    /// <summary>One instruction: <see cref="Arg"/> is a constant, variable or function index, or a jump target; <see cref="Arg2"/> a call's argument count.</summary>
    internal readonly record struct Instr(Op Op, int Arg = 0, int Arg2 = 0, int Position = 0);

    // ================================================================ lexer and compiler

    private enum Tok
    {
        End, Int, Float, String, Name, True, False, NoneLit, LParen, RParen, Comma, Semicolon, Dot,
        Not, Neq, Assign, Eq, Lt, Le, Gt, Ge, Plus, Minus, Star, Slash, Percent, And, Or,
        PlusAssign, MinusAssign, StarAssign, SlashAssign,
    }

    private struct Token
    {
        public Tok Kind;
        public int Start, Length;
        public string? Text; // names and strings
        public DialogueValue Value; // numbers and strings
    }

    private sealed class Compiler(string text, Resolver resolver)
    {
        private readonly List<Instr> _code = [];
        private readonly List<DialogueValue> _constants = [];
        private readonly List<DialogueVariableRef> _vars = [];
        private readonly List<string> _functions = [];
        private readonly List<DialogueVariableRef> _reads = [];
        private readonly List<DialogueVariableRef> _writes = [];
        private int _pos;
        private Token _tok;
        private int _depth, _stack, _maxStack;
        private DialogueSyntaxError? _error;

        public bool Run(DialogueExpressionKind kind, out DialogueSyntaxError error)
        {
            Next();
            if (kind == DialogueExpressionKind.Value)
            {
                if (_tok.Kind == Tok.End) Fail("Expected an expression.");
                else
                {
                    Expr();
                    if (_error == null && _tok.Kind != Tok.End)
                        Fail(_tok.Kind == Tok.Assign ? "'=' assigns; compare with '=='." : $"Unexpected '{Describe(_tok)}'.");
                }
            }
            else
            {
                if (_tok.Kind == Tok.End) Fail("Expected an assignment (name = value).");
                while (_error == null && _tok.Kind != Tok.End)
                {
                    Assignment();
                    if (_error != null) break;
                    if (_tok.Kind == Tok.Semicolon) Next();
                    else if (_tok.Kind != Tok.End) Fail($"Expected ';' between assignments, not '{Describe(_tok)}'.");
                }
            }
            error = _error ?? default;
            return _error == null;
        }

        public DialogueExpression Build(DialogueExpression e)
        {
            e.Code = _code.ToArray();
            e.Constants = _constants.ToArray();
            e.Vars = _vars.ToArray();
            e.FunctionNames = _functions.ToArray();
            e.MaxStack = Math.Max(1, _maxStack);
            e._reads = _reads.ToArray();
            e._writes = _writes.ToArray();
            return e;
        }

        // ------------------------------------------------ errors

        private void Fail(string message) => Fail(message, _tok.Start, Math.Max(_tok.Length, _tok.Kind == Tok.End ? 0 : 1));

        private void Fail(string message, int at, int length)
        {
            _error ??= new DialogueSyntaxError(message, at, length);
            _tok.Kind = Tok.End; // stop parsing
        }

        private string Describe(in Token t) => t.Kind == Tok.End ? "end of text" : text.Substring(t.Start, Math.Max(1, t.Length));

        // ------------------------------------------------ emit

        private void Emit(Op op, int arg = 0, int arg2 = 0, int effect = 0, int at = -1)
        {
            _code.Add(new Instr(op, arg, arg2, at < 0 ? _tok.Start : at));
            _stack += effect;
            if (_stack > _maxStack) _maxStack = _stack;
        }

        private void Constant(DialogueValue value, int at)
        {
            var index = _constants.IndexOf(value);
            if (index < 0 || _constants[index].Type != value.Type)
            {
                index = _constants.Count;
                _constants.Add(value);
            }
            Emit(Op.Const, index, 0, +1, at);
        }

        private int VarIndex(in DialogueVariableRef v)
        {
            var index = _vars.IndexOf(v);
            if (index >= 0) return index;
            _vars.Add(v);
            return _vars.Count - 1;
        }

        // ------------------------------------------------ grammar

        private void Assignment()
        {
            if (_tok.Kind != Tok.Name)
            {
                Fail($"Expected a variable to assign, not '{Describe(_tok)}'.");
                return;
            }
            var at = _tok.Start;
            if (!Variable(out var target)) return;
            var op = _tok.Kind;
            if (op is not (Tok.Assign or Tok.PlusAssign or Tok.MinusAssign or Tok.StarAssign or Tok.SlashAssign))
            {
                Fail(op == Tok.Eq ? "'==' compares; assign with '='." : $"Expected '=' after {target}, not '{Describe(_tok)}'.");
                return;
            }
            var index = VarIndex(target);
            if (op != Tok.Assign)
            {
                Emit(Op.Load, index, 0, +1, at);
                if (!_reads.Contains(target)) _reads.Add(target);
            }
            var opAt = _tok.Start;
            Next();
            if (_tok.Kind == Tok.End || _tok.Kind == Tok.Semicolon)
            {
                Fail($"Expected a value after '{text.Substring(opAt, op == Tok.Assign ? 1 : 2)}'.");
                return;
            }
            Expr();
            if (_error != null) return;
            switch (op)
            {
                case Tok.PlusAssign: Emit(Op.Add, 0, 0, -1, opAt); break;
                case Tok.MinusAssign: Emit(Op.Sub, 0, 0, -1, opAt); break;
                case Tok.StarAssign: Emit(Op.Mul, 0, 0, -1, opAt); break;
                case Tok.SlashAssign: Emit(Op.Div, 0, 0, -1, opAt); break;
            }
            Emit(Op.Store, index, 0, -1, at);
            if (!_writes.Contains(target)) _writes.Add(target);
        }

        private void Expr()
        {
            if (++_depth > MaxDepth)
            {
                Fail($"The expression nests deeper than {MaxDepth} levels.");
                return;
            }
            Or();
            _depth--;
        }

        private void Or()
        {
            And();
            if (_tok.Kind != Tok.Or) return;
            var jumps = new List<int>();
            while (_error == null && _tok.Kind == Tok.Or)
            {
                var at = _tok.Start;
                jumps.Add(_code.Count);
                Emit(Op.OrJump, 0, 0, 0, at); // keeps the value and jumps when truthy; else pops (accounted below)
                _stack--;
                Next();
                And();
            }
            Emit(Op.ToBool);
            foreach (var j in jumps) _code[j] = _code[j] with { Arg = _code.Count };
        }

        private void And()
        {
            Equality();
            if (_tok.Kind != Tok.And) return;
            var jumps = new List<int>();
            while (_error == null && _tok.Kind == Tok.And)
            {
                var at = _tok.Start;
                jumps.Add(_code.Count);
                Emit(Op.AndJump, 0, 0, 0, at);
                _stack--;
                Next();
                Equality();
            }
            Emit(Op.ToBool);
            foreach (var j in jumps) _code[j] = _code[j] with { Arg = _code.Count };
        }

        private void Equality()
        {
            Comparison();
            while (_error == null && _tok.Kind is Tok.Eq or Tok.Neq)
            {
                var (op, at) = (_tok.Kind == Tok.Eq ? Op.Eq : Op.Ne, _tok.Start);
                Next();
                Comparison();
                Emit(op, 0, 0, -1, at);
            }
        }

        private void Comparison()
        {
            Sum();
            while (_error == null && _tok.Kind is Tok.Lt or Tok.Le or Tok.Gt or Tok.Ge)
            {
                var op = _tok.Kind switch { Tok.Lt => Op.Lt, Tok.Le => Op.Le, Tok.Gt => Op.Gt, _ => Op.Ge };
                var at = _tok.Start;
                Next();
                Sum();
                Emit(op, 0, 0, -1, at);
            }
        }

        private void Sum()
        {
            Product();
            while (_error == null && _tok.Kind is Tok.Plus or Tok.Minus)
            {
                var (op, at) = (_tok.Kind == Tok.Plus ? Op.Add : Op.Sub, _tok.Start);
                Next();
                Product();
                Emit(op, 0, 0, -1, at);
            }
        }

        private void Product()
        {
            Unary();
            while (_error == null && _tok.Kind is Tok.Star or Tok.Slash or Tok.Percent)
            {
                var op = _tok.Kind switch { Tok.Star => Op.Mul, Tok.Slash => Op.Div, _ => Op.Mod };
                var at = _tok.Start;
                Next();
                Unary();
                Emit(op, 0, 0, -1, at);
            }
        }

        private void Unary()
        {
            if (_tok.Kind is Tok.Not or Tok.Minus)
            {
                var (op, at) = (_tok.Kind == Tok.Not ? Op.Not : Op.Neg, _tok.Start);
                if (++_depth > MaxDepth)
                {
                    Fail($"The expression nests deeper than {MaxDepth} levels.");
                    return;
                }
                Next();
                Unary();
                _depth--;
                Emit(op, 0, 0, 0, at);
                return;
            }
            Primary();
        }

        private void Primary()
        {
            var t = _tok;
            switch (t.Kind)
            {
                case Tok.Int:
                case Tok.Float:
                case Tok.String:
                    Constant(t.Value, t.Start);
                    Next();
                    return;
                case Tok.True:
                case Tok.False:
                    Constant(DialogueValue.Bool(t.Kind == Tok.True), t.Start);
                    Next();
                    return;
                case Tok.NoneLit:
                    Constant(DialogueValue.None, t.Start);
                    Next();
                    return;
                case Tok.LParen:
                    Next();
                    Expr();
                    if (_error != null) return;
                    if (_tok.Kind != Tok.RParen)
                    {
                        Fail($"Expected ')', not '{Describe(_tok)}'.");
                        return;
                    }
                    Next();
                    return;
                case Tok.Name:
                    if (Peek() == '(')
                    {
                        Call();
                        return;
                    }
                    if (!Variable(out var v)) return;
                    Emit(Op.Load, VarIndex(v), 0, +1, t.Start);
                    if (!_reads.Contains(v)) _reads.Add(v);
                    return;
                case Tok.End:
                    Fail("The expression ends too early.");
                    return;
                default:
                    Fail($"Unexpected '{Describe(t)}'.");
                    return;
            }
        }

        private void Call()
        {
            var name = _tok.Text!;
            var at = _tok.Start;
            Next(); // name
            Next(); // (
            if (++_depth > MaxDepth)
            {
                Fail($"The expression nests deeper than {MaxDepth} levels.");
                return;
            }
            var argc = 0;
            if (_tok.Kind != Tok.RParen)
            {
                while (true)
                {
                    if (++argc > MaxArguments)
                    {
                        Fail($"A call takes at most {MaxArguments} arguments.");
                        return;
                    }
                    Expr();
                    if (_error != null) return;
                    if (_tok.Kind == Tok.Comma)
                    {
                        Next();
                        continue;
                    }
                    break;
                }
            }
            if (_tok.Kind != Tok.RParen)
            {
                Fail($"Expected ',' or ')' in the call to {name}, not '{Describe(_tok)}'.");
                return;
            }
            Next();
            _depth--;
            var index = _functions.IndexOf(name);
            if (index < 0)
            {
                index = _functions.Count;
                _functions.Add(name);
            }
            Emit(Op.Call, index, argc, 1 - argc, at);
            if (_stack > _maxStack) _maxStack = _stack;
        }

        /// <summary>Reads <c>name</c> or <c>prefix.name</c> at a name token.</summary>
        private bool Variable(out DialogueVariableRef v)
        {
            v = default;
            var first = _tok;
            Next();
            string? prefix = null;
            var name = first.Text!;
            if (_tok.Kind == Tok.Dot)
            {
                Next();
                if (_tok.Kind != Tok.Name)
                {
                    Fail($"Expected a variable name after '{first.Text}.'.");
                    return false;
                }
                prefix = name;
                name = _tok.Text!;
                Next();
                if (_tok.Kind == Tok.Dot)
                {
                    Fail("A variable has at most one prefix (global.name, local.name, speaker.name, role.name).");
                    return false;
                }
                if (_tok.Kind == Tok.LParen)
                {
                    Fail("Only registered functions can be called, by name: no members.", first.Start, _tok.Start - first.Start);
                    return false;
                }
            }
            var problem = resolver(prefix, name, out v);
            if (problem != null)
            {
                Fail(problem, first.Start, Math.Max(1, _tok.Start - first.Start));
                return false;
            }
            return true;
        }

        // ------------------------------------------------ lexer

        private char Peek()
        {
            var p = _pos;
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
            return p < text.Length ? text[p] : '\0';
        }

        private void Next()
        {
            if (_error != null)
            {
                _tok.Kind = Tok.End;
                return;
            }
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos])) _pos++;
            _tok = new Token { Start = _pos };
            if (_pos >= text.Length)
            {
                _tok.Kind = Tok.End;
                return;
            }
            var c = text[_pos];
            if (char.IsAsciiLetter(c) || c == '_')
            {
                var start = _pos;
                while (_pos < text.Length && (char.IsAsciiLetterOrDigit(text[_pos]) || text[_pos] == '_')) _pos++;
                var word = text[start.._pos];
                _tok.Length = _pos - start;
                _tok.Kind = word switch
                {
                    "true" => Tok.True,
                    "false" => Tok.False,
                    "none" => Tok.NoneLit,
                    "and" => Tok.And,
                    "or" => Tok.Or,
                    "not" => Tok.Not,
                    _ => Tok.Name,
                };
                _tok.Text = word;
                return;
            }
            if (char.IsAsciiDigit(c) || c == '.' && _pos + 1 < text.Length && char.IsAsciiDigit(text[_pos + 1]))
            {
                Number();
                return;
            }
            if (c is '"' or '\'')
            {
                String(c);
                return;
            }
            var two = _pos + 1 < text.Length ? text.AsSpan(_pos, 2) : default;
            var kind = two switch
            {
                "&&" => Tok.And,
                "||" => Tok.Or,
                "==" => Tok.Eq,
                "!=" => Tok.Neq,
                "<=" => Tok.Le,
                ">=" => Tok.Ge,
                "+=" => Tok.PlusAssign,
                "-=" => Tok.MinusAssign,
                "*=" => Tok.StarAssign,
                "/=" => Tok.SlashAssign,
                _ => Tok.End,
            };
            if (kind != Tok.End)
            {
                _tok.Kind = kind;
                _tok.Length = 2;
                _pos += 2;
                return;
            }
            kind = c switch
            {
                '(' => Tok.LParen,
                ')' => Tok.RParen,
                ',' => Tok.Comma,
                ';' => Tok.Semicolon,
                '.' => Tok.Dot,
                '!' => Tok.Not,
                '=' => Tok.Assign,
                '<' => Tok.Lt,
                '>' => Tok.Gt,
                '+' => Tok.Plus,
                '-' => Tok.Minus,
                '*' => Tok.Star,
                '/' => Tok.Slash,
                '%' => Tok.Percent,
                _ => Tok.End,
            };
            if (kind == Tok.End)
            {
                Fail(c is '&' or '|' ? $"'{c}' on its own isn't an operator: use '{c}{c}'." : $"Unexpected character '{c}'.", _pos, 1);
                return;
            }
            _tok.Kind = kind;
            _tok.Length = 1;
            _pos++;
        }

        private void Number()
        {
            var start = _pos;
            var isFloat = false;
            while (_pos < text.Length && char.IsAsciiDigit(text[_pos])) _pos++;
            if (_pos < text.Length && text[_pos] == '.' && _pos + 1 < text.Length && char.IsAsciiDigit(text[_pos + 1]))
            {
                isFloat = true;
                _pos++;
                while (_pos < text.Length && char.IsAsciiDigit(text[_pos])) _pos++;
            }
            if (_pos < text.Length && text[_pos] is 'e' or 'E')
            {
                var p = _pos + 1;
                if (p < text.Length && text[p] is '+' or '-') p++;
                if (p < text.Length && char.IsAsciiDigit(text[p]))
                {
                    isFloat = true;
                    _pos = p;
                    while (_pos < text.Length && char.IsAsciiDigit(text[_pos])) _pos++;
                }
            }
            if (_pos < text.Length && (char.IsAsciiLetter(text[_pos]) || text[_pos] == '_'))
            {
                Fail($"'{text[start..(_pos + 1)]}' isn't a number or a name.", start, _pos + 1 - start);
                return;
            }
            var span = text.AsSpan(start, _pos - start);
            _tok.Length = _pos - start;
            if (!isFloat)
            {
                if (!int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var i))
                {
                    Fail($"{span} doesn't fit an int (−2147483648 to 2147483647); write it as a float ({span}.0).", start, _pos - start);
                    return;
                }
                _tok.Kind = Tok.Int;
                _tok.Value = DialogueValue.Int(i);
                return;
            }
            if (!float.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) || !float.IsFinite(f))
            {
                Fail($"{span} isn't a finite float.", start, _pos - start);
                return;
            }
            _tok.Kind = Tok.Float;
            _tok.Value = DialogueValue.Float(f);
        }

        private void String(char quote)
        {
            var start = _pos++;
            var sb = new System.Text.StringBuilder();
            while (_pos < text.Length && text[_pos] != quote)
            {
                var c = text[_pos++];
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (_pos >= text.Length) break;
                var e = text[_pos++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case '\\' or '"' or '\'': sb.Append(e); break;
                    default:
                        Fail($"Unknown escape '\\{e}' (use \\n, \\t, \\\\, \\\" or \\').", _pos - 2, 2);
                        return;
                }
            }
            if (_pos >= text.Length)
            {
                Fail("The string isn't closed.", start, text.Length - start);
                return;
            }
            _pos++;
            _tok.Kind = Tok.String;
            _tok.Length = _pos - start;
            _tok.Text = sb.ToString();
            _tok.Value = DialogueValue.String(_tok.Text);
        }
    }
}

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
