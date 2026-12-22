using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23 A7b (D-077): every program the native full tier creates passes SPIRV-Tools' validator for Vulkan 1.3 / SPIR-V 1.6
/// (glslang's own copy, run on the optimized output, as the validation layers run spirv-val at <c>vkCreateShaderModule</c>).
/// CI's lavapipe job found <c>VUID-StandaloneSpirv-None-10684</c> (an explicit layout on a Function-storage array) only at
/// run time; this checks the whole native seed list, the post kernels' v2 twins and the self-tests' v2 programs with no GPU.
/// </summary>
public class NativeSpirvValidationTests
{
    [Fact]
    public void Every_native_seed_program_passes_spirv_validation()
    {
        var programs = EnginePrograms.Native().ToList();
        Assert.True(programs.Count >= 29, $"only {programs.Count} native programs");
        var failures = Validate(programs);
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    /// <summary>
    /// The lit, terrain, sky and meshlet twins at other light limits (rule 10: a game sets them), since which local
    /// arrays collide with the lighting block's arrays depends on their lengths.
    /// </summary>
    [Theory]
    [InlineData("#define MAX_DIRECTIONAL 1\n#define MAX_POINT 2\n#define MAX_SPOT 1\n#define MAX_SHADOW_SPOT 1\n#define MAX_SHADOW_POINT 1\n#define MAX_CASCADES 4\n#define MAX_PROBES 4\n")]
    [InlineData("#define MAX_DIRECTIONAL 4\n#define MAX_POINT 8\n#define MAX_SPOT 8\n#define MAX_SHADOW_SPOT 4\n#define MAX_SHADOW_POINT 4\n#define MAX_CASCADES 4\n#define MAX_PROBES 8\n")]
    public void The_mesh_twins_pass_spirv_validation_at_other_light_limits(string limits)
    {
        var programs = new List<NativeSeedProgram>();
        foreach (var (name, vertex, fragment, defines, include) in Yeti.Graphics.LitInterface2.AllPrograms(limits))
            programs.Add(new NativeSeedProgram(name, vertex, fragment, defines, include));
        foreach (var (name, task, mesh, fragment, defines) in Yeti.Graphics.LitInterface2.MeshletPrograms(limits))
            programs.Add(new NativeSeedProgram(name, "", fragment, defines, Yeti.Graphics.LitInterface2.Include, mesh, task));
        var failures = Validate(programs);
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    private static List<string> Validate(IEnumerable<NativeSeedProgram> programs)
    {
        var failures = new List<string>();
        foreach (var p in programs)
        {
            if (p.Mesh != null)
            {
                var mesh = NativeShaderCompiler.CompileMeshUncached(p.Task == null ? null : ShaderInterface2.PrepareMesh(p.Task, task: true, p.Defines, p.Include),
                    ShaderInterface2.PrepareMesh(p.Mesh, task: false, p.Defines, p.Include),
                    ShaderInterface2.Prepare(p.Fragment, ShaderStage.Fragment, p.Defines, p.Include, ShaderTarget2.Full), p.Name, validate: true);
                if (mesh.Program == null) failures.Add(mesh.Log);
                continue;
            }
            var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(p), validate: true);
            if (result.Program == null) failures.Add(result.Log);
        }
        return failures;
    }

    [Fact]
    public void Every_native_kernel_and_self_test_program_passes_spirv_validation()
    {
        var failures = new List<string>();
        foreach (var file in Yeti.Graphics.BatchInterface2.PostKernels)
        {
            var family = Yeti.Graphics.BatchInterface2.KernelFamily(file);
            var source = ShaderInterface2.PrepareCompute(Yeti.Graphics.LitShader.ReadResourceRaw(file), "", family.Include, ShaderTarget2.Full);
            Compute(source, file);
        }
        // M23b B5a: the fog's, foliage's and GPU particles' kernels.
        foreach (var (file, include) in Yeti.Graphics.BatchInterface2.FeatureKernels())
        {
            var family = Yeti.Graphics.BatchInterface2.KernelFamily(file, include);
            Compute(ShaderInterface2.PrepareCompute(Yeti.Graphics.LitShader.ReadResourceRaw(file), "", family.Include, ShaderTarget2.Full), file);
        }
        Compute(ShaderInterface2.PrepareCompute(BindlessSelfTest.KernelSource, "#define YETI_HEAP_BUFFERS 1\n", null, ShaderTarget2.Full), "bindless kernel");
        Compute(ShaderInterface2.PrepareCompute(BindlessSelfTest.AddressSource, "", null, ShaderTarget2.Full), "bindless address");
        Compute(ShaderInterface2.PrepareCompute(MeshletSelfTest.CountKernel, "#define YETI_HEAP_BUFFERS 1\n", null, ShaderTarget2.Full), "meshlet count");
        // M23b B0: the meshlet fallback's cull kernel, at the engine's light limits (compiled at run time, not seeded).
        Compute(ShaderInterface2.PrepareCompute(Yeti.Graphics.LitShader.ReadResourceRaw(Yeti.Graphics.LitInterface2.MeshletCullFile),
            Yeti.Graphics.LitInterface2.Defines(EnginePrograms.LightDefines(), false), Yeti.Graphics.LitInterface2.Include, ShaderTarget2.Full), "meshlet cull");
        var columns = NativeShaderCompiler.CompileUncached(new ShaderDesc(
            ShaderInterface2.Prepare(MeshletSelfTest.ColumnsVertex, ShaderStage.Vertex, "", null, ShaderTarget2.Full),
            ShaderInterface2.Prepare(MeshletSelfTest.Fragment, ShaderStage.Fragment, "", null, ShaderTarget2.Full), "meshlet columns"), validate: true);
        if (columns.Program == null) failures.Add(columns.Log);
        var tasks = NativeShaderCompiler.CompileMeshUncached(ShaderInterface2.PrepareMesh(MeshletSelfTest.Task, task: true, "", null),
            ShaderInterface2.PrepareMesh(MeshletSelfTest.Mesh, task: false, "", null),
            ShaderInterface2.Prepare(MeshletSelfTest.Fragment, ShaderStage.Fragment, "", null, ShaderTarget2.Full), "meshlet tasks", validate: true);
        if (tasks.Program == null) failures.Add(tasks.Log);
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));

