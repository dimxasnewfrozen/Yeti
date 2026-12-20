// =====================================================================================================================
// README: the SDL3 shader toolchain (M20 S1, D-074; docs/design/sdl3-backend.md 3, 2.6, 2.7)
// =====================================================================================================================
//
// Input:  a ShaderDesc whose two sources are ShaderPreprocessor.Prepare's output for GpuConventions.Sdl3 (what
//         GpuProgram.Compile hands IGpuDevice.CreateShader). Output: an Sdl3CompiledProgram, or a log.
//
// Use from the device (G1):
//
//     var compiler = new Sdl3ShaderCompiler(new Sdl3ShaderCache(Sdl3ShaderCache.DefaultDirectory(appName)));
//     var result = compiler.Compile(desc);                  // seed, then disk cache, then glslang (and stored)
//     if (!result.Ok) return new ShaderResult(default, null, result.Log);
//     var p = result.Program!;
//     // per stage (p.Vertex, p.Fragment): SDL_CreateGPUShader with
//     //     code = stage.Code, format SPIRV or MSL (p.Target), entrypoint stage.EntryPoint ("main" / "main0"),
//     //     num_samplers = stage.NumSamplers, num_uniform_buffers = stage.NumUniformBuffers (others 0)
//     // keep p.Reflection (CreateShader's ShaderResult.Reflection, Reflect(shader)), and per stage
//     //     stage.SamplerUnits   slot -> logical unit: at draw, bind units[SamplerUnits[i]] at slot i
//     //                          (SDL_BindGPUVertexSamplers / SDL_BindGPUFragmentSamplers, first slot 0)
//     //     stage.UniformBytes   push block[0..UniformBytes] to slot 0 (SDL_PushGPU{Vertex,Fragment}UniformData)
//
// What Compile does, in order:
//   1. Sdl3ShaderRewrites: uvec4 bone-index input with a widening macro (UByte4/UShort4 streams), sampler arrays
//      split into name_0..name_{n-1} (constant indices only), gl_PointSize = 1.0 in the vertex wrapper.
//   2. glslang (Glslang.NET): GLSL 330 as Vulkan 1.0 / SPIR-V 1.0 with VulkanRulesRelaxed | AutoMapBindings |
//      AutoMapLocations, messages SpvRules | VulkanRules, the default uniform block at set 1 binding 0; both stages
//      linked in one program, then MapIO, so loose uniforms merge into one std140 block with the same offsets in both
//      stages and varyings get matching locations by name. SPIR-V per stage with the optimizer on.
//   3. SPIRV-Cross (SpirvReflector): the block (members, offsets, strides, size, the active range per stage), the
//      samplers and the stage inputs.
//   4. Checks: the block is identical in both stages; each stage reads at most MaxStageUniformBytes of it (4 KB, the
//      range SDL 3.4 binds every uniform descriptor with); every sampler reads a unit 0..15.
//   5. Units and slots: ShaderReflection.FromLayout assigns units by name (TextureUnits), as on GL. Per stage, the
//      distinct units its samplers read, ascending, are its slots; samplers sharing a unit alias one binding
//      (terrain: 17 samplers, 13 fragment slots).
//   6. SPIR-V patched in place to SDL's layout: vertex samplers set 0, block set 1; fragment samplers set 2,
//      block set 3; bindings = slots, block binding 0.
//
// Targets (M21 MO1): the compiler makes SPIR-V for SDL's Vulkan driver, or, with Sdl3ShaderTarget.Msl, translates that
// SPIR-V to MSL for SDL's Metal driver (Sdl3MslTranslator: same slots, SDL's Metal argument indices, entry main0).
//
// Caching (Sdl3ShaderCache): key = SHA-256 of (the target language and its options; the two sources, which carry the
// defines; the compiler options; the Glslang.NET and Vortice.SpirvCross versions; ShaderAbi). Lookups go to the
// embedded seed of the engine's default programs (Sdl3ShaderSeed, built by tools/sdl3-shader-seed; SPIR-V only), then
// to the per-user directory. For MSL, a miss translates the seed's SPIR-V when it has the program (else compiles it)
// and stores the MSL under the MSL key. Any read error is a miss. Bump ShaderAbi whenever these rules or the rewrites
// change, then re-run the seed tool.
// =====================================================================================================================

