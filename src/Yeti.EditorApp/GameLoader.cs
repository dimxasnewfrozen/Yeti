using System.Reflection;
using System.Runtime.Loader;

namespace Yeti.EditorApp;

/// <summary>
/// Loads the game's gameplay assembly into the editor process, before the engine creates its first world.
/// </summary>
/// <remarks>
/// <para><b>Why before the world, and why not a collectible context:</b> Friflo builds its component schema once per
/// process, from the assemblies loaded when the first <c>EntityStore</c> is created. Component types loaded later throw
/// in Friflo's <c>StructInfo&lt;T&gt;</c> initializer, and the schema keeps every registered type (and so its load
/// context) alive. So a game DLL is loaded once per editor process, first, and a reload starts a new process (D-045).</para>
/// <para><b>No file locks:</b> assemblies are read into memory (<see cref="AssemblyLoadContext.LoadFromStream(Stream, Stream?)"/>,
/// with their .pdb for stack traces), so <c>dotnet build</c> can overwrite them while the editor runs.</para>
/// <para><b>Engine assemblies</b> (<c>Yeti.*</c>) bind to the editor's own copies (they are on its default probing
/// path), so the game and the editor share one engine; a game built against a different Yeti version fails to load with
/// a missing-member error. Other dependencies are taken from the game's output folder.</para>
/// </remarks>
internal static class GameLoader
{
    /// <summary>
    /// Loads every engine assembly next to the editor (<c>Yeti.*.dll</c>). Call before the first world: an engine
    /// assembly loaded later (e.g. Yeti.Net, found by type name when the editor checks for networking) would bring
    /// component and tag types the ECS schema doesn't know, and scenes would fail on them.
    /// </summary>
    public static void LoadEngine()
    {
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "Yeti.*.dll"))
        {
            try { AssemblyLoadContext.Default.LoadFromAssemblyName(AssemblyName.GetAssemblyName(file)); }
            // Not a managed assembly, or a stray file the app doesn't reference (not in its deps.json): skip it.
            catch (Exception e) when (e is BadImageFormatException or FileLoadException or FileNotFoundException) { }
        }
    }

    /// <summary>Loads <paramref name="dllPath"/> and every assembly it references from its folder; returns the game assembly.</summary>
    public static Assembly Load(string dllPath, OutputLog log)
    {
        dllPath = Path.GetFullPath(dllPath);
        if (!File.Exists(dllPath)) throw new FileNotFoundException($"The gameplay assembly {dllPath} doesn't exist. Build the project first.");
        var dir = Path.GetDirectoryName(dllPath)!;
        Editor.XmlDocs.AddFolder(dir); // the inspector's help for the game's own fields
        var context = AssemblyLoadContext.Default;
        context.Resolving += (ctx, name) =>
        {
            // Already loaded from bytes (the gameplay assembly, when the editor plugins' assembly asks for it): reuse it.
            foreach (var loaded in ctx.Assemblies)
                if (string.Equals(loaded.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase)) return loaded;
            var candidate = Path.Combine(dir, name.Name + ".dll");
            return File.Exists(candidate) ? FromBytes(ctx, candidate) : null;
        };
        var game = FromBytes(context, dllPath);
        // Load the whole reference graph now, while the ECS schema can still pick up component types in it.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        LoadReferences(game, seen, log);
        return game;
    }

    private static void LoadReferences(Assembly assembly, HashSet<string> seen, OutputLog log)
    {
        foreach (var name in assembly.GetReferencedAssemblies())
        {
            if (name.Name == null || !seen.Add(name.Name)) continue;
            Assembly loaded;
            try { loaded = AssemblyLoadContext.Default.LoadFromAssemblyName(name); }
            catch (Exception e)
            {
                log.Add($"Could not load {name.Name} (referenced by {assembly.GetName().Name}): {e.Message}", OutputKind.Warning);
                continue;
            }
            if (string.IsNullOrEmpty(loaded.Location)) LoadReferences(loaded, seen, log); // the game's own (from bytes)
        }
    }

    private static Assembly FromBytes(AssemblyLoadContext context, string path)
    {
        using var dll = new MemoryStream(File.ReadAllBytes(path));
        var pdbPath = Path.ChangeExtension(path, ".pdb");
        using var pdb = File.Exists(pdbPath) ? new MemoryStream(File.ReadAllBytes(pdbPath)) : null;
        return context.LoadFromStream(dll, pdb);
    }

    /// <summary>Creates a plugin named in the project (<paramref name="setting"/>: which entry), with a readable error when it can't.</summary>
    public static IPlugin CreatePlugin(Assembly game, string typeName, string setting = "\"gamePlugin\"")
    {
        var type = game.GetType(typeName, throwOnError: false)
            ?? throw new InvalidOperationException($"{game.GetName().Name} has no type {typeName} ({setting} in yeti.project.json).");
        if (!typeof(IPlugin).IsAssignableFrom(type))
            throw new InvalidOperationException($"{typeName} doesn't implement Yeti.IPlugin.");
        if (type.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException($"{typeName} needs a public parameterless constructor for the editor to create it.");
        return (IPlugin)Activator.CreateInstance(type)!;
    }
}
