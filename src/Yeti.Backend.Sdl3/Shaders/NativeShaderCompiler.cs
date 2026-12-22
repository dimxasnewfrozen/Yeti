using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Vortice.SpirvCross;
using GL = Glslang.NET;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The full tier's shader toolchain (M23 A5, D-077; docs/design/native-vulkan.md D8): contract v2 programs prepared by
/// <see cref="ShaderInterface2.Prepare"/> for <see cref="ShaderTarget2.Full"/>, compiled by the same glslang as GLSL 460
/// for Vulkan 1.3 / SPIR-V 1.6 and reflected by the same SPIRV-Cross. Nothing is patched: the prelude declares contract
/// v2's one pipeline layout (the heap at set 0 bindings 0–3, the frame constants at set 1 binding 0, at most 128 B of
/// push constants), and the compiler rejects anything else (a combined sampler, a uniform block of the program's own,
/// another set or binding), so every v2 program fits the one layout. The reflection has the vertex inputs (the native
/// device feeds inputs no stream feeds, as for every program) and a compute shader's workgroup size; no members, samplers
/// or storage slots. The disk cache keys these with the <see cref="Sdl3ShaderTarget.Vulkan"/> target (ShaderAbi 6); the
/// seed has none yet (no engine program is on v2 before A6). One instance per device; not thread-safe.
/// </summary>
internal sealed class NativeShaderCompiler(Sdl3ShaderCache? cache = null, Sdl3ShaderSeed? seed = null)
{
    /// <summary>The graphics compiler options, as they enter the cache key.</summary>
    public const string Options = "glsl460;vulkan1.3;spv1.6;AutoMapLocations;SpvRules|VulkanRules;link+MapIO;opt;contract-v2;layout-fix";

    /// <summary>The compute compiler options, as they enter the cache key.</summary>
    public const string ComputeOptions = "glsl460;compute;vulkan1.3;spv1.6;SpvRules|VulkanRules;opt;contract-v2;layout-fix";

    /// <summary>The SPIR-V version word of the output (1.6).</summary>
    public const uint SpirvVersion = 0x00010600;

    private const GL.MessageType Messages = GL.MessageType.SpvRules | GL.MessageType.VulkanRules;

    /// <summary>The cache in use, if any.</summary>
    public Sdl3ShaderCache? Cache { get; } = cache;

    /// <summary>
    /// The native seed looked up first (M23 A6, D-077 A5 answer 4: <see cref="Sdl3ShaderSeed.Native"/>, the full tier's
    /// engine programs compiled ahead of time), if any.
    /// </summary>
    public Sdl3ShaderSeed? Seed { get; } = seed;

    /// <summary>Compiles a prepared v2 program: from the native seed or the disk cache when they have it, else with glslang (and stored).</summary>
    public Sdl3ShaderResult Compile(in ShaderDesc desc)
    {
        if (Seed == null && Cache == null) return CompileUncached(desc);
        var key = Key(desc);
        if (Seed != null && Seed.TryGet(key, out var seeded) && seeded.Target == Sdl3ShaderTarget.Vulkan) return new Sdl3ShaderResult(seeded, "", Sdl3ShaderOrigin.Seed);
        if (Cache == null) return CompileUncached(desc);
        if (Cache.TryGet(key, out var cached, out var origin) && cached.Target == Sdl3ShaderTarget.Vulkan) return new Sdl3ShaderResult(cached, "", origin);
        var result = CompileUncached(desc);
        if (result.Program != null) Cache.Put(key, result.Program);
        return result;
    }

    /// <summary>Compiles a prepared v2 compute shader: from the disk cache when it has it, else with glslang (and stored).</summary>
    public Sdl3ComputeResult CompileCompute(in ComputeShaderDesc desc)
    {
        if (Cache == null) return CompileComputeUncached(desc);
        var key = ComputeKey(desc);
        if (Cache.TryGetCompute(key, out var cached) && cached.Target == Sdl3ShaderTarget.Vulkan) return new Sdl3ComputeResult(cached, "", Sdl3ShaderOrigin.Disk);
        var result = CompileComputeUncached(desc);
        if (result.Shader != null) Cache.PutCompute(key, result.Shader);
        return result;
    }

