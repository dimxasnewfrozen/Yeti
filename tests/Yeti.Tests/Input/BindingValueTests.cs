using System.Text;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Testing;

namespace Yeti.Tests.Input;

/// <summary>M21 SR1: bindings as public values, defaults, conflicts, the saved diff and keyed settings.</summary>
public class BindingValueTests
{
    private static InputActions Actions(out InputAction jump, out InputAction move)
    {
        var actions = new InputActions();
        jump = actions.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        move = actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);
        return actions;
    }

    [Fact]
    public void Fluent_bindings_are_listed_as_values()
    {
        Actions(out var jump, out var move);
        Assert.Equal([InputBinding.Single(InputControl.Of(Key.Space)), InputBinding.Single(InputControl.Of(GamepadButton.RightFaceDown))], jump.Bindings);
        Assert.Equal(InputBindingKind.KeyVector, move.Bindings[0].Kind);
        Assert.Equal(4, move.Bindings[0].PartCount);
        Assert.Equal(InputControl.Of(Key.W), move.Bindings[0][2]);
        Assert.Equal(InputBinding.Stick(GamepadStick.Left), move.Bindings[1]);
        Assert.Equal(1, move.Bindings[1].PartCount);

        var view = jump.Bindings; // live view
        jump.Bind(Key.Enter);
        Assert.Equal(3, view.Count);
    }

    [Fact]
    public void Controls_round_trip_through_their_text_form()
    {
        InputControl[] controls =
        [
            InputControl.Of(Key.Space), InputControl.Of(MouseButton.Right), InputControl.Of(GamepadButton.RightFaceDown),
            InputControl.Of(GamepadAxis.LeftY, AxisDirection.Negative), InputControl.Of(GamepadAxis.RightTrigger), InputControl.None,
        ];
        Assert.Equal("Keyboard:Space", controls[0].ToString());
        Assert.Equal("GamepadAxis:LeftY-", controls[3].ToString());
        foreach (var c in controls)
        {
            Assert.True(InputControl.TryParse(c.ToString(), out var parsed));
            Assert.Equal(c, parsed);
        }
        Assert.True(InputControl.TryParse("keyboard:space", out var lower));
        Assert.Equal(InputControl.Of(Key.Space), lower);
        Assert.False(InputControl.TryParse("Keyboard:NoSuchKey", out _));
        Assert.False(InputControl.TryParse("Joystick:A", out _));
    }

    [Fact]
    public void Editing_captures_defaults_and_reset_restores_them()
    {
        Actions(out var jump, out _);
        Assert.True(jump.IsDefault);
        var version = jump.BindingsVersion;
        jump.SetControl(0, 0, InputControl.Of(Key.J));
        Assert.True(jump.BindingsVersion > version);
        Assert.False(jump.IsDefault);
        Assert.Equal(InputControl.Of(Key.Space), jump.DefaultBindings[0].A);
        Assert.Equal(InputControl.Of(Key.J), jump.Bindings[0].A);

        jump.AddBinding(InputBinding.Single(InputControl.Of(MouseButton.Left)));
        jump.RemoveBinding(1);
        Assert.Equal(2, jump.Bindings.Count);
        jump.ResetBindings();
        Assert.True(jump.IsDefault);
        Assert.Equal(InputControl.Of(GamepadButton.RightFaceDown), jump.Bindings[1].A);
    }

    [Fact]
    public void Bindings_that_do_not_fit_are_rejected()
    {
        Actions(out var jump, out var move);
        Assert.Throws<ArgumentException>(() => jump.SetBinding(0, InputBinding.Stick(GamepadStick.Left)));
        Assert.Throws<ArgumentException>(() => jump.AddBinding(new InputBinding(InputBindingKind.Source, default)));
        Assert.False(move.CanSetControl(1, 0, InputControl.Of(Key.Q))); // a stick takes axes only
        Assert.Throws<ArgumentException>(() => move.SetControl(1, 0, InputControl.Of(Key.Q)));
        move.SetControl(1, 0, InputControl.Of(GamepadAxis.RightY, AxisDirection.Negative)); // any axis of a stick picks it
        Assert.Equal(InputBinding.Stick(GamepadStick.Right), move.Bindings[1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => jump.SetControl(5, 0, InputControl.Of(Key.Q)));
    }

    [Fact]
    public void Rebound_controls_drive_the_action_and_a_held_key_is_a_fresh_press()
    {
        using var test = TestApp.Create();
        var actions = test.Get<InputActions>();
        var jump = actions.Button("jump").Bind(Key.Space);
        var steer = actions.Axis("steer").BindKeys(Key.A, Key.D);

        test.Input.Press(Key.J);
        test.Step();
        Assert.False(jump.IsDown);

        jump.SetControl(0, 0, InputControl.Of(Key.J)); // J is already held
        test.Step();
        Assert.True(jump.IsDown);
        Assert.True(jump.WasPressed);

        // A KeyAxis part rebound to one half of a pad axis: the negative half drives -1.
        steer.SetControl(0, 0, InputControl.Of(GamepadAxis.LeftX, AxisDirection.Negative));
        test.Input.SetAxis(GamepadAxis.LeftX, -1f);
        test.Step();
        Assert.Equal(-1f, steer.Value, 3);
        test.Input.SetAxis(GamepadAxis.LeftX, 1f); // the other half does nothing
        test.Step();
        Assert.Equal(0f, steer.Value);

        // Button on one direction of a stick.
        jump.SetControl(0, 0, InputControl.Of(GamepadAxis.LeftY, AxisDirection.Negative));
        test.Input.SetAxis(GamepadAxis.LeftY, -0.9f);
        test.Step();
        Assert.True(jump.IsDown);
    }

    [Fact]
    public void Conflicts_are_found_within_a_group_only()
    {
        var actions = Actions(out var jump, out var move);
        var interact = actions.Button("interact").Bind(Key.E);
        var submit = actions.Button("ui.submit").Bind(Key.Enter).Bind(Key.Space);
        submit.ConflictGroup = "ui";

        var conflicts = actions.FindConflicts(InputControl.Of(Key.Space), "");
        Assert.Equal([new InputConflict(jump, 0, 0)], conflicts);
        Assert.Equal([new InputConflict(submit, 1, 0)], actions.FindConflicts(InputControl.Of(Key.Space), "ui"));

        Assert.Equal([new InputConflict(move, 0, 2)], actions.FindConflicts(InputControl.Of(Key.W), ""));
        Assert.Empty(actions.FindConflicts(InputControl.Of(Key.E), "", except: new InputConflict(interact, 0, 0)));
        // A stick binding conflicts with any of its axes; a whole axis overlaps either half.
        Assert.Equal([new InputConflict(move, 1, 0)], actions.FindConflicts(InputControl.Of(GamepadAxis.LeftY, AxisDirection.Positive), ""));
    }

    [Fact]
    public void Swap_and_clear_resolve_a_conflict()
    {
        var actions = Actions(out var jump, out var move);
        var interact = actions.Button("interact").Bind(Key.E);

        Assert.True(actions.Swap(new InputConflict(interact, 0, 0), new InputConflict(jump, 0, 0)));
        Assert.Equal(InputControl.Of(Key.Space), interact.Bindings[0].A);
        Assert.Equal(InputControl.Of(Key.E), jump.Bindings[0].A);

        // A key can't go into a stick: that side is cleared instead.
        Assert.False(actions.Swap(new InputConflict(move, 1, 0), new InputConflict(jump, 0, 0)));
        Assert.True(move.Bindings[1].A.IsNone);

        actions.Clear(new InputConflict(interact, 0, 0));
        Assert.True(interact.Bindings[0].A.IsNone);
    }

    [Fact]
    public void Overrides_store_only_changes_and_round_trip()
    {
        var actions = Actions(out var jump, out var move);
        actions.CaptureDefaults();
        Assert.Empty(InputBindingOverrides.Capture(actions).Actions);

        jump.SetControl(0, 0, InputControl.Of(Key.J));
        move.SetControl(0, 2, InputControl.Of(Key.Up));
        move.RemoveBinding(1);
        var saved = InputBindingOverrides.Capture(actions);
        Assert.Equal(["jump", "move"], saved.Actions.Keys.Order());
        Assert.Single(saved.Actions["jump"]); // index 1 (the pad button) is unchanged
        Assert.Equal(["Keyboard:J"], saved.Actions["jump"][0].Controls);

        var storage = new MemorySaveStorage();
        new InputBindings(actions, storage).Save();
        var json = Encoding.UTF8.GetString(storage.TryRead("settings/input/default.json", out var bytes) ? bytes : []);
        Assert.Contains("\"version\": 1", json);
        Assert.Contains("\"Keyboard:J\"", json);
        Assert.DoesNotContain("RightFaceDown", json);

        // A fresh game with the same defaults gets the player's bindings back.
        var again = Actions(out var jump2, out var move2);
        Assert.True(new InputBindings(again, storage).Load());
        Assert.Equal(jump.Bindings, jump2.Bindings);
        Assert.Equal(move.Bindings, move2.Bindings);
        Assert.Equal(InputControl.Of(Key.Space), jump2.DefaultBindings[0].A);
    }

    [Fact]
    public void A_new_default_reaches_actions_and_bindings_the_player_never_touched()
    {
        var storage = new MemorySaveStorage();
        var v1 = Actions(out var jump, out _);
        v1.Button("fire").Bind(MouseButton.Left);
        jump.SetControl(0, 0, InputControl.Of(Key.J));
        new InputBindings(v1, storage).Save();

        // Version 2 of the game: fire moves to Ctrl, jump's pad button moves to RightFaceUp.
        var v2 = new InputActions();
        var jump2 = v2.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceUp);
        var fire2 = v2.Button("fire").Bind(Key.LeftControl);
        new InputBindings(v2, storage).Load();
        Assert.Equal(InputControl.Of(Key.J), jump2.Bindings[0].A);                    // the player's change
        Assert.Equal(InputControl.Of(GamepadButton.RightFaceUp), jump2.Bindings[1].A); // the new default
        Assert.Equal(InputControl.Of(Key.LeftControl), fire2.Bindings[0].A);
    }

    [Fact]
    public void Unknown_actions_are_kept_and_bad_controls_are_skipped_with_a_warning()
    {
        var storage = new MemorySaveStorage();
        storage.Write("settings/input/default.json", Encoding.UTF8.GetBytes("""
            { "version": 1, "actions": {
                "gone": [ { "index": 0, "controls": ["Keyboard:Q"] } ],
                "jump": [ { "index": 0, "controls": ["Keyboard:Nope"] }, { "index": 2, "kind": "Single", "controls": ["Mouse:Right"] } ] } }
            """));
        var actions = Actions(out var jump, out _);
        using var test = TestApp.Create();
        var bindings = new InputBindings(actions, storage, log: test.App.CreateLogger<InputBindings>());
        bindings.Load();
        Assert.Equal(InputControl.Of(Key.Space), jump.Bindings[0].A);
        Assert.Equal(InputControl.Of(MouseButton.Right), jump.Bindings[2].A); // an added binding
        Assert.Single(test.Log.Warnings); // the bad control; the unknown action is kept, not warned about
        Assert.Equal(["gone"], bindings.PendingActions);
    }

    [Fact]
    public void Plugin_loads_the_profile_on_the_first_frame_after_startup()
    {
        var storage = new MemorySaveStorage();
        var seed = Actions(out var seedJump, out _);
        seedJump.SetControl(0, 0, InputControl.Of(Key.K));
        new InputBindings(seed, storage, "p2").Save();
        Assert.True(storage.Exists("settings/input/p2.json"));

        using var test = TestApp.Create(new TestAppOptions { Saves = storage }, app =>
        {
            app.AddPlugin(new InputBindingsPlugin("p2"));
            app.OnStartup(a => a.Resources.Get<InputActions>().Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown));
        });
        var jump = test.Get<InputActions>().Get("jump");
        Assert.Equal(InputControl.Of(Key.Space), jump.Bindings[0].A);
        test.Step();
        Assert.Equal(InputControl.Of(Key.K), jump.Bindings[0].A);
        Assert.Equal(InputControl.Of(Key.Space), jump.DefaultBindings[0].A);

        // Back to defaults and saved: the file goes away.
        var bindings = test.Get<InputBindings>();
        bindings.ResetAll();
        bindings.Save();
        Assert.False(storage.Exists("settings/input/p2.json"));
    }

    private static MemorySaveStorage SavedLevelRebind()
    {
        // A player's file from an earlier session: jump moved to K, and level 2's interact moved to F.
        var storage = new MemorySaveStorage();
        var earlier = Actions(out var jump, out _);
        var interact = earlier.Button("level2.interact").Bind(Key.E);
        jump.SetControl(0, 0, InputControl.Of(Key.K));
        interact.SetControl(0, 0, InputControl.Of(Key.F));
        new InputBindings(earlier, storage).Save();
        return storage;
    }

    [Fact]
    public void An_action_defined_after_the_load_gets_its_saved_rebind()
    {
        var storage = SavedLevelRebind();
        using var test = TestApp.Create(new TestAppOptions { Saves = storage }, app =>
        {
            app.AddPlugin(new InputBindingsPlugin());
            app.Resources.Get<InputActions>().Button("jump").Bind(Key.Space);
        });
        test.Step(); // the first-frame load: level 2 isn't loaded yet
        var bindings = test.Get<InputBindings>();
        Assert.Equal(["level2.interact"], bindings.PendingActions);
        Assert.DoesNotContain(test.Log.Warnings, w => w.Contains("unknown action", StringComparison.Ordinal));

        var interact = test.Get<InputActions>().Button("level2.interact").Bind(Key.E); // level 2 loads
        test.Step();
        Assert.Equal(InputControl.Of(Key.F), interact.Bindings[0].A);
        Assert.Equal(InputControl.Of(Key.E), interact.DefaultBindings[0].A);
        Assert.Empty(bindings.PendingActions);

        // Defined and applied at once, without waiting for a frame.
        var direct = new InputBindings(Actions(out _, out _), storage);
        direct.Load();
        var later = direct.Actions.Button("level2.interact").Bind(Key.E);
        Assert.Equal(1, direct.ApplyPending());
        Assert.Equal(InputControl.Of(Key.F), later.Bindings[0].A);
    }

    [Fact]
    public void Saving_before_the_action_is_defined_keeps_its_rebind()
    {
        var storage = SavedLevelRebind();
        var actions = Actions(out var jump, out _);
        var bindings = new InputBindings(actions, storage);
        bindings.Load();
        jump.SetControl(0, 0, InputControl.Of(Key.L)); // the player changes something else and applies
        bindings.Save();
        var json = Encoding.UTF8.GetString(storage.TryRead(InputBindings.KeyFor("default"), out var b) ? b : []);
        Assert.Contains("level2.interact", json);
        Assert.Contains("Keyboard:F", json);
        Assert.Contains("Keyboard:L", json);

        // The next launch still has it for level 2.
        var next = new InputBindings(Actions(out _, out _), storage);
        next.Load();
        var interact = next.Actions.Button("level2.interact").Bind(Key.E);
        next.ApplyPending();
        Assert.Equal(InputControl.Of(Key.F), interact.Bindings[0].A);

        // Defaults everywhere drops it, once saved.
        bindings.ResetAll();
        bindings.Save();
        Assert.False(storage.Exists(InputBindings.KeyFor("default")));
    }

    private sealed class Prefs
    {
        public float Volume = 1;
        public string Name = "player";
        public Dictionary<string, float> Buses = new() { ["Master"] = 1, ["Music"] = 1 };
    }

    [Fact]
    public void Keyed_settings_save_only_changes_and_load_them_over_new_defaults()
    {
        using var test = TestApp.Create(app => app.AddSettings<Prefs>("settings/prefs.json", changesOnly: true));
        var prefs = test.Get<Settings<Prefs>>();
        Assert.Equal("settings/prefs.json", prefs.Key);
        Assert.True(prefs.IsDefault);
        prefs.Value.Buses["Music"] = 0.25f;
        prefs.Save();
        var json = Encoding.UTF8.GetString(prefs.Serialize());
        Assert.Contains("Music", json);
        Assert.DoesNotContain("Master", json);
        Assert.DoesNotContain("Volume", json);

        var reloaded = new Settings<Prefs>(test.Saves, "settings/prefs.json") { ChangesOnly = true };
        reloaded.Load();
        Assert.Equal(0.25f, reloaded.Value.Buses["Music"]);
        Assert.Equal(1f, reloaded.Value.Buses["Master"]); // kept from the defaults, not replaced by the file's dictionary
        Assert.Equal("player", reloaded.Value.Name);
        Assert.False(test.Saves.Exists("settings.json"));     // never the game's own key
    }
}