using System.Runtime.InteropServices;
using System.Text;
using GL = Glslang.NET;

namespace Yeti.Backend.Sdl3;

/// <summary>Where a compiled program came from.</summary>
internal enum Sdl3ShaderOrigin
{
    /// <summary>It failed to compile.</summary>
    Failed,

    /// <summary>glslang compiled it now.</summary>
    Compiled,

    /// <summary>The embedded seed of the engine's default programs.</summary>
    Seed,

    /// <summary>The per-user disk cache.</summary>
    Disk,
}

/// <summary>The outcome of <see cref="Sdl3ShaderCompiler.Compile"/>.</summary>
/// <param name="Program">The program; null when it failed.</param>
/// <param name="Log">The error (glslang's log or the toolchain's rule), empty on success.</param>
/// <param name="Origin">Where the program came from.</param>
internal readonly record struct Sdl3ShaderResult(Sdl3CompiledProgram? Program, string Log, Sdl3ShaderOrigin Origin)
{
    /// <summary>Whether it compiled.</summary>
    public bool Ok => Program != null;
}

/// <summary>
/// Compiles a preprocessed GLSL 330 program into SPIR-V for SDL_gpu, or into MSL through SPIR-V (see the README at the
/// top of this file). One instance per device; not thread-safe (call it where the device creates shaders).
/// </summary>
internal sealed class Sdl3ShaderCompiler(Sdl3ShaderCache? cache = null, Sdl3ShaderTarget target = Sdl3ShaderTarget.Spirv)
{
    /// <summary>
    /// The version of the toolchain's own rules (rewrites, options, patching, the value format). Part of every cache
    /// key: bump it whenever compiled output would change, then re-run <c>tools/sdl3-shader-seed</c>.
    /// </summary>
    public const int ShaderAbi = 3; // 3: the value format carries the target and entry points (M21 MO1)

    /// <summary>
    /// The most uniform bytes one stage may read, from the start of the program's block: 4,096. SDL 3.4's Vulkan backend
    /// binds every uniform descriptor with this range (<c>MAX_UBO_SECTION_SIZE</c>, SDL_gpu_vulkan.c in release-3.4.20,
    /// written as each descriptor's <c>range</c>), so a read past it is outside the bound buffer: undefined, even where
    /// a driver doesn't enforce it. Every <c>Lighting</c> configuration the engine accepts keeps lit within it (its
    /// light arrays are capped at <c>Lighting.LightUniformBudget</c>).
    /// </summary>
    public const int MaxStageUniformBytes = 4096;

    /// <summary>SDL's sampler slots per stage (<c>MAX_TEXTURE_SAMPLERS_PER_STAGE</c>).</summary>
    public const int MaxSamplersPerStage = 16;

    /// <summary>SDL's SPIR-V descriptor sets: vertex samplers, vertex uniforms, fragment samplers, fragment uniforms.</summary>
    public const int VertexSamplerSet = 0, VertexUniformSet = 1, FragmentSamplerSet = 2, FragmentUniformSet = 3;

    /// <summary>The compiler options, as they enter the cache key.</summary>
    public const string Options = "glsl330;vulkan1.0;spv1.0;VulkanRulesRelaxed|AutoMapBindings|AutoMapLocations;SpvRules|VulkanRules;ubo=1/0;link+MapIO;opt";

    private const GL.MessageType Messages = GL.MessageType.SpvRules | GL.MessageType.VulkanRules;

