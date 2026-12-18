namespace Yeti.Editor.Tests;

/// <summary>
/// The editor's process-wide reflection caches (component info, entity-field walks, nullable strings) are shared by
/// every App's editor in the process; several Apps ask at once in tests. They must answer the same on every thread.
/// </summary>
public sealed class SharedCacheTests
{
    [Fact]
    public void Editor_type_caches_answer_the_same_from_many_threads_at_once()
    {
        var types = typeof(App).Assembly.GetTypes().Concat(typeof(Graphics.Sprite).Assembly.GetTypes())
            .Where(t => t is { IsValueType: true, IsGenericTypeDefinition: false } && typeof(IComponent).IsAssignableFrom(t)).ToArray();
        var fields = typeof(Graphics.LookAtIK).GetFields().Concat(typeof(Name).GetFields()).Where(f => f.FieldType == typeof(string)).ToArray();
        Assert.NotEmpty(types);
        string Answer()
        {
            var parts = new List<string>();
            foreach (var t in types)
                parts.Add($"{t.Name}:{ComponentInfo.For(t)?.Name ?? "-"}:{EntityFields.Has(t)}");
            foreach (var f in fields) parts.Add($"{f.Name}:{FieldEditor.IsNullableString(f)}");
            foreach (var t in types) parts.Add(FieldEditor.Placeholder(t)?.GetType().Name ?? "null");
            return string.Join(",", parts);
        }

        var answers = new string[16];
        using var start = new Barrier(answers.Length);
        var threads = Enumerable.Range(0, answers.Length).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            try { answers[i] = Answer(); }
            catch (Exception e) { answers[i] = e.ToString(); } // a failure, not a crashed test host
        })).ToArray();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        Assert.Single(answers.Distinct());
        Assert.Equal(Answer(), answers[0]);
        Assert.Contains("Transform3D:Transform3D:False", answers[0]);
        Assert.Contains("TwoBoneIK:TwoBoneIK:True", answers[0]); // it names entities
    }
}
