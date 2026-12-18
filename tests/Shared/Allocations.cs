namespace Yeti.Testing;

/// <summary>
/// Steady-state allocation checks that don't flake under load. Linked into the test projects that measure allocations.
/// </summary>
/// <remarks>
/// The runtime can do one-time work on the test thread inside a measured window (tiered and PGO recompilation, a few KB
/// once), more likely when the machine is busy running other tests. A real per-call allocation shows in every window,
/// so the check is the cleanest of several windows. Warm the code up before measuring, and keep the measured action's
/// delegate (and anything it captures) created outside it.
/// </remarks>
internal static class Allocations
{
    /// <summary>The fewest bytes this thread allocated running <paramref name="run"/> once per window, over up to <paramref name="windows"/> windows (stopping at 0).</summary>
    public static long Fewest(Action run, int windows = 5)
    {
        var fewest = long.MaxValue;
        for (var window = 0; window < windows && fewest != 0; window++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            run();
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return fewest;
    }

    /// <summary>Asserts that <paramref name="run"/> allocates nothing in at least one of <paramref name="windows"/> windows.</summary>
    public static void AssertNone(Action run, int windows = 5) => Xunit.Assert.Equal(0, Fewest(run, windows));
}