    /// <summary>The versions of the native toolchain and of these rules, as they enter the cache key.</summary>
    public static string CompilerVersion { get; } =
        $"Glslang.NET {typeof(GL.Program).Assembly.GetName().Version}; Vortice.SpirvCross {typeof(Vortice.SpirvCross.SpirvCrossApi).Assembly.GetName().Version}; abi {ShaderAbi}";

    /// <summary>The cache in use, if any.</summary>
    public Sdl3ShaderCache? Cache { get; } = cache;

    /// <summary>The language this compiler produces: what the device's SDL driver takes.</summary>
    public Sdl3ShaderTarget Target { get; } = target;

    /// <summary>
    /// Compiles <paramref name="desc"/>: from the seed or the disk cache when they have it, else with glslang (and the
    /// result goes to the disk cache). For MSL, a seeded program is translated from the seed's SPIR-V.
    /// </summary>
    public Sdl3ShaderResult Compile(in ShaderDesc desc)
    {
        if (Cache == null) return CompileUncached(desc, Target);
        var key = Sdl3ShaderCache.Key(desc, Target);
        if (Cache.TryGet(key, out var cached, out var origin) && cached.Target == Target) return new Sdl3ShaderResult(cached, "", origin);
        var result = Target == Sdl3ShaderTarget.Spirv ? CompileUncached(desc) : FromSpirv(desc);
        if (result.Program != null) Cache.Put(key, result.Program);
        return result;
    }

    /// <summary>MSL for <paramref name="desc"/>: the seed's SPIR-V translated when it has the program, else compiled and translated.</summary>
    private Sdl3ShaderResult FromSpirv(in ShaderDesc desc)
    {
        if (Cache?.Seed != null && Cache.Seed.TryGet(Sdl3ShaderCache.Key(desc, Sdl3ShaderTarget.Spirv), out var seeded))
        {
            var translated = ToMsl(desc.Name ?? "shader", seeded);
            return translated.Ok ? translated with { Origin = Sdl3ShaderOrigin.Seed } : translated;
        }
        return CompileUncached(desc, Sdl3ShaderTarget.Msl);
    }

    /// <summary>
    /// Deletes <paramref name="desc"/>'s disk-cache entry and compiles it again (storing the result): for an entry that
    /// read back fine but SDL rejected.
    /// </summary>
    public Sdl3ShaderResult Recompile(in ShaderDesc desc)
    {
        if (Cache == null) return CompileUncached(desc, Target);
        var key = Sdl3ShaderCache.Key(desc, Target);
        Cache.Remove(key);
        var result = CompileUncached(desc, Target);
        if (result.Program != null) Cache.Put(key, result.Program);
        return result;
    }

    /// <summary>Compiles <paramref name="desc"/> with glslang for <paramref name="target"/>, without any cache.</summary>
    public static Sdl3ShaderResult CompileUncached(in ShaderDesc desc, Sdl3ShaderTarget target)
    {
        var result = CompileUncached(desc);
        return target == Sdl3ShaderTarget.Spirv || !result.Ok ? result : ToMsl(desc.Name ?? "shader", result.Program!);
    }

    /// <summary>Translates a compiled SPIR-V program to MSL (<see cref="Sdl3MslTranslator"/>), keeping its origin.</summary>
    private static Sdl3ShaderResult ToMsl(string name, Sdl3CompiledProgram spirv)
    {
        try
        {
            return new Sdl3ShaderResult(Sdl3MslTranslator.Translate(spirv), "", Sdl3ShaderOrigin.Compiled);
        }
        catch (InvalidDataException e)
        {
            return Fail($"{name}: MSL: {e.Message}");
        }
    }

