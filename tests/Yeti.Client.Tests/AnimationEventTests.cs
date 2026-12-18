using System.Numerics;
using System.Text;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Client.Tests;

/// <summary>
/// M16 animation events: the crossing rules (<see cref="EventTiming"/>), skeletal events through
/// <see cref="Animators"/>' clock step (loops, fast playback, crossfades, setting the time, code and file sources,
/// scripts), the event-table and glTF-extras parsers, and sprite frame events. No GPU: clip sets are built by hand.
/// </summary>
public sealed class AnimationEventTests
{
    // ---------------------------------------------------------------- EventTiming

    /// <summary>One step through the real clock (<see cref="AnimatorTiming.Advance"/>), collecting over its stored times.</summary>
    private static List<int> Hits(float[] times, float start, float delta, float duration, bool loop, int max = 64)
    {
        var hits = new List<int>();
        var a = new Animator { Time = start, Speed = MathF.Sign(delta), Loop = loop, Playing = true };
        AnimatorTiming.Advance(ref a, duration, MathF.Abs(delta));
        EventTiming.Collect(times, start, a.Time, delta, duration, loop, max, hits);
        return hits;
    }

    [Fact]
    public void Consecutive_steps_fire_each_event_exactly_once_and_the_start_is_inclusive()
    {
        float[] times = [0f, 0.25f, 0.5f];
        Assert.Equal([0, 1], Hits(times, 0f, 0.5f, 1f, loop: false)); // [0, 0.5): 0.5 waits for the next step
        Assert.Equal([2], Hits(times, 0.5f, 0.1f, 1f, loop: false));
        Assert.Empty(Hits(times, 0.6f, 0.3f, 1f, loop: false));
        Assert.Empty(Hits(times, 0.3f, 0f, 1f, loop: true)); // no movement, no events
    }

    [Fact]
    public void A_looping_step_that_wraps_fires_the_rest_of_the_pass_then_the_next_start()
    {
        float[] times = [0.1f, 0.9f];
        Assert.Equal([1, 0], Hits(times, 0.8f, 0.4f, 1f, loop: true)); // 0.9, then 1.1 = next pass's 0.1
        Assert.Equal([0], Hits(times, 0.05f, 0.1f, 1f, loop: true));
    }

    [Fact]
    public void Fast_playback_fires_once_per_pass_covered_up_to_the_cap()
    {
        float[] times = [0.25f];
        Assert.Equal(3, Hits(times, 0f, 3f, 1f, loop: true).Count); // three passes in one step
        Assert.Equal(2, Hits(times, 0f, 3f, 1f, loop: true, max: 2).Count);
        Assert.Single(Hits(times, 0f, 3f, 1f, loop: false)); // a one-shot clip stops at its end
    }

    [Fact]
    public void One_shot_clips_fire_their_end_event_on_the_finishing_step_only()
    {
        float[] times = [1f];
        Assert.Empty(Hits(times, 0.5f, 0.4f, 1f, loop: false));
        Assert.Equal([0], Hits(times, 0.9f, 0.4f, 1f, loop: false));
        Assert.Empty(Hits(times, 1f, 0.4f, 1f, loop: false)); // already parked at the end
    }

    [Fact]
    public void Backwards_playback_crosses_events_backwards()
    {
        float[] times = [0.2f, 0.5f, 0.8f];
        Assert.Equal([1, 0], Hits(times, 0.6f, -0.5f, 1f, loop: false)); // (0.1, 0.6]: 0.5 then 0.2
        Assert.Equal([0, 2], Hits(times, 0.3f, -0.6f, 1f, loop: true)); // (-0.3, 0.3]: 0.2, then wraps back past 0.8
    }

    // ---------------------------------------------------------------- skeletal events through Animators

    private sealed class Rig
    {
        public readonly App App = new(new AppConfig { DefaultPlugins = DefaultPlugins.None });
        public readonly Animators Animators;
        public readonly AnimationClipsAsset Clips;
        public readonly SkinInstance Instance;
        public readonly Entity Entity;
        public Animator Animator;

        public Rig(ClipEventDef[][]? fileEvents = null)
        {
            var assets = new AssetServer(new AssetConfig { Root = Path.GetTempPath(), HotReload = false });
            Animators = new Animators(new Models(new Window("t", 8, 8), assets));
            Clips = new AnimationClipsAsset
            {
                Count = 2, Names = ["Walk", "Run"], Durations = [1f, 0.5f], BoneCounts = [0, 0],
                FileEvents = fileEvents ?? [[], []],
            };
            Entity = App.World.CreateEntity();
            Instance = new SkinInstance { Owner = Entity };
            Animator = new Animator(ModelAnimations.FromAssetId(7), "Walk");
        }

