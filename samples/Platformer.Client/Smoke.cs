using System.Collections;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Platformer;
using Yeti;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Timing;
using Yeti.Transforms;
using Yeti.UI;

/// <summary>
/// Hidden checks, scripted as unscaled coroutines that drive the real menus (through <see cref="GameFlow.Click"/>):
/// <c>--smoke-menu</c> and <c>--smoke-pause</c> take screenshots; <c>--smoke-flow</c> plays new game → level 1 → goal →
/// level 2 → Save &amp; Quit → Continue → win, logging and checking each step (exit code 1 on failure).
/// </summary>
internal static class Smoke
{
    public static void Run(App app, string[] args, GameFlow flow, GameAudio audio)
    {
        var script =
            args.Contains("--smoke-menu") ? Menu(app, flow) :
            args.Contains("--smoke-pause") ? Pause(app, flow) :
            args.Contains("--smoke-flow") ? Flow(app, flow, audio) : null;
        if (script != null) app.Resources.Get<Coroutines>().Start(script, unscaled: true);
    }

    private static Wait MenuShown(GameFlow flow) =>
        Wait.Until(() => flow.Screen == Screen.Menu && !flow.MenuCanvas.HasTag<UiHidden>());

    private static Wait LevelReady(App app, int number)
    {
        var level = app.Resources.Get<Level>();
        var scenes = app.Resources.Get<SceneManager>();
        return Wait.Until(() => level.Active && level.Number == number && !scenes.IsTransitioning);
    }

    private static IEnumerator Shot(App app, string path)
    {
        app.Resources.Get<Window>().Screenshot(path);
        app.Log.LogInformation("smoke: screenshot {Path}", path);
        yield return Wait.Frames(2);
    }

    private static IEnumerator Menu(App app, GameFlow flow)
    {
        yield return MenuShown(flow);
        yield return Wait.Seconds(1.5f); // music fading in, coins bobbing
        yield return Shot(app, "platformer-menu.png");
        app.RequestExit();
    }

    private static IEnumerator Pause(App app, GameFlow flow)
    {
        yield return MenuShown(flow);
        flow.Click(flow.PlayButton);
        flow.Click(flow.StartButton);
        yield return LevelReady(app, 1);
        yield return Wait.Seconds(2.8f); // let the intro play out
        flow.Pause();
        yield return Wait.Frames(3);
        yield return Shot(app, "platformer-pause.png");
        flow.Click(flow.PauseSettingsButton);
        yield return Wait.Frames(3);
        yield return Shot(app, "platformer-settings.png");
        app.RequestExit();
    }

