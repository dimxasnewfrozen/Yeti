using Yeti.Audio;
using Yeti.Backend;
using Yeti.Backend.Sdl3;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Testing;
using Yeti.UI;
using Yeti.UI.Settings;

namespace Yeti.Client.Tests;

/// <summary>The code of docs/guides/settings-and-rebinding.md, compiled and run headlessly (null backend).</summary>
public class SettingsGuideExampleTests
{
    public sealed class GameplaySettings
    {
        public float MouseSensitivity = 1;
        public bool InvertY;
    }

    [Fact]
    public void The_guide_examples_work()
    {
        var storage = new MemorySaveStorage();
        var app = new App(new AppConfig { Name = "My Game", SaveStorage = storage });
        var tiers = new QualityTiers(
        [
            new QualityTier("Potato") { ShadowResolution = 512, ShadowCascades = 1, Ssao = false, Gtao = false, Bloom = false, ScatterDensity = 0.3f },
            new QualityTier("Pretty") { Apply = a => a.Resources.Get<Lods>().ImpostorsEnabled = false },
        ])
        { DefaultTier = "Pretty" };
        app.AddPlugin(new GraphicsSettingsPlugin { Backends = { ["sdl3"] = Sdl3Backend.Create }, Tiers = tiers })
            .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720, Backend = new NullBackend() }))
            .AddPlugin(new AudioSettingsPlugin())
            .AddPlugin(new InputBindingsPlugin())
            .AddPlugin(new SettingsMenuPlugin());

        app.AddSettings<GameplaySettings>("settings/gameplay.json", changesOnly: true);
        var gameplay = app.Resources.Get<Settings<GameplaySettings>>();
        gameplay.Value.InvertY = true;
        gameplay.Save();
        Assert.DoesNotContain("MouseSensitivity", System.Text.Encoding.UTF8.GetString(storage.TryRead("settings/gameplay.json", out var g) ? g : []));

        var actions = app.Resources.Get<InputActions>();
        var jump = actions.Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        var move = actions.Vector2("move").BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left);
        jump.SetControl(0, 0, InputControl.Of(Key.J));
        move.SetControl(0, 2, InputControl.Of(Key.Up));
        jump.SetBinding(1, InputBinding.Single(InputControl.Of(GamepadAxis.RightTrigger)));
        jump.ResetBindings();
        Assert.True(jump.IsDefault);

        SettingsMenuBinder? binder = null;
        app.OnStartup(a =>
        {
            var canvas = a.World.CreateEntity(new UiCanvas { SortOrder = 50 });
            var screen = SettingsMenuLayout.Create(a, ["Master", "Music", "Sfx"]);
            screen.Get<UiPanel>().Color = new Color(30, 20, 40, 240);
            canvas.AddChild(screen);
            binder = a.Resources.Get<SettingsMenus>().Bind(screen, new SettingsMenuOptions
            {
                ResolveConflict = _ => ConflictResolution.Clear,
            });
        });
        app.Startup();

        var graphics = app.Resources.Get<Settings<GraphicsSettings>>();
        graphics.Value.Mode = WindowDisplayMode.Borderless;
        graphics.Value.VSync = false;
        graphics.Value.Quality = "Potato";
        graphics.NotifyChanged();
        var audio = app.Resources.Get<Settings<AudioSettings>>();
        audio.Value.Volume["Music"] = 0.4f;
        audio.Value.Muted["Sfx"] = true;
        audio.NotifyChanged();
        app.Update(1 / 60.0);
        Assert.Equal("Potato", tiers.Current.Name);
        Assert.Equal(512, app.Resources.Get<RenderQuality>().MaxShadowResolution);
        Assert.Equal(0.4f, app.Resources.Get<AudioPlayer>().GetBusVolume(AudioBus.Music), 3);

        var rebinder = app.Resources.Get<InputRebinder>();
        rebinder.Begin(jump, bindingIndex: 0, part: 0);
        rebinder.Cancel();
        if (rebinder.Result is { Cancelled: false } result) rebinder.Apply(result, ConflictResolution.Swap);

        var names = app.Resources.Get<InputNames>();
        Assert.Equal("pad.generic.south", names.Get(InputControl.Of(GamepadButton.RightFaceDown)).IconKey);
        Assert.Equal("W/A/S/D", names.GetText(move, 0));
        Assert.NotNull(binder);
        Assert.Equal(5, binder!.Rows.Count); // jump, and the four parts of move
    }
}
