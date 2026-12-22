using System.Runtime.InteropServices;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23 A5 (D-077; docs/design/native-vulkan.md D4, D8): shader interface v2 through the toolchains, with no GPU. The full
/// tier compiles <c>yeti.glsl</c> programs as SPIR-V 1.6 into contract v2's one layout and rejects anything outside it;
/// the portable tier compiles the same sources with the SDL3 toolchain (push and frame constants as block members, heap
/// textures on units 0..7, heap buffers at storage slots) and translates them to MSL; ShaderAbi 6 keys the profiles apart.
/// </summary>
public class ShaderInterface2ToolchainTests
{
    private static ShaderDesc Full(string vertex, string fragment, string defines = "") => new(
        ShaderInterface2.Prepare(vertex, ShaderStage.Vertex, defines, null, ShaderTarget2.Full),
        ShaderInterface2.Prepare(fragment, ShaderStage.Fragment, defines, null, ShaderTarget2.Full), "v2 test");

    private static ShaderDesc Portable(string vertex, string fragment, string defines = "") => new(
        ShaderInterface2.Prepare(vertex, ShaderStage.Vertex, defines, null, ShaderTarget2.Portable, GpuConventions.Sdl3),
        ShaderInterface2.Prepare(fragment, ShaderStage.Fragment, defines, null, ShaderTarget2.Portable, GpuConventions.Sdl3), "v2 test");

    private static uint[] Words(byte[] code) => MemoryMarshal.Cast<byte, uint>(code).ToArray();

    private const string Stripes = "#define STRIPES 16\n";

    [Fact]
    public void The_full_tier_compiles_a_v2_program_to_spirv_1_6_in_the_one_layout()
    {
        var result = NativeShaderCompiler.CompileUncached(Full(BindlessSelfTest.StripesVertex, BindlessSelfTest.StripesFragment, Stripes));

        Assert.True(result.Ok, result.Log);
        var p = result.Program!;
        Assert.Equal(Sdl3ShaderTarget.Vulkan, p.Target);
        Assert.Equal(NativeShaderCompiler.SpirvVersion, Words(p.Fragment.Code)[1]);
        Assert.Equal(AttributeLocations.Position, p.Reflection.FindInput("vertexPosition"));
        Assert.Empty(p.Reflection.Members); // no uniform block of its own: push constants and the frame block
        Assert.Empty(p.Fragment.SamplerUnits); // nothing patched, no slot tables
        var fragment = SpirvReflector.Reflect(Words(p.Fragment.Code));
        Assert.Null(NativeShaderCompiler.Interface(fragment, "fragment"));
        Assert.Contains(fragment.Bindings, b => (b.Set, b.Binding) == (ShaderInterface2.HeapSet, ShaderInterface2.TexturesBinding));
        Assert.Contains(fragment.Bindings, b => (b.Set, b.Binding) == (ShaderInterface2.HeapSet, ShaderInterface2.SamplersBinding));
        Assert.Equal(PushConstants.Bytes, fragment.PushConstantBytes);
    }

