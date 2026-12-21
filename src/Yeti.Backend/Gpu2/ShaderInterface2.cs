using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Yeti.Backend;

/// <summary>Which compiler profile a contract v2 shader is prepared for (D-077; docs/design/native-vulkan.md D8).</summary>
internal enum ShaderTarget2
{
    /// <summary>
    /// The full tier: GLSL 460 for Vulkan 1.3 / SPIR-V 1.6, the bindless heap at set 0, the frame constants at set 1,
    /// 128 B of push constants, <c>GL_EXT_nonuniform_qualifier</c> and buffer references.
    /// </summary>
    Full,

    /// <summary>
    /// The portable tier: GLSL 330 (compute 450) for a v1 device, prepared further by <see cref="ShaderPreprocessor"/>:
    /// push and frame constants become members of the v1 uniform block, heap reads go through texture units and storage
    /// slots the adapter binds per draw (<see cref="PortableGpuDevice"/>), and v2 clip space is converted to GL's.
    /// </summary>
    Portable,
}

/// <summary>
/// A contract v2 program's sources (step A5): GLSL written against <c>yeti.glsl</c> (<see cref="ShaderInterface2"/>), with
/// no <c>#version</c> line of its own, no samplers or uniforms of its own (textures come from the heap, parameters from push
/// constants), drawn in Vulkan-native conventions (<see cref="GpuConventions2"/>).
/// </summary>
/// <param name="VertexSource">The vertex stage.</param>
/// <param name="FragmentSource">The fragment stage.</param>
/// <param name="Name">A debug label.</param>
/// <param name="Defines">Defines both stages get (<c>#define NAME VALUE</c> lines).</param>
/// <param name="Include">Resolves <c>#include "name"</c> (null: only <c>yeti.glsl</c>).</param>
/// <param name="MeshSource">
/// M23 A7: a mesh-shader program's mesh stage (<c>GL_EXT_mesh_shader</c>, full tier only): with it the program has no
/// vertex stage (<paramref name="VertexSource"/> is ignored), draws with <see cref="ICommandEncoder.DrawMeshTasks"/>, and its
/// pipelines have no vertex input.
/// </param>
/// <param name="TaskSource">M23 A7: the optional task stage before <paramref name="MeshSource"/>.</param>
internal readonly record struct ShaderDesc2(string VertexSource, string FragmentSource, string? Name = null, string Defines = "", Func<string, string?>? Include = null,
    string? MeshSource = null, string? TaskSource = null)
{
    /// <summary>Whether it is a mesh-shader program (<see cref="MeshSource"/>).</summary>
    public bool IsMesh => MeshSource != null;
}

/// <summary>A contract v2 compute shader's source (step A5), written against <c>yeti.glsl</c> like <see cref="ShaderDesc2"/>.</summary>
/// <param name="Source">The compute stage, with its <c>layout(local_size_x = N, ...) in;</c>.</param>
/// <param name="Name">A debug label.</param>
/// <param name="Defines">Defines (<c>YETI_HEAP_BUFFERS</c>: how many heap buffers the kernel writes on the portable tier).</param>
/// <param name="Include">Resolves <c>#include "name"</c>.</param>
internal readonly record struct ComputeShaderDesc2(string Source, string? Name = null, string Defines = "", Func<string, string?>? Include = null);

/// <summary>
/// The frame and view constants of contract v2's one pipeline layout (design D4: set 1, a uniform buffer with a dynamic
/// offset into the frame ring; <see cref="ICommandEncoder.SetFrameConstants"/>). The layout is <c>yeti.glsl</c>'s
/// <c>YetiFrameBlock</c> byte for byte (std140; matrices as System.Numerics stores them, so GLSL's <c>M * v</c> is
/// C#'s <c>v * M</c>). On the portable tier the same bytes become the v1 block member <c>yetiFrameWords</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FrameConstants
{
    /// <summary>The bytes the block holds.</summary>
    public const int Size = 320;

    /// <summary>World to view.</summary>
    public Matrix4x4 View;

    /// <summary>View to clip, in the device's v2 conventions (<see cref="GpuConventions2.Perspective"/>).</summary>
    public Matrix4x4 Projection;

    /// <summary><see cref="View"/> × <see cref="Projection"/>.</summary>
    public Matrix4x4 ViewProjection;

    /// <summary>The inverse of <see cref="ViewProjection"/>.</summary>
    public Matrix4x4 InverseViewProjection;

    /// <summary>The camera's world position (w unused).</summary>
    public Vector4 CameraPosition;

    /// <summary>The viewport: width, height, 1/width, 1/height.</summary>
    public Vector4 Viewport;

    /// <summary>Time in seconds, the frame's delta, the frame number, unused.</summary>
    public Vector4 Time;

    /// <summary>The depth conventions: near plane, far plane (unused with reverse-Z), 1 with reverse-Z else 0, unused.</summary>
    public Vector4 Depth;
}

