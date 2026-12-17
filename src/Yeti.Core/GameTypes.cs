using System.Reflection;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti;

/// <summary>
/// Finds game types by the names files store: <see cref="Scripting.Script"/> classes in <see cref="Scripting.Scripts"/>
/// data and data asset types in <c>.data.json</c> files (<see cref="DataAssetAttribute"/>). A type's name is its
/// <see cref="SceneNameAttribute"/> name if it has one, else its full name (<see cref="NameOf"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Hosts can replace the lookup</b> (rule 10), e.g. to restrict it to the game's assembly. The default finds types
/// in every assembly in <see cref="AppDomain.GetAssemblies"/>, including one loaded from bytes (the editor loads the
/// game DLL that way before the first world; it reloads game code by restarting, since the ECS fixes its component
/// schema at the first world). <see cref="Forget"/> drops cached metadata for an assembly that goes away.
/// </para>
/// <para>
/// The default (<see cref="ResolveDefault"/>) searches every loaded assembly that references Yeti.Core, newest first,
/// so after a reload the new copy of a type wins over an old one that hasn't unloaded yet. Results are cached.
/// </para>
/// </remarks>
public static class GameTypes
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, Type> Cache = new(StringComparer.Ordinal);
    private static Func<string, Type?> _resolver = ResolveDefault;

    /// <summary>
    /// Turns a stored type name into a type, or null if no loaded type has it. Defaults to <see cref="ResolveDefault"/>;
    /// a host may wrap it (try its own load context, then fall back to the default).
    /// </summary>
    public static Func<string, Type?> Resolver
    {
        get => _resolver;
        set => _resolver = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Resolves <paramref name="name"/> through <see cref="Resolver"/>; null for null, empty or unknown names.</summary>
    public static Type? Resolve(string? name) => string.IsNullOrEmpty(name) ? null : Resolver(name);

    /// <summary>The name files store for <paramref name="type"/>: its <see cref="SceneNameAttribute"/> name, else its full name.</summary>
    public static string NameOf(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.GetCustomAttribute<SceneNameAttribute>(false)?.Name ?? type.FullName ?? type.Name;
    }

    /// <summary>The default <see cref="Resolver"/>: the newest loaded type whose <see cref="NameOf"/> is <paramref name="name"/>.</summary>
    public static Type? ResolveDefault(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (Lock)
        {
            if (Cache.TryGetValue(name, out var cached)) return cached;
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (var i = assemblies.Length - 1; i >= 0; i--)
            {
                var assembly = assemblies[i];
                if (!UsesYeti(assembly)) continue;
                var exact = assembly.GetType(name, throwOnError: false);
                if (exact != null && NameOf(exact) == name) return Cache[name] = exact;
                foreach (var type in TypesOf(assembly))
                    if (type.IsDefined(typeof(SceneNameAttribute), false) && NameOf(type) == name)
                        return Cache[name] = type;
            }
            return null;
        }
    }

    /// <summary>
    /// Every concrete <see cref="Scripting.Script"/> class in the loaded assemblies, newest assembly first, for an
    /// editor's "add script" menu. Scans assemblies on each call; cache the result.
    /// </summary>
    public static IReadOnlyList<Type> FindScripts() =>
        Find(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } && typeof(Scripting.Script).IsAssignableFrom(t));

    /// <summary>
    /// Every type marked <see cref="DataAssetAttribute"/> in the loaded assemblies, newest assembly first, for an
    /// editor's "create data asset" menu. Scans assemblies on each call; cache the result.
    /// </summary>
    public static IReadOnlyList<Type> FindDataAssets() =>
        Find(t => !t.IsGenericTypeDefinition && t.IsDefined(typeof(DataAssetAttribute), false));

    private static List<Type> Find(Func<Type, bool> match)
    {
        var result = new List<Type>();
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (var i = assemblies.Length - 1; i >= 0; i--)
            if (UsesYeti(assemblies[i]))
                result.AddRange(TypesOf(assemblies[i]).Where(match));
        return result;
    }

    /// <summary>
    /// Drops everything Yeti cached about types from <paramref name="assembly"/>: name lookups here, scene component
    /// registrations and field metadata, script and data asset metadata. Call it before unloading a collectible
    /// assembly (an editor's game-code reload), after <see cref="Scripting.ScriptRunner.ReloadAll"/> has released the
    /// script instances.
    /// </summary>
    public static void Forget(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        lock (Lock)
        {
            foreach (var key in Cache.Where(p => p.Value.Assembly == assembly).Select(p => p.Key).ToList())
                Cache.Remove(key);
        }
        SceneSchema.Forget(assembly);
        SerializedType.Forget(assembly);
    }

    private static bool UsesYeti(Assembly assembly) =>
        assembly == typeof(GameTypes).Assembly || assembly.GetReferencedAssemblies().Any(a => a.Name == "Yeti.Core");

    private static IEnumerable<Type> TypesOf(Assembly assembly)
    {
        Type?[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types; }
        return types.OfType<Type>();
    }
}
