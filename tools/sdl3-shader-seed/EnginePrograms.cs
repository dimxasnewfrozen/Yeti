using System.Reflection;
using Yeti.Backend.Sdl3;
using Yeti.Graphics;

namespace Yeti.Tools.Sdl3ShaderSeed;

/// <summary>
/// The engine's default shader programs, as Yeti.Client creates them on a device with the default <see cref="Lighting"/>
/// limits (docs/design/sdl3-backend.md 3.3): every <c>GpuProgram.Compile</c> site in Yeti.Client. The sources are
/// Yeti.Client's embedded shaders and its built-in 2D shader; the light defines come from <c>Lighting.FreezeDefines</c>.
/// Editor programs (ImGui, the asset preview) aren't seeded: they compile at run time in a few milliseconds.
/// Shared with tests/Yeti.Backend.Sdl3.Tests (linked).
/// </summary>
internal static class EnginePrograms
{
    private static readonly Assembly Client = typeof(Lighting).Assembly;

    /// <summary>The define that selects a GPU-skinning variant (<c>LitShader.SkinningDefine</c>).</summary>
    public static string SkinningDefine => Const("Yeti.Graphics.LitShader", "SkinningDefine");

    /// <summary>The define of the depth-only variants.</summary>
    public const string ShadowPass = "#define SHADOW_PASS 1\n";

    /// <summary>
    /// An embedded engine shader file as v1 programs compile it (M23 A6c: its <c>YETI_V2</c> conditionals resolved for v1,
    /// <c>LitShader.ReadResource</c>); the v2 twins read theirs as written (<c>LitInterface2.Programs</c>).
    /// </summary>
    public static string Read(string file) => LitShader.ReadResource(file);

    /// <summary>
    /// The engine's includes as an SDL3 device with 3D storage textures resolves them
    /// (<c>GpuProgram.EngineInclude(name, storageBuffers: true, fogVolume: true)</c>: M22 S5, <c>yeti_clusters.glsl</c> with
    /// the light clusters' storage buffers; M22 S8, <c>yeti_fog.glsl</c> with the volumetric fog's header and volume, and
    /// the fog kernels' <c>fog_common.glsl</c>); null for other names.
    /// </summary>
    public static string? Include(string name) =>
        name is "yeti_vertex.glsl" or "yeti_lighting.glsl" or "yeti_brdf.glsl" or "particles_common.glsl" or "yeti_clusters.glsl" or "yeti_fog.glsl"
            or "fog_common.glsl" ? Read(name) : null;

    /// <summary>
    /// M22: the engine's compute kernels (<c>GpuParticles.KernelFiles</c>, <c>PostProcessor.KernelFiles</c>, <c>GpuFoliage.KernelFiles</c>,
    /// <c>ClusteredLights.KernelFile</c>, <c>PostProcessor.TemporalKernelFiles</c>, <c>FroxelFog.KernelFiles</c>), named after their files,
    /// as raw sources
    /// (they are compiled at run time, not seeded; <c>--msl</c> translates them).
    /// </summary>
    public static IReadOnlyList<(string Name, string Source)> Kernels() =>
    [
        .. new[]
        {
            "particles_emit.comp", "particles_args.comp", "particles_simulate.comp", "particles_prefix.comp", "particles_scatter.comp",
            "particles_keys.comp", "particles_sort.comp", "particles_sort_local.comp", "particles_unpack.comp",
            // PostProcessor.KernelFiles (M22 S3)
            "exposure_histogram.comp", "exposure_adapt.comp",
            // GpuFoliage (M22 S7)
            "foliage_hiz_depth.comp", "foliage_hiz_reduce.comp", "foliage_reset.comp", "foliage_place.comp", "foliage_args.comp",
            // ClusteredLights (M22 S5)
            "clusters_build.comp",
            // PostProcessor.TemporalKernelFiles (M22 S4: the Hi-Z kernels above, shared, and the reflection trace)
            "ssr_trace.comp",
            // FroxelFog.KernelFiles (M22 S8)
            "fog_inject.comp", "fog_scatter.comp", "fog_integrate.comp",
        }.Select(f => (f, Read(f))),
    ];

