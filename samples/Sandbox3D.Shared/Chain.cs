using System.Numerics;
using Yeti;
using Yeti.Input;
using Yeti.Physics3D;

namespace Sandbox3D;

/// <summary>
/// A chain of capsule links joined by ball sockets, hanging from a fixed point in the world and ending in a heavy ball.
/// One is spawned at startup; C ("chain") drops another one behind it. Each joint sits on its link (body A) and names the
/// link above it (body B), or the world for the top link. The links are <see cref="Prop"/>s, so R deletes them and F5/F9
/// save and load them, joints included.
/// </summary>
public sealed class ChainPlugin : IPlugin
{
    /// <summary>Links per chain.</summary>
    public const int Links = 8;
    /// <summary>Link capsule length and radius, and the radius of the ball at the end, in meters.</summary>
    public const float LinkLength = 0.6f, LinkRadius = 0.1f, BallRadius = 0.35f;
    /// <summary>Where the first chain hangs from.</summary>
    public static readonly Vector3 FirstAnchor = new(-3f, 8f, -5f);

    /// <inheritdoc/>
    public void Build(App app)
    {
        var spawn = app.Resources.Get<InputActions>().Button("chain").Bind(Key.C);
        app.AddSystem(Phase.FixedUpdate, new SpawnChainSystem(spawn), SystemOrder.BeforePhysics);
        app.OnStartup(a => Spawn(a.World, FirstAnchor));
    }

    /// <summary>
    /// Spawns a chain hanging from the world point <paramref name="anchor"/>, laid out horizontally along +X so it swings
    /// down as soon as it's created.
    /// </summary>
    public static void Spawn(World world, Vector3 anchor)
    {
        // Links are capsules along their local Y; turning them -90° about Z lays local +Y along world +X.
        var sideways = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2);
        var top = new Vector3(0, -LinkLength / 2, 0);    // the end towards the anchor, in link space
        var bottom = new Vector3(0, LinkLength / 2, 0);  // the end away from it
        var previous = default(Entity);
        for (var i = 0; i < Links; i++)
        {
            var center = anchor + new Vector3((i + 0.5f) * LinkLength, 0, 0);
            var link = SandboxPlugin.Spawn(world, center, sideways, Collider3D.Capsule(LinkRadius, LinkLength), i % SandboxPlugin.PaletteSize);
            // Neighbouring links overlap at the sockets; a joint doesn't collide the two bodies it joins.
            link.Add(i == 0 ? Joint3D.BallSocket(default, top, anchor) : Joint3D.BallSocket(previous, top, bottom));
            previous = link;
        }
        var end = anchor + new Vector3(Links * LinkLength + BallRadius, 0, 0);
        var ball = SandboxPlugin.Spawn(world, end, Quaternion.Identity, Collider3D.Sphere(BallRadius) with { Density = 4f }, 3);
        ball.Add(Joint3D.BallSocket(previous, new Vector3(-BallRadius, 0, 0), bottom));
    }
}

/// <summary>On "chain", spawns another chain a little behind the previous one.</summary>
public sealed class SpawnChainSystem(InputAction spawn) : GameSystem
{
    private int _count;

    /// <inheritdoc/>
    protected override void OnUpdate()
    {
        if (!spawn.WasPressedFixed) return;
        _count = _count % 4 + 1;
        ChainPlugin.Spawn(World, ChainPlugin.FirstAnchor - new Vector3(0, 0, 1.5f * _count));
    }
}
