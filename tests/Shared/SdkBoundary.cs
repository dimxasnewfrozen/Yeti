using System.Reflection;

namespace Yeti.Testing;

/// <summary>
/// Finds public API surface that mentions third-party types (D-012/D-013: Yeti is an SDK). Linked into each test
/// project that checks an engine assembly.
/// </summary>
/// <remarks>
/// Checks every public type of an assembly and each of its public and protected members: base types, interfaces,
/// generic constraints, fields, properties (and indexer parameters), events, method and constructor parameters
/// and return types. Types are inspected recursively (generic arguments, arrays, by-ref, pointers).
/// </remarks>
internal static class SdkBoundary
{
    /// <summary>Third-party namespaces games must never see in a Yeti signature.</summary>
    public static readonly string[] ForbiddenNamespaces =
        ["Friflo", "Raylib_cs", "Box2D", "Box3D", "DotTiled", "ImGuiNET", "BepuPhysics", "BepuUtilities", "LiteNetLib", "DotRecast",
         "SDL3", "Glslang", "Vortice", "SharpGLTF", "BCnEncoder", "CommunityToolkit"];

    /// <summary>
    /// The only projects that may reference the Raylib-cs package (D-073, M19 S11): the raylib backend and its parity
    /// tests. The SDL3 backend reaches raylib's audio and decoders only through its <c>Yeti.Backend.Raylib</c> project
    /// reference (D-074). The same rule as <c>tools/check-sdk-boundary.ps1</c>.
    /// </summary>
    public static readonly string[] RaylibAllowed = ["Yeti.Backend.Raylib.csproj", "Yeti.Backend.Raylib.Tests.csproj"];

    /// <summary>The SDL3 backend's libraries (D-074): SDL3, glslang, SPIRV-Cross and SharpGLTF, with their native packages.</summary>
    public static readonly string[] Sdl3Packages =
        ["SDL3-CS", "SDL3-CS.Windows", "SDL3-CS.Linux", "SDL3-CS.MacOS", "Glslang.NET", "Vortice.SpirvCross", "Vortice.SPIRV", "SharpGLTF.Core"];

    /// <summary>The only projects that may reference <see cref="Sdl3Packages"/>: the SDL3 backend and its tests.</summary>
    public static readonly string[] Sdl3Allowed = ["Yeti.Backend.Sdl3.csproj", "Yeti.Backend.Sdl3.Tests.csproj"];

    /// <summary>
    /// Every project under <paramref name="root"/> (bin/ and obj/ skipped) that references Raylib-cs but isn't in
    /// <see cref="RaylibAllowed"/>, as paths relative to the root.
    /// </summary>
    public static List<string> FindRaylibReferences(string root) => FindPackageReferences(root, ["Raylib-cs"], RaylibAllowed);

    /// <summary>
    /// Every project under <paramref name="root"/> that references one of <see cref="Sdl3Packages"/> but isn't in
    /// <see cref="Sdl3Allowed"/>, as "path: package".
    /// </summary>
    /// <remarks>SharpGLTF.Core is also allowed in <see cref="SharpGltfAlsoAllowed"/>, the import tests, which read converted GLB files with it.</remarks>
    public static List<string> FindSdl3References(string root) =>
        FindPackageReferences(root, Sdl3Packages, Sdl3Allowed)
            .Where(f => !(f.EndsWith(": SharpGLTF.Core", StringComparison.Ordinal) && SharpGltfAlsoAllowed.Any(a => f.Contains(a, StringComparison.Ordinal))))
            .ToList();

    /// <summary>Test projects that may reference SharpGLTF.Core besides the SDL3 backend: the FBX converter's tests (M21, D-075).</summary>
    public static readonly string[] SharpGltfAlsoAllowed = ["Yeti.Import.Tests.csproj"];

    /// <summary>The native Vulkan backend's libraries (D-077): the Vulkan binding and the memory allocator.</summary>
    public static readonly string[] VulkanPackages = ["Vortice.Vulkan", "Vortice.VulkanMemoryAllocator"];

    /// <summary>
    /// The only projects that may reference <see cref="VulkanPackages"/>: the native backend, and the SDL3 tests project,
    /// which holds its tests so that its devices share the serial SDL3 device collection.
    /// </summary>
    public static readonly string[] VulkanAllowed = ["Yeti.Backend.Vulkan.csproj", "Yeti.Backend.Sdl3.Tests.csproj"];

    /// <summary>Every project that references one of <see cref="VulkanPackages"/> but isn't in <see cref="VulkanAllowed"/>, as "path: package".</summary>
    public static List<string> FindVulkanReferences(string root) => FindPackageReferences(root, VulkanPackages, VulkanAllowed);

    /// <summary>The build-time texture encoder and its dependency (D-075 A1).</summary>
    public static readonly string[] ImportPackages = ["BCnEncoder.Net", "CommunityToolkit.HighPerformance"];

    /// <summary>The only projects that may reference <see cref="ImportPackages"/>: Yeti.Import and its tests.</summary>
    public static readonly string[] ImportAllowed = ["Yeti.Import.csproj", "Yeti.Import.Tests.csproj"];

    /// <summary>Every project that references one of <see cref="ImportPackages"/> but isn't in <see cref="ImportAllowed"/>.</summary>
    public static List<string> FindImportPackageReferences(string root) => FindPackageReferences(root, ImportPackages, ImportAllowed);