    /// <summary>Compiles <paramref name="desc"/> with glslang to SPIR-V, without any cache.</summary>
    public static Sdl3ShaderResult CompileUncached(in ShaderDesc desc)
    {
        var name = desc.Name ?? "shader";
        if (string.IsNullOrWhiteSpace(desc.VertexSource) || string.IsNullOrWhiteSpace(desc.FragmentSource))
            return Fail($"{name}: a stage has no source.");

        var arrays = new List<(string Name, int Count)>();
        var vertexText = Sdl3ShaderRewrites.Apply(desc.VertexSource, ShaderStage.Vertex, arrays, out var error);
        if (vertexText == null) return Fail($"{name}: vertex stage: {error}");
        var fragmentText = Sdl3ShaderRewrites.Apply(desc.FragmentSource, ShaderStage.Fragment, arrays, out error);
        if (fragmentText == null) return Fail($"{name}: fragment stage: {error}");

        if (!Glslang(vertexText, fragmentText, out var vertexWords, out var fragmentWords, out error)) return Fail($"{name}: {error}");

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
        return Assemble(name, vertex, fragment, vertexWords, fragmentWords, arrays);
    }

    /// <summary>Links both stages in one glslang program and generates SPIR-V for each.</summary>
    private static bool Glslang(string vertex, string fragment, out uint[] vertexWords, out uint[] fragmentWords, out string error)
    {
        vertexWords = fragmentWords = [];
        using var vs = Parse(vertex, GL.ShaderStage.Vertex, out var vsError);
        if (vs == null)
        {
            error = "vertex stage: " + vsError;
            return false;
        }
        using var fs = Parse(fragment, GL.ShaderStage.Fragment, out var fsError);
        if (fs == null)
        {
            error = "fragment stage: " + fsError;
            return false;
        }
        using var program = new GL.Program();
        program.AddShader(vs);
        program.AddShader(fs);
        if (!program.Link(Messages))
        {
            error = "link: " + Log(program.GetInfoLog(), program.GetDebugLog());
            return false;
        }
        // The GLSL I/O mapper (glslang_program_map_io_with_resolver): it matches varyings across the linked stages by
        // name. The plain MapIO() maps each stage on its own, in declaration order.
        using var mapper = new GL.Mapper();
        using var resolver = new GL.Resolver(program, GL.ShaderStage.Vertex);
        if (!program.MapIO(mapper, resolver))
        {
            error = "I/O mapping: " + Log(program.GetInfoLog(), program.GetDebugLog());
            return false;
        }
        var options = new GL.SPIRVOptions { disableOptimizer = false, optimizeSize = false, generateDebugInfo = false, stripDebugInfo = false };
        if (!program.GenerateSPIRV(out vertexWords, GL.ShaderStage.Vertex, options) || !program.GenerateSPIRV(out fragmentWords, GL.ShaderStage.Fragment, options)
            || vertexWords.Length == 0 || fragmentWords.Length == 0)
        {
            error = "SPIR-V generation: " + program.GetSPIRVMessages();
            return false;
        }
        error = "";
        return true;
    }

