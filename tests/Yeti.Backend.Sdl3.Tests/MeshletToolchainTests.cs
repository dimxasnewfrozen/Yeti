using System.Runtime.InteropServices;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M23 A7 (D-077): the meshlet programs through the full tier's toolchain, with no GPU. The task and mesh stages compile
/// for Vulkan 1.3 / SPIR-V 1.6 (<c>GL_EXT_mesh_shader</c>) and link with the lit and depth fragment stages into contract
/// v2's one layout; the native seed holds them (mesh and fragment under the program's key, the task stage under its own)
/// and serves them; a mesh stage that reads outside the layout is rejected.
/// </summary>
public class MeshletToolchainTests
{
    private const uint MeshExecutionModel = 5365, TaskExecutionModel = 5364; // SpvExecutionModelMeshEXT, TaskEXT

    [Theory]
    [InlineData("")]
    [InlineData("#define MAX_DIRECTIONAL 1\n#define MAX_POINT 2\n#define MAX_SPOT 1\n#define MAX_SHADOW_SPOT 1\n#define MAX_SHADOW_POINT 1\n#define MAX_CASCADES 4\n#define MAX_PROBES 4\n")]
    public void The_meshlet_programs_compile_for_vulkan_1_3_and_spirv_1_6(string limits)
    {
        var defines = limits.Length > 0 ? limits : EnginePrograms.LightDefines();
        var programs = Yeti.Graphics.LitInterface2.MeshletPrograms(defines);
        Assert.Equal(3, programs.Count);
        foreach (var (name, task, mesh, fragment, programDefines) in programs)
        {
            var include = Yeti.Graphics.LitInterface2.Include;
            var result = NativeShaderCompiler.CompileMeshUncached(ShaderInterface2.PrepareMesh(task, task: true, programDefines, include),
                ShaderInterface2.PrepareMesh(mesh, task: false, programDefines, include),
                ShaderInterface2.Prepare(fragment, ShaderStage.Fragment, programDefines, include, ShaderTarget2.Full), name);
            Assert.True(result.Program != null, name + ": " + result.Log);
            var program = result.Program!;
            Assert.NotNull(program.Task);
            Assert.Equal(NativeShaderCompiler.SpirvVersion, Words(program.Task!)[1]);
            Assert.Equal(NativeShaderCompiler.SpirvVersion, Words(program.Mesh)[1]);
            Assert.Equal(NativeShaderCompiler.SpirvVersion, Words(program.Fragment)[1]);
            Assert.True(HasEntryPoint(Words(program.Task!), TaskExecutionModel), name + ": no TaskEXT entry point");
            Assert.True(HasEntryPoint(Words(program.Mesh), MeshExecutionModel), name + ": no MeshEXT entry point");

            // Every fragment input the mesh stage writes is at the mesh output's location (the stages link by name).
            var outputs = Locations(Words(program.Mesh));
            var inputs = Locations(Words(program.Fragment));
            foreach (var (input, location) in inputs)
                if (outputs.TryGetValue(input, out var at)) Assert.True(at == location, $"{name}: '{input}' is at {at} in the mesh stage, {location} in the fragment stage");
            Assert.Contains("fragTexCoord", outputs.Keys);
        }
    }

