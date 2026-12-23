using System.Numerics;
using Xunit;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Atmosphere;
using Yeti.Dialogue;
using Yeti.Interaction;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay.Tests;

/// <summary>Talking, conditions and saved games, headless.</summary>
public class QuestTests
{
    private const string Talk = """
        { "type": "yeti.dialogue", "version": 1, "data": {
          "Start": "start", "Variables": [ { "Name": "quest", "Scope": "Global", "Default": "0" } ],
          "Nodes": [
            { "Id": "start", "Kind": "Branch", "Cases": [ { "Condition": "has(\"gear\")", "Target": "take" } ], "Next": "hello" },
            { "Id": "hello", "Kind": "Line", "Speaker": "R-7", "Text": "Find it?", "Animation": "wave", "Next": "ask" },
            { "Id": "ask", "Kind": "Choice", "Options": [ { "Text": "Yes", "Set": "quest = 1" }, { "Text": "No" } ] },
            { "Id": "take", "Kind": "Event", "Event": "take", "Parameters": [ "\"gear\"" ], "Next": "give" },
            { "Id": "give", "Kind": "Event", "Event": "give", "Parameters": [ "\"bolt\"", "3" ] } ] } }
        """;

    private static World3D WithDialogue()
    {
        var w = new World3D(also: static app =>
        {
            app.AddPlugin(new DialoguePlugin());
            app.AddPlugin(new GameplayDialoguePlugin());
        });
        w.App.Files.Write("r7.dialogue.data.json", Talk);
        return w;
    }

    private static Entity Robot(World3D w, Vector3 at)
    {
        var dialogue = w.App.Get<DataAssets>().LoadNow<DialogueAsset>("r7.dialogue.data.json");
        var robot = w.World.CreateEntity(new Name("R-7"), new Transform3D(at), new Talk { Dialogue = dialogue });
        robot.AddChild(w.World.CreateEntity(new Transform3D(), new AnimationParameters()));
        return robot;
    }

    [Fact]
    public void A_press_starts_the_conversation_and_the_player_stands_still_until_it_is_over()
    {
        using var w = WithDialogue();
        var player = w.Player(Vector3.Zero);
        var robot = Robot(w, new Vector3(0, 0, 1.8f));
        w.Run(0.1);
        Assert.Equal("prompt.talk", robot.Get<Interactable>().Prompt);

        w.App.Input.Tap("interact");
        Assert.Single(w.Run<TalkStarted>(0.1));
        var session = w.App.Get<DialogueRunner>().Sessions[0];
        Assert.Equal("R-7", session.Line.Actor);
        w.App.Step();
        Assert.True(robot.Children[0].Get<AnimationParameters>().GetBool("wave"));

        w.App.Input.SetVector("move", new Vector2(1, 0));
        w.Run(0.5);
        Assert.InRange(player.WorldPosition().X, -0.01f, 0.01f);
        Assert.True(Facing.Of(robot).Z < -0.9f, "it turned to the player");

        session.Advance();
        session.Choose(0);
        Assert.Single(w.Run<TalkEnded>(0.1));
        w.Run(0.5);
        Assert.True(player.WorldPosition().X > 0.3f, "the player walks again");
        Assert.Equal(1, w.App.Get<DialogueVariables>().GetGlobal("quest").AsInt);
    }

    [Fact]
    public void Conversations_take_and_give_items_and_ask_what_the_player_has()
    {
        using var w = WithDialogue();
        var player = w.Player(Vector3.Zero);
        player.Get<Inventory>().Add("gear");
        Robot(w, new Vector3(0, 0, 1.8f));
        w.Run(0.1);
        w.App.Input.Tap("interact");
        w.App.Step(3);
        Assert.Equal(0, player.Get<Inventory>().Count("gear"));
        Assert.Equal(3, player.Get<Inventory>().Count("bolt"));
    }

