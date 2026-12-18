using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Systems;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Tests.Testing;

[SceneName("m14.testapp.health")]
public struct TestHealth : IComponent { public int Value; }

public class TestAppTests
{
    [Fact]
    public void Step_runs_one_fixed_step_per_frame_without_the_wall_clock()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 50 });
        var fixedSteps = 0;
        test.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => fixedSteps++));

        test.Step(10);
        Assert.Equal(10, fixedSteps);
        Assert.Equal(10, test.Time.FixedTick);
        Assert.Equal(0.2, test.Time.Elapsed, 9);
        Assert.Equal(0.0, test.Time.FixedAlpha, 9);
    }

    [Fact]
    public void StepFixed_counts_steps_under_scale_and_pause()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 60 });
        test.Time.Scale = 0.25;
        test.StepFixed(3);
        Assert.Equal(3, test.Time.FixedTick);

        test.Time.Scale = 4;
        test.StepFixed(5);
        Assert.Equal(8, test.Time.FixedTick);

        test.Time.Paused = true;
        test.StepFixed(2); // frame-by-frame stepping
        Assert.Equal(10, test.Time.FixedTick);

        test.Time.Paused = false;
        test.Time.Scale = 0;
        Assert.Throws<InvalidOperationException>(() => test.StepFixed(1));
    }

    [Fact]
    public void StepSeconds_covers_the_span_in_fixed_sized_frames()
    {
        using var test = TestApp.Create(new TestAppOptions { FixedHz = 10 });
        test.StepSeconds(1.05);
        Assert.Equal(10, test.Time.FixedTick);
        Assert.Equal(11, test.Time.Frame);
        Assert.Equal(1.05, test.Time.Elapsed, 9);
        Assert.Throws<ArgumentOutOfRangeException>(() => test.StepSeconds(-1));
    }

    [Fact]
    public void Two_runs_with_the_same_seed_give_the_same_world()
    {
        static (int, float) Run()
        {
            using var test = TestApp.Create(new TestAppOptions { Seed = 42 }, app =>
            {
                var random = app.Resources.Get<Random>();
                app.AddSystem(Phase.FixedUpdate, new ActionSystem(() =>
                {
                    if (random.Next(3) == 0) app.World.CreateEntity(new Transform2D(new Vector2(random.NextSingle(), 0)));
                }));
            });
            test.Step(120);
            var sum = 0f;
            foreach (var e in test.All<Transform2D>()) sum += e.Get<Transform2D>().Position.X;
            return (test.Count<Transform2D>(), sum);
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Tap_and_hold_release_by_themselves()
    {
        using var test = TestApp.Create();
        var jump = test.Get<InputActions>().Button("jump").Bind(Key.Space);

        test.Input.Tap(Key.Space);
        test.Step();
        Assert.True(jump.WasPressed);
        test.Step();
        Assert.True(jump.WasReleased);

        test.Input.Hold(Key.Space, 3);
        test.Step(3);
        Assert.True(jump.IsDown);
        test.Step();
        Assert.False(jump.IsDown);
    }

    [Fact]
    public void Actions_are_driven_through_an_input_source_without_knowing_their_keys()
    {
        using var test = TestApp.Create();
        var actions = test.Get<InputActions>();
        var fire = actions.Button("fire").Bind(Key.F);
        var move = actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S);
        var pressedInFixed = 0;
        test.App.AddSystem(Phase.FixedUpdate, new ActionSystem(() => { if (fire.WasPressedFixed) pressedInFixed++; }));

        test.Input.Press("fire").SetVector("move", new Vector2(0, -1));
        test.Step();
        Assert.True(fire.WasPressed);
        Assert.Equal(1, pressedInFixed);
        Assert.Equal(new Vector2(0, -1), move.Vector);
        Assert.Equal(1, fire.BindingCount - 1); // the key binding plus one test source

        test.Input.Press("fire"); // binding again reuses the same source
        Assert.Equal(2, fire.BindingCount);
        test.Input.Release("fire").SetVector("move", Vector2.Zero);
        test.Step();
        Assert.True(fire.WasReleased);
        Assert.Equal(Vector2.Zero, move.Vector);

        Assert.Throws<KeyNotFoundException>(() => test.Input.Press("missing"));
    }

    [Fact]
    public void Touch_simulation_reports_began_moved_and_ended()
    {
        using var test = TestApp.Create();
        var devices = test.Input.Devices;
        test.Input.Touch(7, new Vector2(10, 10));
        test.Step();
        Assert.True(devices.TryGetTouch(7, out var t));
        Assert.Equal(TouchPhase.Began, t.Phase);

        test.Input.Touch(7, new Vector2(15, 10));
        test.Step();
        devices.TryGetTouch(7, out t);
        Assert.Equal(TouchPhase.Moved, t.Phase);
        Assert.Equal(new Vector2(5, 0), t.Delta);

        test.Input.Lift(7);
        test.Step();
        devices.TryGetTouch(7, out t);
        Assert.Equal(TouchPhase.Ended, t.Phase);
        test.Step();
        Assert.False(devices.TryGetTouch(7, out _));
    }

    [Fact]
    public void Scenes_load_from_json_spawn_and_are_found_by_name_and_component()
    {
        using var test = TestApp.Create();
        var root = test.SpawnScene("""
            { "version": 1, "entities": [
              { "id": 1, "components": { "Yeti.Name": { "Value": "Hero" }, "m14.testapp.health": { "Value": 3 } } },
              { "id": 2, "components": { "Yeti.Name": { "Value": "Rock" } } } ] }
            """);

        Assert.Equal(2, root.ChildCount);
        Assert.Equal(3, test.Find("Hero").Get<TestHealth>().Value);
        Assert.Equal(test.Find("Hero"), test.AssertExists<TestHealth>());
        test.AssertCount<TestHealth>(1);
        Assert.Equal(1, test.Count<TestHealth>());
        Assert.Empty(test.FindAll("Nobody"));

        var missing = Assert.Throws<TestAssertionException>(() => test.Find("Nobody"));
        Assert.Contains("Nobody", missing.Message);
        Assert.Throws<TestAssertionException>(() => test.AssertNone<TestHealth>());
        Assert.Throws<TestAssertionException>(() => test.AssertCount<TestHealth>(2));
        test.World.CreateEntity(new Name("Hero"));
        Assert.Throws<TestAssertionException>(() => test.Find("Hero"));
    }

    [Fact]
    public void SaveScene_writes_into_memory_and_loads_back()
    {
        using var test = TestApp.Create();
        test.World.CreateEntity(new Name("Saved"), new TestHealth { Value = 9 });
        var json = test.SaveScene("saved.scene.json");
        Assert.Contains("m14.testapp.health", json);
        Assert.Equal(json, test.Files.ReadText("saved.scene.json"));

        var copy = test.Spawn(test.Scenes.Load("saved.scene.json"));
        Assert.Equal(9, copy.Get<TestHealth>().Value);
        Assert.Equal(2, test.FindAll("Saved").Count);
    }

    [Fact]
    public void Saves_and_settings_stay_in_memory()
    {
        using var test = TestApp.Create(app => app.AddSettings<TestSettings>());
        var saves = test.Get<SaveGames>();
        saves.Save("slot1", new TestSettings { Volume = 3 });
        Assert.True(saves.TryLoad<TestSettings>("slot1", out var loaded));
        Assert.Equal(3, loaded.Volume);
        Assert.Contains("saves/slot1.json", ((MemorySaveStorage)test.Saves).Keys);

        var settings = test.Get<Settings<TestSettings>>();
        settings.Value.Volume = 7;
        settings.Save();
        Assert.Contains("\"Volume\": 7", ((MemorySaveStorage)test.Saves).GetText("settings.json"));
    }

    [Fact]
    public void The_log_is_captured_and_errors_can_be_asserted()
    {
        using var test = TestApp.Create();
        test.Log.AssertNoErrors();
        test.SpawnScene("""{ "version": 1, "entities": [ { "id": 1, "components": { "m14.no-such-component": {} } } ] }""");
        Assert.True(test.Log.Contains("m14.no-such-component", Microsoft.Extensions.Logging.LogLevel.Warning));
        test.App.Log.LogError("boom");
        Assert.Equal(["boom"], test.Log.Errors);
        Assert.Throws<TestAssertionException>(() => test.Log.AssertNoErrors());
        test.Log.Clear();
        test.Log.AssertNoErrors();
    }

    [Fact]
    public void A_real_asset_folder_sits_under_the_memory_files()
    {
        using var dir = new Assets.TempDir();
        dir.Write("disk.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "m14.testapp.health": { "Value": 1 } } } ] }""");
        using var test = TestApp.Create(new TestAppOptions { AssetDirectory = dir.Path });

        Assert.Equal(1, test.Spawn(test.Scenes.Load("disk.scene.json")).Get<TestHealth>().Value);
        // Memory overrides the disk.
        test.Files.Write("disk.scene.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "m14.testapp.health": { "Value": 2 } } } ] }""");
        test.WaitForAssets();
        Assert.Equal(2, test.Spawn(test.Scenes.Load("disk.scene.json")).Get<TestHealth>().Value);
        Assert.Equal(0, test.Files.WatcherCount - 1); // only the memory layer is watched
    }

    [Fact]
    public void Leaving_out_input_makes_Input_explain_itself()
    {
        using var test = TestApp.Create(new TestAppOptions { DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.Input });
        Assert.Throws<InvalidOperationException>(() => test.Input);
        test.Step();
    }

    [Fact]
    public void Yeti_Testing_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(TestApp).Assembly);
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    public sealed class TestSettings { public int Volume = 1; }
}