    /// <summary>The light-limit defines of a <see cref="Lighting"/> (default limits when null).</summary>
    public static string LightDefines(Lighting? lighting = null)
    {
        var method = typeof(Lighting).GetMethod("FreezeDefines", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Lighting.FreezeDefines not found.");
        return (string)method.Invoke(lighting ?? new Lighting(), null)!;
    }

    /// <summary>Every engine program at <paramref name="lightDefines"/> (default: the default light limits).</summary>
    public static IReadOnlyList<Sdl3SeedProgram> All(string? lightDefines = null)
    {
        var d = lightDefines ?? LightDefines();
        var skin = SkinningDefine;
        return
        [
            // LitShader
            new("lit", Read("lit.vert"), Read("lit.frag"), d),
            new("lit (skinned)", Read("lit.vert"), Read("lit.frag"), d, skin),
            // DepthShaders
            new("shadow", Read("shadow.vert"), Read("shadow.frag"), d),
            new("shadow cutout", Read("shadow.vert"), Read("shadow_cutout.frag"), d),
            new("shadow (skinned)", Read("shadow.vert"), Read("shadow.frag"), d, skin),
            // TerrainKind
            new("terrain", Read("terrain.vert"), Read("terrain.frag"), d),
            new("terrain depth", Read("terrain.vert"), Read("shadow.frag"), d, ShadowPass),
            // DecalRenderer
            new("decal", Read("decal.vert"), Read("decal.frag"), d),
            // Impostors
            new("impostor", Read("impostor.vert"), Read("impostor.frag"), d),
            new("impostor depth", Read("impostor.vert"), Read("impostor_depth.frag"), d, ShadowPass),
            new("impostor bake", Read("impostor_bake.vert"), Read("impostor_bake.frag"), ""),
            // SkyRenderer
            new("sky", Read("sky.vert"), Read("sky.frag"), ""),
            new("sky capture", Read("sky.vert"), Read("sky.frag"), Const("Yeti.Graphics.SkyRenderer", "CaptureDefine")),
            // IblRenderer (M22 S2)
            new("ibl filter", Read("sky.vert"), Read("ibl_filter.frag"), ""),
            // PostProcessing (named after the fragment file, as the client does)
            new("post_final.frag", Read("post.vert"), Read("post_final.frag"), ""),
            new("bloom_down.frag", Read("post.vert"), Read("bloom_down.frag"), ""),
            new("bloom_up.frag", Read("post.vert"), Read("bloom_up.frag"), ""),
            new("ssao.frag", Read("post.vert"), Read("ssao.frag"), ""),
            new("ssao_blur.frag", Read("post.vert"), Read("ssao_blur.frag"), ""),
            // M22 S3: GTAO, the auto-exposure meter (fragment path) and depth of field
            new("gtao.frag", Read("post.vert"), Read("gtao.frag"), ""),
            new("exposure_lum.frag", Read("post.vert"), Read("exposure_lum.frag"), ""),
            new("exposure_reduce.frag", Read("post.vert"), Read("exposure_reduce.frag"), ""),
            new("exposure_adapt.frag", Read("post.vert"), Read("exposure_adapt.frag"), ""),
            new("dof_prepare.frag", Read("post.vert"), Read("dof_prepare.frag"), ""),
            new("dof_bokeh.frag", Read("post.vert"), Read("dof_bokeh.frag"), ""),
            // M22 S4: temporal anti-aliasing (SDL3 only)
            new("taa_resolve.frag", Read("post.vert"), Read("taa_resolve.frag"), ""),
            new("taa_sharpen.frag", Read("post.vert"), Read("taa_sharpen.frag"), ""),
            // The screen-space occlusion's temporal accumulation (the GTAO flicker fix; cameras with motion vectors)
            new("ao_temporal.frag", Read("post.vert"), Read("ao_temporal.frag"), ""),
            // GpuParticles (M22 S6)
            new("particles gpu", Read("particles_gpu.vert"), Read("particles_gpu.frag"), ""),
            // FoliagePrograms (M22 S7)
            new("foliage", Read("foliage.vert"), Read("lit.frag"), d),
            new("foliage depth", Read("foliage.vert"), Read("shadow.frag"), d, ShadowPass),
            new("foliage depth cutout", Read("foliage.vert"), Read("shadow_cutout.frag"), d, ShadowPass),
            // Batch2D
            new("batch2d", Const("Yeti.Graphics.Batch2D", "DefaultVertex"), Const("Yeti.Graphics.Batch2D", "DefaultFragment"), ""),
        ];
    }

    private static string Const(string type, string field) =>
        (string?)(Client.GetType(type, throwOnError: true)!.GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{type}.{field} not found.")).GetRawConstantValue()
        ?? throw new InvalidOperationException($"{type}.{field} is null.");

    /// <summary>
    /// The full tier's engine programs (M23 A6, D-077 A5 answer 4): every contract v2 program the engine creates on the
    /// native device with <c>CreateShader2</c>, with the defines it uses there: the device self-test's (the bindless heap's
    /// stripes and reverse-Z depth draws), and since A6c the mesh programs' v2 twins (<c>LitInterface2.AllPrograms</c>, the lit
    /// and shadow shaders at the default light limits, and since A6d the terrain's, each with its include resolver). Each
    /// feature that moves adds its programs here.
    /// </summary>
    public static IEnumerable<NativeSeedProgram> Native()
    {
        foreach (var p in Yeti.Backend.Sdl3.Sdl3ShaderSeed.NativePrograms()) yield return p;
        foreach (var (name, vertex, fragment, defines, include) in LitInterface2.AllPrograms(LightDefines()))
            yield return new NativeSeedProgram(name, vertex, fragment, defines, include);
        // M23 A7: the lit and shadow twins' mesh-shader variants (GPU-driven meshlets).
        foreach (var (name, task, mesh, fragment, defines) in LitInterface2.MeshletPrograms(LightDefines()))
            yield return new NativeSeedProgram(name, "", fragment, defines, LitInterface2.Include, mesh, task);
    }
}