    [Fact]
    public void A_pickup_can_wait_for_a_condition()
    {
        using var w = WithDialogue();
        var player = w.Player(Vector3.Zero);
        w.World.CreateEntity(new Transform3D(new Vector3(1, 0, 0)), new Pickup { Item = "gear", PressToTake = true, Radius = 2 }, new UsableWhen { Condition = "quest == 1 and not has(\"gear\")" });
        w.Run(0.1);
        w.App.Input.Tap("interact");
        w.Run(0.1);
        Assert.Equal(0, player.Get<Inventory>().Count("gear"));
        w.App.Get<DialogueVariables>().SetGlobal("quest", 1);
        w.Run(0.1);
        w.App.Input.Tap("interact");
        w.Run(0.1);
        Assert.Equal(1, player.Get<Inventory>().Count("gear"));
    }

    [Fact]
    public void Conditions_outside_a_conversation_read_globals_and_unset_ones_are_zero()
    {
        var runner = new DialogueRunner();
        Assert.True(runner.Holds("quest == 0"));
        Assert.False(runner.Holds("quest >= 1"));
        runner.Variables.SetGlobal("quest", 2);
        Assert.True(runner.Holds("quest == 2"));
        Assert.False(runner.Holds("quest ="));
        Assert.False(runner.Holds("quest = 3"));
        Assert.Equal(2, runner.Variables.GetGlobal("quest").AsInt);
    }

    [Fact]
    public void Without_dialogue_only_empty_conditions_hold()
    {
        var conditions = new GameConditions();
        Assert.True(conditions.Hold(""));
        Assert.False(conditions.Hold("quest == 0"));
        conditions.Test = static c => c == "night";
        Assert.True(conditions.Hold("night"));
    }

    /// <summary>A level as a file: loading it is what a save does first.</summary>
    private static void Level(World3D w)
    {
        using var other = Testing.TestApp.Create();
        var level = other.World;
        level.CreateEntity(new Name("Floor"), new Transform3D(new Vector3(0, -0.5f, 0)), Physics3D.RigidBody3D.Static, Physics3D.Collider3D.Box(new Vector3(100, 1, 100)));
        level.CreateEntity(new Name("Player"), new Transform3D(new Vector3(0, 0.1f, 0)), new CharacterMover3D(), new PlayerControl(), new Inventory(), new Health(100) { AfterDeath = AfterDeath.Respawn });
        level.CreateEntity(new Name("Enemy"), new Transform3D(new Vector3(20, 0.1f, 0)), new CharacterMover3D(), new Health(50) { AfterDeath = AfterDeath.Disappear, Delay = 0.1f });
        level.CreateEntity(new Name("Enemy"), new Transform3D(new Vector3(-20, 0.1f, 0)), new CharacterMover3D(), new Health(50));
        level.CreateEntity(new Name("Coin"), new Transform3D(new Vector3(3, 0, 0)), new Pickup());
        level.CreateEntity(new Name("Gate"), new Transform3D(new Vector3(0, 0, 30)), new Door { OpensWhen = OpensWhen.Told, Closes = false });
        level.CreateEntity(new Name("Clock"), new TimeOfDay(8f));
        level.CreateEntity(new Name("Camp"), new Transform3D(new Vector3(0, 0, -5)), new RespawnPoint { Checkpoint = true });
        w.App.Files.Write("level.scene.json", other.SceneJson());
        w.App.Get<SceneManager>().Load("level.scene.json");
        Settle(w);
    }

    private static void Settle(World3D w)
    {
        for (var i = 0; i < 200 && (w.App.Get<GameSaves>().IsLoading || w.App.Get<SceneManager>().IsTransitioning || w.App.FindAll("Player").Count == 0); i++)
        {
            w.App.WaitForAssets();
            w.App.Step();
        }
        w.App.Step(2);
    }

