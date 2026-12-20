// =====================================================================================================================
// README: SPIR-V to MSL for SDL's Metal driver (M21 MO1, D-075; docs/design/shipping-essentials.md 6.1)
// =====================================================================================================================
//
// Input: a program Sdl3ShaderCompiler compiled to SPIR-V (SDL's Vulkan layout patched in: vertex samplers set 0, vertex
// block set 1, fragment samplers set 2, fragment block set 3; sampler bindings = slots, block binding 0). Output: the
// same program as MSL source, with the same slot tables, uniform byte counts and reflection, so the device binds it
// exactly as it binds SPIR-V.
//
// SDL's Metal rules (SDL_CreateGPUShader; SDL_gpu_metal.m in release-3.4.20), per stage:
//   [[texture(i)]], [[sampler(i)]]   sampler slot i: SDL_Bind{Vertex,Fragment}Samplers binds slot i's texture at texture
//                                    index i and its sampler at sampler index i (setFragmentTextures withRange 0..n)
//   [[buffer(i)]]                    uniform slot i (setFragmentBuffer atIndex:i); the engine uses slot 0 only
//   [[buffer(14 + s)]]               vertex buffer slot s (METAL_FIRST_VERTEX_BUFFER_SLOT); never written by us: the
//                                    vertex inputs use [[stage_in]] and [[attribute(location)]], and the pipeline's
//                                    vertex descriptor places them
// SPIRV-Cross gets those indices explicitly (spvc_compiler_msl_add_resource_binding), never automatic ones.
//
// Aliasing: Vulkan lets several samplers share one binding (the terrain's layer normal maps alias layer albedos 4..7:
// 17 samplers on 13 fragment slots). Metal function arguments need distinct indices, so before translating, every load
// of an aliasing sampler variable is pointed at the first variable on its binding (they read the same unit, so this
// changes nothing), and the alias drops out of the entry point.
//
// Options: MSL 2.1 for macOS (Metal on macOS 10.14+, which SDL requires anyway; SDL compiles the source with the OS's
// default language version, which is newer). Base vertex and base instance keep their Vulkan meaning
// ([[base_vertex]]/[[base_instance]]); the device draws with first instance 0 anyway. gl_PointSize stays: SDL draws
// point lists with it. Conventions need nothing here: SDL presents the same NDC (Y up, depth 0..1), framebuffer and
// texture origins (top left) on Metal as on Vulkan, so D-074's GL layout (negated clip Y, inverted front face, flipped
// blit) carries over as is; no flip_vert_y.
//
// Seed: none for MSL. The embedded seed stays SPIR-V; on Metal, a seeded program is translated here at load (about a
// millisecond per stage) and the MSL goes to the disk cache under its own key. Metal itself compiles the source when
// SDL creates the shader, so an MSL seed would save only this translation, and a metallib seed would need Xcode
// wherever the seed is built (Windows and Linux CI can't).
// =====================================================================================================================

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Vortice.SPIRV;
using Vortice.SpirvCross;
using static Vortice.SpirvCross.SpirvCrossApi;

namespace Yeti.Backend.Sdl3;

/// <summary>Translates SDL3 SPIR-V programs to MSL for SDL's Metal driver (see the README at the top of this file).</summary>
internal static unsafe class Sdl3MslTranslator
{
    /// <summary>The MSL version asked of SPIRV-Cross: 2.1 (<c>make_msl_version(2, 1)</c>).</summary>
    public const uint MslVersion = 20100;

    /// <summary>The translation's options, as they enter the MSL cache key.</summary>
    public const string Options = "msl2.1;macos;sdl3-metal-indices;dealias-samplers";

    /// <summary>The entry point SPIRV-Cross gives <c>main</c> (MSL reserves the name).</summary>
    public const string EntryPoint = "main0";

    private const uint OpFunctionCall = 57, OpLoad = 61, OpAccessChain = 65, OpInBoundsAccessChain = 66, OpCopyObject = 83, OpDecorate = 71, OpVariable = 59;

    /// <summary>Translates both stages of <paramref name="program"/> (SPIR-V) to MSL.</summary>
    /// <exception cref="InvalidDataException">SPIRV-Cross rejects a stage, or the result breaks SDL's binding rules.</exception>
    public static Sdl3CompiledProgram Translate(Sdl3CompiledProgram program)
    {
        if (program.Target != Sdl3ShaderTarget.Spirv) throw new ArgumentException("Only SPIR-V programs translate to MSL.", nameof(program));
        var vertex = TranslateStage(program.Vertex, SpvExecutionModel.Vertex, Sdl3ShaderCompiler.VertexSamplerSet, Sdl3ShaderCompiler.VertexUniformSet);
        var fragment = TranslateStage(program.Fragment, SpvExecutionModel.Fragment, Sdl3ShaderCompiler.FragmentSamplerSet, Sdl3ShaderCompiler.FragmentUniformSet);
        var msl = new Sdl3CompiledProgram(vertex, fragment, program.Reflection, Sdl3ShaderTarget.Msl);
        var problems = CheckIndices(msl);
        if (problems.Count > 0) throw new InvalidDataException(string.Join("; ", problems));
        return msl;
    }