    [Fact]
    public void The_full_tier_compiles_heap_kernels_and_buffer_references()
    {
        var kernel = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(
            ShaderInterface2.PrepareCompute(BindlessSelfTest.KernelSource, "", null, ShaderTarget2.Full), "kernel"));
        var address = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(
            ShaderInterface2.PrepareCompute(BindlessSelfTest.AddressSource, "", null, ShaderTarget2.Full), "address"));
        var depth = NativeShaderCompiler.CompileUncached(Full(BindlessSelfTest.DepthVertex, BindlessSelfTest.DepthFragment));

        Assert.True(kernel.Ok, kernel.Log);
        Assert.True(address.Ok, address.Log);
        Assert.True(depth.Ok, depth.Log);
        Assert.Equal((64, 1, 1), kernel.Shader!.Reflection.WorkgroupSize);
        Assert.Equal(Sdl3ShaderTarget.Vulkan, kernel.Shader.Target);
        var vertex = SpirvReflector.Reflect(Words(depth.Program!.Vertex.Code));
        Assert.Contains(vertex.Bindings, b => (b.Set, b.Binding) == (ShaderInterface2.FrameSet, 0)); // the frame constants' block
    }

    [Theory]
    [InlineData("layout(set = 0, binding = 0) uniform sampler2D albedo;\nout vec4 finalColor;\nvoid main() { finalColor = texture(albedo, vec2(0.5)); }", "through the heap")]
    [InlineData("layout(set = 2, binding = 0) readonly buffer Extra { uint a[]; } extra;\nout vec4 finalColor;\nvoid main() { finalColor = vec4(float(extra.a[0])); }",
        "set 2 binding 0")]
    [InlineData("layout(set = 0, binding = 7) uniform texture2D stray;\nout vec4 finalColor;\nvoid main() { finalColor = texelFetch(stray, ivec2(0), 0); }",
        "set 0 binding 7")]
    public void The_full_tier_rejects_resources_outside_the_one_layout(string fragment, string expected)
    {
        var result = NativeShaderCompiler.CompileUncached(Full(BindlessSelfTest.DepthVertex, fragment));

        Assert.False(result.Ok);
        Assert.Contains(expected, result.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void The_portable_tier_compiles_with_the_sdl3_toolchain_push_and_frame_constants_as_block_members()
    {
        var result = Sdl3ShaderCompiler.CompileUncached(Portable(BindlessSelfTest.StripesVertex, BindlessSelfTest.StripesFragment, "#define STRIPES 8\n"));
        var depth = Sdl3ShaderCompiler.CompileUncached(Portable(BindlessSelfTest.DepthVertex, BindlessSelfTest.DepthFragment));

        Assert.True(result.Ok, result.Log);
        Assert.True(depth.Ok, depth.Log);
        var r = result.Program!.Reflection;
        var push = r.Members[r.Find(ShaderInterface2.PushMember)];
        Assert.Equal((UniformType.IVec4, 8, 16), (push.Type, push.ArrayLength, push.Stride)); // 128 B, the same bytes as the full tier's block
        Assert.True(r.Find(ShaderInterface2.UnitsMember) >= 0);
        for (var u = 0; u < ShaderInterface2.PortableTextures; u++) Assert.Equal(u, r.FindTexture(ShaderInterface2.PortableSampler(u)));
        var frame = depth.Program!.Reflection;
        Assert.Equal((UniformType.Vec4, 20), (frame.Members[frame.Find(ShaderInterface2.FrameMember)].Type, frame.Members[frame.Find(ShaderInterface2.FrameMember)].ArrayLength));
        Assert.Equal(FrameConstants.Size, 20 * 16);
    }

    [Fact]
    public void A_portable_kernel_takes_its_heap_buffers_at_storage_slots_and_its_textures_on_units()
    {
        var result = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(
            ShaderInterface2.PrepareCompute(BindlessSelfTest.KernelSource, "#define YETI_HEAP_BUFFERS 1\n", null, ShaderTarget2.Portable, GpuConventions.Sdl3), "kernel"));

        Assert.True(result.Ok, result.Log);
        var shader = result.Shader!;
        Assert.Equal([0], shader.ReadWriteBuffers); // the compute pass's declared write at slot 0
        Assert.Equal(8, shader.SamplerUnits.Length);
        Assert.True(shader.Reflection.Find(ShaderInterface2.BuffersMember) >= 0);
    }

    [Fact]
    public void Portable_v2_programs_translate_to_msl_with_sdls_argument_indices()
    {
        var result = Sdl3ShaderCompiler.CompileUncached(Portable(BindlessSelfTest.StripesVertex, BindlessSelfTest.StripesFragment, "#define STRIPES 8\n"), Sdl3ShaderTarget.Msl);
        var kernel = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(
            ShaderInterface2.PrepareCompute(BindlessSelfTest.KernelSource, "#define YETI_HEAP_BUFFERS 1\n", null, ShaderTarget2.Portable, GpuConventions.Sdl3), "kernel"),
            Sdl3ShaderTarget.Msl);

        Assert.True(result.Ok, result.Log);
        Assert.True(kernel.Ok, kernel.Log);
        Assert.Equal(Sdl3ShaderTarget.Msl, result.Program!.Target);
        Assert.Empty(Sdl3MslTranslator.CheckIndices(result.Program));
        Assert.Contains("yetiHeapTexture7", System.Text.Encoding.UTF8.GetString(result.Program.Fragment.Code), StringComparison.Ordinal);
    }

    [Fact]
    public void Shader_abi_6_keys_the_full_tier_apart_and_its_programs_round_trip_through_the_cache_format()
    {
        Assert.Equal(6, Sdl3ShaderCompiler.ShaderAbi); // M23 A5: contract v2's profiles; the seed was regenerated with it
        var desc = Full(BindlessSelfTest.DepthVertex, BindlessSelfTest.DepthFragment);
        Assert.NotEqual(Sdl3ShaderCache.Key(desc), NativeShaderCompiler.Key(desc));
        Assert.Contains("target=vulkan1.3", Sdl3ShaderCompiler.TargetKey(Sdl3ShaderTarget.Vulkan), StringComparison.Ordinal);

        var program = NativeShaderCompiler.CompileUncached(desc).Program!;
        var back = Sdl3CompiledProgram.Deserialize(program.Serialize());
        Assert.Equal(Sdl3ShaderTarget.Vulkan, back.Target);
        Assert.Equal(program.Vertex.Code, back.Vertex.Code);

        var directory = Path.Combine(Path.GetTempPath(), "yeti-native-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var compiler = new NativeShaderCompiler(new Sdl3ShaderCache(directory, null));
            Assert.Equal(Sdl3ShaderOrigin.Compiled, compiler.Compile(desc).Origin);
            Assert.Equal(Sdl3ShaderOrigin.Disk, compiler.Compile(desc).Origin);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void A_v2_source_keeps_its_line_numbers_in_errors_on_both_tiers()
    {
        const string fragment = "out vec4 finalColor;\nvoid main()\n{\n    finalColor = undefinedThing;\n}\n";
        var full = NativeShaderCompiler.CompileUncached(Full(BindlessSelfTest.DepthVertex, fragment));
        var portable = Sdl3ShaderCompiler.CompileUncached(Portable(BindlessSelfTest.DepthVertex, fragment));

        Assert.False(full.Ok);
        Assert.False(portable.Ok);
        Assert.Contains("0:4:", full.Log, StringComparison.Ordinal);
        Assert.Contains("0:4:", portable.Log, StringComparison.Ordinal);
    }

    /// <summary>
    /// M23 A6 (D-077 A5 answer 4): the native seed holds the full tier's engine programs as the native toolchain compiles
    /// them (what <c>sdl3-shader-seed --verify</c> checks), and the native compiler serves them from it with no disk, so
    /// the device's first frames don't compile; a program outside it still compiles.
    /// </summary>
    [Fact]
    public void The_native_seed_is_up_to_date_and_serves_the_full_tiers_engine_programs()
    {
        var embedded = Sdl3ShaderSeed.Native;
        Assert.True(embedded != null, $"No native seed embedded; run tools/sdl3-shader-seed to write {Sdl3ShaderSeed.NativeRepoPath}.");
        var errors = new List<string>();
        // M23 A6c: the seed also holds the mesh programs' v2 twins (Yeti.Client's LitInterface2), so build from the tool's list.
        var built = Sdl3ShaderSeed.BuildNative(EnginePrograms.Native(), errors, EnginePrograms.All(), EnginePrograms.Include);
        Assert.Empty(errors);
        var differences = Sdl3ShaderSeed.Compare(embedded!, built);
        Assert.True(differences.Count == 0, "The native seed is stale; run tools/sdl3-shader-seed:\n" + string.Join("\n", differences));
        Assert.NotEqual(0, built.Count);

        var compiler = new NativeShaderCompiler(cache: null, seed: embedded);
        foreach (var program in EnginePrograms.Native().Where(p => p.Mesh == null)) // M23 A7: the mesh programs, MeshletToolchainTests
        {
            var result = compiler.Compile(Sdl3ShaderSeed.PrepareNative(program));
            Assert.True(result.Program != null, result.Log);
            Assert.Equal(Sdl3ShaderOrigin.Seed, result.Origin);
            Assert.Equal(Sdl3ShaderTarget.Vulkan, result.Program!.Target);
        }
        // M23 A6b: the engine's v1 programs as the native device prepares them (its conventions), served to the v1 shim's
        // SDL3 toolchain from the same seed.
        var v1 = new Sdl3ShaderCompiler(new Sdl3ShaderCache(null, embedded), Sdl3ShaderTarget.Spirv);
        foreach (var program in EnginePrograms.All())
        {
            Assert.NotNull(embedded!.KeyOf(Sdl3ShaderSeed.NativeV1Prefix + program.Name));
            var result = v1.Compile(Sdl3ShaderSeed.Prepare(program, EnginePrograms.Include, GpuConventions.Native));
            Assert.True(result.Program != null, result.Log);
            Assert.Equal(Sdl3ShaderOrigin.Seed, result.Origin);
        }
        var other = compiler.Compile(Full("in vec2 vertexPosition; void main() { gl_Position = vec4(vertexPosition, 0.0, 1.0); }",
            "out vec4 finalColor; void main() { finalColor = yetiPushVec4(0); }"));
        Assert.Equal(Sdl3ShaderOrigin.Compiled, other.Origin);
    }
    /// <summary>
    /// M23 A6c: the mesh programs' v2 twins (the built-in lit and shadow shaders compiled against shader interface v2) at
    /// the default light limits and at other limits, each in the one layout: the records come through the heap's buffer
    /// array, textures through its sampled images, the fog volume through its storage images.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("#define MAX_DIRECTIONAL 1\n#define MAX_POINT 2\n#define MAX_SPOT 1\n#define MAX_SHADOW_SPOT 1\n#define MAX_SHADOW_POINT 1\n#define MAX_CASCADES 4\n#define MAX_PROBES 4\n")]
    public void The_mesh_programs_v2_twins_compile_for_the_full_tier_in_the_one_layout(string limits)
    {
        var defines = limits.Length > 0 ? limits : EnginePrograms.LightDefines();
        var programs = Yeti.Graphics.LitInterface2.Programs(defines);
        Assert.Equal(5, programs.Count);
        foreach (var (name, vertex, fragment, programDefines) in programs)
        {
            var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(new NativeSeedProgram(name, vertex, fragment, programDefines,
                Yeti.Graphics.LitInterface2.Include)));
            Assert.True(result.Program != null, name + ": " + result.Log);
            var inputs = result.Program!.Reflection.Inputs;
            Assert.Contains(inputs, i => i.Name == "vertexPosition" && i.Location == AttributeLocations.Position);
            if (name.Contains("skinned", StringComparison.Ordinal))
                Assert.Contains(inputs, i => i.Name == "yetiBoneIndicesU" && i.Location == AttributeLocations.BoneIndices); // integer bone indices
        }
    }

    [Fact]
    public void The_v2_twins_are_in_the_tools_native_seed_list_with_their_include_resolver()
    {
        var native = EnginePrograms.Native().ToList();
        foreach (var name in new[] { "lit (v2)", "lit (skinned, v2)", "shadow (v2)", "shadow cutout (v2)", "shadow (skinned, v2)", "terrain (v2)", "terrain depth (v2)", "sky (v2)", "sky capture (v2)",
            "ibl filter (v2)" })
            Assert.Contains(native, p => p.Name == name && p.Include != null && p.Defines.Contains("#define YETI_GBUFFER 1", StringComparison.Ordinal));
        Assert.Contains(native, p => p.Name == "terrain depth (v2)" && p.Defines.Contains("#define SHADOW_PASS 1", StringComparison.Ordinal));
    }

    /// <summary>
    /// M23 A6d: the terrain's v2 twins (terrain.vert/frag and the depth variant) compile for the full tier at two sets of
    /// light limits, reading the terrain's draw record (its own <c>yeti_v2_draw.glsl</c>); the lit one writes the
    /// G-buffer-lite outputs the v1 toolchain injects for it.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("#define MAX_DIRECTIONAL 1\n#define MAX_POINT 2\n#define MAX_SPOT 1\n#define MAX_SHADOW_SPOT 1\n#define MAX_SHADOW_POINT 1\n#define MAX_CASCADES 4\n#define MAX_PROBES 4\n")]
    public void The_terrain_programs_v2_twins_compile_for_the_full_tier(string limits)
    {
        var defines = limits.Length > 0 ? limits : EnginePrograms.LightDefines();
        var terrain = Yeti.Graphics.LitInterface2.AllPrograms(defines).Where(p => p.Name.StartsWith("terrain", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, terrain.Count);
        foreach (var (name, vertex, fragment, programDefines, include) in terrain)
        {
            Assert.Contains("float terrainBlend;", include(Yeti.Graphics.LitInterface2.DrawInclude), StringComparison.Ordinal);
            var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(new NativeSeedProgram(name, vertex, fragment, programDefines, include)));
            Assert.True(result.Program != null, name + ": " + result.Log);
            Assert.Contains(result.Program!.Reflection.Inputs, i => i.Name == "vertexPosition" && i.Location == AttributeLocations.Position);
        }
    }

    /// <summary>
    /// M23 A6d: the sky's v2 twins (camera and IBL capture) and the IBL filter's compile for the full tier, each reading its
    /// family's draw record; the camera sky reads the fog volume through the heap's 3D storage images.
    /// </summary>
    [Fact]
    public void The_sky_and_ibl_programs_v2_twins_compile_for_the_full_tier()
    {
        var programs = Yeti.Graphics.LitInterface2.AllPrograms(EnginePrograms.LightDefines())
            .Where(p => p.Name.StartsWith("sky", StringComparison.Ordinal) || p.Name.StartsWith("ibl", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, programs.Count);
        foreach (var (name, vertex, fragment, programDefines, include) in programs)
        {
            var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(new NativeSeedProgram(name, vertex, fragment, programDefines, include)));
            Assert.True(result.Program != null, name + ": " + result.Log);
        }
        Assert.Contains("vec4 fog;", Yeti.Graphics.LitInterface2.Sky.Glsl, StringComparison.Ordinal);
        Assert.Contains("float roughness;", Yeti.Graphics.LitInterface2.Ibl.Glsl, StringComparison.Ordinal);
    }

    /// <summary>
    /// M23b B5b: the decals' and the impostors' v2 twins (lit, depth and bake) compile for the full tier against their
    /// record families, the native seed list holds them, and their v1 text has no v2 branch left.
    /// </summary>
    [Fact]
    public void The_decal_and_impostor_programs_v2_twins_compile_for_the_full_tier()
    {
        var native = EnginePrograms.Native().ToList();
        var programs = Yeti.Graphics.LitInterface2.AllPrograms(EnginePrograms.LightDefines())
            .Where(p => p.Name.StartsWith("decal", StringComparison.Ordinal) || p.Name.StartsWith("impostor", StringComparison.Ordinal)).ToList();
        Assert.Equal(["decal (v2)", "impostor (v2)", "impostor depth (v2)", "impostor bake (v2)"], programs.Select(p => p.Name));
        foreach (var (name, vertex, fragment, programDefines, include) in programs)
        {
            Assert.Contains(native, p => p.Name == name && p.Include != null);
            var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(new NativeSeedProgram(name, vertex, fragment, programDefines, include)));
            Assert.True(result.Program != null, name + ": " + result.Log);
            Assert.Contains(result.Program!.Reflection.Inputs, i => i.Name == "vertexPosition" && i.Location == AttributeLocations.Position);
        }
        foreach (var file in (string[])["decal.vert", "decal.frag", "impostor.vert", "impostor.frag", "impostor_depth.frag", "impostor_bake.vert", "impostor_bake.frag"])
        {
            Assert.DoesNotContain("YETI_V2", Yeti.Graphics.LitShader.ReadResource(file), StringComparison.Ordinal);
            Assert.Contains("YETI_V2", Yeti.Graphics.LitShader.ReadResourceRaw(file), StringComparison.Ordinal);
        }
        Assert.Contains("#define depthCopy yetiDrawTexture(2)", Yeti.Graphics.LitInterface2.Decal.Glsl, StringComparison.Ordinal);
        Assert.Contains("#define texture1 yetiDrawTexture(1)", Yeti.Graphics.LitInterface2.Impostor.Glsl, StringComparison.Ordinal);
        Assert.Contains("#define bakeNormals (yetiDraw.bakeNormals)", Yeti.Graphics.LitInterface2.ImpostorBake.Glsl, StringComparison.Ordinal);
    }

    /// <summary>
    /// M23 A6d: the post stack's screen passes compile as v2 twins for the full tier, each against its generated batch
    /// family, and the tool's native seed list holds them with their resolvers.
    /// </summary>
    [Fact]
    public void The_post_passes_v2_twins_compile_for_the_full_tier()
    {
        var native = EnginePrograms.Native().ToList();
        foreach (var (name, vertex, fragment, defines, include) in Yeti.Graphics.BatchInterface2.Programs())
        {
            Assert.Contains(native, p => p.Name == name && p.Include != null);
            var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(new NativeSeedProgram(name, vertex, fragment, defines, include)));
            Assert.True(result.Program != null, name + ": " + result.Log);
            if (name.StartsWith(Yeti.Graphics.GpuParticles.DrawProgramName, StringComparison.Ordinal)) continue; // M23b B5a: quads from the particle buffers, no vertex stream
            Assert.Contains(result.Program!.Reflection.Inputs, i => i.Name == "vertexTexCoord" && i.Location == AttributeLocations.TexCoord);
        }
    }

    /// <summary>
    /// M23 A6d: the post stack's kernels (the exposure histogram and adaptation, the reflection trace) compile as v2 compute
    /// programs for the full tier, against their generated kernel families.
    /// </summary>
    [Fact]
    public void The_post_kernels_v2_twins_compile_for_the_full_tier()
    {
        foreach (var file in Yeti.Graphics.BatchInterface2.PostKernels)
        {
            var family = Yeti.Graphics.BatchInterface2.KernelFamily(file);
            var source = ShaderInterface2.PrepareCompute(Yeti.Graphics.LitShader.ReadResourceRaw(file), "", family.Include, ShaderTarget2.Full);
            var result = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(source, file));
            Assert.True(result.Shader != null, file + ": " + result.Log);
        }
    }
}