/// <summary>
/// Shader interface v2 (D-077; docs/design/native-vulkan.md D4, D8; step A5): the <c>yeti.glsl</c> prelude every v2
/// program gets, generated per <see cref="ShaderTarget2"/>, and the preparation of v2 sources for each tier. The same
/// source compiles on both tiers:
/// <list type="bullet">
/// <item><b>Push constants</b> (128 B, 32 words): <c>yetiPushU32(word)</c>, <c>yetiPushF32</c>, <c>yetiPushVec4</c>
/// (4 words from a multiple of 4), <c>yetiPushAddress</c> (2 words, a buffer address). The encoder's
/// <see cref="ICommandEncoder.PushConstants"/> writes them; the full tier pushes them, the portable tier writes them into
/// the v1 block member <c>yetiPushWords</c>.</item>
/// <item><b>Frame constants</b> (<see cref="FrameConstants"/>): <c>yetiView</c>, <c>yetiProjection</c>,
/// <c>yetiViewProjection</c>, <c>yetiInverseViewProjection</c>, <c>yetiCameraPosition</c>, <c>yetiViewport</c>,
/// <c>yetiTime</c>, <c>yetiDepthParams</c>.</item>
/// <item><b>The heap:</b> <c>yetiSample(texture, sampler, uv)</c>, <c>yetiSampleLod</c>, <c>yetiTexelFetch</c>,
/// <c>yetiTextureSize</c>, <c>yetiLoad(b, word)</c>, <c>yetiLoadFloat</c>, compute's <c>yetiStore</c>; the
/// full tier also has storage images (<c>yetiImageLoad</c>/<c>yetiImageStore</c>, rgba8, plus <c>Rgba16f</c> and
/// <c>R32f</c> variants) and buffer references (<c>YETI_DEVICE_ADDRESS</c>). On the full tier the indices go through
/// <c>nonuniformEXT</c> into the runtime arrays; on the portable tier each draw's <see cref="ICommandEncoder.UseHeap"/>
/// textures are bound to <see cref="PortableTextures"/> units and buffers to storage slots, and the helpers look the index
/// up among them.</item>
/// <item><b>Conventions:</b> <c>yetiNdcToUv</c> (the texture coordinates of an image the engine rendered),
/// <c>yetiFragCoord()</c> (top-left origin), <c>yetiLinearDepth</c>, <c>YETI_REVERSE_Z</c>, <c>YETI_FAR_DEPTH</c>. A v2
/// vertex stage writes <c>gl_Position</c> in v2 clip space (Y down, depth 0..1); the portable tier converts it to GL's.</item>
/// <item><b>Tier defines:</b> <c>YETI_V2</c>, <c>YETI_FULL</c> or <c>YETI_PORTABLE</c>, <c>YETI_HEAP_IMAGES</c>,
/// <c>YETI_DEVICE_ADDRESS</c>, <c>YETI_HEAP_BUFFERS</c> (portable: the storage slots the heap buffers take).</item>
/// </list>
/// </summary>
internal static partial class ShaderInterface2
{
    /// <summary>The include name of the prelude (a source may include it; it is always there).</summary>
    public const string Include = "yeti.glsl";

    /// <summary>Push constant words (<see cref="PushConstants.Bytes"/> / 4).</summary>
    public const int PushWords = PushConstants.Bytes / 4;

    /// <summary>The texture units the portable tier binds a draw's heap textures to (0..7): at most this many per draw.</summary>
    public const int PortableTextures = 8;

