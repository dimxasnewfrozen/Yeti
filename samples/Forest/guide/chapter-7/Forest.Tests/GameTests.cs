using Yeti.Dialogue;
using Yeti.Gameplay;
using Yeti.Transforms;
using Xunit;
using Yeti;
using Yeti.Testing;

namespace Forest.Tests;

/// <summary>Tests of the game's rules. They run without a window, and time only passes when a test says so.</summary>
public class GameTests
{
    /// <summary>The game with its first scene, as it is after the first step.</summary>
    private static TestApp Start()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "assets");
        var test = TestApp.Create(new TestAppOptions { AssetDirectory = assets }, app => app.AddPlugin<Forest.ForestPlugin>());
        test.SpawnAll(test.Scenes.Load("main.scene.json"));
        return test.Step();
    }

    [Fact]
    public void The_first_scene_runs()
    {
        using var test = Start();
        test.StepSeconds(1);
        test.Log.AssertNoErrors();
    }

    [Fact]
    public void The_gear_can_only_be_taken_once_R7_asked_for_it()
    {
        using var test = Start();
        var player = test.Find("Player");
        player.TeleportToWorld(test.Find("Golden gear").WorldPosition());

        test.Input.Tap("interact");
        test.StepSeconds(0.1);
        Assert.Equal(0, player.Get<Inventory>().Count("golden gear"));

        test.Get<DialogueVariables>().SetGlobal("quest", 1);
        test.StepSeconds(0.1);
        test.Input.Tap("interact");
        test.StepSeconds(0.1);
        Assert.Equal(1, player.Get<Inventory>().Count("golden gear"));
    }
}