    private static GL.Shader? Parse(string text, GL.ShaderStage stage, out string error)
    {
        var shader = new GL.Shader(new GL.CompilationInput
        {
            language = GL.SourceType.GLSL,
            stage = stage,
            client = GL.ClientType.Vulkan,
            clientVersion = GL.TargetClientVersion.Vulkan_1_0,
            targetLanguage = GL.TargetLanguage.SPV,
            targetLanguageVersion = GL.TargetLanguageVersion.SPV_1_0,
            code = text,
            defaultVersion = 330,
            defaultProfile = GL.ShaderProfile.None,
            messages = Messages,
            resourceLimits = GL.ResourceLimits.DefaultResource,
        });
        shader.SetOptions(GL.ShaderOptions.VulkanRulesRelaxed | GL.ShaderOptions.AutoMapBindings | GL.ShaderOptions.AutoMapLocations);
        shader.SetDefaultUniformBlockSetAndBinding(VertexUniformSet, 0); // one value for both stages, or the link fails; the fragment set is patched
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

    /// <summary>Merges the two stages' reflection, applies the limits, assigns units and slots and patches the SPIR-V.</summary>
    private static Sdl3ShaderResult Assemble(string name, SpirvStageInfo vertex, SpirvStageInfo fragment, uint[] vertexWords, uint[] fragmentWords,
        List<(string Name, int Count)> arrays)
    {
        foreach (var (stage, info) in (ReadOnlySpan<(string, SpirvStageInfo)>)[("vertex", vertex), ("fragment", fragment)])
        {
            if (info.BlockCount > 1)
                return Fail($"{name}: the {stage} stage has {info.BlockCount} uniform blocks; the SDL3 backend supports loose uniforms only (one block per program).");
            if (info.UnsupportedResources.Count > 0)
                return Fail($"{name}: the {stage} stage declares resources SDL3 programs can't use: {string.Join(", ", info.UnsupportedResources)}.");
        }

        // One block, shared: every member both stages declare must sit at the same offset with the same layout.
        var members = new List<UniformMember>(vertex.Members);
        var byName = new Dictionary<string, UniformMember>(StringComparer.Ordinal);
        foreach (var m in vertex.Members) byName[m.Name] = m;
        foreach (var m in fragment.Members)
        {
            if (!byName.TryGetValue(m.Name, out var other))
            {
                members.Add(m);
                byName[m.Name] = m;
            }
            else if (other != m)
                return Fail($"{name}: the uniform '{m.Name}' has a different layout in the two stages ({other} vs {m}); the stages must share one block.");
        }
        var blockSize = Math.Max(vertex.BlockSize, fragment.BlockSize);
        foreach (var (info, stage) in (ReadOnlySpan<(SpirvStageInfo, string)>)[(vertex, "vertex"), (fragment, "fragment")])
            if (info.ActiveBytes > MaxStageUniformBytes)
                return Fail($"{name}: the {stage} stage reads {info.ActiveBytes:N0} bytes of uniforms, more than the {MaxStageUniformBytes:N0} bytes "
                    + "the SDL3 backend can bind for one stage (SDL 3.4 binds 4 KB of uniforms per draw). For a 3D surface shader, lower the Lighting "
                    + "light limits (MaxPointLights, MaxSpotLights, MaxDirectionalLights, MaxShadowedSpotLights, MaxShadowedPointLights); otherwise "
                    + "shrink the shader's uniform arrays or move data into a texture.");

        // Samplers, program-wide, in declaration order (vertex first), split arrays as their original array.
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (array, count) in arrays) counts[array] = count;
        var samplers = new List<(string Name, int Count)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var info in (ReadOnlySpan<SpirvStageInfo>)[vertex, fragment])
            foreach (var s in info.Samplers)
            {
                var (baseName, _) = SplitElement(s.Name, counts);
                if (seen.Add(baseName)) samplers.Add((baseName, counts.GetValueOrDefault(baseName, 1)));
            }

        var inputs = new List<VertexInput>(vertex.Inputs.Count);
        foreach (var i in vertex.Inputs) inputs.Add(new VertexInput(Sdl3ShaderRewrites.InputName(i.Name), i.Location));

        ShaderReflection reflection;
        try
        {
            reflection = ShaderReflection.FromLayout(members, blockSize, samplers, inputs);
        }
        catch (ArgumentException e)
        {
            return Fail($"{name}: {e.Message}");
        }

