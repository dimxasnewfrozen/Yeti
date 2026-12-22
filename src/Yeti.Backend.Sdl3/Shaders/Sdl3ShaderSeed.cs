using System.IO.Compression;
using System.Text;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// An engine program for the seed: the raw sources, the defines every stage gets (<see cref="Defines"/>, the light
/// limits for 3D programs) and extra defines put into the vertex source first (<see cref="VertexDefines"/>:
/// <c>SHADOW_PASS</c>, <c>YETI_SKINNING</c>), exactly as the client composes them before
/// <see cref="ShaderPreprocessor.Prepare"/>.
/// </summary>
internal sealed record Sdl3SeedProgram(string Name, string Vertex, string Fragment, string Defines, string VertexDefines = "");

/// <summary>
/// One full-tier engine program in the native seed (M23 A6, D-077 A5 answer 4): a contract v2 program's sources, written
/// against <c>yeti.glsl</c> (<see cref="ShaderInterface2"/>), and the defines it is created with.
/// </summary>
/// <param name="Name">A unique name (the seed's key for diffs).</param>
/// <param name="Vertex">The vertex stage, as <see cref="ShaderDesc2.VertexSource"/>.</param>
/// <param name="Fragment">The fragment stage.</param>
/// <param name="Defines">Defines both stages get.</param>
/// <param name="Include">Resolves its <c>#include</c>s as the engine does when it creates it (M23 A6c: the mesh programs' generated includes); null: only <c>yeti.glsl</c>.</param>
/// <param name="Mesh">M23 A7: a mesh-shader program's mesh stage (<see cref="ShaderDesc2.MeshSource"/>; <paramref name="Vertex"/> unused).</param>
/// <param name="Task">M23 A7: its task stage, if any.</param>
internal sealed record NativeSeedProgram(string Name, string Vertex, string Fragment, string Defines = "", Func<string, string?>? Include = null, string? Mesh = null,
    string? Task = null);

/// <summary>
/// The cache seed (docs/design/sdl3-backend.md 3.3): the engine's default programs compiled ahead of time, embedded in
/// this assembly as <see cref="ResourceName"/> so a first launch doesn't compile them. Built and checked by
/// <c>tools/sdl3-shader-seed</c> (<c>--verify</c> in CI). A miss only costs a run-time compile.
/// </summary>
internal sealed class Sdl3ShaderSeed
{
    /// <summary>The embedded resource holding the seed.</summary>
    public const string ResourceName = "Yeti.Backend.Sdl3.Shaders.engine.shaderseed";

    /// <summary>The seed file's path under the repository root.</summary>
    public const string RepoPath = "src/Yeti.Backend.Sdl3/Shaders/engine.shaderseed";

    /// <summary>The native seed's resource name (M23 A6): the full tier's engine programs, compiled by <see cref="NativeShaderCompiler"/>.</summary>
    public const string NativeResourceName = "Yeti.Backend.Sdl3.Shaders.native.shaderseed";

    /// <summary>The native seed's path in the repository (the seed tool writes it).</summary>
    public const string NativeRepoPath = "src/Yeti.Backend.Sdl3/Shaders/native.shaderseed";

    private static readonly Lazy<Sdl3ShaderSeed?> LazyNative = new(() => LoadEmbedded(NativeResourceName));

    private static ReadOnlySpan<byte> Magic => "YSEED1"u8;

    private static readonly Lazy<Sdl3ShaderSeed?> LazyEmbedded = new(() => LoadEmbedded(ResourceName));

    private readonly SortedDictionary<string, (string Key, byte[] Value)> _byName;
    private readonly Dictionary<string, byte[]> _byKey;