    private static readonly Regex Index = new(@"\[\[(texture|sampler|buffer)\((\d+)\)\]\]", RegexOptions.CultureInvariant);

    /// <summary>
    /// How an MSL program breaks SDL's Metal argument rules (the README), one line each; empty when it doesn't. Per stage:
    /// the <c>[[texture(i)]]</c> and <c>[[sampler(i)]]</c> indices are exactly 0..n-1 for its n sampler slots, each
    /// once; <c>[[buffer(0)]]</c> appears once if it reads uniforms and no other buffer index appears (vertex buffers
    /// are SDL's, from 14, through <c>[[stage_in]]</c>); the entry point is a <c>vertex</c>/<c>fragment</c> function.
    /// </summary>
    public static List<string> CheckIndices(Sdl3CompiledProgram program)
    {
        var problems = new List<string>();
        foreach (var (name, stage, kind) in (ReadOnlySpan<(string, Sdl3CompiledStage, string)>)[("vertex", program.Vertex, "vertex"), ("fragment", program.Fragment, "fragment")])
        {
            var text = Encoding.UTF8.GetString(stage.Code);
            var found = new Dictionary<string, List<int>>(StringComparer.Ordinal) { ["texture"] = [], ["sampler"] = [], ["buffer"] = [] };
            foreach (Match m in Index.Matches(text)) found[m.Groups[1].Value].Add(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            var slots = Enumerable.Range(0, stage.NumSamplers).ToList();
            foreach (var table in (ReadOnlySpan<string>)["texture", "sampler"])
            {
                var indices = found[table].Order().ToList();
                if (!indices.SequenceEqual(slots))
                    problems.Add($"{name}: [[{table}]] indices are ({string.Join(", ", indices)}), SDL binds ({string.Join(", ", slots)})");
            }
            var buffers = found["buffer"];
            if (!buffers.SequenceEqual(stage.NumUniformBuffers > 0 ? [0] : []))
                problems.Add($"{name}: [[buffer]] indices are ({string.Join(", ", buffers)}), SDL binds ({(stage.NumUniformBuffers > 0 ? "0" : "")})");
            if (!text.Contains(kind + " ", StringComparison.Ordinal) || !text.Contains(" " + stage.EntryPoint + "(", StringComparison.Ordinal))
                problems.Add($"{name}: no {kind} function '{stage.EntryPoint}'");
        }
        return problems;
    }

    /// <summary>
    /// Whether <paramref name="code"/> plausibly is MSL source with <paramref name="entryPoint"/> (a cache read check:
    /// UTF-8, the Metal standard library header, the entry point declared).
    /// </summary>
    public static bool LooksLikeMsl(byte[] code, string entryPoint)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(code);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        return text.Contains("#include <metal_stdlib>", StringComparison.Ordinal) && text.Contains(" " + entryPoint + "(", StringComparison.Ordinal);
    }

    private static Sdl3CompiledStage TranslateStage(Sdl3CompiledStage stage, SpvExecutionModel model, int samplerSet, int uniformSet)
    {
        if (stage.Code.Length % 4 != 0) throw new InvalidDataException("The SPIR-V isn't whole words.");
        var words = MemoryMarshal.Cast<byte, uint>(stage.Code).ToArray();
        Dealias(words, samplerSet);

        spvc_context context;
        Check(spvc_context_create(&context), "create a context");
        try
        {
            spvc_parsed_ir ir;
            fixed (uint* p = words)
                Check(spvc_context_parse_spirv(context, p, (nuint)words.Length, &ir), "parse the SPIR-V", context);
            spvc_compiler compiler;
            Check(spvc_context_create_compiler(context, Vortice.SpirvCross.Backend.MSL, ir, CaptureMode.TakeOwnership, &compiler), "create an MSL compiler", context);
            spvc_compiler_options options;
            Check(spvc_compiler_create_compiler_options(compiler, &options), "create options", context);
            Check(spvc_compiler_options_set_uint(options, CompilerOption.MSLVersion, MslVersion), "set the MSL version", context);
            Check(spvc_compiler_options_set_uint(options, CompilerOption.MSLPlatform, (uint)MSLPlatform.MACOS), "set the platform", context);
            Check(spvc_compiler_install_compiler_options(compiler, options), "install the options", context);

            // SDL's argument indices (the README): sampler slot i is texture i and sampler i; the block is buffer 0.
            for (var slot = 0; slot < stage.NumSamplers; slot++)
                Bind(compiler, context, model, samplerSet, slot, buffer: 0, texture: (uint)slot, sampler: (uint)slot);
            if (stage.NumUniformBuffers > 0) Bind(compiler, context, model, uniformSet, 0, buffer: 0, texture: 0, sampler: 0);

            Check(spvc_compiler_compile(compiler, out var source), "translate to MSL", context);
            if (string.IsNullOrEmpty(source)) throw new InvalidDataException($"SPIRV-Cross produced no MSL for the {model} stage.");
            for (var slot = 0; slot < stage.NumSamplers; slot++)
                if (!spvc_compiler_msl_is_resource_used(compiler, model, (uint)samplerSet, (uint)slot))
                    throw new InvalidDataException($"The MSL {model} stage doesn't use sampler slot {slot}, which SDL will bind.");
            string? entry;
            fixed (byte* main = "main\0"u8)
                entry = Marshal.PtrToStringUTF8((nint)spvc_compiler_get_cleansed_entry_point_name(compiler, main, model));
            return new Sdl3CompiledStage(Encoding.UTF8.GetBytes(source), stage.SamplerUnits, stage.UniformBytes, string.IsNullOrEmpty(entry) ? EntryPoint : entry);
        }
        finally
        {
            spvc_context_destroy(context);
        }
    }