    [Fact]
    public void A_saved_game_comes_back_as_it_was()
    {
        using var w = WithDialogue();
        Level(w);
        var saves = w.App.Get<GameSaves>();
        Assert.False(saves.Exists());
        var player = w.App.Find("Player");
        var enemies = w.App.FindAll("Enemy");
        player.TeleportToWorld(new Vector3(3, 0.1f, 0)); // on the coin
        Facing.Turn(player, Vector3.UnitX);
        w.App.Get<Damage>().Kill(enemies[0]);
        w.App.Get<Damage>().Deal(enemies[1], 20);
        w.App.Get<Damage>().Deal(player, 30);
        w.App.Get<DialogueVariables>().SetGlobal("quest", 1);
        Door.Open(w.App.Find("Gate"));
        w.App.Find("Clock").Get<TimeOfDay>().Hours = 21f;
        w.Run(1.5);
        Assert.Single(w.App.FindAll("Enemy"));
        Assert.Empty(w.App.FindAll("Coin"));
        Assert.True(saves.Save());

        saves.Start(); // a new game: all of it is fresh
        Settle(w);
        Assert.Equal(2, w.App.FindAll("Enemy").Count);
        Assert.Single(w.App.FindAll("Coin"));
        Assert.True(w.App.Get<DialogueVariables>().GetGlobal("quest").IsNone);
        Assert.Equal(100f, w.App.Find("Player").Get<Health>().Current);

        var loaded = 0;
        saves.Loaded += _ => loaded++;
        Assert.True(saves.Load());
        Settle(w);
        Assert.Equal(1, loaded);
        player = w.App.Find("Player");
        Assert.InRange(player.WorldPosition().X, 2.9f, 3.1f);
        Assert.True(Facing.Of(player).X > 0.99f);
        Assert.Equal(70f, player.Get<Health>().Current);
        Assert.Equal(1, player.Get<Inventory>().Count("coin"));
        Assert.Empty(w.App.FindAll("Coin"));
        var left = Assert.Single(w.App.FindAll("Enemy"));
        Assert.Equal(30f, left.Get<Health>().Current);
        Assert.True(left.WorldPosition().X < -15f, "the other one was defeated, not this one");
        Assert.Equal(21f, w.App.Find("Clock").Get<TimeOfDay>().Hours);
        Assert.Equal(1f, w.App.Find("Gate").Get<DoorState>().Openness);
        Assert.Equal(1, w.App.Get<DialogueVariables>().GetGlobal("quest").AsInt);
    }

    [Fact]
    public void The_last_checkpoint_is_saved_and_a_player_who_is_down_cannot_save()
    {
        using var w = WithDialogue();
        Level(w);
        var saves = w.App.Get<GameSaves>();
        w.App.Find("Player").TeleportToWorld(new Vector3(0, 0.1f, -5));
        w.Run(0.1);
        Assert.True(saves.Save());
        Assert.True(saves.Load());
        Settle(w);
        Assert.Equal(w.App.Find("Camp"), w.App.Find("Player").Get<HealthState>().Checkpoint);
        w.App.Get<Damage>().Kill(w.App.Find("Player"));
        w.Run(0.1);
        Assert.False(saves.CanSave);
        Assert.False(saves.Save());
    }

    private sealed class Score
    {
        public int Points { get; set; }
    }

    [Fact]
    public void Games_add_parts_of_their_own_and_rules_leave_objects_out()
    {
        using var w = WithDialogue();
        Level(w);
        var saves = w.App.Get<GameSaves>();
        var points = 7;
        saves.AddPart("score", () => new Score { Points = points }, s => points = s?.Points ?? 0);
        w.App.Resources.Insert<SaveRules>(new NotEnemies());
        w.App.Get<Damage>().Deal(w.App.FindAll("Enemy")[1], 20);
        w.Run(0.1);
        Assert.True(saves.Save());
        saves.Start();
        Settle(w);
        Assert.Equal(0, points);
        Assert.True(saves.Load());
        Settle(w);
        Assert.Equal(7, points);
        Assert.All(w.App.FindAll("Enemy"), static e => Assert.Equal(50f, e.Get<Health>().Current));
    }

    private sealed class NotEnemies : SaveRules
    {
        public override bool Saves(Entity entity) => entity.Has<PlayerControl>();
    }

    [Fact]
    public void Loading_what_is_not_there_does_nothing()
    {
        using var w = WithDialogue();
        Level(w);
        Assert.False(w.App.Get<GameSaves>().Load("nothing"));
        Assert.False(w.App.Get<GameSaves>().IsLoading);
        Assert.False(w.App.Get<SaveGames>().Exists("nothing"));
    }
}
