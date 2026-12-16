namespace Yeti;

/// <summary>
/// Named positions for <see cref="App.AddSystem"/>'s <c>order</c> (D-017). Within a phase, systems run sorted by
/// order, and systems with the same order run in the order they were added. The anchors are 1000 apart so games and
/// plugins can slot between them, e.g. <c>SystemOrder.Physics + 10</c> runs right after the physics step.
/// </summary>
public static class SystemOrder
{
    /// <summary>Built-in engine systems that must see the world first: transform snapshot, input, propagation.</summary>
    public const int Engine = -3000;

    /// <summary>Gameplay that feeds the physics step: forces, velocities, moving kinematic bodies.</summary>
    public const int BeforePhysics = -2000;

    /// <summary>The physics step (e.g. <c>Physics2DPlugin</c>).</summary>
    public const int Physics = -1000;

    /// <summary>The default for game systems. Runs after physics, so this step's collision events are visible.</summary>
    public const int Default = 0;

    /// <summary>Systems that must run after ordinary gameplay, e.g. cameras following what gameplay moved.</summary>
    public const int Late = 1000;

    /// <summary>
    /// Engine output passes that must run after everything else in their phase: sprite animation, the render and
    /// screen-draw passes, editor overlays. Games normally don't use it.
    /// </summary>
    public const int Final = 2000;
}
