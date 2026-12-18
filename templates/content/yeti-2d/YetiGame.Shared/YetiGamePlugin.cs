using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics2D;

namespace YetiGame;

/// <summary>Names the client, the server and the editor share.</summary>
public static class GameInfo
{
    /// <summary>The first scene, relative to the assets folder ("startupScene" in yeti.project.json too).</summary>
    public const string StartupScene = "main.scene.json";
}

/// <summary>
/// An example component: the entity jumps when the "jump" action (Space, or the gamepad's bottom face button) is
/// pressed. It needs a dynamic 2D body. Select the ball in the editor to change <see cref="Speed"/>.
/// </summary>
public struct Jumper : IComponent
{
    /// <summary>Upward speed of a jump, in pixels per second.</summary>
    public float Speed;

    /// <summary>A jumper with the default speed.</summary>
    public Jumper() => Speed = 600;
}

/// <summary>The game's gameplay. The client, the server and the editor all add it.</summary>
public sealed class YetiGamePlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddPlugin<Physics2DPlugin>(); // pixels, +Y down, gravity 980 px/s² (Physics2DConfig)
        var jump = app.Resources.Get<InputActions>().Button("jump").Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        app.AddSystem(Phase.FixedUpdate, new JumpSystem(jump, app.Resources.Get<PhysicsWorld2D>()), SystemOrder.BeforePhysics);
    }
}

/// <summary>An example system: on "jump", gives every <see cref="Jumper"/> its upward speed.</summary>
public sealed class JumpSystem(InputAction jump, PhysicsWorld2D physics) : QuerySystem<Jumper>
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        if (!jump.WasPressedFixed) return; // fixed-step edge (WasPressed is for Update)
        foreach (var chunk in Query.Chunks)
        {
            var jumpers = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < jumpers.Length; i++)
            {
                var velocity = physics.GetVelocity(entities[i]);
                physics.SetVelocity(entities[i], new Vector2(velocity.X, -jumpers[i].Speed));
            }
        }
    }
}
