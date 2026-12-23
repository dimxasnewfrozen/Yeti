using Yeti.Gameplay;
using System.Numerics;
using Yeti;
using Yeti.Transforms;

namespace Forest;

/// <summary>Names the client, the server and the editor share.</summary>
public static class GameInfo
{
    /// <summary>The first scene, relative to the assets folder ("startupScene" in yeti.project.json too).</summary>
    public const string StartupScene = "main.scene.json";
}

/// <summary>An example component: turns the entity around <see cref="Axis"/>. Edit it in the editor's inspector.</summary>
public struct Spin : IComponent
{
    /// <summary>The axis to turn around, in the entity's parent space.</summary>
    public Vector3 Axis;

    /// <summary>Radians per second.</summary>
    public float Speed;

    /// <summary>One radian per second around +Y.</summary>
    public Spin()
    {
        Axis = Vector3.UnitY;
        Speed = 1f;
    }
}

/// <summary>The game's gameplay. The client, the server and the editor all add it.</summary>
public sealed class ForestPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddSystem(Phase.FixedUpdate, new SpinSystem());
        app.Resources.Insert<MoveRules3D>(new DoubleJump());
    }
}

/// <summary>An example system: turns every <see cref="Spin"/> entity at the fixed rate.</summary>
public sealed class SpinSystem : QuerySystem<Transform3D, Spin>
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var transforms = chunk.Span1;
            var spins = chunk.Span2;
            for (var i = 0; i < transforms.Length; i++)
            {
                var axis = spins[i].Axis;
                if (axis.LengthSquared() < 1e-8f) continue;
                var turn = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), spins[i].Speed * dt);
                transforms[i].Rotation = Quaternion.Normalize(turn * transforms[i].Rotation);
            }
        }
    }
}
