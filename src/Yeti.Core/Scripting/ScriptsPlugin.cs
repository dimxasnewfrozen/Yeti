namespace Yeti.Scripting;

/// <summary>Settings for <see cref="ScriptsPlugin"/>. Every value has a default; pass your own to the plugin to change it.</summary>
public sealed record ScriptsConfig
{
    /// <summary>Where the runner syncs and starts scripts in <see cref="Phase.PreUpdate"/> (default <see cref="SystemOrder.Engine"/> + 500).</summary>
    public int SyncOrder { get; init; } = SystemOrder.Engine + 500;

    /// <summary>Where <see cref="Script.OnFixedUpdate"/> runs in <see cref="Phase.FixedUpdate"/> (default <see cref="SystemOrder.Default"/>, after physics).</summary>
    public int FixedUpdateOrder { get; init; } = SystemOrder.Default;

    /// <summary>Where <see cref="Script.OnUpdate"/> runs in <see cref="Phase.Update"/> (default <see cref="SystemOrder.Default"/>, after timers and coroutines).</summary>
    public int UpdateOrder { get; init; } = SystemOrder.Default;

    /// <summary>Whether a script that throws from a callback is disabled (default true), rather than logging every frame.</summary>
    public bool DisableOnException { get; init; } = true;

    /// <summary>The initial <see cref="ScriptRunner.Running"/> (default true). An editor host starts with it false.</summary>
    public bool Running { get; init; } = true;
}

/// <summary>
/// Adds the <see cref="ScriptRunner"/> resource and the systems that drive it: sync in <see cref="Phase.PreUpdate"/>,
/// <see cref="Script.OnFixedUpdate"/> in <see cref="Phase.FixedUpdate"/>, <see cref="Script.OnUpdate"/> in
/// <see cref="Phase.Update"/> (orders in <see cref="ScriptsConfig"/>). Flushes script fields before scene saves.
/// <see cref="App"/> adds it automatically (<see cref="DefaultPlugins.Scripts"/>); headless, so servers run scripts.
/// It costs nothing while no entity has <see cref="Scripts"/>.
/// </summary>
/// <remarks>To change the settings, add <c>new ScriptsPlugin(new ScriptsConfig { ... })</c> in
/// <see cref="AppConfig.EarlyPlugins"/>, or leave the flag out and add it later.</remarks>
public sealed class ScriptsPlugin : IPlugin
{
    private readonly ScriptsConfig _config;

    /// <summary>Creates the plugin with the default settings.</summary>
    public ScriptsPlugin() : this(new ScriptsConfig()) { }

    /// <summary>Creates the plugin with <paramref name="config"/>.</summary>
    public ScriptsPlugin(ScriptsConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
    }

    /// <inheritdoc />
    public void Build(App app)
    {
        var runner = app.Resources.GetOrInsert(() => new ScriptRunner(app, _config, app.CreateLogger<ScriptRunner>()));
        app.AddSystem(Phase.PreUpdate, new SyncSystem(runner), _config.SyncOrder);
        app.AddSystem(Phase.FixedUpdate, new FixedSystem(runner), _config.FixedUpdateOrder);
        app.AddSystem(Phase.Update, new UpdateSystem(runner), _config.UpdateOrder);
        if (app.Resources.TryGet<Scenes.Scenes>(out var scenes))
            scenes.Saving += world =>
            {
                if (world == runner.App.World) runner.Flush();
            };
    }

    /// <summary>Creates and destroys scripts to match the entities.</summary>
    private sealed class SyncSystem(ScriptRunner runner) : GameSystem
    {
        protected override void OnUpdate() => runner.Sync(Delta);
    }

    /// <summary>Calls the scripts' fixed update.</summary>
    private sealed class FixedSystem(ScriptRunner runner) : GameSystem
    {
        protected override void OnUpdate() => runner.FixedUpdate(Delta);
    }

    /// <summary>Calls the scripts' update.</summary>
    private sealed class UpdateSystem(ScriptRunner runner) : GameSystem
    {
        protected override void OnUpdate() => runner.Update(Delta);
    }
}