    private static void Bind(spvc_compiler compiler, spvc_context context, SpvExecutionModel model, int set, int binding, uint buffer, uint texture, uint sampler)
    {
        spvc_msl_resource_binding b;
        spvc_msl_resource_binding_init(&b);
        b.stage = model;
        b.desc_set = (uint)set;
        b.binding = (uint)binding;
        b.msl_buffer = buffer;
        b.msl_texture = texture;
        b.msl_sampler = sampler;
        Check(spvc_compiler_msl_add_resource_binding(compiler, &b), $"bind set {set} binding {binding}", context);
    }

    /// <summary>
    /// Points every use of a sampler variable that shares its binding with an earlier one at that earlier variable (the
    /// README's aliasing): loads, access chains, copies and function-call arguments. The variables must have the same type.
    /// </summary>
    private static void Dealias(uint[] words, int samplerSet)
    {
        // Each variable's set and binding, from its decorations.
        var sets = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var types = new Dictionary<uint, uint>();
        for (var at = 5; at < words.Length;)
        {
            var count = (int)(words[at] >> 16);
            var op = words[at] & 0xFFFF;
            if (count == 0 || at + count > words.Length) throw new InvalidDataException("Malformed SPIR-V.");
            if (op == OpDecorate && count >= 4)
            {
                if (words[at + 2] == (uint)SpvDecoration.DescriptorSet) sets[words[at + 1]] = words[at + 3];
                else if (words[at + 2] == (uint)SpvDecoration.Binding) bindings[words[at + 1]] = words[at + 3];
            }
            else if (op == OpVariable && count >= 4)
                types[words[at + 2]] = words[at + 1];
            at += count;
        }

        var primary = new Dictionary<uint, uint>(); // binding -> first variable on it
        var alias = new Dictionary<uint, uint>();   // aliasing variable -> primary
        foreach (var (id, binding) in bindings.OrderBy(b => b.Key))
        {
            if (!sets.TryGetValue(id, out var set) || set != (uint)samplerSet) continue;
            if (!primary.TryAdd(binding, id))
            {
                var first = primary[binding];
                if (types.GetValueOrDefault(first) != types.GetValueOrDefault(id))
                    throw new InvalidDataException($"Two samplers of different types share binding {binding}.");
                alias[id] = first;
            }
        }
        if (alias.Count == 0) return;

        for (var at = 5; at < words.Length;)
        {
            var count = (int)(words[at] >> 16);
            var op = words[at] & 0xFFFF;
            switch (op)
            {
                case OpLoad or OpAccessChain or OpInBoundsAccessChain or OpCopyObject when count >= 4:
                    Replace(words, at + 3, alias);
                    break;
                case OpFunctionCall:
                    for (var i = 4; i < count; i++) Replace(words, at + i, alias);
                    break;
            }
            at += count;
        }
    }

    private static void Replace(uint[] words, int at, Dictionary<uint, uint> alias)
    {
        if (alias.TryGetValue(words[at], out var to)) words[at] = to;
    }

    private static void Check(Result result, string what, spvc_context context = default)
    {
        if (result == Result.Success) return;
        var detail = context.IsNull ? "" : ": " + spvc_context_get_last_error_string(context);
        throw new InvalidDataException($"SPIRV-Cross couldn't {what} for MSL ({result}){detail}");
    }
}
