using Yeti.Backend.Vulkan;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests.Vulkan;

/// <summary>
/// M23 A7b (D-077): the native device's fragment variants for passes with fewer colour attachments than the program
/// writes (the G-buffer-lite outputs at locations 1 and 2 in passes without the G-buffer, which the validation layers warn
/// about on every draw). The extra outputs become Private variables: nothing else in the module changes.
/// </summary>
public class FragmentOutputsTests
{
    /// <summary>A fragment module writing zero to three vec4 outputs at locations 0, 1 and 2 (SPIR-V <paramref name="version"/>).</summary>
    private static uint[] ThreeOutputs(uint version) =>
    [
        0x07230203, version, 0, 12, 0,
        0x00020011, 1,                                     // OpCapability Shader
        0x0003000E, 0, 1,                                  // OpMemoryModel Logical GLSL450
        0x0008000F, 4, 9, 0x6E69616D, 0, 4, 5, 6,          // OpEntryPoint Fragment %9 "main" %4 %5 %6
        0x00030010, 9, 7,                                  // OpExecutionMode %9 OriginUpperLeft
        0x00040047, 4, 30, 0,                              // OpDecorate %4 Location 0
        0x00040047, 5, 30, 1,                              // OpDecorate %5 Location 1
        0x00040047, 6, 30, 2,                              // OpDecorate %6 Location 2
        0x00030016, 1, 32,                                 // %1 = OpTypeFloat 32
        0x00040017, 2, 1, 4,                               // %2 = OpTypeVector %1 4
        0x00040020, 3, 3, 2,                               // %3 = OpTypePointer Output %2
        0x0004003B, 3, 4, 3,                               // %4 = OpVariable %3 Output
        0x0004003B, 3, 5, 3,                               // %5 = OpVariable %3 Output
        0x0004003B, 3, 6, 3,                               // %6 = OpVariable %3 Output
        0x00020013, 7,                                     // %7 = OpTypeVoid
        0x00030021, 8, 7,                                  // %8 = OpTypeFunction %7
        0x0003002E, 2, 11,                                 // %11 = OpConstantNull %2
        0x00050036, 7, 9, 0, 8,                            // %9 = OpFunction %7 None %8
        0x000200F8, 10,                                    // %10 = OpLabel
        0x0003003E, 4, 11,                                 // OpStore %4 %11
        0x0003003E, 5, 11,                                 // OpStore %5 %11
        0x0003003E, 6, 11,                                 // OpStore %6 %11
        0x000100FD,                                        // OpReturn
        0x00010038,                                        // OpFunctionEnd
    ];

    private static List<uint[]> Instructions(uint[] words)
    {
        var list = new List<uint[]>();
        for (var i = 5; i < words.Length && words[i] >> 16 != 0; i += (int)(words[i] >> 16)) list.Add(words[i..(i + (int)(words[i] >> 16))]);
        return list;
    }

    [Theory]
    [InlineData(0x00010600u)]
    [InlineData(0x00010000u)]
    public void Outputs_past_the_attachment_count_become_private_variables(uint version)
    {
        var module = ThreeOutputs(version);
        Assert.Equal(3, FragmentOutputs.Count(module));
        Assert.Null(FragmentOutputs.Prune(module, 3));

        var pruned = FragmentOutputs.Prune(module, 1)!;
        Assert.NotNull(pruned);
        Assert.Equal(1, FragmentOutputs.Count(pruned));
        var instructions = Instructions(pruned);
        var variables = instructions.Where(w => (w[0] & 0xFFFF) == 59).ToList();
        Assert.Equal(3u, variables.Single(v => v[2] == 4)[3]);                            // location 0 stays an output
        Assert.All(variables.Where(v => v[2] is 5 or 6), v => Assert.Equal(6u, v[3]));    // Private
        var privatePointer = instructions.Single(w => (w[0] & 0xFFFF) == 32 && w[2] == 6); // OpTypePointer Private %2
        Assert.Equal(2u, privatePointer[3]);
        Assert.All(variables.Where(v => v[2] is 5 or 6), v => Assert.Equal(privatePointer[1], v[1]));
        Assert.DoesNotContain(instructions, w => (w[0] & 0xFFFF) == 71 && w[1] is 5 or 6); // their Location decorations are gone
        Assert.Equal(13u, pruned[3]);                                                      // one new id
        var entry = instructions.Single(w => (w[0] & 0xFFFF) == 15);
        // SPIR-V 1.4 lists every global the entry point uses; before it, only inputs and outputs.
        Assert.Equal(version >= 0x00010400 ? [4u, 5u, 6u] : [4u], entry[5..]);
        // The writes stay where they were.
        Assert.Equal(3, instructions.Count(w => (w[0] & 0xFFFF) == 62));
    }

    /// <summary>The real programs: the lit twin writes its G-buffer outputs; a pass with one attachment gets a variant writing one.</summary>
    [Fact]
    public void The_lit_twins_gbuffer_outputs_are_pruned_for_a_single_attachment()
    {
        var lit = EnginePrograms.Native().First(p => p.Name == "lit (v2)");
        var result = NativeShaderCompiler.CompileUncached(Sdl3ShaderSeed.PrepareNative(lit));
        Assert.True(result.Program != null, result.Log);
        var fragment = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.Program!.Fragment.Code).ToArray();
        Assert.Equal(3, FragmentOutputs.Count(fragment));
        var pruned = FragmentOutputs.Prune(fragment, 1);
        Assert.NotNull(pruned);
        Assert.Equal(1, FragmentOutputs.Count(pruned));
        Assert.Null(SpirvLayout.Find(pruned));
    }
}
