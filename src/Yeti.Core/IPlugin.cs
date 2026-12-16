namespace Yeti;

/// <summary>
/// A unit of engine or game functionality. Engine modules (rendering, physics, networking)
/// and games use the same interface to register systems, resources and lifecycle hooks.
/// </summary>
public interface IPlugin
{
    /// <summary>Called once while the app is being configured, before it runs.</summary>
    void Build(App app);
}
