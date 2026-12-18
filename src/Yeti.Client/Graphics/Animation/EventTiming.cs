namespace Yeti.Graphics;

/// <summary>
/// Which timed events a playhead crosses in one step: the arithmetic behind <see cref="Animators.Events"/> and
/// <see cref="SpriteAnimations.Events"/>, kept pure (no ECS, no raylib) so it can be tested headless.
/// </summary>
/// <remarks>
/// <para><b>Crossing rule.</b> Moving forward from <c>start</c> by <c>delta</c> covers the half-open span
/// [start, start + delta): an event exactly at the start fires (a clip played from 0 fires its event at 0 on its first
/// step), one exactly at the end fires on the next step, so consecutive steps fire every event exactly once. Moving
/// backwards covers (start + delta, start].</para>
/// <para><b>Loops</b> unwrap time: a step that wraps fires the events after the playhead, then those from the start
/// of the next pass, in order; a step longer than the clip fires each event once per pass it covers (fast playback).
/// On a looping clip, times 0 and <c>duration</c> are the same instant, so events at both fire together at the wrap.</para>
/// <para><b>One-shot clips</b> stop at their ends; the step that reaches the end also fires events exactly at the end.</para>
/// <para>The playhead's position before the step is wherever it is: setting the time directly (scrubbing) is never a
/// crossing, because only the step's own span is scanned.</para>
/// </remarks>
internal static class EventTiming
{
    /// <summary>
    /// Appends to <paramref name="hits"/>, in the order they are crossed, the indices of the events in
    /// <paramref name="times"/> (sorted ascending, within 0..<paramref name="duration"/>) that a playhead crosses moving
    /// from <paramref name="start"/> by <paramref name="delta"/>, at most <paramref name="max"/> of them.
    /// </summary>
    public static void Collect(ReadOnlySpan<float> times, float start, float delta, float duration, bool loop, int max, List<int> hits)
    {
        if (times.IsEmpty || max <= 0 || delta == 0 || !float.IsFinite(delta) || !float.IsFinite(start) || !float.IsFinite(duration)) return;
        var added = 0;
        if (!loop || !(duration > 0))
        {
            var d = Math.Max(duration, 0f);
            var s = Math.Clamp(start, 0f, d);
            var raw = start + delta;
            if (delta > 0)
            {
                var reached = raw >= d && s < d; // this step arrives at the end (not one already parked there)
                var end = Math.Min(raw, d);
                for (var i = 0; i < times.Length && added < max; i++)
                {
                    var e = times[i];
                    if (e >= s && (e < end || reached && e <= d)) { hits.Add(i); added++; }
                }
            }
            else
            {
                var reached = raw <= 0 && s > 0;
                var end = Math.Max(raw, 0f);
                for (var i = times.Length - 1; i >= 0 && added < max; i--)
                {
                    var e = times[i];
                    if (e <= s && (e > end || reached && e >= 0)) { hits.Add(i); added++; }
                }
            }
            return;
        }

        // Looping: every event recurs at e + k * duration. Doubles keep the pass arithmetic exact enough at high speed.
        double D = duration, a = start, b = (double)start + delta;
        if (delta > 0)
        {
            var first = Math.Floor((a - D) / D);
            var last = Math.Ceiling(b / D);
            for (var k = first; k <= last && added < max; k++)
                for (var i = 0; i < times.Length && added < max; i++)
                {
                    var u = times[i] + k * D;
                    if (u >= a && u < b) { hits.Add(i); added++; }
                }
        }
        else
        {
            var first = Math.Ceiling(a / D);
            var last = Math.Floor((b - D) / D);
            for (var k = first; k >= last && added < max; k--)
                for (var i = times.Length - 1; i >= 0 && added < max; i--)
                {
                    var u = times[i] + k * D;
                    if (u <= a && u > b) { hits.Add(i); added++; }
                }
        }
    }

    /// <summary>
    /// Sorts <paramref name="times"/> ascending, moving <paramref name="names"/> with them; equal times keep their order
    /// (insertion sort: event lists are short, and this runs only when they change).
    /// </summary>
    public static void Sort(Span<float> times, Span<string> names)
    {
        for (var i = 1; i < times.Length; i++)
        {
            var t = times[i];
            var n = names[i];
            var j = i - 1;
            while (j >= 0 && times[j] > t)
            {
                times[j + 1] = times[j];
                names[j + 1] = names[j];
                j--;
            }
            times[j + 1] = t;
            names[j + 1] = n;
        }
    }
}
