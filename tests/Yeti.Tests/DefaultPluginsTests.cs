using System.Collections;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Timing;
using Yeti.Transforms;

namespace Yeti.Tests;

public sealed class CoroutineScript : Script
{
    public Exception? Error;
    public override void OnStart()
    {
        try { StartCoroutine(Routine()); }
        catch (Exception e) { Error = e; }
    }

    private static IEnumerator Routine() { yield return null; }
}

/// <summary>Opting out of built-in plugins (D-038, M11 priority 5): each flag alone, and what needs what.</summary>
public class DefaultPluginsTests
{
    public static TheoryData<DefaultPlugins> EachFlag()
    {
        var data = new TheoryData<DefaultPlugins>();
        foreach (var flag in Enum.GetValues<DefaultPlugins>())
            if (flag is not (DefaultPlugins.None or DefaultPlugins.All)) data.Add(flag);
        return data;
    }

    private static App Build(DefaultPlugins plugins)
    {
        var app = new App(new AppConfig { DefaultPlugins = plugins, SaveStorage = new Yeti.Testing.MemorySaveStorage(), ConfigureLogging = b => b.ClearProviders() });
        return app;
    }

    [Theory]
    [MemberData(nameof(EachFlag))]
    public void Clearing_one_flag_builds_and_steps_or_explains_what_is_missing(DefaultPlugins flag)
    {
        App app;
        try
        {
            app = Build(DefaultPlugins.All & ~flag);
        }
        catch (InvalidOperationException e)
        {
            // Only a plugin whose requirement is gone may refuse, and it must say how to fix it.
            Assert.Equal(DefaultPlugins.Assets, flag);
            Assert.Contains("AssetServer", e.Message);
            Assert.Contains("EarlyPlugins", e.Message);
            return;
        }
        app.World.CreateEntity(new Transform2D());
        app.Startup();
        for (var i = 0; i < 3; i++) app.Update(app.Time.FixedDelta);
        app.Render();
        app.Shutdown();
    }

    [Theory]
    [MemberData(nameof(EachFlag))]
    public void Only_the_chosen_flag_works_alone(DefaultPlugins flag)
    {
        // The other direction: each plugin with nothing else, except Scenes, which needs an asset server.
        if (flag == DefaultPlugins.Scenes)
        {
            Assert.Throws<InvalidOperationException>(() => Build(flag));
            var withAssets = Build(flag | DefaultPlugins.Assets);
            Assert.True(withAssets.Resources.Contains<Scenes.Scenes>());
            return;
        }
        var app = Build(flag);
        app.Startup();
        app.Update(app.Time.FixedDelta);
        app.Shutdown();
    }

    [Fact]
    public void None_leaves_only_world_time_and_resources()
    {
        var app = Build(DefaultPlugins.None);
        Assert.False(app.Resources.Contains<InputDevices>());
        Assert.False(app.Resources.Contains<AssetServer>());
        Assert.False(app.Resources.Contains<Timers>());
        Assert.False(app.Resources.Contains<SaveGames>());
        Assert.False(app.Resources.Contains<ScriptRunner>());
        Assert.True(app.Resources.Contains<World>());
        Assert.True(app.Resources.Contains<Time>());
        app.Startup();
        app.Update(0.1);
        Assert.Equal(6, app.Time.FixedTick);
    }

    [Fact]
    public void A_replacement_in_EarlyPlugins_satisfies_scenes_without_the_built_in_assets_plugin()
    {
        var mine = new AssetServer(new AssetConfig { Root = Path.GetTempPath(), HotReload = false });
        var app = new App(new AppConfig
        {
            DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.Assets,
            EarlyPlugins = [new InsertAssets(mine)],
            ConfigureLogging = b => b.ClearProviders(),
        });
        Assert.Same(mine, app.Resources.Get<AssetServer>());
        Assert.True(app.Resources.Contains<Scenes.Scenes>());
        mine.Dispose();
    }

    [Fact]
    public void Script_coroutines_without_timing_throw_a_clear_error()
    {
        var app = Build(DefaultPlugins.All & ~DefaultPlugins.Timing);
        var script = app.Resources.Get<ScriptRunner>().Add<CoroutineScript>(app.World.CreateEntity());
        app.Startup();
        app.Update(app.Time.FixedDelta);
        var e = Assert.IsType<InvalidOperationException>(script.Error);
        Assert.Contains("DefaultPlugins.Timing", e.Message);
    }

    [Fact]
    public void Built_in_plugins_keep_a_replacement_instance_and_its_resource()
    {
        var devices = new InputDevices(gamepadCount: 8);
        var app = new App(new AppConfig { EarlyPlugins = [new InsertDevices(devices)], ConfigureLogging = b => b.ClearProviders() });
        Assert.Same(devices, app.Resources.Get<InputDevices>());
        Assert.True(app.HasPlugin<InputPlugin>());

        var custom = new ScriptsPlugin(new ScriptsConfig { Running = false });
        app = new App(new AppConfig { EarlyPlugins = [custom], ConfigureLogging = b => b.ClearProviders() });
        Assert.False(app.Resources.Get<ScriptRunner>().Running); // the configured instance won
    }

    private sealed class InsertAssets(AssetServer server) : IPlugin
    {
        public void Build(App app) => app.Resources.Insert(server);
    }

    private sealed class InsertDevices(InputDevices devices) : IPlugin
    {
        public void Build(App app) => app.Resources.Insert(devices);
    }
}
