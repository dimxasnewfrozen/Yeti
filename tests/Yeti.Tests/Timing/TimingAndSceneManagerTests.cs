using System.Collections;
using Yeti.Scenes;
using Yeti.Systems;
using Yeti.Testing;
using Yeti.Timing;
using Yeti.Transforms;

namespace Yeti.Tests.Timing;

/// <summary>Timers, tweens, coroutines and the scene manager.</summary>
public class TimingAndSceneManagerTests
{
    // ---------------------------------------------------------------- timers

    [Fact]
    public void Every_catches_up_at_most_four_times_a_frame_and_keeps_its_phase()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 10 });
        var timers = test.Get<Timers>();
        var calls = 0;
        var timer = timers.Every(0.1f, () => calls++);

        test.Frame(0.25); // a long frame (the default clamp): 2 intervals due
        Assert.Equal(2, calls);
        Assert.Equal(0.05f, timers.GetRemaining(timer), 4);

        test.App.Time.Scale = 4;
        test.Frame(0.25); // 1 s of game time: 10 intervals due, 4 run, the rest dropped
        Assert.Equal(6, calls);
        Assert.InRange(timers.GetRemaining(timer), 0.0001f, 0.1f);

        Assert.True(timers.Cancel(timer));
        Assert.False(timers.Cancel(timer));
        Assert.False(timers.IsActive(timer));
        Assert.Equal(0f, timers.GetRemaining(timer));
    }

    [Fact]
    public void Paused_frames_stop_scaled_timers_but_not_unscaled_ones()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 8 }); // binary fractions: exact in float and double
        var timers = test.Get<Timers>();
        int scaled = 0, unscaled = 0;
        timers.After(0.125f, () => scaled++);
        timers.After(0.125f, () => unscaled++, unscaled: true);
        test.Time.Paused = true;
        test.Step(2);
        Assert.Equal((0, 1), (scaled, unscaled));
        test.Time.Paused = false;
        test.Step();
        Assert.Equal((1, 1), (scaled, unscaled));
        Assert.Equal(0, timers.Count);
    }

    [Fact]
    public void Timer_callbacks_may_add_cancel_and_throw()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 10 });
        var timers = test.Get<Timers>();
        var log = new List<string>();
        TimerHandle second = default;
        timers.After(0, () =>
        {
            log.Add("first");
            timers.Cancel(second);
            timers.After(0, () => log.Add("added")); // runs next frame, not in this tick
            throw new InvalidOperationException("boom");
        });
        second = timers.After(0, () => log.Add("second"));
        timers.After(0, () => log.Add("third"));

        test.Step();
        Assert.Equal(["first", "third"], log);
        Assert.Single(test.Log.Errors);
        test.Step();
        Assert.Equal(["first", "third", "added"], log);
        Assert.Throws<ArgumentOutOfRangeException>(() => timers.Every(0, () => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => timers.After(float.NaN, () => { }));
    }

    // ---------------------------------------------------------------- tweens

    [Fact]
    public void A_tween_on_a_deleted_entity_stops_quietly_and_loops_finish()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 10 });
        var tweens = test.Get<Tweens>();
        var e = test.World.CreateEntity(new Transform2D());
        var move = tweens.MoveTo(e, new System.Numerics.Vector2(10, 0), 1f);
        test.Step(5);
        Assert.Equal(5f, e.Get<Transform2D>().Position.X, 3);
        e.Delete();
        test.Step();
        Assert.False(move.IsActive);
        test.Log.AssertNoErrors();

        var values = new List<float>();
        var done = 0;
        tweens.Tween(0, 1, 0.2f, Ease.Linear, values.Add).Loop(2, LoopMode.PingPong).OnComplete(() => done++);
        test.Step(5);
        Assert.Equal(1, done);
        Assert.Equal(0f, values[^1], 4); // ping-pong ends back at the start
        Assert.Throws<ArgumentException>(() => tweens.MoveTo(e, default(System.Numerics.Vector2), 1));
    }

    [Fact]
    public void A_throwing_tween_callback_stops_only_that_tween()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 10 });
        var tweens = test.Get<Tweens>();
        var other = 0f;
        var bad = tweens.Tween(0, 1, 1, Ease.Linear, _ => throw new InvalidOperationException("boom"));
        tweens.Tween(0, 1, 1, Ease.Linear, v => other = v);
        test.Step(2);
        Assert.False(bad.IsActive);
        Assert.Equal(0.2f, other, 3);
        Assert.Single(test.Log.Errors);
    }

    // ---------------------------------------------------------------- coroutines

    private static IEnumerator Steps(List<string> log, Func<bool> gate)
    {
        log.Add("a");
        yield return null;
        log.Add("b");
        yield return Wait.Seconds(0.25f);
        log.Add("c");
        yield return Nested(log);
        log.Add("e");
        yield return Wait.Until(gate);
        log.Add("f");
    }

    private static IEnumerator Nested(List<string> log)
    {
        yield return Wait.Frames(2);
        log.Add("d");
    }

    [Fact]
    public void Coroutines_wait_for_frames_seconds_nesting_and_conditions()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 8 });
        var coroutines = test.Get<Coroutines>();
        var log = new List<string>();
        var open = false;
        var handle = coroutines.Start(Steps(log, () => open));

        test.Step(); Assert.Equal("a", string.Concat(log));
        test.Step(); Assert.Equal("ab", string.Concat(log));
        test.Step(); Assert.Equal("ab", string.Concat(log));
        test.Step(); Assert.Equal("abc", string.Concat(log));
        test.Step(2); Assert.Equal("abcde", string.Concat(log));
        test.Step(3); Assert.Equal("abcde", string.Concat(log));
        open = true;
        test.Step(); Assert.Equal("abcdef", string.Concat(log));
        Assert.False(coroutines.IsRunning(handle));
    }

    [Fact]
    public void An_owned_coroutine_stops_with_its_entity_and_a_throwing_one_is_stopped()
    {
        using var test = TestApp.Create();
        var coroutines = test.Get<Coroutines>();
        var owner = test.World.CreateEntity();
        var ticks = 0;
        IEnumerator Forever()
        {
            while (true)
            {
                ticks++;
                yield return null;
            }
        }
        IEnumerator Throws()
        {
            yield return null;
            throw new InvalidOperationException("boom");
        }
        var owned = coroutines.Start(owner, Forever());
        var throwing = coroutines.Start(Throws());
        test.Step(2);
        owner.Delete();
        test.Step(2);
        Assert.Equal(2, ticks);
        Assert.False(coroutines.IsRunning(owned));
        Assert.False(coroutines.IsRunning(throwing));
        Assert.Single(test.Log.Errors);
    }

    [Fact]
    public void A_coroutine_waits_for_a_tween_to_complete_and_resumes_in_that_frame()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 8 });
        var tweens = test.Get<Tweens>();
        var coroutines = test.Get<Coroutines>();
        var log = new List<string>();
        var tween = tweens.Tween(0, 1, 0.5f, Ease.Linear, _ => { }).OnComplete(() => log.Add("done"));
        IEnumerator Routine()
        {
            log.Add("start");
            yield return Wait.ForTween(tween);
            log.Add("after");
        }
        var routine = coroutines.Start(Routine());

        var frames = 0;
        while (tween.IsActive && frames < 100)
        {
            test.Step();
            frames++;
            if (tween.IsActive) Assert.Equal(["start"], log);
        }
        Assert.InRange(frames, 2, 99);
        Assert.Equal(["start", "done", "after"], log); // tweens tick before coroutines
        Assert.False(coroutines.IsRunning(routine));
    }

    [Fact]
    public void Waiting_for_a_cancelled_or_invalid_tween_resumes_at_the_next_tick()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 8 });
        var tweens = test.Get<Tweens>();
        var coroutines = test.Get<Coroutines>();
        var looping = tweens.Tween(0, 1, 0.1f, Ease.Linear, _ => { }).Loop(); // never completes by itself
        var resumed = new List<string>();
        IEnumerator WaitFor(TweenHandle tween, string name)
        {
            yield return Wait.ForTween(tween);
            resumed.Add(name);
        }
        coroutines.Start(WaitFor(looping, "looping"));
        coroutines.Start(WaitFor(default, "invalid"));

        test.Step();      // first steps: both yield their wait
        test.Step(5);
        Assert.Equal(["invalid"], resumed);
        Assert.True(looping.Cancel());
        test.Step();
        Assert.Equal(["invalid", "looping"], resumed);
        Assert.Equal(0, coroutines.Count);
    }

    // ---------------------------------------------------------------- scene manager

    private static string Level(int n) =>
        $$"""{ "version": 1, "entities": [ { "id": 1, "components": { "Yeti.Name": { "Value": "Level{{n}}" }, "m14.n": { "N": {{n}} } } } ] }""";

    [Fact]
    public void Objects_keep_their_numbers_from_the_file_and_the_scene_its_path()
    {
        var (test, manager, _) = Manager();
        using var app = test;
        Assert.Null(manager.ActivePath);
        test.Files.Write("numbers.scene.json", """
            { "version": 1, "entities": [
              { "id": 7, "components": { "Yeti.Name": { "Value": "Seven" } } },
              { "id": 3, "parent": 7, "components": { "Yeti.Name": { "Value": "Three" } } } ] }
            """);
        for (var round = 0; round < 2; round++)
        {
            manager.Load("numbers.scene.json");
            Settle(test, manager);
            Assert.Equal("numbers.scene.json", manager.ActivePath);
            Assert.Equal(7, manager.IdOf(test.Find("Seven")));
            Assert.Equal(3, manager.IdOf(test.Find("Three")));
        }
        Assert.Equal(0, manager.IdOf(test.World.CreateEntity()));
        Assert.Equal(0, manager.IdOf(default));
    }

    private static (TestApp Test, SceneManager Manager, List<SceneEvent> Events) Manager()
    {
        var events = new List<SceneEvent>();
        var test = TestApp.Create(new TestAppOptions { FixedHz = 10 }, app =>
        {
            // After the manager in First: sees each frame's events.
            app.AddSystem(Phase.First, new ActionSystem(() => events.AddRange(app.Resources.Get<SceneManager>().Events.ToArray())));
        });
        test.Files.Write("one.scene.json", Level(1)).Write("two.scene.json", Level(2)).Write("three.scene.json", Level(3));
        return (test, test.Get<SceneManager>(), events);
    }

    /// <summary>Runs zero-length frames until the manager is idle and nothing loads (fades need Step: they run on real time).</summary>
    private static void Settle(TestApp test, SceneManager manager)
    {
        for (var i = 0; i < 100 && (manager.IsTransitioning || test.Assets.PendingCount > 0); i++)
        {
            test.WaitForAssets();
            test.Frame(0);
        }
        test.WaitForAssets();
    }

    [Fact]
    public void A_single_load_replaces_every_root_but_persistent_ones()
    {
        var (test, manager, events) = Manager();
        using var _ = test;
        var code = test.World.CreateEntity(new Name("FromCode"));
        var keep = test.World.CreateEntity(new Name("Keep"));
        keep.AddTag<Persistent>();

        var one = manager.Load("one.scene.json");
        Settle(test, manager);
        Assert.Equal(one, manager.Active);
        Assert.False(code.IsAlive);
        Assert.True(keep.IsAlive);
        Assert.Equal(one.Id, test.Find("Level1").Get<SceneMember>().Instance);

        var two = manager.Load("two.scene.json");
        Settle(test, manager);
        Assert.Empty(test.FindAll("Level1"));
        Assert.Equal(two, manager.Active);
        Assert.True(keep.IsAlive);
        Assert.Equal([(SceneEventKind.Loaded, one.Id), (SceneEventKind.Unloaded, one.Id), (SceneEventKind.Loaded, two.Id)],
            events.Select(e => (e.Kind, e.Instance.Id)));
        Assert.Equal(1, manager.LoadedCount);
    }

    [Fact]
    public void Additive_loads_unload_exactly_their_entities_and_pending_ones_cancel()
    {
        var (test, manager, events) = Manager();
        using var _ = test;
        var a = manager.Load("one.scene.json", SceneLoadMode.Additive);
        var b = manager.Load("two.scene.json", SceneLoadMode.Additive);
        Assert.False(manager.IsTransitioning); // background loads
        Settle(test, manager);
        Assert.True(manager.IsLoaded(a) && manager.IsLoaded(b));
        Assert.True(manager.TryGetScene(a, out var scene) && scene.IsValid);

        Assert.True(manager.Unload(a));
        Assert.False(manager.Unload(a));
        Assert.Empty(test.FindAll("Level1"));
        test.Find("Level2");

        var c = manager.Load("three.scene.json", SceneLoadMode.Additive);
        Assert.True(manager.Unload(c)); // still loading: cancelled
        Settle(test, manager);
        Assert.Empty(test.FindAll("Level3"));
        Assert.Contains(events, e => e.Instance == c && e.Kind == SceneEventKind.Failed && e.Error == "Cancelled");
        Assert.False(manager.Unload(default));
    }

    [Fact]
    public void A_later_single_load_supersedes_queued_ones()
    {
        var (test, manager, events) = Manager();
        using var _ = test;
        var first = manager.Load("one.scene.json", SceneLoadMode.Single, SceneTransition.Fade(0.2f));
        var queued = manager.Load("two.scene.json");
        var extra = manager.Load("three.scene.json", SceneLoadMode.Additive); // queued behind the pipeline
        var last = manager.Load("three.scene.json");

        for (var i = 0; i < 40 && (manager.IsTransitioning || test.Assets.PendingCount > 0); i++)
        {
            test.WaitForAssets();
            test.Step();
        }
        Assert.Equal(last, manager.Active);
        Assert.Contains(events, e => e.Instance == queued && e.Kind == SceneEventKind.Failed && e.Error!.Contains("Superseded"));
        Assert.Contains(events, e => e.Instance == first && e.Kind == SceneEventKind.Loaded);
        Assert.Contains(events, e => e.Instance == extra && e.Kind == SceneEventKind.Failed); // the additive one went with it
        Assert.Empty(test.FindAll("Level1"));
        Assert.Single(test.FindAll("Level3"));
    }

    [Fact]
    public void Fades_run_on_real_time_even_while_paused()
    {
        var (test, manager, _) = Manager();
        using var testScope = test;
        test.Time.Paused = true;
        manager.Load("one.scene.json", SceneLoadMode.Single, new SceneTransition(0.2f, 0.2f, Color.White));
        Assert.Equal(Color.White, manager.TransitionColor);
        test.Step(); // 0.1 s
        Assert.Equal(0.5f, manager.TransitionAlpha, 3);
        test.Step();
        Assert.Equal(1f, manager.TransitionAlpha, 3);
        test.WaitForAssets();
        for (var i = 0; i < 10 && test.FindAll("Level1").Count == 0; i++) test.Step();
        Assert.Single(test.FindAll("Level1"));
        for (var i = 0; i < 10 && manager.IsTransitioning; i++) test.Step();
        Assert.False(manager.IsTransitioning);
        Assert.Equal(0f, manager.TransitionAlpha);
        Assert.Throws<ArgumentException>(() => manager.Load("x.scene.json", SceneLoadMode.Single, new SceneTransition(-1, 0, Color.Black)));
        Assert.Throws<ArgumentException>(() => manager.Load(""));
    }

    [Fact]
    public void A_failed_load_reports_the_error_and_leaves_the_world_alone()
    {
        var (test, manager, events) = Manager();
        using var _ = test;
        test.Files.Write("loop.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "yeti.scene-link": { "Scene": "loop.scene.json" } } } ] }""");
        var one = manager.Load("one.scene.json");
        Settle(test, manager);

        var missing = manager.Load("missing.scene.json");
        Settle(test, manager);
        var cycle = manager.Load("loop.scene.json");
        Settle(test, manager);

        Assert.Equal(one, manager.Active);
        test.Find("Level1");
        Assert.Contains(events, e => e.Instance == missing && e.Kind == SceneEventKind.Failed && !string.IsNullOrEmpty(e.Error));
        Assert.Contains(events, e => e.Instance == cycle && e.Kind == SceneEventKind.Failed && e.Error!.Contains("contains itself"));
        Assert.False(manager.IsTransitioning);
    }

    [Fact]
    public void Unloads_made_by_systems_are_reported_in_the_next_frame()
    {
        var (test, manager, events) = Manager();
        using var _ = test;
        var a = manager.Load("one.scene.json", SceneLoadMode.Additive);
        Settle(test, manager);
        events.Clear();
        manager.Unload(a); // outside the manager's update, as a gameplay system would
        Assert.Empty(manager.Events.ToArray());
        test.Step();
        Assert.Equal([(SceneEventKind.Unloaded, a.Id)], events.Select(e => (e.Kind, e.Instance.Id)));
        test.Step();
        Assert.Single(events); // reported once
    }
}
