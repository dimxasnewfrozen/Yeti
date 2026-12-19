using System.Globalization;
using Yeti.Assets;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M16 review: animation and sprite events must fire exactly once per pass at ordinary frame rates. The collector once
/// recomputed a step's end as <c>(double)start + delta</c> while the clock stored the float sum, so an event near a step
/// boundary fired in two steps or in none. These sweeps step the real clocks (<see cref="AnimatorTiming.Advance"/>,
/// <see cref="Animators"/>' step, <see cref="SpriteAnimationSystem.Advance"/>) over many loops and compare every
/// event's fire count with the instances lying in the whole unwrapped travel.
/// </summary>
public sealed class EventTimingSweepTests
{
    private static readonly float[] FrameSteps = [1f / 60f, 1f / 144f, 1f / 30f, 0.016f, 0.0071f];

    /// <summary>Per-event bookkeeping for one sweep: fire counts, the step of the last fire, and duplicates.</summary>
    private sealed class Tally(int events, double period)
    {
        public readonly int[] Count = new int[events];
        private readonly int[] _last = Enumerable.Repeat(-1, events).ToArray();
        public int Dups, Misses;

        public void Fire(int index, int step)
        {
            Count[index]++;
            var last = _last[index];
            if (last >= 0 && step - last < period * 0.5) Dups++;
            if (last >= 0 && step - last > period * 1.5) Misses++;
            _last[index] = step;
        }
    }

    /// <summary>
    /// How many instances of an event at <paramref name="e"/> the whole travel from <paramref name="a"/> to the
    /// unwrapped <paramref name="b"/> crosses, by the documented rule (an event at the duration is closed at the
    /// arrival end).
    /// </summary>
    private static int Expected(float e, float duration, double a, double b)
    {
        double d = duration;
        var n = 0;
        for (var k = Math.Floor(Math.Min(a, b) / d) - 2; k <= Math.Ceiling(Math.Max(a, b) / d) + 2; k++)
        {
            var u = e + k * d;
            var atEnd = e >= duration;
            if (b > a ? atEnd ? u > a && u <= b : u >= a && u < b
                      : atEnd ? u < a && u >= b : u <= a && u > b) n++;
        }
        return n;
    }

    /// <summary>
    /// Steps a looping <see cref="Animator"/> <paramref name="steps"/> times by <paramref name="dt"/> at
    /// <paramref name="speed"/>, collecting each step's events, then checks the totals against the whole travel.
    /// </summary>
    private static Tally Sweep(float[] times, float duration, float dt, float speed, float start, int steps)
    {
        var tally = new Tally(times.Length, duration / (dt * Math.Abs(speed)));
        var hits = new List<int>();
        var a = new Animator { Time = start, Speed = speed, Loop = true, Playing = true };
        var wraps = 0;
        for (var s = 0; s < steps; s++)
        {
            var from = a.Time;
            var delta = dt * a.Speed;
            AnimatorTiming.Advance(ref a, duration, dt);
            if (speed > 0 ? a.Time < from : a.Time > from) wraps++;
            hits.Clear();
            EventTiming.Collect(times, from, a.Time, delta, duration, loop: true, 64, hits);
            foreach (var h in hits) tally.Fire(h, s);
        }
        var end = speed > 0 ? (double)a.Time + wraps * (double)duration : (double)a.Time - wraps * (double)duration;
        for (var i = 0; i < times.Length; i++)
            Assert.True(Expected(times[i], duration, start, end) == tally.Count[i],
                $"dt={dt} speed={speed} D={duration:R} e={times[i]:R}: fired {tally.Count[i]}, expected {Expected(times[i], duration, start, end)}");
        return tally;
    }

