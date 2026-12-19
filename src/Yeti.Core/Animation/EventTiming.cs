namespace Yeti.Animation;

/// <summary>
/// Which timed events a playhead crosses in one step: the arithmetic behind <c>Animators.Events</c> (Yeti.Client),
/// <c>SpriteAnimations.Events</c> and the headless <see cref="AnimationTiming"/>, kept pure (no ECS, no raylib) so it can be tested headless.
/// </summary>
/// <remarks>
/// <para><b>Crossing rule.</b> A step moves the playhead from the stored time <c>start</c> to the stored time
/// <c>end</c> (what the clock keeps after the step, wrapped or clamped). Moving forward covers the half-open span
/// [start, end): an event exactly at the start fires (a clip played from 0 fires its event at 0 on its first step), one
/// exactly at the end fires on the next step, so consecutive steps fire every event exactly once. Moving backwards
/// covers (end, start].</para>
/// <para><b>Exact endpoints.</b> The span's ends are the stored times themselves, not <c>start + delta</c> recomputed
/// here: float and double sums round differently, and a recomputed end that disagrees with the next step's start makes
/// an event near it fire twice or not at all. Loops unwrap <c>end</c> by whole durations (in doubles, which hold
/// <c>e + k * duration</c> exactly for float inputs), so every comparison is exact.</para>
/// <para><b>Loops</b> unwrap time: a step that wraps fires the events after the playhead, then those from the start
/// of the next pass, in order; a step longer than the clip fires each event once per pass it covers (fast playback).
/// On a looping clip, times 0 and <c>duration</c> are the same instant. An event at 0 fires when playback leaves or
/// passes that instant (including the first step from 0); an event exactly at <c>duration</c> fires only when playback
/// <i>arrives</i> there, so on an actual wrap and never on the first step of a play from 0. Its span is closed at the
/// arrival end instead: (start, end] forward, [end, start) backwards.</para>
/// <para><b>One-shot clips</b> stop at their ends; the step that reaches the end also fires events exactly at the end.
/// <b>Zero-length clips</b> (duration 0) fire all their events on the single step that plays them.</para>
/// <para>The playhead's position before the step is wherever it is: setting the time directly (scrubbing) is never a
/// crossing, because only the step's own span is scanned.</para>
/// </remarks>
internal static class EventTiming
{
    /// <summary>
    /// Appends to <paramref name="hits"/>, in the order they are crossed, the indices of the events in
    /// <paramref name="times"/> (sorted ascending, within 0..<paramref name="duration"/>) that a playhead crosses moving
    /// from the stored time <paramref name="start"/> to the stored time <paramref name="end"/>, at most
    /// <paramref name="max"/> of them. <paramref name="delta"/> is the signed distance the clock tried to move: its
    /// sign gives the direction, and on a loop it picks how many whole passes lie between <paramref name="start"/> and
    /// <paramref name="end"/>.
    /// </summary>
    public static void Collect(ReadOnlySpan<float> times, float start, float end, float delta, float duration, bool loop, int max, List<int> hits)
    {
        if (times.IsEmpty || max <= 0 || delta == 0 || !float.IsFinite(delta) || !float.IsFinite(start) || !float.IsFinite(end)
            || !float.IsFinite(duration)) return;
        var added = 0;
        if (!(duration > 0))
        {
            // A zero-length clip: everything sits at 0, and the one step that plays it fires it all.
            for (var i = 0; i < times.Length && added < max; i++) { hits.Add(delta > 0 ? i : times.Length - 1 - i); added++; }
            return;
        }
        if (!loop)
        {
            var d = duration;
            var s = Math.Clamp(start, 0f, d);
            if (delta > 0)
            {
                var reached = end >= d && s < d; // this step arrives at the end (not one already parked there)
                var stop = Math.Min(end, d);
                for (var i = 0; i < times.Length && added < max; i++)
                {
                    var e = times[i];
                    if (e >= s && (e < stop || reached && e <= d)) { hits.Add(i); added++; }
                }
            }
            else
            {
                var reached = end <= 0 && s > 0;
                var stop = Math.Max(end, 0f);
                for (var i = times.Length - 1; i >= 0 && added < max; i--)
                {
                    var e = times[i];
                    if (e <= s && (e > stop || reached && e >= 0)) { hits.Add(i); added++; }
                }
            }
            return;
        }

        // Looping: every event recurs at e + k * duration. The span is [a, b) with a = start and b = end unwrapped by
        // whole passes, so the next step's start is exactly this step's end.
        double period = duration, a = start;
        var b = end + Math.Round(((double)start + delta - end) / period) * period;
        if (delta > 0)
        {
            var first = Math.Floor((a - period) / period);
            var last = Math.Ceiling(b / period);
            for (var k = first; k <= last && added < max; k++)
                for (var i = 0; i < times.Length && added < max; i++)
                {
                    var u = times[i] + k * period;
                    var crossed = times[i] >= duration ? u > a && u <= b : u >= a && u < b;
                    if (crossed) { hits.Add(i); added++; }
                }
        }
        else
        {
            var first = Math.Ceiling(a / period);
            var last = Math.Floor((b - period) / period);
            for (var k = first; k >= last && added < max; k--)
                for (var i = times.Length - 1; i >= 0 && added < max; i--)
                {
                    var u = times[i] + k * period;
                    var crossed = times[i] >= duration ? u < a && u >= b : u <= a && u > b;
                    if (crossed) { hits.Add(i); added++; }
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