    /// <summary>The storage slots the portable tier's heap buffers may take (slots 0..3).</summary>
    public const int PortableBuffers = 4;

    /// <summary>The v1 block member holding the push constants on the portable tier (<c>ivec4[8]</c>).</summary>
    public const string PushMember = "yetiPushWords";

    /// <summary>The v1 block member holding the frame constants on the portable tier (<c>vec4[20]</c>).</summary>
    public const string FrameMember = "yetiFrameWords";

    /// <summary>The v1 block member holding the heap index bound at each portable texture unit (<c>ivec4[2]</c>; -1 for none).</summary>
    public const string UnitsMember = "yetiHeapUnits";

    /// <summary>The v1 block member holding the heap index bound at each portable storage slot (<c>ivec4</c>; -1 for none).</summary>
    public const string BuffersMember = "yetiHeapBufferSlots";

    /// <summary>The v1 block member holding the pass's target size on the portable tier (<c>vec4</c>: width, height).</summary>
    public const string TargetMember = "yetiTargetSize";

    /// <summary>The sampler name of portable unit <paramref name="unit"/>.</summary>
    public static string PortableSampler(int unit) => "yetiHeapTexture" + unit.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The full tier's heap: set 0, binding 0 sampled images, 1 samplers, 2 storage images, 3 storage buffers, 4 combined
    /// image samplers (M23b B0a: <c>yetiHeapCombined</c>, a 2D texture with a sampler, <see cref="IGpuDevice2.CombinedHeapIndexOf"/>).
    /// </summary>
    public const int HeapSet = 0, TexturesBinding = 0, SamplersBinding = 1, ImagesBinding = 2, BuffersBinding = 3, CombinedBinding = 4;

    /// <summary>
    /// The combined image-sampler slots of the full tier's heap (M23b B0a): a fixed size, because the prelude declares the
    /// array sized (glslang's I/O mapping rejects an unsized array of combined samplers) and a layout binding must have at
    /// least the slots a shader declares. Every descriptor-indexing GPU allows 500,000; when they run out, new pairs read
    /// slot 0 (white).
    /// </summary>
    public const int CombinedSlots = 16384;

    /// <summary>The full tier's frame constants: set 1, binding 0.</summary>
    public const int FrameSet = 1;

    /// <summary>
    /// The full tier's draw record (M23b B0a): set 2, binding 0, a std430 uniform block at a dynamic offset into the frame
    /// ring (<see cref="ICommandEncoder.SetDrawRecord"/>), declared by the engine's generated record includes.
    /// </summary>
    public const int RecordSet = 2;