    /// <summary>
    /// Every project under <paramref name="root"/> (bin/ and obj/ skipped) that isn't in <paramref name="allowed"/> and
    /// has a package reference to one of <paramref name="packages"/>, as a path relative to the root (plus ": package"
    /// when more than one package is checked).
    /// </summary>
    public static List<string> FindPackageReferences(string root, string[] packages, string[] allowed)
    {
        var found = new List<string>();
        foreach (var project in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, project);
            var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Contains("bin") || parts.Contains("obj") || allowed.Contains(Path.GetFileName(project))) continue;
            var text = File.ReadAllText(project);
            foreach (var package in packages)
            {
                var reference = new System.Text.RegularExpressions.Regex(
                    @"<PackageReference\s+Include\s*=\s*""" + System.Text.RegularExpressions.Regex.Escape(package) + @"""",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (reference.IsMatch(text)) found.Add(packages.Length == 1 ? relative : relative + ": " + package);
            }
        }
        return found;
    }

    /// <summary>The repository root: the first folder above <paramref name="start"/> that holds <c>Yeti.slnx</c>; null if none.</summary>
    public static string? FindRepoRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Yeti.slnx"))) return dir.FullName;
        return null;
    }

    /// <summary>
    /// The only sanctioned leaks: the storage marker interfaces that <c>Yeti.IComponent</c> and <c>Yeti.ITag</c> derive
    /// from (the storage requires them). Each is allowed only in the interface list of a type that also implements
    /// the Yeti interface it comes with, i.e. only when inherited through it.
    /// </summary>
    public static readonly (Type Backend, Type Yeti)[] AllowedInterfaces =
    [
        (typeof(IComponent).GetInterfaces().Single(), typeof(IComponent)),
        (typeof(ITag).GetInterfaces().Single(), typeof(ITag)),
    ];

    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    /// <summary>Violations in all exported types of <paramref name="assembly"/>.</summary>
    public static List<string> FindViolations(Assembly assembly, params string[] forbiddenNamespaces) =>
        FindViolations(assembly.GetExportedTypes(), forbiddenNamespaces);

    /// <summary>Violations in <paramref name="types"/>, each described as "<c>Type.Member: mentions X</c>".</summary>
    public static List<string> FindViolations(IEnumerable<Type> types, params string[] forbiddenNamespaces)
    {
        if (forbiddenNamespaces.Length == 0) forbiddenNamespaces = ForbiddenNamespaces;
        var violations = new List<string>();

        foreach (var type in types)
        {
            void Check(string where, Type? mentioned)
            {
                if (mentioned != null && FindForbidden(mentioned, forbiddenNamespaces, new HashSet<Type>()) is { } bad)
                    violations.Add($"{type.FullName}{where}: mentions {bad.FullName ?? bad.Name}");
            }

            void CheckGenericParameters(string where, Type[] parameters)
            {
                foreach (var p in parameters)
                    foreach (var constraint in p.GetGenericParameterConstraints())
                        Check($"{where} constraint on {p.Name}", constraint);
            }

            Check(" base type", type.BaseType);
            foreach (var iface in type.GetInterfaces())
                if (!AllowedInterfaces.Any(a => a.Backend == iface && a.Yeti.IsAssignableFrom(type)))
                    Check(" interface", iface);
            if (type.IsGenericTypeDefinition)
                CheckGenericParameters("", type.GetGenericArguments());

            foreach (var member in type.GetMembers(Declared))
            {
                switch (member)
                {
                    case FieldInfo f when IsVisible(f.IsPublic, f.IsFamily, f.IsFamilyOrAssembly):
                        Check($".{f.Name}", f.FieldType);
                        break;
                    case PropertyInfo p:
                        var accessors = p.GetAccessors(nonPublic: true);
                        if (!accessors.Any(a => IsVisible(a.IsPublic, a.IsFamily, a.IsFamilyOrAssembly))) break;
                        Check($".{p.Name}", p.PropertyType);
                        foreach (var index in p.GetIndexParameters())
                            Check($".{p.Name}[{index.Name}]", index.ParameterType);
                        break;
                    case EventInfo e:
                        var add = e.GetAddMethod(nonPublic: true);
                        if (add == null || !IsVisible(add.IsPublic, add.IsFamily, add.IsFamilyOrAssembly)) break;
                        Check($".{e.Name}", e.EventHandlerType);
                        break;
                    // Property and event accessors are covered above; operators (op_*) are checked as methods.
                    case MethodInfo { IsSpecialName: true } accessor when !accessor.Name.StartsWith("op_", StringComparison.Ordinal):
                        break;
                    case MethodBase m when IsVisible(m.IsPublic, m.IsFamily, m.IsFamilyOrAssembly):
                        if (m is MethodInfo mi)
                        {
                            Check($".{m.Name} return", mi.ReturnType);
                            if (mi.IsGenericMethodDefinition)
                                CheckGenericParameters($".{m.Name}", mi.GetGenericArguments());
                        }
                        foreach (var parameter in m.GetParameters())
                            Check($".{m.Name}({parameter.Name})", parameter.ParameterType);
                        break;
                }
            }
        }
        return violations;
    }

    private static bool IsVisible(bool isPublic, bool isFamily, bool isFamilyOrAssembly) =>
        isPublic || isFamily || isFamilyOrAssembly;

    /// <summary>The first forbidden type reachable from <paramref name="type"/>, or null.</summary>
    private static Type? FindForbidden(Type type, string[] forbiddenNamespaces, HashSet<Type> seen)
    {
        if (!seen.Add(type)) return null;
        if (type.HasElementType)
            return FindForbidden(type.GetElementType()!, forbiddenNamespaces, seen);
        if (type.IsGenericParameter)
            return null; // constraints are checked where the parameter is declared
        if (type.Namespace is { } ns && forbiddenNamespaces.Any(f => ns == f || ns.StartsWith(f + ".", StringComparison.Ordinal)))
            return type;
        if (type.IsGenericType)
            foreach (var argument in type.GetGenericArguments())
                if (FindForbidden(argument, forbiddenNamespaces, seen) is { } bad)
                    return bad;
        return null;
    }
}
