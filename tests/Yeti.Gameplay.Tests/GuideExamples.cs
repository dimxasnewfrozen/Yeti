using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;
using Yeti.Atmosphere;
using Yeti.Client;
using Yeti.Menus;
using Yeti.Physics3D;
using Yeti.Scripting;

namespace Yeti.Gameplay.Tests;

public static class GuidePlugins
{
    public static void AddBehaviours(App app)
    {
        app.AddPlugin(new Physics3DPlugin());
        app.AddPlugin(new GameplayPlugin());
        app.AddPlugin(new GameplayPhysics3DPlugin());
    }

    public static void UseMyRules(App app)
    {
        app.Resources.Insert<MoveRules3D>(new DoubleJump());
        app.Resources.Insert<DamageRules>(new Headshots());
    }

    public static void AddWithoutPickups(App app) => app.AddPlugin(new GameplayPlugin(new GameplayConfig { Pickups = false }));
}

/// <summary>Opens a door once ten coins were collected.</summary>
public sealed class CoinGate : Script, IScriptHandler<PickedUp>
{
    public Entity Gate;
    public int Coins = 10;

    public void OnEvent(in PickedUp e)
    {
        if (e.Item == "coin" && e.Total >= Coins) Door.Open(Gate);
    }
}

/// <summary>Counts the hits for the client's damage numbers.</summary>
public sealed class HitCounter(GameplayEvents events) : GameSystem
{
    public int Hits { get; private set; }

    protected override void OnUpdate()
    {
        foreach (ref readonly var hit in events.Frame<Damaged>())
            if (hit.Cause == DamageCause.Hit) Hits++;
    }
}

/// <summary>Runs faster while it is badly hurt.</summary>
public sealed class Adrenaline : Script
{
    public float Boost = 1.5f;

    private float _speed;

    public override void OnStart() => _speed = Entity.Get<CharacterMover3D>().RunSpeed;

    public override void OnFixedUpdate()
    {
        var hurt = Entity.Get<Health>() is { IsDead: false, Current: < 25f };
        Entity.Get<CharacterMover3D>().RunSpeed = hurt ? _speed * Boost : _speed;
    }
}

/// <summary>A second jump in the air.</summary>
public sealed class DoubleJump : MoveRules3D
{
    public override bool Jumps(in MoveStep3D step, ref CharacterMotion3D motion) =>
        base.Jumps(step, ref motion) || (step.Input.Jump && !step.Ground.IsGrounded && motion.Jumps < 2);
}

/// <summary>Hits on part 1, the head, count double.</summary>
public sealed class Headshots : DamageRules
{
    public override float Amount(in DamageInfo hit, in Health health) => base.Amount(hit, health) * (hit.Part == 1 ? 2f : 1f);
}

/// <summary>A button that makes it morning.</summary>
public sealed class MorningButton : Script, IScriptHandler<ButtonPressed>
{
    public Entity Clock;

    public void OnEvent(in ButtonPressed e) => Clock.Get<TimeOfDay>().Hours = 8f;
}

public sealed class Score
{
    public int Points { get; set; }
}

public static class MenusGuide
{
    public static void Save(App app)
    {
        var saves = app.Resources.Get<GameSaves>();
        saves.Save();                       // or Save("slot2")
        if (saves.Exists()) saves.Load();   // the level comes back, then what the save says
        saves.Start("cave.scene.json");     // a new game in a level
    }

    public static void SaveTheScore(App app, Score score)
    {
        app.Resources.Get<GameSaves>().AddPart("score",
            capture: () => score,
            restore: saved => score.Points = saved?.Points ?? 0); // null: a new game, or an older save
    }

    public static App InCode()
    {
        var app = new App(new AppConfig { Name = "My Game" })
            .AddPlugin(new SavedGraphicsPlugin())   // before the client: the window opens with the saved settings
            .AddPlugin(new ClientPlugin())
            .AddPlugin(new GameplayPlugin())
            .AddPlugin(new GameplayClientPlugin())
            .AddPlugin(new MenusPlugin());
        return app;
    }
}

/// <summary>The code of docs/guides/gameplay.md and menus.md is the code above, and it does what the guides say.</summary>
public partial class GuideExampleTests
{
    [Fact]
    public void Every_code_block_of_the_guide_is_compiled_here()
    {
        var root = typeof(GuideExampleTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(static a => a.Key == "RepoRoot").Value!;
        static string Flat(string text) => string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(static l => l.Trim()).Where(static l => l.Length > 0));
        var code = Flat(File.ReadAllText(Path.Combine(root, "tests", "Yeti.Gameplay.Tests", "GuideExamples.cs")));
        var blocks = CodeBlock().Matches(File.ReadAllText(Path.Combine(root, "docs", "guides", "gameplay.md")).ReplaceLineEndings("\n"));
        Assert.True(blocks.Count > 4);
        foreach (Match block in blocks) Assert.Contains(Flat(block.Groups[1].Value), code);
    }

    [Fact]
    public void The_examples_work()
    {
        using var w = new World3D(also: GuidePlugins.UseMyRules);
        var gate = w.World.CreateEntity(new Transforms.Transform3D(new System.Numerics.Vector3(50, 0, 0)), new Door { OpensWhen = OpensWhen.Told });
        var player = w.Player(default);
        player.Add(new Health());
        var scripts = w.App.Get<ScriptRunner>();
        scripts.Add<CoinGate>(player).Gate = gate;
        scripts.Add<Adrenaline>(player);
        w.Run(0.1);
        w.World.CreateEntity(new Transforms.Transform3D(), new Pickup { Count = 10 });
        Assert.Single(w.Run<DoorOpened>(0.2));
        w.App.Get<Damage>().Deal(new DamageInfo { Victim = player, Amount = 40, Part = 1 });
        w.Run(0.1);
        Assert.Equal(20f, player.Get<Health>().Current);
        Assert.Equal(7.5f, player.Get<CharacterMover3D>().RunSpeed);
    }

    [GeneratedRegex("```csharp\n(.*?)```", RegexOptions.Singleline)]
    private static partial Regex CodeBlock();
}