        /// <summary>One frame: returns the names fired.</summary>
        public string[] Step(float dt)
        {
            Animators.BeginEvents();
            Animators.Step(Instance, Entity, ref Animator, Clips, dt, out _, out _, out _, out _, out _);
            return Animators.Events.ToArray().Select(e => e.Name).ToArray();
        }
    }

    [Fact]
    public void Events_from_files_and_code_merge_by_time_and_resolve_normalized_times()
    {
        var rig = new Rig([[new ClipEventDef("late", 0.75f, false)], []]);
        rig.Animators.AddEvent(rig.Animator.Animations, "walk", "half", 0.5f, normalized: true); // clip names ignore case
        rig.Animators.AddEvent(rig.Animator.Animations, "Run", "elsewhere", 0f);
        Assert.Empty(rig.Step(0.4f));
        Assert.Equal(["half"], rig.Step(0.2f));
        Assert.Equal(["late"], rig.Step(0.2f));
        var e = rig.Animators.Events[0];
        Assert.Equal((rig.Entity, "Walk", 0.75f), (e.Entity, e.Clip, e.Time));

        Assert.Equal(1, rig.Animators.RemoveEvents(rig.Animator.Animations, name: "half"));
        rig.Animator.Time = 0.4f;
        Assert.Empty(rig.Step(0.2f)); // removed events stop at once
    }

    [Fact]
    public void Loops_and_fast_playback_fire_every_crossing()
    {
        var rig = new Rig([[new ClipEventDef("step", 0.5f, false)], []]);
        Assert.Empty(rig.Step(0.4f));
        Assert.Equal(["step"], rig.Step(0.4f));
        Assert.Equal(["step"], rig.Step(1f)); // 0.8 → 1.8 wraps and crosses 1.5
        rig.Animator.Speed = 4f;
        Assert.Equal(4, rig.Step(1f).Length); // 4 passes in one frame
        rig.Animators.MaxEventsPerAnimator = 2;
        Assert.Equal(2, rig.Step(1f).Length);
    }

    [Fact]
    public void Setting_the_time_or_pausing_fires_nothing_for_the_jump()
    {
        var rig = new Rig([[new ClipEventDef("step", 0.5f, false)], []]);
        rig.Step(0.1f);
        rig.Animator.Time = 0.9f; // scrubbed past the event
        Assert.Empty(rig.Step(0.05f));
        rig.Animator.Playing = false;
        rig.Animator.Time = 0.4f;
        Assert.Empty(rig.Step(0.2f));
        rig.Animator.Playing = true;
        Assert.Equal(["step"], rig.Step(0.2f)); // playback from the new time fires as usual
    }

    [Fact]
    public void A_crossfade_fires_only_the_target_clip_from_its_start()
    {
        var rig = new Rig([[new ClipEventDef("walk", 0.1f, false)], [new ClipEventDef("run", 0f, false)]]);
        rig.Step(0.5f);
        Assert.Equal(0, rig.Instance.ClipIndex);
        rig.Animator.Clip = "Run";
        rig.Animator.Time = 0f; // what Animators.Play does
        rig.Animator.CrossFade = 0.3f;
        var fired = rig.Step(0.6f); // the walk would cross 0.1 again while blending out: silent
        Assert.Equal(["run", "run"], fired); // 0 at the start, then the wrap at 0.5
        Assert.Equal(-1, rig.Instance.PreviousIndex); // the fade is over
    }

    [Fact]
    public void One_shot_clips_fire_their_last_event_and_stop()
    {
        var rig = new Rig([[new ClipEventDef("end", 1f, true)], []]);
        rig.Animator.Loop = false;
        Assert.Equal(["end"], rig.Step(2f));
        Assert.True(rig.Animator.Finished);
        Assert.Empty(rig.Step(1f));
    }

    private sealed class Listener : Script, IScriptHandler<AnimationEvent>, IScriptHandler<SpriteFrameEvent>
    {
        public readonly List<string> Got = [];
        public void OnEvent(in AnimationEvent e) => Got.Add("anim:" + e.Name);
        public void OnEvent(in SpriteFrameEvent e) => Got.Add($"sprite:{e.Name}@{e.Frame}");
    }