    private Sdl3ShaderSeed(string compilerVersion, SortedDictionary<string, (string Key, byte[] Value)> byName)
    {
        CompilerVersion = compilerVersion;
        _byName = byName;
        _byKey = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (key, value) in byName.Values) _byKey[key] = value;
    }

    /// <summary>The seed embedded in this assembly, or null if there is none or it can't be read.</summary>
    public static Sdl3ShaderSeed? Embedded => LazyEmbedded.Value;

    /// <summary>
    /// The native seed embedded in this assembly (M23 A6, D-077 A5 answer 4): the full tier's engine programs as
    /// <see cref="NativeShaderCompiler"/> compiles them, so the native device's first frames don't compile; null when the
    /// build has none.
    /// </summary>
    public static Sdl3ShaderSeed? Native => LazyNative.Value;

    /// <summary>The <see cref="Sdl3ShaderCompiler.CompilerVersion"/> the seed was built with.</summary>
    public string CompilerVersion { get; }

    /// <summary>The entries' names, in order.</summary>
    public IEnumerable<string> Names => _byName.Keys;

    /// <summary>The number of programs.</summary>
    public int Count => _byName.Count;

    /// <summary>The cache key of the program called <paramref name="name"/>, or null.</summary>
    public string? KeyOf(string name) => _byName.TryGetValue(name, out var e) ? e.Key : null;

    /// <summary>The program stored under <paramref name="key"/>.</summary>
    public bool TryGet(string key, out Sdl3CompiledProgram program)
    {
        program = null!;
        if (!_byKey.TryGetValue(key, out var value)) return false;
        try
        {
            program = Sdl3CompiledProgram.Deserialize(value);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// The task stage stored under <paramref name="key"/> (M23 A7: a mesh program's, in the compute format,
    /// <see cref="NativeShaderCompiler.TaskKey"/>).
    /// </summary>
    public bool TryGetCompute(string key, out Sdl3CompiledCompute shader)
    {
        shader = null!;
        if (!_byKey.TryGetValue(key, out var value)) return false;
        try
        {
            shader = Sdl3CompiledCompute.Deserialize(value);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// The <see cref="ShaderDesc"/> the client creates for <paramref name="program"/> on SDL3:
    /// <see cref="ShaderPreprocessor.InjectDefines"/> of the vertex defines, then <see cref="ShaderPreprocessor.Prepare"/>
    /// of both stages with <paramref name="include"/> and <see cref="GpuConventions.Sdl3"/>.
    /// </summary>
    public static ShaderDesc Prepare(Sdl3SeedProgram program, Func<string, string?> include) => Prepare(program, include, GpuConventions.Sdl3);

    /// <summary>
    /// The <see cref="ShaderDesc"/> a device with <paramref name="conventions"/> gets for <paramref name="program"/> (M23 A6b:
    /// the native backend's v1 programs, <see cref="GpuConventions.Native"/>).
    /// </summary>
    public static ShaderDesc Prepare(Sdl3SeedProgram program, Func<string, string?> include, in GpuConventions conventions)
    {
        var vertex = program.VertexDefines.Length > 0 ? ShaderPreprocessor.InjectDefines(program.Vertex, program.VertexDefines) : program.Vertex;
        return new ShaderDesc(
            ShaderPreprocessor.Prepare(vertex, ShaderStage.Vertex, program.Defines, include, conventions),
            ShaderPreprocessor.Prepare(program.Fragment, ShaderStage.Fragment, program.Defines, include, conventions), program.Name);
    }

    /// <summary>The prefix of the native seed's v1 programs' names (M23 A6b), which share it with the full tier's v2 programs.</summary>
    public const string NativeV1Prefix = "v1 ";

    /// <summary>Compiles <paramref name="programs"/> into a seed. Programs that fail are left out and listed in <paramref name="errors"/>.</summary>
    public static Sdl3ShaderSeed Build(IEnumerable<Sdl3SeedProgram> programs, Func<string, string?> include, List<string> errors)
    {
        var byName = new SortedDictionary<string, (string, byte[])>(StringComparer.Ordinal);
        foreach (var p in programs)
        {
            var desc = Prepare(p, include);
            var result = Sdl3ShaderCompiler.CompileUncached(desc);
            if (result.Program == null) errors.Add(result.Log);
            else if (!byName.TryAdd(p.Name, (Sdl3ShaderCache.Key(desc), result.Program.Serialize()))) errors.Add($"Two seed programs are called '{p.Name}'.");
        }
        return new Sdl3ShaderSeed(Sdl3ShaderCompiler.CompilerVersion, byName);
    }

    /// <summary>
    /// A mesh-shader program's seed entries (M23 A7): the mesh and fragment stages under its name and
    /// <see cref="NativeShaderCompiler.MeshKey"/>, its task stage under "<c>name (task)</c>" and
    /// <see cref="NativeShaderCompiler.TaskKey"/>, as <see cref="NativeShaderCompiler.CompileMesh"/> looks them up.
    /// </summary>
    private static void AddMesh(SortedDictionary<string, (string, byte[])> byName, NativeSeedProgram p, List<string> errors)
    {
        var task = p.Task == null ? null : ShaderInterface2.PrepareMesh(p.Task, task: true, p.Defines, p.Include);
        var mesh = ShaderInterface2.PrepareMesh(p.Mesh!, task: false, p.Defines, p.Include);
        var fragment = ShaderInterface2.Prepare(p.Fragment, ShaderStage.Fragment, p.Defines, p.Include, ShaderTarget2.Full);
        var result = NativeShaderCompiler.CompileMeshUncached(task, mesh, fragment, p.Name);
        if (result.Program == null)
        {
            errors.Add(result.Log);
            return;
        }
        var key = NativeShaderCompiler.MeshKey(task, mesh, fragment);
        var (program, taskEntry) = NativeShaderCompiler.ToEntries(result.Program);
        if (!byName.TryAdd(p.Name, (key, program.Serialize()))) errors.Add($"Two native seed programs are called '{p.Name}'.");
        if (taskEntry != null && !byName.TryAdd(p.Name + " (task)", (NativeShaderCompiler.TaskKey(key), taskEntry.Serialize())))
            errors.Add($"Two native seed programs are called '{p.Name} (task)'.");
    }

    /// <summary>
    /// A full-tier program as the native device creates it: <see cref="ShaderInterface2.Prepare"/> for
    /// <see cref="ShaderTarget2.Full"/>, each stage, as <c>CreateShader2</c> does.
    /// </summary>
    public static ShaderDesc PrepareNative(NativeSeedProgram program) => new(
        ShaderInterface2.Prepare(program.Vertex, ShaderStage.Vertex, program.Defines, program.Include, ShaderTarget2.Full),
        ShaderInterface2.Prepare(program.Fragment, ShaderStage.Fragment, program.Defines, program.Include, ShaderTarget2.Full), program.Name);

    /// <summary>
    /// The full tier's engine programs (M23 A6, D-077 A5 answer 4): every contract v2 program the engine creates on the
    /// native device with <c>CreateShader2</c>, with the defines it uses there. Until features move to v2 these are the
    /// device self-test's (the bindless heap's stripes and reverse-Z depth draws); each feature that moves adds its
    /// programs here. <c>tools/sdl3-shader-seed</c> compiles them into the native seed.
    /// </summary>
    public static IEnumerable<NativeSeedProgram> NativePrograms()
    {
        yield return new NativeSeedProgram("bindless self-test stripes", BindlessSelfTest.StripesVertex, BindlessSelfTest.StripesFragment, "#define STRIPES 16\n");
        yield return new NativeSeedProgram("bindless self-test depth", BindlessSelfTest.DepthVertex, BindlessSelfTest.DepthFragment);
    }

    /// <summary>
    /// Compiles the full tier's engine programs with <see cref="NativeShaderCompiler"/> into a native seed; failures go to
    /// <paramref name="errors"/>. M23 A6b: with <paramref name="v1Programs"/>, the seed also holds the engine's v1
    /// programs as the native device compiles them for their reflection (<see cref="GpuConventions.Native"/>, the SDL3
    /// toolchain, named with <see cref="NativeV1Prefix"/>), so the native device's first frames compile nothing.
    /// </summary>
    public static Sdl3ShaderSeed BuildNative(IEnumerable<NativeSeedProgram> programs, List<string> errors,
        IEnumerable<Sdl3SeedProgram>? v1Programs = null, Func<string, string?>? include = null)
    {
        var byName = new SortedDictionary<string, (string, byte[])>(StringComparer.Ordinal);
        foreach (var p in programs)
        {
            if (p.Mesh != null)
            {
                AddMesh(byName, p, errors);
                continue;
            }
            var desc = PrepareNative(p);
            var result = NativeShaderCompiler.CompileUncached(desc);
            if (result.Program == null) errors.Add(result.Log);
            else if (!byName.TryAdd(p.Name, (NativeShaderCompiler.Key(desc), result.Program.Serialize()))) errors.Add($"Two native seed programs are called '{p.Name}'.");
        }
        foreach (var p in v1Programs ?? [])
        {
            var desc = Prepare(p, include ?? (_ => null), GpuConventions.Native);
            var result = Sdl3ShaderCompiler.CompileUncached(desc);
            if (result.Program == null) errors.Add(result.Log);
            else if (!byName.TryAdd(NativeV1Prefix + p.Name, (Sdl3ShaderCache.Key(desc), result.Program.Serialize())))
                errors.Add($"Two native seed programs are called '{NativeV1Prefix + p.Name}'.");
        }
        return new Sdl3ShaderSeed(Sdl3ShaderCompiler.CompilerVersion, byName);
    }

    /// <summary>
    /// <paramref name="programs"/> and the SDL3 device's clear programs (0..4 colour targets) compiled and translated to
    /// MSL exactly as the Metal device does (M21 MO1/MO2: the macOS CI job compiles them with Xcode's <c>metal</c>; tests
    /// check them on any OS), by name. A failed program has a null program and its log.
    /// </summary>
    public static List<(string Name, Sdl3CompiledProgram? Program, string Log)> ToMsl(IEnumerable<Sdl3SeedProgram> programs, Func<string, string?> include)
    {
        var descs = new List<ShaderDesc>();
        foreach (var p in programs) descs.Add(Prepare(p, include));
        for (var colors = 0; colors <= 4; colors++) descs.Add(Sdl3GpuDevice.ClearProgram(colors));
        var results = new List<(string, Sdl3CompiledProgram?, string)>(descs.Count);
        foreach (var desc in descs)
        {
            var result = Sdl3ShaderCompiler.CompileUncached(desc, Sdl3ShaderTarget.Msl);
            results.Add((desc.Name ?? "shader", result.Program, result.Log));
        }
        return results;
    }

    /// <summary>M22: the device self-test's storage-reading program (storage in a fragment stage) in MSL, for <c>--msl</c>.</summary>
    public static (string Name, Sdl3CompiledProgram? Program, string Log) StorageToMsl()
    {
        var desc = DeviceSelfTest.StorageProgram(GpuConventions.Sdl3);
        var result = Sdl3ShaderCompiler.CompileUncached(desc, Sdl3ShaderTarget.Msl);
        return (desc.Name ?? "storage", result.Program, result.Log);
    }

    /// <summary>
    /// M23 A5: the bindless self-test's contract v2 programs and kernel, prepared for the portable tier on SDL3
    /// (<see cref="ShaderInterface2"/>) and translated to MSL as the Metal device does, for <c>--msl</c>: the macOS CI job
    /// compiles the portable <c>yeti.glsl</c> with Xcode's <c>metal</c>.
    /// </summary>
    public static (List<(string Name, Sdl3CompiledProgram? Program, string Log)> Programs, List<(string Name, Sdl3CompiledCompute? Shader, string Log)> Kernels) V2ToMsl()
    {
        var c = GpuConventions.Sdl3;
        var programs = new List<(string, Sdl3CompiledProgram?, string)>();
        foreach (var (name, vertex, fragment, defines) in (ReadOnlySpan<(string, string, string, string)>)[
            ("v2 stripes", BindlessSelfTest.StripesVertex, BindlessSelfTest.StripesFragment, "#define STRIPES 8\n"),
            ("v2 depth", BindlessSelfTest.DepthVertex, BindlessSelfTest.DepthFragment, "")])
        {
            var desc = new ShaderDesc(ShaderInterface2.Prepare(vertex, ShaderStage.Vertex, defines, null, ShaderTarget2.Portable, c),
                ShaderInterface2.Prepare(fragment, ShaderStage.Fragment, defines, null, ShaderTarget2.Portable, c), name);
            var result = Sdl3ShaderCompiler.CompileUncached(desc, Sdl3ShaderTarget.Msl);
            programs.Add((name, result.Program, result.Log));
        }
        var kernel = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(
            ShaderInterface2.PrepareCompute(BindlessSelfTest.KernelSource, "#define YETI_HEAP_BUFFERS 1\n", null, ShaderTarget2.Portable, c), "v2 kernel"), Sdl3ShaderTarget.Msl);
        return (programs, [("v2 kernel", kernel.Shader, kernel.Log)]);
    }

    /// <summary>
    /// M22: the device self-test's compute shaders and <paramref name="kernels"/> (the engine's, raw sources prepared
    /// with <paramref name="include"/>), compiled and translated to MSL kernels as the Metal device does, for
    /// <c>tools/sdl3-shader-seed --msl</c>.
    /// </summary>
    public static List<(string Name, Sdl3CompiledCompute? Shader, string Log)> ComputeToMsl(IEnumerable<(string Name, string Source)>? kernels = null,
        Func<string, string?>? include = null)
    {
        var results = new List<(string, Sdl3CompiledCompute?, string)>();
        var descs = new List<ComputeShaderDesc>(DeviceSelfTest.ComputePrograms(GpuConventions.Sdl3));
        foreach (var (name, source) in kernels ?? [])
            descs.Add(new ComputeShaderDesc(ShaderPreprocessor.PrepareCompute(source, "", include ?? (_ => null), GpuConventions.Sdl3), name));
        foreach (var desc in descs)
        {
            var result = Sdl3ShaderCompiler.CompileComputeUncached(desc, Sdl3ShaderTarget.Msl);
            results.Add((desc.Name ?? "compute", result.Shader, result.Log));
        }
        return results;
    }

    /// <summary>
    /// How <paramref name="actual"/> (just built) differs from <paramref name="expected"/> (checked in): one line per
    /// program that is missing, extra, or has another key or value; empty when they match.
    /// </summary>
    public static List<string> Compare(Sdl3ShaderSeed expected, Sdl3ShaderSeed actual)
    {
        var differences = new List<string>();
        if (expected.CompilerVersion != actual.CompilerVersion)
            differences.Add($"compiler: the seed was built with '{expected.CompilerVersion}', this build has '{actual.CompilerVersion}'");
        foreach (var (name, (key, value)) in actual._byName)
        {
            if (!expected._byName.TryGetValue(name, out var e)) differences.Add($"{name}: missing from the seed");
            else if (e.Key != key) differences.Add($"{name}: its source or defines changed (key {e.Key[..12]}… → {key[..12]}…)");
            else if (!e.Value.AsSpan().SequenceEqual(value)) differences.Add($"{name}: compiles to different output");
        }
        foreach (var name in expected._byName.Keys)
            if (!actual._byName.ContainsKey(name)) differences.Add($"{name}: in the seed but no longer an engine program");
        return differences;
    }

    /// <summary>The seed as file bytes (compressed; deterministic for the same contents).</summary>
    public byte[] ToBytes()
    {
        using var raw = new MemoryStream();
        using (var w = new BinaryWriter(raw, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(CompilerVersion);
            w.Write(_byName.Count);
            foreach (var (name, (key, value)) in _byName)
            {
                w.Write(name);
                w.Write(key);
                w.Write(value.Length);
                w.Write(value);
            }
        }
        using var file = new MemoryStream();
        file.Write(Magic);
        using (var z = new ZLibStream(file, CompressionLevel.SmallestSize, leaveOpen: true))
            raw.WriteTo(z);
        return file.ToArray();
    }

    /// <summary>Reads <see cref="ToBytes"/>'s bytes.</summary>
    /// <exception cref="InvalidDataException">They aren't a seed.</exception>
    public static Sdl3ShaderSeed FromBytes(byte[] bytes)
    {
        if (bytes.Length < Magic.Length || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new InvalidDataException("Not an SDL3 shader seed.");
        try
        {
            using var z = new ZLibStream(new MemoryStream(bytes, Magic.Length, bytes.Length - Magic.Length, writable: false), CompressionMode.Decompress);
            using var r = new BinaryReader(z, Encoding.UTF8);
            var version = r.ReadString();
            var count = r.ReadInt32();
            if (count < 0 || count > 100_000) throw new InvalidDataException($"A seed with {count} programs.");
            var byName = new SortedDictionary<string, (string, byte[])>(StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var name = r.ReadString();
                var key = r.ReadString();
                var length = r.ReadInt32();
                var value = r.ReadBytes(length);
                if (length < 0 || value.Length != length) throw new InvalidDataException("A truncated seed.");
                byName[name] = (key, value);
            }
            return new Sdl3ShaderSeed(version, byName);
        }
        catch (Exception e) when (e is EndOfStreamException or IOException)
        {
            throw new InvalidDataException("A damaged SDL3 shader seed: " + e.Message, e);
        }
    }

    private static Sdl3ShaderSeed? LoadEmbedded(string resource)
    {
        using var stream = typeof(Sdl3ShaderSeed).Assembly.GetManifestResourceStream(resource);
        if (stream == null) return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        try
        {
            return FromBytes(copy.ToArray());
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