        var vertexStage = Stage(name, "vertex", vertex, vertexWords, reflection, counts, VertexSamplerSet, VertexUniformSet, blockSize, out var error);
        if (vertexStage == null) return Fail(error);
        var fragmentStage = Stage(name, "fragment", fragment, fragmentWords, reflection, counts, FragmentSamplerSet, FragmentUniformSet, blockSize, out error);
        if (fragmentStage == null) return Fail(error);
        return new Sdl3ShaderResult(new Sdl3CompiledProgram(vertexStage, fragmentStage, reflection), "", Sdl3ShaderOrigin.Compiled);
    }

    /// <summary>A stage's slot table and its patched SPIR-V.</summary>
    private static Sdl3CompiledStage? Stage(string name, string stage, SpirvStageInfo info, uint[] words, ShaderReflection reflection,
        Dictionary<string, int> counts, int samplerSet, int uniformSet, int blockSize, out string error)
    {
        error = "";
        var units = new int[info.Samplers.Count];
        var distinct = new SortedSet<int>();
        for (var i = 0; i < units.Length; i++)
        {
            var (baseName, element) = SplitElement(info.Samplers[i].Name, counts);
            var unit = reflection.FindTexture(baseName);
            if (unit < 0)
            {
                error = $"{name}: the sampler '{info.Samplers[i].Name}' has no texture unit.";
                return null;
            }
            unit += element;
            if (unit >= TextureUnits.Count)
            {
                error = $"{name}: the sampler '{info.Samplers[i].Name}' needs texture unit {unit}; the units are 0..{TextureUnits.Count - 1}.";
                return null;
            }
            units[i] = unit;
            distinct.Add(unit);
        }
        if (distinct.Count > MaxSamplersPerStage)
        {
            error = $"{name}: the {stage} stage reads {distinct.Count} texture units; SDL3 allows {MaxSamplersPerStage} per stage.";
            return null;
        }
        var slots = new int[distinct.Count];
        distinct.CopyTo(slots);

        var patched = (uint[])words.Clone();
        for (var i = 0; i < units.Length; i++)
        {
            var s = info.Samplers[i];
            if (!Patch(patched, s.SetWord, (uint)samplerSet) || !Patch(patched, s.BindingWord, (uint)Array.IndexOf(slots, units[i])))
            {
                error = $"{name}: the {stage} stage's sampler '{s.Name}' has no set or binding decoration to patch.";
                return null;
            }
        }
        var uniformBytes = 0;
        if (info.BlockCount > 0)
        {
            if (!Patch(patched, info.BlockSetWord, (uint)uniformSet) || !Patch(patched, info.BlockBindingWord, 0))
            {
                error = $"{name}: the {stage} stage's uniform block has no set or binding decoration to patch.";
                return null;
            }
            if (info.ActiveBytes > 0) uniformBytes = Math.Min(UniformLayout.Align(info.ActiveBytes, 16), UniformLayout.Align(blockSize, 16));
        }
        return new Sdl3CompiledStage(MemoryMarshal.AsBytes(patched.AsSpan()).ToArray(), slots, uniformBytes);
    }

    private static bool Patch(uint[] words, int at, uint value)
    {
        if (at <= 0 || at >= words.Length) return false;
        words[at] = value;
        return true;
    }

    /// <summary>A SPIR-V sampler name's original name and element: <c>faces_3</c> of a split <c>faces[6]</c> is (faces, 3).</summary>
    private static (string Name, int Element) SplitElement(string spirvName, Dictionary<string, int> arrays)
    {
        var underscore = spirvName.LastIndexOf('_');
        if (underscore > 0 && arrays.TryGetValue(spirvName[..underscore], out var count)
            && int.TryParse(spirvName.AsSpan(underscore + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var k)
            && k < count)
            return (spirvName[..underscore], k);
        return (spirvName, 0);
    }

    private static Sdl3ShaderResult Fail(string log) => new(null, log, Sdl3ShaderOrigin.Failed);

    /// <summary>
    /// The program's text as SHA-256 input (what the cache key hashes): the target language and its options first, so
    /// a program's SPIR-V and MSL never share a key.
    /// </summary>
    internal static byte[] KeyBytes(in ShaderDesc desc, Sdl3ShaderTarget target = Sdl3ShaderTarget.Spirv) =>
        Encoding.UTF8.GetBytes("yeti-sdl3-shader\n" + TargetKey(target) + "\n" + CompilerVersion + "\n" + Options + "\n" + desc.VertexSource + "\0" + desc.FragmentSource);

    /// <summary>The target's part of the cache key.</summary>
    internal static string TargetKey(Sdl3ShaderTarget target) => target switch
    {
        Sdl3ShaderTarget.Msl => "target=msl;" + Sdl3MslTranslator.Options,
        _ => "target=spirv",
    };
}
