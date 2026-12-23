using System.Numerics;
using Yeti.Scenes;

namespace Yeti.Tests;

/// <summary>
/// The packages a project added in the editor. Registering is process-wide, so the plugins here need a marker plugin,
/// which keeps them out of the apps of other tests.
/// </summary>
public sealed class ProjectPackagesTests
{
    public sealed class ModeSettings
    {
        public enum Mode { Slow, Fast }

        public sealed class Inner
        {
            public static Inner Shared { get; } = new();
            public float Size { get; init; } = 2;
        }

        public Vector3 Gravity { get; set; } = new(0, -9.81f, 0);
        public int Steps { get; init; } = 4;
        public Mode Kind { get; set; }
        public float? Limit { get; set; }
        public Inner Nested { get; set; } = Inner.Shared;
        public Func<int>? Factory { get; set; }
        public int ReadOnly => 1;
        public int Private { get; private set; } = 5;
    }

    private sealed class Marker : IPlugin
    {
        public void Build(App app) { }
    }

    private sealed class Physics(ModeSettings? settings) : IPlugin
    {
        public Physics() : this(null) { }

        public static int Built;

        public void Build(App app)
        {
            Interlocked.Increment(ref Built);
            app.Resources.Insert(ProjectPackages.Settings(app, settings, static () => new ModeSettings()));
        }
    }

    /// <summary>Registered before the plugin it needs.</summary>
    private sealed class Bridge : IPlugin
    {
        public void Build(App app) => app.Resources.Insert(new Tuple<ModeSettings>(app.Resources.Get<ModeSettings>()));
    }

    private sealed class NeedsMissing : IPlugin
    {
        public void Build(App app) => throw new InvalidOperationException("never");
    }

    private sealed class Broken : IPlugin
    {
        public void Build(App app) => throw new ArgumentException("SubSteps must be at least 1.");
    }

    private sealed class BrokenMarker : IPlugin
    {
        public void Build(App app) { }
    }

    static ProjectPackagesTests()
    {
        ProjectPackages.Add<Bridge>(typeof(Physics));
        ProjectPackages.Add<Physics>(typeof(Marker));
        ProjectPackages.Add<Physics>(typeof(Marker)); // twice does nothing
        ProjectPackages.Add<NeedsMissing>(typeof(Marker), typeof(BrokenMarker));
        ProjectPackages.Add<Broken>(typeof(BrokenMarker));
        ProjectPackages.AddSettings<ModeSettings>("""{ "Gravity": [0, -20, 0], "Kind": "Fast", "Limit": 3, "Nested": { "Size": 7 }, "Gone": 1 }""");
    }

    [Fact]
    public void Packages_are_added_when_the_app_starts_each_after_what_it_needs()
    {
        var app = new App().AddPlugin<Marker>();
        Assert.False(app.HasPlugin<Physics>());
        app.Startup();
        Assert.True(app.HasPlugin<Physics>());
        Assert.True(app.HasPlugin<Bridge>());
        Assert.False(app.HasPlugin<NeedsMissing>());
        // Other tests can register more project plugins process-wide before this runs. Bridge's Build needs
        // Physics's settings, so successful startup above already checks their dependency order.
        Assert.Contains(typeof(Physics), app.PackagePlugins);
        Assert.Contains(typeof(Bridge), app.PackagePlugins);
        var settings = app.Resources.Get<ModeSettings>();
        Assert.Equal((new Vector3(0, -20, 0), ModeSettings.Mode.Fast, 3f, 7f, 4), (settings.Gravity, settings.Kind, settings.Limit, settings.Nested.Size, settings.Steps));
        Assert.Equal(2, ModeSettings.Inner.Shared.Size); // the default everyone shares isn't written to
    }

    [Fact]
    public void A_plugin_added_in_code_is_not_added_again_and_uses_the_projects_settings()
    {
        var app = new App().AddPlugin<Marker>().AddPlugin<Physics>();
        var settings = app.Resources.Get<ModeSettings>();
        app.Startup();
        Assert.Same(settings, app.Resources.Get<ModeSettings>());
        Assert.Equal(-20, settings.Gravity.Y);
        Assert.DoesNotContain(typeof(Physics), app.PackagePlugins);
        Assert.Contains(typeof(Bridge), app.PackagePlugins); // still bridged
    }

    [Fact]
    public void Settings_passed_in_code_win()
    {
        var mine = new ModeSettings { Steps = 9 };
        var app = new App().AddPlugin<Marker>().AddPlugin(new Physics(mine));
        app.Startup();
        Assert.Same(mine, app.Resources.Get<ModeSettings>());
        Assert.Equal(-9.81f, mine.Gravity.Y);
        Assert.Contains(typeof(ModeSettings), app.SettingsFromCode);
    }

    [Fact]
    public void An_app_can_leave_the_packages_out()
    {
        var app = new App(new AppConfig { UseProjectPackages = false }).AddPlugin<Marker>();
        app.Startup();
        Assert.False(app.HasPlugin<Physics>());
    }

    public sealed class Early : IEarlyPlugin
    {
        public void Build(App app) { }
    }

    [Fact]
    public void An_early_plugin_can_be_there_before_the_window()
    {
        ProjectPackages.Add<Early>();
        var app = new App().AddPlugin<Marker>();
        ProjectPackages.BuildEarly(app);
        Assert.True(app.HasPlugin<Early>());
        Assert.False(app.HasPlugin<Physics>());
        app.Startup();
        Assert.True(app.HasPlugin<Physics>());
    }

    [Fact]
    public void A_package_that_cant_start_names_itself()
    {
        var app = new App().AddPlugin<BrokenMarker>();
        var error = Assert.Throws<InvalidOperationException>(app.Startup);
        Assert.Contains("Broken", error.Message);
        Assert.Contains("SubSteps must be at least 1", error.Message);
    }

    [Fact]
    public void Settings_are_the_public_properties_that_files_can_hold()
    {
        var schema = SettingsSchema.For(typeof(ModeSettings));
        Assert.Equal(["Gravity", "Steps", "Kind", "Limit"], schema.Meta.Fields.Select(f => f.Name));
        Assert.Equal(["Nested"], schema.Children.Select(c => c.Name));
    }

    [Fact]
    public void Only_changed_settings_are_written_and_they_read_back()
    {
        var schema = SettingsSchema.For(typeof(ModeSettings));
        var defaults = new ModeSettings();
        Assert.Null(schema.Write(new ModeSettings(), defaults));
        var json = schema.Write(new ModeSettings { Steps = 6, Limit = 0.1f, Nested = new ModeSettings.Inner { Size = 3 } }, defaults)!.ToJsonString();
        Assert.Equal("""{"Steps":6,"Limit":0.1,"Nested":{"Size":3}}""", json);
        var copy = (ModeSettings)schema.Copy(defaults);
        schema.Read(json, copy, static name => Assert.Fail(name));
        Assert.Equal((6, 0.1f, 3f), (copy.Steps, copy.Limit, copy.Nested.Size));
    }

    [Theory]
    [InlineData("""{ "Steps": "many" }""", "Steps")]
    [InlineData("[]", "ModeSettings")]
    [InlineData("{", "ModeSettings")]
    public void A_setting_that_doesnt_fit_is_named(string json, string name) =>
        Assert.Contains(name, Assert.Throws<InvalidDataException>(() => SettingsSchema.For(typeof(ModeSettings)).Read(json, new ModeSettings(), static _ => { })).Message);
}