    [Fact]
    public void Looping_events_fire_once_per_pass_at_common_frame_rates_and_speeds()
    {
        float[] speeds = [1f, 0.7f, 1.37f, 2.5f, -1f, -0.83f];
        foreach (var dt in FrameSteps)
            foreach (var speed in speeds)
                foreach (var duration in new[] { 0.5f, 1f, 1.2345f, 2f, 2.9f })
                {
                    var step = dt * Math.Abs(speed);
                    // On frame boundaries (multiples of the step, summed the way the clock sums them), off them, and
                    // at both ends.
                    var times = new List<float> { 0f, duration, 0.31f * duration, 0.777f * duration };
                    var t = 0f;
                    for (var k = 0; k < 400; k++)
                    {
                        t += step;
                        if (t >= duration) break;
                        if (k % 7 == 0) times.Add(t);
                        if (k % 11 == 0) times.Add(k * step);
                    }
                    var sorted = times.Where(x => x <= duration).Distinct().Order().ToArray();
                    var steps = (int)(duration / step * 30); // 30 passes
                    var tally = Sweep(sorted, duration, dt, speed, 0f, steps);
                    Assert.Equal(0, tally.Dups);
                    Assert.Equal(0, tally.Misses);
                }
    }

    /// <summary>Port of the review's skeletal repro (254 duplicates before the fix): 21 events across each clip.</summary>
    [Fact]
    public void Review_repro_skeletal_has_no_duplicates_or_misses()
    {
        int dups = 0, misses = 0;
        foreach (var dt in FrameSteps)
            for (var duration = 0.5f; duration < 3f; duration += 0.0417f)
            {
                var times = new float[21];
                for (var ei = 0; ei <= 20; ei++) times[ei] = duration * ei / 20f;
                var tally = Sweep(times, duration, dt, 1f, 0f, (int)(duration / dt * 50));
                dups += tally.Dups;
                misses += tally.Misses;
            }
        Assert.Equal((0, 0), (dups, misses));
    }

    [Fact]
    public void Animators_step_fires_once_per_pass_end_to_end()
    {
        foreach (var dt in new[] { 1f / 60f, 1f / 144f })
            foreach (var duration in new[] { 1f, 0.7f })
            {
                ClipEventDef[] defs = [new("start", 0f, true), new("third", 1f / 3f, true), new("onFrame", 7 * dt, false),
                    new("end", 1f, true)];
                var rig = new Rig(defs, duration);
                var counts = new Dictionary<string, int>();
                var steps = (int)(duration / dt * 20);
                for (var s = 0; s < steps; s++)
                {
                    rig.Animators.BeginEvents();
                    rig.Animators.Step(rig.Instance, rig.Entity, ref rig.Animator, rig.Clips, dt, out _, out _, out _, out _, out _);
                    foreach (var e in rig.Animators.Events) counts[e.Name] = counts.GetValueOrDefault(e.Name) + 1;
                }
                // 20 passes, minus whatever the float clock's drift leaves of the last one.
                var passes = (int)Math.Round(steps * (double)dt / duration);
                foreach (var name in new[] { "start", "third", "onFrame" })
                    Assert.InRange(counts[name], passes, passes + 1);
                Assert.InRange(counts["end"], passes - 1, passes); // never on the first frame
            }
    }

    private sealed class Rig
    {
        public readonly Animators Animators;
        public readonly AnimationClipsAsset Clips;
        public readonly SkinInstance Instance;
        public readonly Entity Entity;
        public Animator Animator;