    [GeneratedRegex(@"^[ \t]*#[ \t]*version\b[^\n]*", RegexOptions.Multiline)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\bvoid\s+main\s*\(\s*(?:void\s*)?\)")]
    private static partial Regex MainRegex();

    /// <summary>
    /// Prepares one graphics stage of a v2 program for <paramref name="target"/>. Full tier: the GLSL 460 header, the stage
    /// define, <paramref name="defines"/>, the prelude, includes and vertex input locations: what the native toolchain
    /// compiles. Portable tier: the GLSL 330 header, the prelude, a <c>main</c> that converts v2 clip space to GL's, then
    /// <see cref="ShaderPreprocessor.Prepare"/> for the v1 device's <paramref name="v1"/> conventions: what its
    /// <see cref="IGpuDevice.CreateShader"/> takes.
    /// </summary>
    public static string Prepare(string source, ShaderStage stage, string defines, Func<string, string?>? include, ShaderTarget2 target, in GpuConventions v1 = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var resolve = Resolver(include);
        var body = StripVersion(source);
        if (target == ShaderTarget2.Full)
        {
            var stageDefine = stage == ShaderStage.Vertex ? "#define YETI_VERTEX 1\n" : "#define YETI_FRAGMENT 1\n";
            var text = FullHeader + RayQueryHeader(defines, fragment: stage == ShaderStage.Fragment) + stageDefine + Defines(defines) + Prelude(ShaderTarget2.Full, compute: false) + RayQueryPrelude(defines)
                + "#line 1 0\n" + body;
            text = ShaderPreprocessor.ExpandIncludes(text, resolve, lineDirectives: true);
            return stage == ShaderStage.Vertex ? ShaderPreprocessor.AssignLocations(text) : text;
        }
        var portable = "#version 330\n" + PortableDefines + Defines(defines) + Prelude(ShaderTarget2.Portable, compute: false, HeapBuffers(defines)) + "#line 1 0\n" + body;
        if (stage == ShaderStage.Vertex) portable = WrapPortableVertex(portable);
        return ShaderPreprocessor.Prepare(portable, stage, "", resolve, v1);
    }

    /// <summary>
    /// Prepares a mesh-shader program's task or mesh stage (M23 A7) for the full tier: the GLSL 460 header with
    /// <c>GL_EXT_mesh_shader</c>, <c>YETI_TASK</c> or <c>YETI_MESH</c>, <paramref name="defines"/>, the prelude (read-only
    /// storage, as graphics stages have) and the includes. The portable tier has no mesh shaders.
    /// </summary>
    public static string PrepareMesh(string source, bool task, string defines, Func<string, string?>? include)
    {
        ArgumentNullException.ThrowIfNull(source);
        var stageDefine = task ? "#define YETI_TASK 1\n" : "#define YETI_MESH 1\n";
        var text = FullHeader + "#extension GL_EXT_mesh_shader : require\n" + stageDefine + Defines(defines) + MeshPrelude()
            + "#line 1 0\n" + StripVersion(source);
        return ShaderPreprocessor.ExpandIncludes(text, Resolver(include), lineDirectives: true);
    }

    /// <summary>Prepares a v2 compute shader for <paramref name="target"/> (the portable tier through <see cref="ShaderPreprocessor.PrepareCompute"/>).</summary>
    public static string PrepareCompute(string source, string defines, Func<string, string?>? include, ShaderTarget2 target, in GpuConventions v1 = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var resolve = Resolver(include);
        var body = StripVersion(source);
        if (target == ShaderTarget2.Full)
        {
            var text = FullHeader + RayQueryHeader(defines) + "#define YETI_COMPUTE 1\n" + Defines(defines) + Prelude(ShaderTarget2.Full, compute: true)
                + RayQueryPrelude(defines) + "#line 1 0\n" + body;
            return ShaderPreprocessor.ExpandIncludes(text, resolve, lineDirectives: true);
        }
        var portable = "#version 450\n" + PortableDefines + Defines(defines) + Prelude(ShaderTarget2.Portable, compute: true, HeapBuffers(defines)) + "#line 1 0\n" + body;
        return ShaderPreprocessor.PrepareCompute(portable, "", resolve, v1);
    }

    /// <summary>The include resolver: <c>yeti.glsl</c> is the prelude itself (already there, so empty), others the caller's.</summary>
    private static Func<string, string?> Resolver(Func<string, string?>? include) => name => name == Include ? "" : include?.Invoke(name);

    /// <summary>A <c>#version</c> line in the source becomes an empty line, so the source keeps its line numbers.</summary>
    private static string StripVersion(string source) => VersionRegex().Replace(source, "", 1);

    private static string Defines(string defines) => defines.Length == 0 || defines.EndsWith('\n') ? defines : defines + "\n";

    /// <summary>
    /// Whether a full-tier program traces rays (M23b B1): its defines hold <c>#define YETI_RAY_QUERY 1</c>, which enables
    /// <c>GL_EXT_ray_query</c> and the <c>yetiPushTlas</c> helper. Needs <see cref="GpuFeatures2.RayQuery"/>; the
    /// portable tier has no ray queries.
    /// </summary>
    public static bool TracesRays(string defines) => RayQueryRegex().IsMatch(defines);

    /// <summary>
    /// The extension lines a ray-query program needs, right after the version and the interface's own extensions; a
    /// fragment stage also gets <c>GL_EXT_demote_to_helper_invocation</c> (M23b B2: <c>demote</c> and
    /// <c>helperInvocationEXT</c>, core in Vulkan 1.3), so a cut-out pixel stays in its quad for the derivatives that
    /// filter ray-traced shadows.
    /// </summary>
    private static string RayQueryHeader(string defines, bool fragment = false) => !TracesRays(defines) ? ""
        : fragment ? "#extension GL_EXT_ray_query : require\n#extension GL_EXT_demote_to_helper_invocation : require\n"
        : "#extension GL_EXT_ray_query : require\n";

    /// <summary>
    /// The ray-query helpers (M23b B1): <c>yetiPushTlas(word)</c> is the top level whose device address is in push words
    /// <c>word</c> and <c>word + 1</c> (<see cref="IGpuDevice2.DeviceAddressOf(GpuAccelerationStructure)"/>; no descriptor:
    /// the address converts to the structure, <c>OpConvertUToAccelerationStructureKHR</c>).
    /// </summary>
    private static string RayQueryPrelude(string defines) => TracesRays(defines)
        ? "#define yetiPushTlas(word) accelerationStructureEXT(yetiPushAddress(word))\n#define yetiTlas(address) accelerationStructureEXT(address)\n"
        : "";

    [GeneratedRegex(@"^[ \t]*#[ \t]*define[ \t]+YETI_RAY_QUERY\b", RegexOptions.Multiline)]
    private static partial Regex RayQueryRegex();

    [GeneratedRegex(@"^[ \t]*#[ \t]*define[ \t]+YETI_HEAP_BUFFERS[ \t]+(\d+)", RegexOptions.Multiline)]
    private static partial Regex HeapBuffersRegex();

    /// <summary>
    /// The heap buffers a portable program declares (<c>#define YETI_HEAP_BUFFERS N</c> in its defines, 0..<see cref="PortableBuffers"/>;
    /// 0 without). The declarations are generated, not left to the preprocessor, so every v1 device (and the recording
    /// device's reflection) sees exactly these storage slots.
    /// </summary>
    public static int HeapBuffers(string defines) =>
        HeapBuffersRegex().Match(defines) is { Success: true } m ? Math.Clamp(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), 0, PortableBuffers) : 0;