    /// <summary>The Location decorations of a module's named variables (OpName 5, OpDecorate 71 with Location 30).</summary>
    private static Dictionary<string, uint> Locations(uint[] words)
    {
        var names = new Dictionary<uint, string>();
        var locations = new Dictionary<uint, uint>();
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            var op = words[i] & 0xFFFF;
            if (count == 0) break;
            if (op == 5)
            {
                var bytes = MemoryMarshal.AsBytes(words.AsSpan(i + 2, count - 2));
                var end = bytes.IndexOf((byte)0);
                names[words[i + 1]] = System.Text.Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
            }
            if (op == 71 && count >= 4 && words[i + 2] == 30) locations[words[i + 1]] = words[i + 3];
            i += count;
        }
        var result = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var (id, location) in locations)
            if (names.TryGetValue(id, out var n)) result[n] = location;
        return result;
    }

    [Fact]
    public void The_meshlet_programs_are_in_the_native_seed_and_served_from_it()
    {
        var seed = Sdl3ShaderSeed.Native;
        Assert.NotNull(seed);
        var compiler = new NativeShaderCompiler(cache: null, seed: seed);
        var meshPrograms = EnginePrograms.Native().Where(p => p.Mesh != null).ToList();
        Assert.Equal(3, meshPrograms.Count);
        foreach (var p in meshPrograms)
        {
            Assert.NotNull(seed!.KeyOf(p.Name));
            Assert.NotNull(seed.KeyOf(p.Name + " (task)"));
            var result = compiler.CompileMesh(ShaderInterface2.PrepareMesh(p.Task!, task: true, p.Defines, p.Include),
                ShaderInterface2.PrepareMesh(p.Mesh!, task: false, p.Defines, p.Include),
                ShaderInterface2.Prepare(p.Fragment, ShaderStage.Fragment, p.Defines, p.Include, ShaderTarget2.Full), p.Name);
            Assert.True(result.Ok, result.Log);
            Assert.Equal(Sdl3ShaderOrigin.Seed, result.Origin);
            Assert.NotNull(result.Program!.Task);
        }
    }

    [Fact]
    public void A_mesh_program_round_trips_through_the_disk_cache()
    {
        var dir = Directory.CreateTempSubdirectory("yeti-mesh-cache-").FullName;
        try
        {
            var (task, mesh, fragment) = Tiny();
            var first = new NativeShaderCompiler(new Sdl3ShaderCache(dir, null)).CompileMesh(task, mesh, fragment, "tiny");
            Assert.True(first.Ok, first.Log);
            Assert.Equal(Sdl3ShaderOrigin.Compiled, first.Origin);
            var second = new NativeShaderCompiler(new Sdl3ShaderCache(dir, null)).CompileMesh(task, mesh, fragment, "tiny");
            Assert.True(second.Ok, second.Log);
            Assert.Equal(Sdl3ShaderOrigin.Disk, second.Origin);
            Assert.Equal(first.Program!.Task, second.Program!.Task);
            Assert.Equal(first.Program.Mesh, second.Program.Mesh);
            Assert.Equal(first.Program.Fragment, second.Program.Fragment);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_mesh_stage_outside_the_one_layout_is_rejected()
    {
        var mesh = ShaderInterface2.PrepareMesh("""
            layout(local_size_x = 1) in;
            layout(triangles, max_vertices = 3, max_primitives = 1) out;
            layout(set = 2, binding = 0) uniform sampler2D stray;
            void main()
            {
                SetMeshOutputsEXT(3, 1);
                gl_MeshVerticesEXT[0].gl_Position = textureLod(stray, vec2(0.0), 0.0);
                gl_MeshVerticesEXT[1].gl_Position = vec4(1.0);
                gl_MeshVerticesEXT[2].gl_Position = vec4(0.0);
                gl_PrimitiveTriangleIndicesEXT[0] = uvec3(0, 1, 2);
            }
            """, task: false, "", null);
        var fragment = ShaderInterface2.Prepare("out vec4 finalColor; void main() { finalColor = vec4(1.0); }", ShaderStage.Fragment, "", null, ShaderTarget2.Full);
        var result = NativeShaderCompiler.CompileMeshUncached(null, mesh, fragment, "stray");
        Assert.False(result.Ok);
        Assert.Contains("mesh stage", result.Log, StringComparison.Ordinal);
    }

    /// <summary>A minimal task + mesh + fragment program.</summary>
    internal static (string Task, string Mesh, string Fragment) Tiny() => (
        ShaderInterface2.PrepareMesh("""
            layout(local_size_x = 1) in;
            void main() { EmitMeshTasksEXT(yetiPushU32(0), 1, 1); }
            """, task: true, "", null),
        ShaderInterface2.PrepareMesh("""
            layout(local_size_x = 1) in;
            layout(triangles, max_vertices = 3, max_primitives = 1) out;
            void main()
            {
                SetMeshOutputsEXT(3, 1);
                gl_MeshVerticesEXT[0].gl_Position = vec4(-1.0, -1.0, 0.5, 1.0);
                gl_MeshVerticesEXT[1].gl_Position = vec4(3.0, -1.0, 0.5, 1.0);
                gl_MeshVerticesEXT[2].gl_Position = vec4(-1.0, 3.0, 0.5, 1.0);
                gl_PrimitiveTriangleIndicesEXT[0] = uvec3(0, 1, 2);
            }
            """, task: false, "", null),
        ShaderInterface2.Prepare("out vec4 finalColor; void main() { finalColor = yetiPushVec4(4); }", ShaderStage.Fragment, "", null, ShaderTarget2.Full));

    private static uint[] Words(byte[] code) => MemoryMarshal.Cast<byte, uint>(code).ToArray();

    /// <summary>Whether the module declares an OpEntryPoint (opcode 15) of <paramref name="model"/>.</summary>
    private static bool HasEntryPoint(uint[] words, uint model)
    {
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            if (count == 0) return false;
            if ((words[i] & 0xFFFF) == 15 && words[i + 1] == model) return true;
            i += count;
        }
        return false;
    }
}