        void Compute(string source, string name)
        {
            var result = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(source, name), validate: true);
            if (result.Shader == null) failures.Add(result.Log);
        }
    }

    /// <summary>
    /// <see cref="SpirvLayout.Fix(uint[])"/> on real glslang output that needs it: the engine's programs and kernels through
    /// the SDL3 toolchain (SPIR-V 1.0) in the native conventions. The native device's v1 shim that created these modules is
    /// gone (M23b B5c part 2), but the native compiler still applies the repair to its own output
    /// (<c>NativeShaderCompiler</c>), and this toolchain is the one that still produces the case: shared arrays such as
    /// <c>particles_prefix.comp</c>'s <c>sums[256]</c> carry a storage block's ArrayStride until repaired. After the repair
    /// none breaks the rule.
    /// </summary>
    [Fact]
    public void Sdl3_toolchain_programs_and_kernels_in_native_conventions_pass_the_layout_rule_after_the_repair()
    {
        var failures = new List<string>();
        var repaired = 0;
        foreach (var program in EnginePrograms.All())
        {
            var result = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(program, EnginePrograms.Include, GpuConventions.Native));
            Assert.True(result.Program != null, result.Log);
            foreach (var code in (byte[][])[result.Program!.Vertex.Code, result.Program.Fragment.Code]) Check(code, program.Name);
        }
        foreach (var (name, source) in EnginePrograms.Kernels())
        {
            var result = Sdl3ShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(
                ShaderPreprocessor.PrepareCompute(source, "", EnginePrograms.Include, GpuConventions.Native), name));
            Assert.True(result.Shader != null, result.Log);
            Check(result.Shader!.Code, name);
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(repaired > 0, "no program or kernel needed the repair: the case this covers is gone (update the comment)");

        void Check(byte[] code, string name)
        {
            var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(code).ToArray();
            var fixedWords = SpirvLayout.Fix(words, out var unfixed);
            if (!ReferenceEquals(fixedWords, words)) repaired++;
            if (SpirvLayout.Find(fixedWords) is { } wrong) failures.Add($"{name}: {wrong} {unfixed}");
        }
    }

    /// <summary>
    /// The shape glslang emits: a Function array variable whose type carries a block's ArrayStride, loaded and stored whole.
    /// <see cref="SpirvLayout.Find"/> reports it; <see cref="SpirvLayout.Fix(uint[])"/> moves the variable to an undecorated copy of
    /// the type and converts its load and store with OpCopyLogical, after which nothing is reported.
    /// </summary>
    [Fact]
    public void The_layout_fix_moves_a_function_array_off_a_block_laid_out_type()
    {
        uint[] module =
        [
            0x07230203, 0x00010600, 0, 12, 0,
            0x00020011, 1,                // OpCapability Shader
            0x0003000E, 0, 1,             // OpMemoryModel Logical GLSL450
            0x00040047, 4, 6, 16,         // OpDecorate %4 ArrayStride 16
            0x00030016, 1, 32,            // %1 = OpTypeFloat 32
            0x00040015, 2, 32, 0,         // %2 = OpTypeInt 32 0
            0x0004002B, 2, 3, 4,          // %3 = OpConstant %2 4
            0x0004001C, 4, 1, 3,          // %4 = OpTypeArray %1 %3
            0x00040020, 5, 7, 4,          // %5 = OpTypePointer Function %4
            0x00020013, 6,                // %6 = OpTypeVoid
            0x00030021, 7, 6,             // %7 = OpTypeFunction %6
            0x00050036, 6, 8, 0, 7,       // %8 = OpFunction %6 None %7
            0x000200F8, 9,                // %9 = OpLabel
            0x0004003B, 5, 10, 7,         // %10 = OpVariable %5 Function
            0x0004003D, 4, 11, 10,        // %11 = OpLoad %4 %10
            0x0003003E, 10, 11,           // OpStore %10 %11
            0x000100FD,                   // OpReturn
            0x00010038,                   // OpFunctionEnd
        ];
        Assert.NotNull(SpirvLayout.Find(module));
        var fixedModule = SpirvLayout.Fix(module);
        Assert.Null(SpirvLayout.Find(fixedModule));
        Assert.True(fixedModule[3] > module[3], "new ids");
        Assert.Equal(2, Opcodes(fixedModule).Count(op => op == 400)); // OpCopyLogical at the load and the store
        Assert.Equal(2, Opcodes(fixedModule).Count(op => op == 28));  // the decorated array and its plain copy
        uint[] old = [.. module[..1], 0x00010300, .. module[2..]];
        Assert.Same(old, SpirvLayout.Fix(old)); // SPIR-V 1.3 has no OpCopyLogical: left alone
    }

    /// <summary>
    /// M23a review: from SPIR-V 1.4 an entry point lists every global variable it uses, shared memory included. A Workgroup
    /// array that glslang gave a storage block's <c>ArrayStride</c> (<c>shared uint sums[256]</c> next to a block's
    /// <c>uint[256]</c>) is moved and stays in the interface list, and the module validates at SPIR-V 1.6.
    /// </summary>
    [Fact]
    public void A_shared_array_beside_a_storage_blocks_array_is_repaired_at_spirv_1_6()
    {
        // A storage block reached by address (v2 programs bind nothing else); its uint[256] gets an ArrayStride.
        const string kernel = """
            layout(local_size_x = 256) in;
            layout(buffer_reference, std430, buffer_reference_align = 4) buffer YetiSums { uint values[256]; };
            shared uint sums[256];
            void main()
            {
                YetiSums block = YetiSums(yetiPushAddress(0));
                uint i = gl_LocalInvocationID.x;
                sums[i] = block.values[i];
                barrier();
                block.values[i] = sums[255u - i] + sums[i];
            }
            """;
        var source = ShaderInterface2.PrepareCompute(kernel, "", null, ShaderTarget2.Full);
        var result = NativeShaderCompiler.CompileComputeUncached(new ComputeShaderDesc(source, "shared sums"), validate: true);
        Assert.True(result.Shader != null, result.Log);
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.Shader!.Code).ToArray();
        Assert.True(words[1] >= 0x00010400, $"SPIR-V {words[1]:x8}");
        Assert.Null(SpirvLayout.Find(words));
        // Before the repair, the entry point's interface list naming 'sums' made Fix leave the module as it was.
    }

    [Fact]
    public void A_truncated_module_is_left_as_it_is_rather_than_cut_short()
    {
        uint[] module =
        [
            0x07230203, 0x00010600, 0, 12, 0,
            0x00020011, 1,                // OpCapability Shader
            0x0003000E, 0, 1,             // OpMemoryModel Logical GLSL450
            0x00040047, 4, 6, 16,         // OpDecorate %4 ArrayStride 16
            0x00030016, 1, 32,            // %1 = OpTypeFloat 32
            0x00040015, 2, 32, 0,         // %2 = OpTypeInt 32 0
            0x0004002B, 2, 3, 4,          // %3 = OpConstant %2 4
            0x0004001C, 4, 1, 3,          // %4 = OpTypeArray %1 %3
            0x00040020, 5, 7, 4,          // %5 = OpTypePointer Function %4
            0x00020013, 6,                // %6 = OpTypeVoid
            0x00030021, 7, 6,             // %7 = OpTypeFunction %6
            0x00050036, 6, 8, 0, 7,       // %8 = OpFunction %6 None %7
            0x000200F8, 9,                // %9 = OpLabel
            0x0004003B, 5, 10, 7,         // %10 = OpVariable %5 Function
            0x0004003D, 4, 11, 10,        // %11 = OpLoad %4 %10
            0x0005003E, 10, 11,           // OpStore %10 %11 claiming 5 words: runs past the end
        ];
        Assert.Same(module, SpirvLayout.Fix(module, out var unfixed));
        Assert.Contains("truncated", unfixed, StringComparison.Ordinal);
    }

    /// <summary>The real case CI found: the lit twin's cascade tints (<c>const vec3 tints[4]</c>) next to the lighting block's <c>vec3[4]</c> arrays.</summary>
    [Fact]
    public void The_lit_twins_local_arrays_come_out_without_a_block_layout()
    {
        var lit = EnginePrograms.Native().First(p => p.Name == "lit (v2)");
        var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(lit), validate: true);
        Assert.True(result.Program != null, result.Log);
        var fragment = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.Program!.Fragment.Code).ToArray();
        Assert.Null(SpirvLayout.Find(fragment)); // before the fix: 'indexable' (the tints) had the block's ArrayStride
    }

    private static List<int> Opcodes(uint[] words)
    {
        var ops = new List<int>();
        for (var i = 5; i < words.Length && words[i] >> 16 != 0; i += (int)(words[i] >> 16)) ops.Add((int)(words[i] & 0xFFFF));
        return ops;
    }
}