    private const string FullHeader = """
        #version 460
        #extension GL_EXT_nonuniform_qualifier : require
        #extension GL_EXT_samplerless_texture_functions : require
        #extension GL_EXT_buffer_reference : require
        #extension GL_EXT_buffer_reference_uvec2 : require
        #extension GL_EXT_scalar_block_layout : require
        #define YETI_V2 1
        #define YETI_FULL 1
        #define YETI_REVERSE_Z 1
        #define YETI_FAR_DEPTH 0.0
        #define YETI_HEAP_IMAGES 1
        #define YETI_DEVICE_ADDRESS 1

        """;

    private const string PortableDefines = """
        #define YETI_V2 1
        #define YETI_PORTABLE 1
        #define YETI_REVERSE_Z 0
        #define YETI_FAR_DEPTH 1.0
        #define YETI_HEAP_IMAGES 0
        #define YETI_DEVICE_ADDRESS 0

        """;

    /// <summary>
    /// The portable vertex stage: the source's <c>main</c> runs, then v2 clip space (Y down, depth 0..1) becomes GL's (Y up,
    /// depth -1..1), which the v1 device's own wrapper then converts for its backend.
    /// </summary>
    private static string WrapPortableVertex(string source)
    {
        var renamed = MainRegex().Replace(source, "void yeti_v2_main()");
        if (renamed == source) return source;
        return renamed + (renamed.EndsWith('\n') ? "" : "\n") + """
            void main()
            {
                yeti_v2_main();
                gl_Position.y = -gl_Position.y;
                gl_Position.z = 2.0 * gl_Position.z - gl_Position.w;
            }

            """;
    }

    /// <summary>
    /// <c>yeti.glsl</c> for <paramref name="target"/> (a compute stage gets writable storage); on the portable tier with
    /// <paramref name="heapBuffers"/> storage slots for heap buffers.
    /// </summary>
    public static string Prelude(ShaderTarget2 target, bool compute, int heapBuffers = 0)
    {
        var b = new StringBuilder(4096);
        b.Append("// yeti.glsl: shader interface v2 (contract v2, D-077), generated by Yeti for the ")
            .Append(target == ShaderTarget2.Full ? "full" : "portable").Append(" tier.\n");
        if (target == ShaderTarget2.Full) FullPrelude(b, compute);
        else PortablePrelude(b, compute, heapBuffers);
        b.Append(CommonPrelude);
        return b.ToString();
    }

