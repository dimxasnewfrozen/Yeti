using System.Text;
using Yeti.Audio;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Testing;
using Yeti.UI;
using Yeti.UI.Settings;

namespace Yeti.Client.Tests;

/// <summary>M21 SR5: the settings menu binder on a headless app (null backend), over the default layout.</summary>
public class SettingsMenuTests
{
    private sealed class Harness
    {
        public readonly App App;
        public readonly MemorySaveStorage Storage = new();
        public readonly InputAction Jump, Fire, Move;
        public readonly List<Entity> Clicks = [];
        public readonly List<(Entity, float)> Changes = [];
        public readonly List<Action<InputDevices>> Input = [];
        public SettingsMenuBinder Binder = null!;
        public Entity Root;

        public Harness()
        {
            App = new App(new AppConfig { Name = "MenuTest", SaveStorage = Storage });
            App.AddPlugin(new GraphicsSettingsPlugin())
                .AddPlugin(new AudioSettingsPlugin())
                .AddPlugin(new InputBindingsPlugin())
                .AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }))
                .AddPlugin(new SettingsMenuPlugin());
            var actions = App.Resources.Get<InputActions>();
            Jump = actions.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
            Fire = actions.Button("fire").Bind(Key.F);
            Move = actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);
            var devices = App.Resources.Get<InputDevices>();
            var events = App.Resources.Get<UiEvents>();
            // Like a backend: device writes right after BeginFrame; UI events after the UI's own pass, before the binder.
            App.AddSystem(Phase.First, new Yeti.Systems.ActionSystem(() =>
            {
                foreach (var write in Input) write(devices);
                Input.Clear();
            }), SystemOrder.Engine);
            App.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
            {
                foreach (var e in Clicks) events.AddClicked(e);
                foreach (var (e, v) in Changes) events.AddChanged(e, v);
                Clicks.Clear();
                Changes.Clear();
            }), SystemOrder.Default);
            App.Startup();
            var canvas = App.World.CreateEntity(new UiCanvas());
            Root = SettingsMenuLayout.Create(App.World);
            canvas.AddChild(Root);
            Step(); // InputBindingsPlugin captures the defaults and loads at the first frame
            Binder = App.Resources.Get<SettingsMenus>().Bind(Root);
        }

        public void Step(int frames = 1)
        {
            for (var i = 0; i < frames; i++) App.Update(1 / 60.0);
        }

        public Entity Find(string name, Entity? under = null) => Named(under ?? Root, name);

        public static Entity Named(Entity root, string name)
        {
            foreach (var c in root.Children)
            {
                if (c.TryGet<Name>(out var n) && n.Value == name) return c;
                var d = Named(c, name);
                if (d.IsAlive) return d;
            }
            return default;
        }

        public string Text(Entity e) => e.Get<UiText>().Text ?? "";

        public void Click(Entity e)
        {
            Clicks.Add(e);
            Step();
        }
    }

    [Fact]
    public void Rows_are_made_for_rebindable_actions_with_their_names()
    {
        var h = new Harness();
        var rows = h.Binder.Rows;
        Assert.Equal(6, rows.Count); // jump, fire, and move's four parts; the UI's ui.* actions are left out
        Assert.True(h.Find("bindings.row").HasTag<UiHidden>()); // the template stays, hidden
        var jump = rows[0];
        Assert.Equal("Jump", h.Text(Harness.Named(jump, "label"))); // no DisplayName: the name made readable
        Assert.Equal("Space", h.Text(Harness.Named(jump, "binding0")));
        Assert.Equal("South Button", h.Text(Harness.Named(jump, "binding1")));
        var moveLeft = rows[2];
        Assert.Equal("Move Left", h.Text(Harness.Named(moveLeft, "label")));
        Assert.Equal("A", h.Text(Harness.Named(moveLeft, "binding0")));
        Assert.Equal("Left Stick Left", h.Text(Harness.Named(moveLeft, "binding1"))); // the stick's direction for the row
        Assert.Equal("Left Stick Right", h.Text(Harness.Named(rows[3], "binding1")));
        Assert.Equal("Left Stick Down", h.Text(Harness.Named(rows[5], "binding1")));
        Assert.Equal("W", h.Text(Harness.Named(rows[4], "binding0")));
    }

    [Fact]
    public void Clicking_a_binding_listens_and_a_conflict_is_swapped()
    {
        var h = new Harness();
        var jumpCell = Harness.Named(h.Binder.Rows[0], "binding0");
        h.Click(jumpCell);
        Assert.True(h.Binder.IsListening);
        Assert.Equal("Press a key...", h.Text(jumpCell));

        h.Input.Add(d => d.SetKey(Key.F, true));
        h.Step();
        Assert.False(h.Binder.IsListening);
        Assert.Equal(InputControl.Of(Key.F), h.Jump.Bindings[0].A);
        Assert.Equal(InputControl.Of(Key.Space), h.Fire.Bindings[0].A); // swapped
        Assert.Equal("F", h.Text(jumpCell));
        Assert.Equal("Space", h.Text(Harness.Named(h.Binder.Rows[1], "binding0")));
        Assert.False(h.Storage.Exists(InputBindings.KeyFor("default"))); // not saved before Apply

        h.Click(h.Find("apply"));
        Assert.Contains("Keyboard:F", Encoding.UTF8.GetString(h.Storage.TryRead(InputBindings.KeyFor("default"), out var b) ? b : []));

        // Escape cancels and changes nothing.
        h.Input.Add(d => d.SetKey(Key.F, false));
        h.Click(jumpCell);
        h.Input.Add(d => d.SetKey(Key.Escape, true));
        h.Step();
        Assert.False(h.Binder.IsListening);
        Assert.Equal("F", h.Text(jumpCell));
    }

    [Fact]
    public void Choices_toggles_and_sliders_preview_and_apply_saves_them()
    {
        var h = new Harness();
        var graphics = h.App.Resources.Get<Settings<GraphicsSettings>>();
        var audio = h.App.Resources.Get<Settings<AudioSettings>>();
        var mode = h.Find("graphics.mode");
        Assert.Equal("Windowed", h.Text(h.Find("value", mode)));
        Assert.Equal("High", h.Text(h.Find("value", h.Find("graphics.quality"))));
        Assert.Equal("4x", h.Text(h.Find("value", h.Find("graphics.msaa"))));
        Assert.Equal("1280 × 720", h.Text(h.Find("value", h.Find("graphics.resolution"))));

        h.Click(h.Find("next", mode));
        Assert.Equal(WindowDisplayMode.Borderless, graphics.Value.Mode);
        Assert.Equal("Borderless", h.Text(h.Find("value", mode)));
        h.Click(h.Find("prev", h.Find("graphics.quality")));
        Assert.Equal("Medium", graphics.Value.Quality);
        Assert.Equal("Medium", h.App.Resources.Get<QualityTiers>().Current.Name); // previewed live
        h.Changes.Add((h.Find("graphics.vsync"), 0));
        h.Changes.Add((h.Find("audio.Music"), 0.3f));
        h.Step();
        Assert.False(graphics.Value.VSync);
        Assert.Equal(0.3f, audio.Value.Volume["Music"]);
        Assert.Equal(0.3f, h.App.Resources.Get<AudioPlayer>().GetBusVolume(AudioBus.Music), 3);
        Assert.Equal("", h.Text(h.Find("status")));

        h.Click(h.Find("next", h.Find("graphics.msaa"))); // 4x -> 8x: next launch
        Assert.Equal("Some changes apply after a restart.", h.Text(h.Find("status")));
        Assert.False(h.Storage.Exists(GraphicsSettings.DefaultKey));

        h.Click(h.Find("apply"));
        var saved = Encoding.UTF8.GetString(h.Storage.TryRead(GraphicsSettings.DefaultKey, out var b) ? b : []);
        Assert.Contains("Borderless", saved);
        Assert.Contains("Medium", saved);
        Assert.DoesNotContain("Width", saved); // only what the player changed
        Assert.Contains("Music", Encoding.UTF8.GetString(h.Storage.TryRead(AudioSettings.DefaultKey, out var a) ? a : []));
    }

    [Fact]
    public void Revert_restores_the_saved_values_and_defaults_resets_without_saving()
    {
        var h = new Harness();
        var graphics = h.App.Resources.Get<Settings<GraphicsSettings>>();
        h.Click(h.Find("next", h.Find("graphics.mode")));
        h.Jump.SetControl(0, 0, InputControl.Of(Key.J));
        h.Step();
        Assert.Equal("J", h.Text(Harness.Named(h.Binder.Rows[0], "binding0"))); // a change made elsewhere shows
        h.Click(h.Find("revert"));
        Assert.Null(graphics.Value.Mode);
        Assert.Equal(InputControl.Of(Key.Space), h.Jump.Bindings[0].A);
        Assert.Equal("Windowed", h.Text(h.Find("value", h.Find("graphics.mode"))));

        h.Click(h.Find("next", h.Find("graphics.mode")));
        h.Click(h.Find("apply"));
        h.Click(h.Find("defaults"));
        Assert.Null(graphics.Value.Mode);
        Assert.Contains("Borderless", Encoding.UTF8.GetString(h.Storage.TryRead(GraphicsSettings.DefaultKey, out var b) ? b : []));
    }

    [Fact]
    public void A_layout_without_some_elements_binds_what_it_has()
    {
        var h = new Harness();
        var world = h.App.World;
        var root = world.CreateEntity(new UiRect(), new Name("mine"));
        var vsync = world.CreateEntity(new UiRect(), new UiToggle(), new Name("graphics.vsync"));
        root.AddChild(vsync);
        var binder = h.App.Resources.Get<SettingsMenus>().Bind(root);
        Assert.Empty(binder.Rows);
        Assert.True(vsync.Get<UiToggle>().Value);
        h.Changes.Add((vsync, 0));
        h.Step();
        Assert.False(h.App.Resources.Get<Settings<GraphicsSettings>>().Value.VSync);
        Assert.True(h.App.Resources.Get<SettingsMenus>().Unbind(binder));
    }

    [Fact]
    public void Unbound_cells_are_muted_and_clicking_one_adds_a_binding()
    {
        var h = new Harness();
        var fireRow = h.Binder.Rows[1];
        var empty = Harness.Named(fireRow, "binding1");
        Assert.Equal("Unbound", h.Text(empty));
        var white = Harness.Named(fireRow, "binding0").Get<UiText>().Color;
        Assert.True(empty.Get<UiText>().Color.A < white.A); // muted

        // Cancelled: the binding it added for listening goes away again.
        h.Click(empty);
        Assert.True(h.Binder.IsListening);
        Assert.Equal(2, h.Fire.Bindings.Count);
        h.Input.Add(d => d.SetKey(Key.Escape, true));
        h.Step();
        Assert.False(h.Binder.IsListening);
        Assert.Single(h.Fire.Bindings);
        Assert.Equal("Unbound", h.Text(empty));

        // Bound: it stays, and the cell reads like the others.
        h.Input.Add(d => d.SetKey(Key.Escape, false));
        h.Input.Add(d => d.SetGamepadConnected(0, true));
        h.Step();
        h.Click(empty);
        h.Input.Add(d => d.SetGamepadButton(0, GamepadButton.RightTrigger1, true));
        h.Step();
        Assert.Equal(2, h.Fire.Bindings.Count);
        Assert.Equal(InputControl.Of(GamepadButton.RightTrigger1), h.Fire.Bindings[1].A);
        Assert.Equal("Right Bumper", h.Text(empty));
        Assert.Equal(white, empty.Get<UiText>().Color);
    }

    [Fact]
    public void Clicking_any_stick_row_rebinds_the_stick()
    {
        var h = new Harness();
        var moveDown = Harness.Named(h.Binder.Rows[5], "binding1");
        h.Input.Add(d => d.SetGamepadConnected(0, true));
        h.Step();
        h.Click(moveDown);
        Assert.True(h.Binder.IsListening);
        h.Input.Add(d => d.SetGamepadAxis(0, GamepadAxis.RightY, 1f));
        h.Step();
        Assert.False(h.Binder.IsListening);
        Assert.Equal(InputControl.Of(GamepadAxis.RightX), h.Move.Bindings[1].A);
        Assert.Equal("Right Stick Down", h.Text(moveDown));
    }

    [Fact]
    public void The_layout_has_a_title_and_a_graphics_api_choice_when_backends_are_registered()
    {
        var h = new Harness();
        Assert.Equal("Settings", h.Text(h.Find("title")));
        Assert.False(h.Find("graphics.backend").IsAlive); // one backend: no choice

        h.App.Resources.Get<ClientBackends>().Register("sdl3", () => throw new InvalidOperationException("not started in tests"));
        var root = SettingsMenuLayout.Create(h.App);
        h.App.World.CreateEntity(new UiCanvas()).AddChild(root);
        h.App.Resources.Get<SettingsMenus>().Bind(root);
        var backend = Harness.Named(root, "graphics.backend");
        Assert.True(backend.IsAlive);
        // The test runs on the null backend, so the first step picks the first registered: Yeti's own, vulkan first (M23b B0a).
        h.Click(Harness.Named(backend, "next"));
        Assert.Equal("vulkan", h.App.Resources.Get<Settings<GraphicsSettings>>().Value.Backend);
        Assert.Equal("Vulkan (native)", h.Text(Harness.Named(backend, "value"))); // the graphics API, not the id
        h.Click(Harness.Named(backend, "next"));
        Assert.Equal("sdl3", h.App.Resources.Get<Settings<GraphicsSettings>>().Value.Backend);
        Assert.Equal(OperatingSystem.IsMacOS() ? "Metal" : "Vulkan (SDL3)", h.Text(Harness.Named(backend, "value")));
        Assert.Equal("OpenGL", SettingsMenuOptions.DefaultBackendName("raylib")); // M23: two Vulkan paths, told apart from GL
        Assert.Equal("Some changes apply after a restart.", h.Text(Harness.Named(root, "status")));
    }

    [Fact]
    public void Row_copies_own_their_children_and_leave_the_template_alone()
    {
        // Regression: copying a template must never share tree nodes (that once made transform propagation loop forever).
        var h = new Harness();
        var template = h.Find("bindings.row");
        Assert.Equal(3, template.ChildCount);
        foreach (var row in h.Binder.Rows)
        {
            Assert.Equal(3, row.ChildCount);
            foreach (var child in row.Children) Assert.Equal(row, child.Parent);
        }
        foreach (var child in template.Children) Assert.Equal(template, child.Parent);
        h.Step(3); // bounded: propagation and layout finish
    }
}
