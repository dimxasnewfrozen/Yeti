using Friflo.Engine.ECS.Systems;

namespace Yeti.Systems;

/// <summary>A system that runs a delegate once per phase update. Handy for glue code and prototypes.</summary>
public sealed class ActionSystem(Action action) : BaseSystem
{
    /// <inheritdoc />
    protected override void OnUpdateGroup() => action();
}
