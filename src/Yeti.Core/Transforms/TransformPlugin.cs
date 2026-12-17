namespace Yeti.Transforms;

/// <summary>
/// Adds transform propagation and render interpolation. <see cref="App"/> adds it automatically unless
/// <see cref="AppConfig.DefaultPlugins"/> leaves it out.
/// </summary>
/// <remarks>
/// Registers, in the order of the phase they belong to:
/// <list type="bullet">
/// <item><see cref="Phase.FixedUpdate"/>: a snapshot system that copies <see cref="Transform2D"/>/<see cref="Transform3D"/>
/// into <see cref="PreviousTransform2D"/>/<see cref="PreviousTransform3D"/> for entities that have them.
/// Add this plugin before any fixed system that moves entities.</item>
/// <item><see cref="Phase.PostUpdate"/>: a propagation system that adds missing <see cref="WorldMatrix"/>/<see cref="RenderMatrix"/>
/// components and computes them down the entity hierarchy.</item>
/// </list>
/// </remarks>
public sealed class TransformPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddSystem(Phase.FixedUpdate, new TransformSnapshotSystem(app.World), SystemOrder.Engine);
        app.AddSystem(Phase.PostUpdate, new TransformPropagationSystem(app.World, app.Time, app.CreateLogger<TransformPlugin>()), SystemOrder.Engine);
    }
}
