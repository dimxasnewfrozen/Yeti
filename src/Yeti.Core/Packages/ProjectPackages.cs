using Microsoft.Extensions.Logging;
using Yeti.Scenes;

namespace Yeti;

/// <summary>
/// A package's plugin that has to be there before the game's window: saved graphics settings, say. Registered with
/// <see cref="ProjectPackages"/>, it is added when the client plugin is, instead of when the app starts.
/// </summary>
public interface IEarlyPlugin : IPlugin;

/// <summary>
/// The packages a project added in the editor's Packages panel: their plugins, and the settings made there. The generated
/// <c>YetiPackages.g.cs</c> files register them when the game's assemblies load, and every <see cref="App"/> adds the
/// plugins when it starts.
/// </summary>
/// <remarks>
/// <para><b>Code wins.</b> A plugin the game added itself is never added again, and settings passed to a plugin's
/// constructor are used instead of the panel's. A plugin added in code without settings uses the panel's.</para>
/// <para>The plugins are added after everything the game's code adds. When code needs a package's resources while the app
/// is being built, call <see cref="App.AddPlugin{T}"/> for it first: it does nothing if the plugin is there already.</para>
/// <para><see cref="AppConfig.UseProjectPackages"/> turns this off for one app.</para>
/// </remarks>
public static class ProjectPackages
{
    /// <summary>
    /// Adds the registered <see cref="IEarlyPlugin"/>s now. The client calls it before it opens its window; an app without a
    /// client gets them with the others.
    /// </summary>
    internal static void BuildEarly(App app)
    {
        if (!app.Config.UseProjectPackages) return;
        List<Entry> early;
        lock (Gate) early = Plugins.FindAll(static p => typeof(IEarlyPlugin).IsAssignableFrom(p.Type) && p.Needs.Length == 0);
        foreach (var entry in early)
        {
            if (app.HasPlugin(entry.Type)) continue;
            app.PackagePlugins.Add(entry.Type);
            app.AddPlugin(entry.Create());
        }
    }

    private static readonly Lock Gate = new();
    private static readonly List<Entry> Plugins = [];
    private static readonly Dictionary<Type, string> SettingsJson = [];

    /// <summary>A plugin to add, and the plugin types it can't do without.</summary>
    private sealed record Entry(Type Type, Func<IPlugin> Create, Type[] Needs);

    /// <summary>Registers a plugin for every app that starts from now on. Registering a type again does nothing.</summary>
    /// <param name="needs">Plugin types that must be in the app, and are added before it. In an app without them this plugin is left out.</param>
    public static void Add<TPlugin>(params Type[] needs) where TPlugin : IPlugin, new() => Add(typeof(TPlugin), static () => new TPlugin(), needs);

    internal static void Add(Type type, Func<IPlugin> create, Type[] needs)
    {
        lock (Gate)
            if (!Plugins.Exists(p => p.Type == type)) Plugins.Add(new Entry(type, create, needs));
    }

    /// <summary>Registers the project's values for a settings type, replacing earlier ones.</summary>
    /// <param name="json">An object with the properties to change, written as in scene files (vectors are arrays); the others keep their defaults.</param>
    public static void AddSettings<T>(string json) where T : class => AddSettings(typeof(T), json);

    internal static void AddSettings(Type type, string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        lock (Gate) SettingsJson[type] = json;
    }

    /// <summary>
    /// The settings a plugin should use: what the game's code passed, else the defaults with the project's values on top.
    /// Call it from <see cref="IPlugin.Build"/>.
    /// </summary>
    /// <param name="app">The app being built.</param>
    /// <param name="fromCode">What the plugin's constructor was given, or null.</param>
    /// <param name="defaults">Makes new default settings.</param>
    /// <exception cref="InvalidDataException">A value in the project doesn't fit its property.</exception>
    public static T Settings<T>(App app, T? fromCode, Func<T> defaults) where T : class
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(defaults);
        if (fromCode != null)
        {
            app.SettingsFromCode.Add(typeof(T));
            return fromCode;
        }
        var settings = defaults();
        string? json;
        lock (Gate) json = SettingsJson.GetValueOrDefault(typeof(T));
        if (json == null) return settings;
        SettingsSchema.For(typeof(T)).Read(json, settings, name => app.Log.LogWarning("Package settings: {Type} has no setting {Name}; ignored", typeof(T).Name, name));
        return settings;
    }

    /// <summary>Adds the registered plugins <paramref name="app"/> doesn't have, each after the ones it needs.</summary>
    internal static void Build(App app)
    {
        List<Entry> waiting;
        lock (Gate) waiting = [.. Plugins];
        // What a plugin needs may be registered after it (another assembly's), so go round until nothing more can be added.
        for (var progress = true; progress;)
        {
            progress = false;
            for (var i = 0; i < waiting.Count; i++)
            {
                var entry = waiting[i];
                if (!app.HasPlugin(entry.Type) && !Array.TrueForAll(entry.Needs, app.HasPlugin)) continue;
                waiting.RemoveAt(i--);
                progress = true;
                if (app.HasPlugin(entry.Type)) continue;
                app.PackagePlugins.Add(entry.Type);
                try { app.AddPlugin(entry.Create()); }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException)
                {
                    throw new InvalidOperationException($"{entry.Type.Name}, from this project's packages, couldn't start: {e.Message}", e);
                }
            }
        }
        foreach (var entry in waiting)
            app.Log.LogDebug("{Plugin} is left out: this app doesn't have {Needs}", entry.Type.Name, string.Join(", ", entry.Needs.Where(n => !app.HasPlugin(n)).Select(n => n.Name)));
    }
}