    /// <summary>The cache key of a prepared v2 program (SHA-256 hex over its own prefix, the target, the compiler and both sources).</summary>
    public static string Key(in ShaderDesc desc) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        "yeti-native-shader\n" + Sdl3ShaderCompiler.TargetKey(Sdl3ShaderTarget.Vulkan) + "\n" + Sdl3ShaderCompiler.CompilerVersion + "\n" + Options + "\n"
        + desc.VertexSource + "\0" + desc.FragmentSource)));

    /// <summary>The cache key of a prepared v2 compute shader.</summary>
    public static string ComputeKey(in ComputeShaderDesc desc) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        "yeti-native-compute\n" + Sdl3ShaderCompiler.TargetKey(Sdl3ShaderTarget.Vulkan) + "\n" + Sdl3ShaderCompiler.CompilerVersion + "\n" + ComputeOptions + "\n" + desc.Source)));

    /// <summary>
    /// Compiles a prepared v2 program with glslang, without any cache. With <paramref name="validate"/>, SPIRV-Tools'
    /// validator (the one inside glslang, the Vulkan 1.3 environment) checks the optimized SPIR-V too, as the validation
    /// layers do at <c>vkCreateShaderModule</c>, and anything it reports fails the compile (tests only: it costs time).
    /// </summary>
    public static Sdl3ShaderResult CompileUncached(in ShaderDesc desc, bool validate = false)
    {
        var name = desc.Name ?? "shader";
        if (string.IsNullOrWhiteSpace(desc.VertexSource) || string.IsNullOrWhiteSpace(desc.FragmentSource)) return Fail($"{name}: a stage has no source.");
        using var vs = Parse(desc.VertexSource, GL.ShaderStage.Vertex, out var error);
        if (vs == null) return Fail($"{name}: vertex stage: {error}");
        using var fs = Parse(desc.FragmentSource, GL.ShaderStage.Fragment, out error);
        if (fs == null) return Fail($"{name}: fragment stage: {error}");
        uint[] vertexWords, fragmentWords;
        using (var program = new GL.Program())
        {
            program.AddShader(vs);
            program.AddShader(fs);
            if (!program.Link(Messages)) return Fail($"{name}: link: " + Log(program.GetInfoLog(), program.GetDebugLog()));
            using var mapper = new GL.Mapper();
            using var resolver = new GL.Resolver(program, GL.ShaderStage.Vertex);
            if (!program.MapIO(mapper, resolver)) return Fail($"{name}: I/O mapping: " + Log(program.GetInfoLog(), program.GetDebugLog()));
            if (Generate(program, GL.ShaderStage.Vertex, validate, out vertexWords) is { } vertexError) return Fail($"{name}: vertex SPIR-V: {vertexError}");
            if (Generate(program, GL.ShaderStage.Fragment, validate, out fragmentWords) is { } fragmentError) return Fail($"{name}: fragment SPIR-V: {fragmentError}");
        }
        SpirvStageInfo vertex, fragment;
        try
        {
            vertex = SpirvReflector.Reflect(vertexWords);
            fragment = SpirvReflector.Reflect(fragmentWords);
        }
        catch (InvalidDataException e)
        {
            return Fail($"{name}: {e.Message}");
        }
        if ((Interface(vertex, "vertex") ?? Interface(fragment, "fragment")) is { } wrong) return Fail($"{name}: {wrong}");
        var inputs = new List<VertexInput>(vertex.Inputs.Count);
        foreach (var i in vertex.Inputs) inputs.Add(new VertexInput(i.Name, i.Location));
        var reflection = ShaderReflection.FromLayout([], 0, [], inputs);
        return new Sdl3ShaderResult(new Sdl3CompiledProgram(Stage(vertexWords), Stage(fragmentWords), reflection, Sdl3ShaderTarget.Vulkan), "", Sdl3ShaderOrigin.Compiled);
    }

    /// <summary>Compiles a prepared v2 compute shader with glslang, without any cache (<paramref name="validate"/>: as <see cref="CompileUncached"/>).</summary>
    public static Sdl3ComputeResult CompileComputeUncached(in ComputeShaderDesc desc, bool validate = false)
    {
        var name = desc.Name ?? "compute shader";
        if (string.IsNullOrWhiteSpace(desc.Source)) return FailCompute($"{name}: no source.");
        using var shader = Parse(desc.Source, GL.ShaderStage.Compute, out var error);
        if (shader == null) return FailCompute($"{name}: compute stage: {error}");
        uint[] words;
        using (var program = new GL.Program())
        {
            program.AddShader(shader);
            if (!program.Link(Messages)) return FailCompute($"{name}: link: " + Log(program.GetInfoLog(), program.GetDebugLog()));
            if (Generate(program, GL.ShaderStage.Compute, validate, out words) is { } spirvError) return FailCompute($"{name}: SPIR-V: {spirvError}");
        }
        SpirvStageInfo info;
        try
        {
            info = SpirvReflector.Reflect(words);
        }
        catch (InvalidDataException e)
        {
            return FailCompute($"{name}: {e.Message}");
        }
        if (Interface(info, "compute") is { } wrong) return FailCompute($"{name}: {wrong}");
        if (info.WorkgroupSize.X < 1 || info.WorkgroupSize.Y < 1 || info.WorkgroupSize.Z < 1)
            return FailCompute($"{name}: no workgroup size; declare layout(local_size_x = N, local_size_y = N, local_size_z = N) in;");
        var reflection = ShaderReflection.FromLayout([], 0, [], [], [], info.WorkgroupSize);
        var code = MemoryMarshal.AsBytes(words.AsSpan()).ToArray();
        return new Sdl3ComputeResult(new Sdl3CompiledCompute(code, Sdl3CompiledStage.SpirvEntryPoint, [], [], [], [], [], 0, reflection, Sdl3ShaderTarget.Vulkan), "",
            Sdl3ShaderOrigin.Compiled);
    }

    /// <summary>The mesh-shader compiler options (M23 A7), as they enter the cache key.</summary>
    public const string MeshOptions = "glsl460;mesh;vulkan1.3;spv1.6;SpvRules|VulkanRules;link+MapIO;opt;contract-v2;layout-fix";

    /// <summary>
    /// Compiles a prepared mesh-shader program (M23 A7: the task stage, if any, the mesh stage and the fragment stage, from
    /// <see cref="ShaderInterface2.PrepareMesh"/> and <see cref="ShaderInterface2.Prepare"/>): from the native seed or the
    /// disk cache when they have it, else with glslang (and stored). The mesh and fragment stages are stored as a program
    /// (the mesh stage in the vertex slot), the task stage as a compute-format entry under <see cref="TaskKey"/>.
    /// </summary>
    public NativeMeshResult CompileMesh(string? task, string mesh, string fragment, string? name)
    {
        var key = MeshKey(task, mesh, fragment);
        var taskKey = TaskKey(key);
        if (Seed != null && Seed.TryGet(key, out var seeded) && seeded.Target == Sdl3ShaderTarget.Vulkan)
        {
            Sdl3CompiledCompute? seededTask = null;
            if (task == null || Seed.TryGetCompute(taskKey, out seededTask))
                return new NativeMeshResult(new NativeMeshProgram(seededTask?.Code, seeded.Vertex.Code, seeded.Fragment.Code), "", Sdl3ShaderOrigin.Seed);
        }
        if (Cache != null && Cache.TryGet(key, out var cached, out var origin) && cached.Target == Sdl3ShaderTarget.Vulkan)
        {
            if (task == null) return new NativeMeshResult(new NativeMeshProgram(null, cached.Vertex.Code, cached.Fragment.Code), "", origin);
            if (Cache.TryGetCompute(taskKey, out var cachedTask) && cachedTask.Target == Sdl3ShaderTarget.Vulkan)
                return new NativeMeshResult(new NativeMeshProgram(cachedTask.Code, cached.Vertex.Code, cached.Fragment.Code), "", origin);
        }
        var result = CompileMeshUncached(task, mesh, fragment, name);
        if (result.Program is { } program && Cache != null)
        {
            var (stored, storedTask) = ToEntries(program);
            Cache.Put(key, stored);
            if (storedTask != null) Cache.PutCompute(taskKey, storedTask);
        }
        return result;
    }

    /// <summary>
    /// A mesh program as the seed and the cache store it: the mesh and fragment stages as a program (the mesh stage in the
    /// vertex slot) and the task stage, if any, in the compute format.
    /// </summary>
    internal static (Sdl3CompiledProgram Program, Sdl3CompiledCompute? Task) ToEntries(NativeMeshProgram program)
    {
        var reflection = ShaderReflection.FromLayout([], 0, [], []);
        var stored = new Sdl3CompiledProgram(new Sdl3CompiledStage(program.Mesh, [], 0), new Sdl3CompiledStage(program.Fragment, [], 0), reflection, Sdl3ShaderTarget.Vulkan);
        var task = program.Task == null ? null
            : new Sdl3CompiledCompute(program.Task, Sdl3CompiledStage.SpirvEntryPoint, [], [], [], [], [], 0, ShaderReflection.FromLayout([], 0, [], [], [], (1, 1, 1)),
                Sdl3ShaderTarget.Vulkan);
        return (stored, task);
    }

    /// <summary>The cache key of a prepared mesh program (SHA-256 hex over its own prefix, the target, the compiler and the three sources).</summary>
    public static string MeshKey(string? task, string mesh, string fragment) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        "yeti-native-mesh\n" + Sdl3ShaderCompiler.TargetKey(Sdl3ShaderTarget.Vulkan) + "\n" + Sdl3ShaderCompiler.CompilerVersion + "\n" + MeshOptions + "\n"
        + (task ?? "") + "\0" + mesh + "\0" + fragment)));

    /// <summary>The key the task stage of the mesh program under <paramref name="meshKey"/> is stored under.</summary>
    public static string TaskKey(string meshKey) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("yeti-native-task\n" + meshKey)));

    /// <summary>
    /// Compiles a prepared mesh program with glslang, without any cache: one linked program, so the mesh outputs and
    /// fragment inputs match by name (<paramref name="validate"/>: as <see cref="CompileUncached"/>).
    /// </summary>
    public static NativeMeshResult CompileMeshUncached(string? task, string mesh, string fragment, string? name, bool validate = false)
    {
        name ??= "mesh program";
        if (string.IsNullOrWhiteSpace(mesh) || string.IsNullOrWhiteSpace(fragment)) return FailMesh($"{name}: a stage has no source.");
        GL.Shader? ts = null;
        try
        {
            if (task != null && (ts = Parse(task, GL.ShaderStage.Task, out var taskError)) == null) return FailMesh($"{name}: task stage: {taskError}");
            using var ms = Parse(mesh, GL.ShaderStage.Mesh, out var error);
            if (ms == null) return FailMesh($"{name}: mesh stage: {error}");
            using var fs = Parse(fragment, GL.ShaderStage.Fragment, out error);
            if (fs == null) return FailMesh($"{name}: fragment stage: {error}");
            uint[] taskWords = [], meshWords, fragmentWords;
            using (var program = new GL.Program())
            {
                if (ts != null) program.AddShader(ts);
                program.AddShader(ms);
                program.AddShader(fs);
                if (!program.Link(Messages)) return FailMesh($"{name}: link: " + Log(program.GetInfoLog(), program.GetDebugLog()));
                using var mapper = new GL.Mapper();
                using var resolver = new GL.Resolver(program, GL.ShaderStage.Mesh);
                if (!program.MapIO(mapper, resolver)) return FailMesh($"{name}: I/O mapping: " + Log(program.GetInfoLog(), program.GetDebugLog()));
                if (ts != null && Generate(program, GL.ShaderStage.Task, validate, out taskWords) is { } taskSpirvError) return FailMesh($"{name}: task SPIR-V: {taskSpirvError}");
                if (Generate(program, GL.ShaderStage.Mesh, validate, out meshWords) is { } meshError) return FailMesh($"{name}: mesh SPIR-V: {meshError}");
                if (Generate(program, GL.ShaderStage.Fragment, validate, out fragmentWords) is { } fragmentError) return FailMesh($"{name}: fragment SPIR-V: {fragmentError}");
            }
            try
            {
                if (ts != null && Interface(SpirvReflector.Reflect(taskWords), "task") is { } wrongTask) return FailMesh($"{name}: {wrongTask}");
                if ((Interface(SpirvReflector.Reflect(meshWords), "mesh") ?? Interface(SpirvReflector.Reflect(fragmentWords), "fragment")) is { } wrong)
                    return FailMesh($"{name}: {wrong}");
            }
            catch (InvalidDataException e)
            {
                return FailMesh($"{name}: {e.Message}");
            }
            byte[] Bytes(uint[] words) => MemoryMarshal.AsBytes(words.AsSpan()).ToArray();
            return new NativeMeshResult(new NativeMeshProgram(ts != null ? Bytes(taskWords) : null, Bytes(meshWords), Bytes(fragmentWords)), "", Sdl3ShaderOrigin.Compiled);
        }
        finally
        {
            ts?.Dispose();
        }
    }

    /// <summary>
    /// Generates one linked stage's SPIR-V (optimized): null when it worked, else what went wrong. With
    /// <paramref name="validate"/>, glslang's SPIRV-Tools validator and <see cref="SpirvLayout.Find"/> check it too. Local
    /// arrays glslang gave a block's explicit layout are repaired first (<see cref="SpirvLayout.Fix(uint[])"/>).
    /// </summary>
    private static string? Generate(GL.Program program, GL.ShaderStage stage, bool validate, out uint[] words)
    {
        var options = new GL.SPIRVOptions { disableOptimizer = false, optimizeSize = false, generateDebugInfo = false, stripDebugInfo = false, validate = validate };
        if (!program.GenerateSPIRV(out words, stage, options) || words.Length == 0) return "generation failed: " + program.GetSPIRVMessages();
        words = SpirvLayout.Fix(words, out var unfixed); // M23 A7b: local arrays that glslang gave a block's layout (VUID-StandaloneSpirv-None-10684)
        if (!validate) return null;
        if (program.GetSPIRVMessages() is { Length: > 0 } messages && messages.Contains("error", StringComparison.OrdinalIgnoreCase)) return messages.Trim();
        return SpirvLayout.Find(words) is { } wrong ? wrong + (unfixed == null ? "" : " (not repaired: " + unfixed + ")") : null;
    }

    private static NativeMeshResult FailMesh(string log) => new(null, log, Sdl3ShaderOrigin.Failed);

    /// <summary>
    /// What is wrong with a stage's interface for contract v2's one pipeline layout, or null: every descriptor is one of the
    /// heap's five arrays, the frame block or the draw record, and the push constants fit in 128 B.
    /// </summary>
    internal static string? Interface(SpirvStageInfo info, string stage)
    {
        foreach (var b in info.Bindings)
        {
            var expected = (b.Set, b.Binding) switch
            {
                (ShaderInterface2.HeapSet, ShaderInterface2.TexturesBinding) => ResourceType.SeparateImage,
                (ShaderInterface2.HeapSet, ShaderInterface2.SamplersBinding) => ResourceType.SeparateSamplers,
                (ShaderInterface2.HeapSet, ShaderInterface2.ImagesBinding) => ResourceType.StorageImage,
                (ShaderInterface2.HeapSet, ShaderInterface2.BuffersBinding) => ResourceType.StorageBuffer,
                (ShaderInterface2.HeapSet, ShaderInterface2.CombinedBinding) => ResourceType.SampledImage, // M23b B0a: combined image samplers
                (ShaderInterface2.FrameSet, 0) => ResourceType.UniformBuffer,
                (ShaderInterface2.RecordSet, 0) => ResourceType.UniformBuffer, // M23b B0a: the draw record
                _ => (ResourceType?)null,
            };
            if (expected == b.Kind) continue;
            return b.Kind == ResourceType.SampledImage
                ? $"the {stage} stage declares the sampler '{b.Name}'; v2 programs read textures through the heap (yetiSample with indices from push constants)."
                : $"the {stage} stage declares '{b.Name}' ({b.Kind}) at set {b.Set} binding {b.Binding}; v2 programs use only yeti.glsl's heap (set 0), frame constants (set 1) and draw record (set 2).";
        }
        if (info.PushConstantBytes > PushConstants.Bytes)
            return $"the {stage} stage declares {info.PushConstantBytes} bytes of push constants; contract v2 has {PushConstants.Bytes}.";
        return null;
    }

    private static Sdl3CompiledStage Stage(uint[] words) => new(MemoryMarshal.AsBytes(words.AsSpan()).ToArray(), [], 0);

    private static GL.Shader? Parse(string text, GL.ShaderStage stage, out string error)
    {
        var shader = new GL.Shader(new GL.CompilationInput
        {
            language = GL.SourceType.GLSL,
            stage = stage,
            client = GL.ClientType.Vulkan,
            clientVersion = GL.TargetClientVersion.Vulkan_1_3,
            targetLanguage = GL.TargetLanguage.SPV,
            targetLanguageVersion = GL.TargetLanguageVersion.SPV_1_6,
            code = text,
            defaultVersion = 460,
            defaultProfile = GL.ShaderProfile.None,
            messages = Messages,
            resourceLimits = GL.ResourceLimits.DefaultResource,
        });
        shader.SetOptions(GL.ShaderOptions.AutoMapLocations);
        if (shader.Preprocess() && shader.Parse())
        {
            error = "";
            return shader;
        }
        error = Log(shader.GetInfoLog(), shader.GetDebugLog());
        shader.Dispose();
        return null;
    }

    private static string Log(string? info, string? debug) => ((info ?? "") + (string.IsNullOrWhiteSpace(debug) ? "" : "\n" + debug)).Trim();

    private static Sdl3ShaderResult Fail(string log) => new(null, log, Sdl3ShaderOrigin.Failed);

    private static Sdl3ComputeResult FailCompute(string log) => new(null, log, Sdl3ShaderOrigin.Failed);
}

/// <summary>A compiled mesh-shader program (M23 A7): SPIR-V 1.6 of the task stage (or null), the mesh stage and the fragment stage.</summary>
internal sealed record NativeMeshProgram(byte[]? Task, byte[] Mesh, byte[] Fragment);

/// <summary>The outcome of <see cref="NativeShaderCompiler.CompileMesh"/>: the program, or null with the log.</summary>
internal readonly record struct NativeMeshResult(NativeMeshProgram? Program, string Log, Sdl3ShaderOrigin Origin)
{
    /// <summary>Whether it compiled.</summary>
    public bool Ok => Program != null;
}
