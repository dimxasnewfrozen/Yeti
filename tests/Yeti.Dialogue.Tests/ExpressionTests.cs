namespace Yeti.Dialogue.Tests;

public class ExpressionTests
{
    private static DialogueValue Eval(string text, DialogueVariables? vars = null, DialogueFunctions? functions = null) =>
        DialogueExpression.Parse(text).Evaluate(vars ?? new DialogueVariables(), functions ?? new DialogueFunctions());

    [Theory]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("(1 + 2) * 3", 9)]
    [InlineData("10 - 4 - 3", 3)]          // left-associative
    [InlineData("2 * 3 % 4", 2)]           // same level, left to right
    [InlineData("-2 * 3", -6)]
    [InlineData("- -4", 4)]
    [InlineData("7 / 2", 3)]               // int division truncates
    [InlineData("-7 / 2", -3)]
    [InlineData("7 % 3", 1)]
    [InlineData("1 + 2 * (3 - 1) / 2", 3)]
    public void Arithmetic_follows_precedence_and_int_rules(string text, int expected)
    {
        var v = Eval(text);
        Assert.Equal(DialogueValueType.Int, v.Type);
        Assert.Equal(expected, v.AsInt);
    }

    [Theory]
    [InlineData("1 < 2 == true", true)]
    [InlineData("!false && true || false", true)]
    [InlineData("!(true && false)", true)]
    [InlineData("true || false && false", true)]   // && binds tighter than ||
    [InlineData("(true || false) && false", false)]
    [InlineData("not true or 1 == 1 and 2 > 1", true)]
    [InlineData("2 == 2.0", true)]
    [InlineData("1 != 1.5", true)]
    [InlineData("\"abc\" < \"abd\"", true)]
    [InlineData("'x' == \"x\"", true)]
    [InlineData("none == none", true)]
    [InlineData("none == false", false)]
    [InlineData("3 >= 3 && 3 <= 3 && 4 > 3", true)]
    public void Logic_and_comparisons(string text, bool expected)
    {
        var v = Eval(text);
        Assert.Equal(DialogueValueType.Bool, v.Type);
        Assert.Equal(expected, v.AsBool);
    }

    [Fact]
    public void Types_promote_and_join()
    {
        var f = Eval("7.0 / 2");
        Assert.Equal(DialogueValueType.Float, f.Type);
        Assert.Equal(3.5f, f.AsFloat);
        Assert.Equal(DialogueValueType.Float, Eval("1 + 0.5").Type);
        Assert.Equal(2.5e3f, Eval("2.5e3").AsFloat);
        Assert.Equal("gold: 12", Eval("\"gold: \" + 12").AsString);
        Assert.Equal("a\"b\n", Eval("\"a\\\"b\\n\"").AsString);
        Assert.Equal(DialogueValueType.Bool, Eval("1 && 2").Type); // logic gives bools
        Assert.True(Eval("\"x\"").IsTruthy);
        Assert.False(Eval("\"\"").IsTruthy);
        Assert.False(Eval("0.0").IsTruthy);
    }

    [Theory]
    [InlineData("", "Expected an expression", 0)]
    [InlineData("1 +", "ends too early", 3)]
    [InlineData("(1 + 2", "Expected ')'", 6)]
    [InlineData("a = 1", "compare with '=='", 2)]
    [InlineData("\"abc", "isn't closed", 0)]
    [InlineData("1 @ 2", "Unexpected character '@'", 2)]
    [InlineData("a & b", "use '&&'", 2)]
    [InlineData("a.b.c", "at most one prefix", 3)]
    [InlineData("99999999999", "doesn't fit an int", 0)]
    [InlineData("12abc", "isn't a number or a name", 0)]
    [InlineData("min(1, 2", "Expected ',' or ')'", 8)]
    [InlineData("1 2", "Unexpected '2'", 2)]
    public void Syntax_errors_say_what_and_where(string text, string message, int position)
    {
        Assert.False(DialogueExpression.TryParse(text, DialogueExpressionKind.Value, out _, out var error));
        Assert.Contains(message, error.Message);
        Assert.Equal(position, error.Position);
        var thrown = Assert.Throws<DialogueSyntaxException>(() => DialogueExpression.Parse(text));
        Assert.Equal(error, thrown.Error);
    }

    [Theory]
    [InlineData("x == 1", "assign with '='")]
    [InlineData("x = ", "Expected a value")]
    [InlineData("x = 1 y = 2", "Expected ';'")]
    [InlineData("1 = x", "Expected a variable")]
    public void Assignment_syntax_errors(string text, string message)
    {
        Assert.False(DialogueExpression.TryParse(text, DialogueExpressionKind.Assignments, out _, out var error));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Assignments_write_variables_in_order()
    {
        var vars = new DialogueVariables();
        vars.SetActor("robot", "trust", 5);
        var e = DialogueExpression.Parse("global.x = 1; global.x += 2; global.y = global.x * 2; robot.trust -= 1;", DialogueExpressionKind.Assignments);
        e.Evaluate(vars);
        Assert.Equal(3, vars.GetGlobal("x").AsInt);
        Assert.Equal(6, vars.GetGlobal("y").AsInt);
        Assert.Equal(4, vars.GetActor("robot", "trust").AsInt);
        Assert.Throws<DialogueEvaluationException>(() => e.Evaluate(new DialogueVariables())); // none - 1 is a type error
        Assert.Equal(["global.x", "global.y", "robot.trust"], e.Writes.Select(w => w.ToString()));
        Assert.Contains(e.Reads, r => r.ToString() == "global.x");
    }

    [Theory]
    [InlineData("1 / 0", "Division by zero")]
    [InlineData("1.5 % 0", "Division by zero")]
    [InlineData("true + 1", "needs numbers")]
    [InlineData("-\"a\"", "needs a number")]
    [InlineData("\"a\" < 1", "needs numbers")]
    [InlineData("nope(1)", "Unknown function 'nope'")]
    [InlineData("abs(1, 2)", "takes 1 argument")]
    [InlineData("abs(\"x\")", "needs a number")]
    [InlineData("global.unset + 1", "none (an unset variable?)")]
    public void Evaluation_errors_name_the_problem(string text, string message)
    {
        var e = Assert.Throws<DialogueEvaluationException>(() => Eval(text));
        Assert.Contains(message, e.Message);
        Assert.Contains(text, e.Message);
    }

    [Fact]
    public void Registered_functions_are_called_by_name_and_short_circuit_skips_them()
    {
        var calls = 0;
        var functions = new DialogueFunctions();
        functions.Register("twice", (args, _) => { calls++; return args[0].AsInt * 2; }, 1, 1);
        functions.Register("has_item", (args, _) => { calls++; return args[0].AsString == "key"; }, 1, 1);
        Assert.Equal(42, Eval("twice(21)", functions: functions).AsInt);
        Assert.True(Eval("has_item(\"key\") && twice(2) == 4", functions: functions).AsBool);
        Assert.Equal(3, calls);
        Assert.False(Eval("false && twice(1) == 2", functions: functions).AsBool);
        Assert.True(Eval("true || twice(1) == 2", functions: functions).AsBool);
        Assert.Equal(3, calls); // short-circuited
        Assert.Equal(["twice"], DialogueExpression.Parse("twice(twice(1))").Functions);
        Assert.Throws<ArgumentException>(() => functions.Register("not ok", (_, _) => 0));
        Assert.Throws<ArgumentException>(() => functions.Register("true", (_, _) => 0));
    }

    [Fact]
    public void Built_in_functions()
    {
        Assert.Equal(1, Eval("min(3, 1, 2)").AsInt);
        Assert.Equal(2.5f, Eval("max(1, 2.5)").AsFloat);
        Assert.Equal(4, Eval("abs(-4)").AsInt);
        Assert.Equal(-2, Eval("floor(-1.5)").AsInt);
        Assert.Equal(3, Eval("round(2.5)").AsInt);
        Assert.Throws<DialogueEvaluationException>(() => Eval("random(1, 6)")); // needs a conversation
    }

    [Theory]
    [InlineData("System.IO.File.Delete(\"x\")")]
    [InlineData("typeof(System.Environment)")]
    [InlineData("global.Exit()")]
    [InlineData("x.GetType()")]
    [InlineData("new object()")]
    [InlineData("a[0]")]
    [InlineData("$\"{x}\"")]
    [InlineData("x => x")]
    [InlineData("@x")]
    public void Nothing_but_variables_and_registered_functions_is_reachable(string text)
    {
        // Member access, indexing, lambdas, construction: the grammar has none of them, so they don't parse...
        var parsed = DialogueExpression.TryParse(text, DialogueExpressionKind.Value, out var e, out _);
        if (!parsed) return;
        // ...and what does parse can only call registered functions: with none registered, evaluation fails safely.
        Assert.Throws<DialogueEvaluationException>(() => e!.Evaluate(new DialogueVariables(), new DialogueFunctions(builtIns: false)));
    }

    [Fact]
    public void Parsing_is_bounded()
    {
        var deep = new string('(', 100) + "1" + new string(')', 100);
        Assert.False(DialogueExpression.TryParse(deep, DialogueExpressionKind.Value, out _, out var error));
        Assert.Contains("nests deeper", error.Message);
        Assert.False(DialogueExpression.TryParse(new string('!', 200) + "true", DialogueExpressionKind.Value, out _, out error));
        Assert.Contains("nests deeper", error.Message);
        var many = "min(" + string.Join(",", Enumerable.Repeat("1", 20)) + ")";
        Assert.False(DialogueExpression.TryParse(many, DialogueExpressionKind.Value, out _, out error));
        Assert.Contains("at most", error.Message);
        Assert.False(DialogueExpression.TryParse(new string('1', DialogueExpression.MaxLength + 1), DialogueExpressionKind.Value, out _, out error));
        Assert.Contains("longer than", error.Message);
        var fine = new string('(', 40) + "1" + new string(')', 40);
        Assert.Equal(1, Eval(fine).AsInt);
    }

    [Fact]
    public void Values_compare_and_hash_consistently()
    {
        Assert.Equal(DialogueValue.Int(2), DialogueValue.Float(2f));
        Assert.Equal(DialogueValue.Int(2).GetHashCode(), DialogueValue.Float(2f).GetHashCode());
        Assert.NotEqual(DialogueValue.Int(1), DialogueValue.Bool(true));
        Assert.NotEqual(DialogueValue.String("1"), DialogueValue.Int(1));
        Assert.Equal(DialogueValue.None, DialogueValue.String(null));
        Assert.Equal("2.0", DialogueValue.Float(2f).ToLiteral());
        Assert.Equal("\"a\\\"b\"", DialogueValue.String("a\"b").ToLiteral());
#pragma warning disable CA1305 // the parameterless ToString (invariant) is what this asserts
        Assert.Equal("true", DialogueValue.Bool(true).ToString());
#pragma warning restore CA1305
    }
}