    private static IEnumerator Flow(App app, GameFlow flow, GameAudio audio)
    {
        var log = app.Log;
        var level = app.Resources.Get<Level>();
        var score = app.Resources.Get<Score>();
        var scenes = app.Resources.Get<SceneManager>();
        var saves = app.Resources.Get<SaveGames>();
        var settings = app.Resources.Get<Settings<GameSettings>>();
        var failures = new List<string>();
        void Check(bool ok, string what)
        {
            log.LogInformation("smoke: {Result} {What}", ok ? "ok  " : "FAIL", what);
            if (!ok) failures.Add(what);
        }

        yield return MenuShown(flow);
        Check(flow.ContinueButton.HasTag<UiDisabled>(), "1. main menu shown, Continue disabled (no save yet)");
        Check(audio.Player.CurrentMusic == audio.MenuMusic, "   menu music playing");

        flow.Click(flow.PlayButton);
        flow.NameField.Get<UiTextField>().Text = "Tester";
        flow.Click(flow.StartButton);
        yield return LevelReady(app, 1);
        Check(level.Player.IsAlive && flow.NameText.Get<UiText>().Text == "Tester", "2. new game: level 1 built, HUD shows 'Tester'");
        Check(audio.Player.CurrentMusic == audio.LevelMusic, "   music crossfaded to the level track");
        var torch = default(Entity);
        app.World.Query<AudioSource>().ForEach((ref AudioSource _, Entity e) => torch = e);
        Check(torch.IsAlive && audio.Player.IsPlaying(audio.Player.GetSourceVoice(torch)), "   torch's looping spatial AudioSource is playing");

        // Settings apply to the buses at once.
        settings.Value.MasterVolume = 0.5f;
        settings.NotifyChanged();
        Check(audio.Player.GetBusVolume(AudioBus.Master) == 0.5f, "   master volume 0.5 applied to the Master bus");
        settings.Value.MasterVolume = 1f;
        settings.NotifyChanged();

        // Grab a coin, then teleport onto the goal.
        var coin = default(Entity);
        app.World.Query<Transform2D>().WithTag<Coin>().ForEach((ref Transform2D _, Entity e) => coin = e);
        var at = coin.Get<WorldMatrix>().Translation;
        var before = score.Collected; // the player may have fallen through the coin under the spawn point already
        level.Player.TeleportToWorld(new Vector2(at.X, at.Y));
        yield return Wait.Seconds(0.3f);
        Check(score.Collected == before + 1, $"3. teleported onto a coin: coins {before} -> {score.Collected}");
        var coins = score.Collected;
        var goal = default(Entity);
        app.World.Query<Transform2D>().WithTag<Goal>().ForEach((ref Transform2D t, Entity e) => goal = e);
        level.Player.TeleportToWorld(goal.WorldPosition2D());
        log.LogInformation("smoke: teleported to the goal at {Goal}", goal.WorldPosition2D());
        yield return Wait.Until(() => level.Completed);
        Check(true, "4. level 1 complete");
        yield return Wait.Until(() => scenes.IsTransitioning && scenes.TransitionAlpha > 0.5f);
        yield return Shot(app, "platformer-fade.png");
        yield return LevelReady(app, 2);
        Check(level.Number == 2 && flow.CurrentLevelScene == "level2.scene.json", "5. level 2 loaded with a fade");
        Check(saves.TryLoad<SaveData>(GameFlow.SaveSlot, out var auto) && auto.Level == "level2.scene.json" && auto.Coins == coins,
            $"   autosave at level start: level2, {coins} coins");

        yield return Wait.Seconds(0.5f);
        flow.Pause();
        Check(app.Time.Paused && flow.Screen == Screen.Paused, "6. paused");
        flow.Click(flow.SaveQuitButton);
        yield return MenuShown(flow);
        Check(!app.Time.Paused && !flow.ContinueButton.HasTag<UiDisabled>(), "7. saved and quit to the menu; Continue enabled");
        Check(audio.Player.CurrentMusic == audio.MenuMusic, "   music back to the menu track");

        score.Collected = 0; // prove Continue restores it
        flow.Click(flow.ContinueButton);
        yield return LevelReady(app, 2);
        Check(level.Number == 2 && score.Collected == coins && flow.PlayerName == "Tester", $"8. Continue loaded level 2, {coins} coins, 'Tester'");

        yield return Wait.Seconds(0.3f);
        app.World.Query<Transform2D>().WithTag<Goal>().ForEach((ref Transform2D t, Entity e) => goal = e);
        level.Player.TeleportToWorld(goal.WorldPosition2D());
        yield return MenuShown(flow);
        var message = flow.MessageText.Get<UiText>().Text ?? "";
        Check(message.StartsWith("You win, Tester!", StringComparison.Ordinal) && !saves.Exists(GameFlow.SaveSlot), $"9. back at the menu: \"{message}\", save cleared");

        if (failures.Count == 0) log.LogInformation("smoke: FLOW PASSED");
        else log.LogInformation("smoke: FLOW FAILED ({Count} checks)", failures.Count);
        if (failures.Count > 0) Environment.ExitCode = 1;
        app.RequestExit();
    }
}