        public Rig(ClipEventDef[] events, float duration)
        {
            var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.None });
            var assets = new AssetServer(new AssetConfig { Root = Path.GetTempPath(), HotReload = false });
            Animators = new Animators(new Models(new Window("t", 8, 8), assets));
            Clips = new AnimationClipsAsset { Count = 1, Names = ["Loop"], Durations = [duration], BoneCounts = [0], FileEvents = [events] };
            Entity = app.World.CreateEntity();
            Instance = new SkinInstance { Owner = Entity };
            Animator = new Animator(ModelAnimations.FromAssetId(7), "Loop");
        }
    }

    // ---------------------------------------------------------------- sprites

    /// <summary>
    /// Port of the review's sprite repro (3,610 duplicates and a miss before the fix): every frame of clips of 2..16
    /// frames at common sprite rates carries an event, stepped through the sprite clock and collector.
    /// </summary>
    [Fact]
    public void Review_repro_sprites_have_no_duplicates_or_misses()
    {
        var clips = new SpriteAnimations();
        var world = new App(new AppConfig { DefaultPlugins = DefaultPlugins.None }).World;
        var entity = world.CreateEntity();
        int dups = 0, misses = 0;
        foreach (var dt in new[] { 1f / 60f, 1f / 144f, 1f / 30f, 0.016f })
            foreach (var fps in new[] { 8f, 10f, 12f, 15f, 24f, 30f })
                for (var frameCount = 2; frameCount <= 16; frameCount++)
                {
                    var frames = new Rect[frameCount];
                    var id = clips.Add($"sweep-{dt}-{fps}-{frameCount}", frames, fps);
                    for (var f = 0; f < frameCount; f++) clips.AddEvent(id, f, f.ToString(CultureInfo.InvariantCulture));
                    Assert.True(clips.TryGet(id, out var clip));
                    var period = clip.Duration / dt;
                    var tally = new Tally(frameCount, period);
                    var a = new SpriteAnimator(id);
                    var wraps = 0;
                    var steps = (int)(period * 40);
                    for (var s = 0; s < steps; s++)
                    {
                        var from = a.Time;
                        clips.BeginEvents();
                        SpriteAnimationSystem.Advance(ref a, clip.Duration, clip.Loop, dt);
                        if (a.Time < from) wraps++;
                        clips.CollectEvents(entity, id, clip, from, a.Time, dt * a.Speed);
                        foreach (var e in clips.Events) tally.Fire(e.Frame, s);
                    }
                    var end = (double)a.Time + wraps * (double)clip.Duration;
                    for (var f = 0; f < frameCount; f++)
                        Assert.Equal(Expected(f / fps, clip.Duration, 0, end), tally.Count[f]);
                    dups += tally.Dups;
                    misses += tally.Misses;
                }
        Assert.Equal((0, 0), (dups, misses));
    }

    // ---------------------------------------------------------------- edge rules

    [Fact]
    public void Zero_length_clips_fire_their_events_once_on_the_step_that_plays_them()
    {
        float[] times = [0f, 0f];
        var a = new Animator { Speed = 1, Loop = true, Playing = true };
        var hits = new List<int>();
        AnimatorTiming.Advance(ref a, 0f, 1f / 60f);
        EventTiming.Collect(times, 0f, a.Time, 1f / 60f, 0f, loop: true, 64, hits);
        Assert.Equal([0, 1], hits);
        Assert.False(a.Playing); // the clock stops a zero-length clip, so it never steps (or fires) again
        Assert.True(a.Finished);

        // Through Animators.
        var rig = new Rig([new ClipEventDef("once", 0f, false)], 0f);
        var fired = 0;
        for (var s = 0; s < 5; s++)
        {
            rig.Animators.BeginEvents();
            rig.Animators.Step(rig.Instance, rig.Entity, ref rig.Animator, rig.Clips, 1f / 60f, out _, out _, out _, out _, out _);
            fired += rig.Animators.Events.Length;
        }
        Assert.Equal(1, fired);
    }

    [Fact]
    public void A_looping_end_event_fires_on_the_wrap_not_on_the_first_frame()
    {
        var rig = new Rig([new ClipEventDef("end", 1f, true), new ClipEventDef("begin", 0f, true)], 1f);
        string[] Step(float dt)
        {
            rig.Animators.BeginEvents();
            rig.Animators.Step(rig.Instance, rig.Entity, ref rig.Animator, rig.Clips, dt, out _, out _, out _, out _, out _);
            return rig.Animators.Events.ToArray().Select(e => e.Name).ToArray();
        }
        Assert.Equal(["begin"], Step(0.25f)); // the start: "end" stays silent
        Assert.Empty(Step(0.5f));
        Assert.Equal(["end"], Step(0.25f)); // lands exactly on the wrap: arriving fires "end"...
        Assert.Equal(["begin"], Step(0.25f)); // ...and leaving 0 fires "begin" (each once)
        Assert.Empty(Step(0.5f));
        Assert.Equal(["end", "begin"], Step(0.5f)); // passes the wrap

        // Backwards, "end" is likewise not fired by leaving the end; it fires on arriving back through 0 (the wrap).
        var back = new List<int>();
        EventTiming.Collect([0f, 1f], 1f, 0.75f, -0.25f, 1f, loop: true, 64, back);
        Assert.Equal([0], back); // only the event at 0, the instant being left
        back.Clear();
        EventTiming.Collect([0f, 1f], 0.25f, 0.75f, -0.5f, 1f, loop: true, 64, back);
        Assert.Equal([0, 1], back); // (-0.25, 0.25] passes 0, then [-0.25, 0.25) arrives at the end instant
    }
}