    /// <summary>
    /// <c>yeti.glsl</c> for a task or mesh stage (M23 A7): the full tier's, without the frame block at set 1 (whose layout's
    /// stages are the vertex, fragment and compute ones; mesh programs read their per-draw data from records through the
    /// heap and push constants), so <c>yetiDepthParams</c> reads zeros there.
    /// </summary>
    private static string MeshPrelude()
    {
        var b = new StringBuilder(4096);
        b.Append("// yeti.glsl: shader interface v2 (contract v2, D-077), generated by Yeti for the full tier's task and mesh stages.\n");
        FullPrelude(b, compute: false, frameBlock: false);
        b.Append("#define yetiDepthParams vec4(0.0)\n");
        b.Append(CommonPrelude);
        return b.ToString();
    }

    private static void FullPrelude(StringBuilder b, bool compute, bool frameBlock = true)
    {
        var access = compute ? "" : "readonly ";
        b.Append("""
            layout(set = 0, binding = 0) uniform texture2D yetiHeapTextures[];
            layout(set = 0, binding = 0) uniform texture3D yetiHeapTextures3D[];
            layout(set = 0, binding = 1) uniform sampler yetiHeapSamplers[];
            layout(set = 0, binding = 4) uniform sampler2D yetiHeapCombined[16384]; // CombinedSlots (sized: glslang's I/O mapper rejects an unsized one)

            """);
        b.Append("layout(set = 0, binding = 2, rgba8) uniform ").Append(access).Append("image2D yetiHeapImages[];\n");
        b.Append("layout(set = 0, binding = 2, rgba16f) uniform ").Append(access).Append("image2D yetiHeapImagesRgba16f[];\n");
        b.Append("layout(set = 0, binding = 2, r32f) uniform ").Append(access).Append("image2D yetiHeapImagesR32f[];\n");
        b.Append("layout(set = 0, binding = 3, std430) ").Append(access).Append("buffer YetiHeapBuffer { uint words[]; } yetiHeapBuffers[];\n");
        if (frameBlock)
            b.Append("""
            layout(set = 1, binding = 0, std140) uniform YetiFrameBlock
            {
                mat4 yetiView;
                mat4 yetiProjection;
                mat4 yetiViewProjection;
                mat4 yetiInverseViewProjection;
                vec4 yetiCameraPosition;
                vec4 yetiViewport;
                vec4 yetiTime;
                vec4 yetiDepthParams;
            };

            """);
        b.Append("""
            layout(push_constant, std430) uniform YetiPushBlock { uvec4 yetiPushWords[8]; };

            vec4 yetiSample(uint t, uint s, vec2 uv) { return texture(sampler2D(yetiHeapTextures[nonuniformEXT(t)], yetiHeapSamplers[nonuniformEXT(s)]), uv); }
            vec4 yetiSampleLod(uint t, uint s, vec2 uv, float lod) { return textureLod(sampler2D(yetiHeapTextures[nonuniformEXT(t)], yetiHeapSamplers[nonuniformEXT(s)]), uv, lod); }
            vec4 yetiSample3D(uint t, uint s, vec3 uvw) { return textureLod(sampler3D(yetiHeapTextures3D[nonuniformEXT(t)], yetiHeapSamplers[nonuniformEXT(s)]), uvw, 0.0); }
            vec4 yetiTexelFetch(uint t, ivec2 texel, int lod) { return texelFetch(yetiHeapTextures[nonuniformEXT(t)], texel, lod); }
            ivec2 yetiTextureSize(uint t, int lod) { return textureSize(yetiHeapTextures[nonuniformEXT(t)], lod); }
            uint yetiLoad(uint b, uint word) { return yetiHeapBuffers[nonuniformEXT(b)].words[word]; }
            float yetiLoadFloat(uint b, uint word) { return uintBitsToFloat(yetiLoad(b, word)); }
            vec4 yetiImageLoad(uint img, ivec2 texel) { return imageLoad(yetiHeapImages[nonuniformEXT(img)], texel); }
            vec4 yetiImageLoadRgba16f(uint img, ivec2 texel) { return imageLoad(yetiHeapImagesRgba16f[nonuniformEXT(img)], texel); }
            float yetiImageLoadR32f(uint img, ivec2 texel) { return imageLoad(yetiHeapImagesR32f[nonuniformEXT(img)], texel).r; }

            """);
        if (compute)
            b.Append("""
                void yetiStore(uint b, uint word, uint value) { yetiHeapBuffers[nonuniformEXT(b)].words[word] = value; }
                uint yetiAtomicAdd(uint b, uint word, uint value) { return atomicAdd(yetiHeapBuffers[nonuniformEXT(b)].words[word], value); }
                void yetiImageStore(uint img, ivec2 texel, vec4 value) { imageStore(yetiHeapImages[nonuniformEXT(img)], texel, value); }
                void yetiImageStoreRgba16f(uint img, ivec2 texel, vec4 value) { imageStore(yetiHeapImagesRgba16f[nonuniformEXT(img)], texel, value); }
                void yetiImageStoreR32f(uint img, ivec2 texel, float value) { imageStore(yetiHeapImagesR32f[nonuniformEXT(img)], texel, vec4(value)); }

                """);
        b.Append("""
            vec2 yetiNdcToUv(vec2 ndc) { return ndc * 0.5 + 0.5; }
            #ifdef YETI_FRAGMENT
            vec4 yetiFragCoord() { return gl_FragCoord; }
            #endif

            """);
    }

