using System.Reflection;
using System.Text.Json.Nodes;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>A package a component needs and the project doesn't have.</summary>
/// <param name="Name">What the user calls it: "3D physics".</param>
/// <param name="Add">Adds it to the project.</param>
internal sealed record PackageNeed(string Name, Action Add)
{
    /// <summary>The short form, after a type's name.</summary>
    public string Note { get; } = "needs " + Name;
}

/// <summary>What YetiEditor's Packages panel needs to know about, and do to, the running app's packages.</summary>
internal static class PackageHost
{
    /// <summary>Registers a plugin for this process, as a game's generated code does.</summary>
    public static void Register(Type plugin, params Type[] needs) => ProjectPackages.Add(plugin, () => (IPlugin)Activator.CreateInstance(plugin)!, needs);

    /// <inheritdoc cref="ProjectPackages.AddSettings{T}"/>
    public static void RegisterSettings(Type type, string json) => ProjectPackages.AddSettings(type, json);

    public static bool IsRunning(App app, Type plugin) => app.HasPlugin(plugin);

    /// <summary>Whether the game's code added the plugin, not its packages.</summary>
    public static bool IsAddedInCode(App app, Type plugin) => app.HasPlugin(plugin) && !app.PackagePlugins.Contains(plugin);

    /// <summary>Whether the game's code passed these settings to the plugin itself, so the project's don't count.</summary>
    public static bool AreSettingsFromCode(App app, Type settings) => app.SettingsFromCode.Contains(settings);

    /// <summary>
    /// Why <paramref name="plugin"/> refuses <paramref name="settings"/>, or null: tries its constructor that takes them,
    /// which checks them.
    /// </summary>
    public static string? Problem(Type plugin, object settings)
    {
        foreach (var constructor in plugin.GetConstructors())
        {
            var parameters = constructor.GetParameters();
            var at = Array.FindIndex(parameters, p => p.ParameterType == settings.GetType());
            if (at < 0) continue;
            var arguments = new object?[parameters.Length];
            arguments[at] = settings;
            try { constructor.Invoke(arguments); }
            catch (TargetInvocationException e) when (e.InnerException is ArgumentException refused)
            {
                return refused.Message.Split(" (Parameter", 2)[0];
            }
        }
        return null;
    }

    /// <summary>The names by which files refer to the types of <paramref name="assembly"/>: components, tags, scripts and data assets.</summary>
    public static IEnumerable<string> FileNames(Assembly assembly) => assembly.GetExportedTypes().Select(GameTypes.NameOf);

    /// <summary>The first component or tag from <paramref name="assembly"/> on an entity of the world, or null.</summary>
    public static Type? FindInWorld(World world, Assembly assembly)
    {
        foreach (var archetype in world.Store.Archetypes)
        {
            if (archetype.Count == 0) continue;
            foreach (var component in archetype.ComponentTypes)
                if (component.Type.Assembly == assembly) return component.Type;
            foreach (var tag in archetype.Tags)
                if (tag.Type.Assembly == assembly) return tag.Type;
        }
        return null;
    }
}

/// <summary>A package's settings as a form: the values being edited, and what they were.</summary>
internal sealed class SettingsForm
{
    private readonly SettingsSchema _schema;
    private readonly object _defaults;
    private object _value;
    private string _saved;

    /// <param name="type">The settings class.</param>
    /// <param name="json">The project's values, or null for the defaults.</param>
    public SettingsForm(Type type, string? json)
    {
        _schema = SettingsSchema.For(type);
        _defaults = Activator.CreateInstance(type)!;
        _value = _defaults;
        _saved = "";
        Load(json);
    }

    public Type Type => _schema.Type;

    /// <summary>The object being edited.</summary>
    public object Value => _value;

    /// <summary>Whether the form differs from what is saved.</summary>
    public bool IsEdited { get; private set; }

    /// <summary>Why the saved values couldn't all be read, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Fills the form from the project's values.</summary>
    public void Load(string? json)
    {
        _value = _schema.Copy(_defaults);
        Error = null;
        try
        {
            if (json != null) _schema.Read(json, _value, static _ => { });
        }
        catch (InvalidDataException e) { Error = e.Message; }
        _saved = Text();
        IsEdited = false;
    }

    /// <summary>Puts every value back to the engine's default.</summary>
    public void Reset()
    {
        _value = _schema.Copy(_defaults);
        IsEdited = Text() != _saved;
    }

    /// <summary>What to save: the values that differ from the defaults, or null.</summary>
    public JsonObject? ToJson() => _schema.Write(_value, _defaults);

    public void Draw(EditorGui gui)
    {
        if (gui.SettingsFields(_schema, _value)) IsEdited = Text() != _saved;
    }

    private string Text() => ToJson()?.ToJsonString() ?? "";
}