    [Fact]
    public void Events_reach_the_entity_scripts()
    {
        var app = new App(new AppConfig());
        var runner = app.Resources.Get<ScriptRunner>();
        var rig = new Rig([[new ClipEventDef("step", 0.1f, false)], []]);
        var entity = app.World.CreateEntity();
        var listener = runner.Add<Listener>(entity);
        app.Startup();
        app.Update(0.01);
        rig.Animators.Scripts = runner;
        var instance = new SkinInstance { Owner = entity };
        rig.Animators.BeginEvents();
        rig.Animators.Step(instance, entity, ref rig.Animator, rig.Clips, 0.2f, out _, out _, out _, out _, out _);
        rig.Animators.RaiseEvents();
        Assert.Equal(["anim:step"], listener.Got);
    }

    // ---------------------------------------------------------------- file sources

    [Fact]
    public void The_event_table_and_gltf_extras_parse_and_skip_bad_entries()
    {
        var table = """
            { "type": "yeti.animation-events", "version": 1, "data": { "Events": [
              { "Clip": "Walk", "Name": "footstep", "Time": 0.25, "Normalized": true },
              { "Clip": "", "Name": "nameless clip", "Time": 0 },
              { "Clip": "Walk", "Name": "", "Time": 0 } ] } }
            """;
        var parsed = AnimationEventSources.FromTable(Encoding.UTF8.GetBytes(table), "robot.anim.data.json", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var only = Assert.Single(parsed);
        Assert.Equal(("Walk", new ClipEventDef("footstep", 0.25f, true)), only);
        Assert.Equal("models/robot.anim.data.json", AnimationEventTable.PathFor("models/robot.glb"));

        var gltf = """
            { "animations": [
              { "name": "Idle" },
              { "name": "Walk", "extras": { "events": [ { "name": "footstep", "time": 0.4 }, { "name": "mid", "normalizedTime": 0.5 }, { "time": 1 } ] } } ] }
            """;
        var extras = AnimationEventSources.FromGltf(Encoding.UTF8.GetBytes(gltf))!;
        Assert.Null(extras[0]);
        Assert.Equal([new ClipEventDef("footstep", 0.4f, false), new ClipEventDef("mid", 0.5f, true)], extras[1]);
        Assert.Null(AnimationEventSources.FromGltf("{}"u8.ToArray()));

        var clips = new AnimationClipsAsset { Count = 2, Names = ["Idle", "Walk"], GltfEvents = extras, TableEvents = parsed };
        clips.MatchEvents();
        Assert.Empty(clips.FileEvents[0]);
        Assert.Equal(3, clips.FileEvents[1].Length);
    }

    // ---------------------------------------------------------------- sprite frame events

    [Fact]
    public void Sprite_frame_events_fire_on_entering_frames_including_wraps_and_skip_jumps()
    {
        var app = new App(new AppConfig());
        var clips = app.Resources.Insert(new SpriteAnimations());
        app.AddSystem(Phase.Update, new SpriteAnimationSystem(clips), SystemOrder.Final);
        Rect[] frames = [new(0, 0, 8, 8), new(8, 0, 8, 8), new(16, 0, 8, 8), new(24, 0, 8, 8)];
        var run = clips.Add("run-" + Guid.NewGuid().ToString("N"), frames, fps: 10); // 0.4 s per pass
        clips.AddEvent(run, 0, "step");
        clips.AddEvent(run, 2, "step");
        clips.AddEvent(run, 9, "never"); // past the last frame
        var entity = app.World.CreateEntity(new SpriteAnimator(run), new Sprite());
        var listener = app.Resources.Get<ScriptRunner>().Add<Listener>(entity);
        app.Startup();

        var seen = new List<string>();
        void Frame(double dt)
        {
            app.Update(dt);
            foreach (var e in clips.Events) seen.Add($"{e.Name}@{e.Frame}");
        }

        Frame(0.05); // [0, 0.5) frames: frame 0
        Frame(0.2);  // [0.5, 2.5): frame 2
        Frame(0.2);  // [2.5, 4.5): wraps to frame 0
        Assert.Equal(["step@0", "step@2", "step@0"], seen);
        Assert.Equal(["sprite:step@0", "sprite:step@2", "sprite:step@0"], listener.Got.Where(g => g.StartsWith("sprite")));

        seen.Clear();
        entity.Get<SpriteAnimator>().Time = 0.35f; // jump past frame 2: silent
        Frame(0.01);
        Assert.Empty(seen);
        entity.Get<SpriteAnimator>().Speed = 10f;
        Frame(0.1); // 10 frames in one update: frames 0 and 2 twice, plus one more 0... counted below
        Assert.Equal(5, seen.Count);

        Assert.Equal(1, clips.RemoveEvents(run, "never"));
        Assert.Throws<ArgumentException>(() => clips.AddEvent(default, 0, "x"));
    }
}