    private static void PortablePrelude(StringBuilder b, bool compute, int heapBuffers)
    {
        b.Append("""
            uniform ivec4 yetiPushWords[8];
            uniform vec4 yetiFrameWords[20];
            uniform ivec4 yetiHeapUnits[2];
            uniform vec4 yetiTargetSize;
            #define yetiView mat4(yetiFrameWords[0], yetiFrameWords[1], yetiFrameWords[2], yetiFrameWords[3])
            #define yetiProjection mat4(yetiFrameWords[4], yetiFrameWords[5], yetiFrameWords[6], yetiFrameWords[7])
            #define yetiViewProjection mat4(yetiFrameWords[8], yetiFrameWords[9], yetiFrameWords[10], yetiFrameWords[11])
            #define yetiInverseViewProjection mat4(yetiFrameWords[12], yetiFrameWords[13], yetiFrameWords[14], yetiFrameWords[15])
            #define yetiCameraPosition (yetiFrameWords[16])
            #define yetiViewport (yetiFrameWords[17])
            #define yetiTime (yetiFrameWords[18])
            #define yetiDepthParams (yetiFrameWords[19])

            """);
        for (var u = 0; u < PortableTextures; u++) b.Append("uniform sampler2D ").Append(PortableSampler(u)).Append(";\n");
        // The heap's textures: the index is looked up among the draw's units (in the fragment stage the gradients are
        // taken before the branches, so a non-uniform index samples mipmaps right).
        Lookup(b, "vec4 yetiSampleLod(uint t, uint s, vec2 uv, float lod)", "textureLod({0}, uv, lod)", "vec4(0.0)");
        Lookup(b, "vec4 yetiTexelFetch(uint t, ivec2 texel, int lod)", "texelFetch({0}, texel, lod)", "vec4(0.0)");
        Lookup(b, "ivec2 yetiTextureSize(uint t, int lod)", "textureSize({0}, lod)", "ivec2(0)");
        b.Append("#ifdef YETI_FRAGMENT\nvec4 yetiSample(uint t, uint s, vec2 uv)\n{\n    vec2 dx = dFdx(uv), dy = dFdy(uv);\n    int i = int(t);\n");
        for (var u = 0; u < PortableTextures; u++)
            b.Append("    if (i == yetiHeapUnits[").Append(u >> 2).Append("][").Append(u & 3).Append("]) return textureGrad(").Append(PortableSampler(u)).Append(", uv, dx, dy);\n");
        b.Append("    return vec4(0.0);\n}\n#else\nvec4 yetiSample(uint t, uint s, vec2 uv) { return yetiSampleLod(t, s, uv, 0.0); }\n#endif\n");
        // The heap's buffers: as many storage slots as the program's YETI_HEAP_BUFFERS (generated, not left to the
        // preprocessor, so every v1 device, and the recording device's reflection, sees exactly these).
        b.Append("#ifndef YETI_HEAP_BUFFERS\n#define YETI_HEAP_BUFFERS 0\n#endif\n");
        if (heapBuffers > 0)
        {
            b.Append("uniform ivec4 yetiHeapBufferSlots;\n");
            var access = compute ? "" : "readonly ";
            for (var k = 0; k < heapBuffers; k++)
            {
                var slot = k.ToString(CultureInfo.InvariantCulture);
                b.Append("layout(std430, binding = ").Append(slot).Append(") ").Append(access).Append("buffer YetiHeapBuffer").Append(slot)
                    .Append(" { uint words[]; } yetiHeapBuffer").Append(slot).Append(";\n");
            }
            BufferLookup(b, heapBuffers, "uint yetiLoad(uint b, uint word)", "return yetiHeapBuffer{0}.words[word];", "return 0u;");
            b.Append("float yetiLoadFloat(uint b, uint word) { return uintBitsToFloat(yetiLoad(b, word)); }\n");
            if (compute)
            {
                BufferLookup(b, heapBuffers, "void yetiStore(uint b, uint word, uint value)", "{{ yetiHeapBuffer{0}.words[word] = value; return; }}", "");
                BufferLookup(b, heapBuffers, "uint yetiAtomicAdd(uint b, uint word, uint value)", "return atomicAdd(yetiHeapBuffer{0}.words[word], value);", "return 0u;");
            }
        }
        b.Append("""
            vec2 yetiNdcToUv(vec2 ndc) { return vec2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5); }
            #ifdef YETI_FRAGMENT
            vec4 yetiFragCoord() { return vec4(gl_FragCoord.x, yetiTargetSize.y - gl_FragCoord.y, gl_FragCoord.zw); }
            #endif

            """);
    }

