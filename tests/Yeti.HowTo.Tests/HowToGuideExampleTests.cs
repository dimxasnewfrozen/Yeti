using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;
using MyGame;
using NetGame;
using Xunit;
using Yeti.AI;
using Yeti.Net;
using Yeti.Scenes;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.HowTo.Tests;

/// <summary>
/// The code of docs/guides/how-to. The other files of this project are what the guides tell the reader to paste; the
/// first test checks that the guides' code blocks are those files, and the rest play the gameplay headless.
/// </summary>
public partial class HowToGuideExampleTests
{
    private static readonly string Root = typeof(HowToGuideExampleTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == "RepoRoot").Value!;

    [Fact]
    public void Every_code_block_in_the_guides_is_compiled_here()
    {
        var project = Path.Combine(Root, "tests", "Yeti.HowTo.Tests");
        string All(string pattern) => string.Join('\n', Directory.EnumerateFiles(project, pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Select(File.ReadAllText));
        var code = Normalize(All("*.cs"));
        var json = All("*.json").Split('\n').Select(l => l.Trim().TrimEnd(',')).ToHashSet();

        var missing = new List<string>();
        foreach (var guide in Directory.EnumerateFiles(Path.Combine(Root, "docs", "guides", "how-to"), "*.md"))
            foreach (Match block in CodeBlock().Matches(File.ReadAllText(guide).ReplaceLineEndings("\n")))
            {
                var text = block.Groups[2].Value;
                if (block.Groups[1].Value == "csharp")
                {
                    if (!code.Contains(Normalize(text), StringComparison.Ordinal)) missing.Add($"{Path.GetFileName(guide)}: {text.Split('\n')[0]}");
                }
                else
                    missing.AddRange(text.Split('\n').Select(l => l.Trim().TrimEnd(',')).Where(l => !json.Contains(l)).Select(l => $"{Path.GetFileName(guide)}: {l}"));
            }
        Assert.Empty(missing);
    }

    [Fact]
    public void The_player_walks_where_the_camera_looks_and_jumps()
    {
        using var game = StartLevel();
        var player = game.Find("Player", "Player");
        game.Get<PlayerControls>().CameraYaw = MathF.PI; // the camera is behind a player who faces +Z
        game.Input.SetVector("move", new Vector2(0, -1)); // W
        game.StepFixed(60);
        Assert.InRange(player.WorldPosition().Z, 3.5f, 5f);
        Assert.InRange(player.WorldPosition().Y, -0.05f, 0.05f);

        game.Input.SetVector("move", Vector2.Zero);
        game.Input.Tap("jump");
        game.StepFixed(20);
        Assert.InRange(player.WorldPosition().Y, 1f, 1.6f);
    }

    [Fact]
    public void The_enemy_patrols_then_chases_the_player_it_sees()
    {
        using var game = StartLevel();
        var enemy = game.Find("Enemy", "Enemy");
        var player = game.Find("Player", "Player");
        WaitFor(game, () => game.Get<Yeti.Navigation.NavMesh3D>().IsReady); // the bake is on a worker thread
        var start = enemy.WorldPosition();
        game.StepSeconds(8);
        Assert.True(Vector3.Distance(start, enemy.WorldPosition()) > 1f, "it should have walked to a patrol point");

        player.TeleportToWorld(enemy.WorldPosition() + Vector3.Transform(Vector3.UnitZ, enemy.Get<Transform3D>().Rotation) * 5f);
        game.StepSeconds(3);
        Assert.InRange(Vector3.Distance(player.WorldPosition(), enemy.WorldPosition()), 0f, 1.6f);
    }

    [Fact]
    public void Four_punches_defeat_the_enemy()
    {
        using var game = StartLevel();
        var enemy = game.Find("Enemy", "Enemy");
        enemy.Get<BehaviourTreeRunner>().Enabled = false;
        enemy.TeleportToWorld(new Vector3(0, 0, 1f));
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(100f - 25f * i, enemy.Get<Health>().Current);
            game.Input.Tap("attack");
            game.StepSeconds(1);
        }
        Assert.False(enemy.IsAlive);
        Assert.Equal(4, game.Get<Queue<Damaged>>().Count);
    }

