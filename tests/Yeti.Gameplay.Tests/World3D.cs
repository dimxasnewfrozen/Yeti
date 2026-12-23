using System.Numerics;
using Yeti.AI;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Gameplay.Tests;

/// <summary>A headless 3D game with the ready-made behaviours, a floor at y = 0, and shorthands.</summary>
internal sealed class World3D : IDisposable
{
    public TestApp App { get; }

    public World3D(GameplayConfig? config = null, Action<App>? also = null, bool ai = false)
    {
        App = TestApp.Create(app =>
        {
            app.AddPlugin(new Physics3DPlugin());
            if (ai)
            {
                app.AddPlugin(new AIPlugin());
                app.AddPlugin(new NavigationPlugin());
            }
            app.AddPlugin(new GameplayPlugin(config));
            app.AddPlugin(new GameplayPhysics3DPlugin());
            if (ai) app.AddPlugin(new GameplayAIPlugin(new GameplayAIConfig { FindsNavMesh = false }));
            also?.Invoke(app);
        });
        Box(new Vector3(0, -0.5f, 0), new Vector3(100, 1, 100));
        App.StepFixed(1);
    }

    public World World => App.World;

    public GameplayEvents Events => App.Get<GameplayEvents>();

    public Entity Box(Vector3 at, Vector3 size, bool moves = false) =>
        World.CreateEntity(new Transform3D(at), moves ? RigidBody3D.Kinematic : RigidBody3D.Static, Collider3D.Box(size));

    /// <summary>A person with its feet at a point.</summary>
    public Entity Person(Vector3 at, CharacterMover3D? mover = null, int team = 0)
    {
        var person = World.CreateEntity(new Transform3D(at + new Vector3(0, 0.02f, 0)), mover ?? new CharacterMover3D(),
            new CharacterController3D { Radius = 0.4f, Height = 1.8f, Offset = new Vector3(0, 0.9f, 0) });
        if (team != 0) person.Add(new Team(team));
        return person;
    }

    public Entity Player(Vector3 at)
    {
        var player = Person(at, team: 1);
        player.Add(new PlayerControl());
        player.Add(new Inventory());
        return player;
    }

    /// <summary>Steps, and collects every event of a type.</summary>
    public List<T> Run<T>(double seconds) where T : struct, IGameplayEvent
    {
        var seen = new List<T>();
        for (var i = 0; i < (int)Math.Round(seconds * 60); i++)
        {
            App.StepFixed(1);
            seen.AddRange(Events.Step<T>());
        }
        return seen;
    }

    public void Run(double seconds) => App.StepFixed((int)Math.Round(seconds * 60));

    public void Dispose() => App.Dispose();
}