    /// <summary>A helper that finds the texture's unit among the draw's and calls <paramref name="call"/> on its sampler.</summary>
    private static void Lookup(StringBuilder b, string signature, string call, string none)
    {
        b.Append(signature).Append("\n{\n    int i = int(t);\n");
        for (var u = 0; u < PortableTextures; u++)
            b.Append("    if (i == yetiHeapUnits[").Append(u >> 2).Append("][").Append(u & 3).Append("]) return ")
                .Append(string.Format(CultureInfo.InvariantCulture, call, PortableSampler(u))).Append(";\n");
        b.Append("    return ").Append(none).Append(";\n}\n");
    }

    /// <summary>A helper that finds the buffer's storage slot among the draw's <paramref name="count"/>.</summary>
    private static void BufferLookup(StringBuilder b, int count, string signature, string body, string none)
    {
        b.Append(signature).Append("\n{\n    int i = int(b);\n");
        for (var k = 0; k < count; k++)
        {
            var slot = k.ToString(CultureInfo.InvariantCulture);
            b.Append("    if (i == yetiHeapBufferSlots[").Append(slot).Append("]) ").Append(string.Format(CultureInfo.InvariantCulture, body, slot)).Append('\n');
        }
        if (none.Length > 0) b.Append("    ").Append(none).Append('\n');
        b.Append("}\n");
    }

    /// <summary>What both tiers share: the push-constant accessors and the depth helpers.</summary>
    private const string CommonPrelude = """
        uint yetiPushU32(int word) { return uint(yetiPushWords[word >> 2][word & 3]); }
        float yetiPushF32(int word) { return uintBitsToFloat(yetiPushU32(word)); }
        vec4 yetiPushVec4(int word) { return uintBitsToFloat(uvec4(yetiPushWords[word >> 2])); }
        uvec2 yetiPushAddress(int word) { return uvec2(yetiPushU32(word), yetiPushU32(word + 1)); }
        // The view distance of a depth value: reverse-Z with an infinite far plane on the full tier, standard depth on the portable one.
        float yetiLinearDepth(float depth)
        {
        #if YETI_REVERSE_Z
            return yetiDepthParams.x / max(depth, 1e-30);
        #else
            return yetiDepthParams.x * yetiDepthParams.y / (yetiDepthParams.y - depth * (yetiDepthParams.y - yetiDepthParams.x));
        #endif
        }

        """;
}
