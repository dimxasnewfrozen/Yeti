namespace Yeti.Systems;

/// <summary>A system that runs a delegate once per phase update. Handy for glue code, prototypes and tests.</summary>
/// <param name="action">The code to run. It is created once, so capturing variables here costs nothing per frame.</param>
public sealed class ActionSystem(Action action) : GameSystem
{
    /// <inheritdoc />
    protected override void OnUpdate() => action();
}