    [Fact]
    public void Coins_are_picked_up_and_a_save_brings_everything_back()
    {
        using var game = StartLevel();
        var player = game.Find("Player", "Player");
        player.TeleportToWorld(new Vector3(0, 0, -4));
        game.StepFixed(5);
        Assert.Equal(1, game.Get<Inventory>().Count("coin"));
        Assert.DoesNotContain(game.All<Name>(), e => e.Get<Name>().Value == "Coin");

        player.TeleportToWorld(new Vector3(6, 0, 6));
        game.Get<GameSaves>().Save();
        game.Get<Inventory>().Add("coin", 5);
        player.TeleportToWorld(new Vector3(-6, 0, 2));
        Assert.True(game.Get<GameSaves>().Load());
        WaitFor(game, () => game.Get<GameSaves>().Pending == null);
        Assert.Equal(1, game.Get<Inventory>().Count("coin"));
        Assert.True(Vector3.Distance(new Vector3(6, 0, 6), game.Find("Player", "Player").WorldPosition()) < 0.2f);
    }

    [Fact]
    public void A_dash_is_decided_by_the_server_and_seen_by_the_client()
    {
        var network = new LoopbackNetwork();
        using var server = TestApp.Create(app =>
        {
            app.AddPlugin(new NetServerPlugin(new NetServerConfig { GameId = GameNet.GameId, Port = 1, Transport = network.CreateTransport }));
            app.AddPlugin<YetiGamePlugin>();
            app.AddPlugin<GameServerPlugin>();
            DashNet.Configure(app.Resources.Get<NetServer>());
            app.AddSystem(Phase.FixedUpdate, new DashSystem(app.Resources.Get<NetServer>()));
        });
        using var client = TestApp.Create(app =>
        {
            app.AddPlugin(new NetClientPlugin(new NetClientConfig { GameId = GameNet.GameId, Address = "loopback", Port = 1, Transport = network.CreateTransport }));
            GameNet.Configure(app.Resources.Get<NetClient>());
            DashNet.Configure(app.Resources.Get<NetClient>());
        });
        var seen = false;
        for (var i = 0; i < 1200 && !seen; i++)
        {
            foreach (var ball in server.All<Velocity2D>())
                if (!ball.Has<Dash>()) ball.Add(new Dash());
            client.Get<NetInput<PlayerInput>>().Current.Move = Vector2.UnitX;
            client.Get<NetInput<DashInput>>().Current.Pressed = true;
            server.Step();
            client.Step();
            seen = client.All<Dash>().Any(e => e.Get<Dash>().Left > 0f);
        }
        Assert.True(seen);
    }

    private static TestApp StartLevel()
    {
        var game = TestApp.Create(new TestAppOptions { AssetDirectory = Path.Combine(AppContext.BaseDirectory, "assets") }, app => app.AddPlugin<MyGamePlugin>());
        game.Get<SceneManager>().Load(MyGame.GameInfo.StartupScene);
        WaitFor(game, () => game.All<Player>().Count > 0); // the level loads on a worker thread
        game.StepFixed(10);
        return game;
    }

    /// <summary>Runs frames of no game time until background work has landed, so a slow machine only takes longer.</summary>
    private static void WaitFor(TestApp game, Func<bool> done)
    {
        for (var i = 0; i < 1_000_000 && !done(); i++)
        {
            game.Frame(0);
            Thread.Yield();
        }
        Assert.True(done());
    }

    private static string Normalize(string text) => Space().Replace(text, " ").Trim();

    [GeneratedRegex(@"```(csharp|json)\n(.*?)\n\s*```", RegexOptions.Singleline)]
    private static partial Regex CodeBlock();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}

internal static class TestAppExtensions
{
    /// <summary>The content entity of a placed prefab: its link root in the level has the same name.</summary>
    public static Entity Find(this TestApp game, string root, string child) =>
        game.All<Name>().Single(e => e.Get<Name>().Value == child && e.Parent.IsAlive && e.Parent.TryGet<Name>(out var p) && p.Value == root);
}
