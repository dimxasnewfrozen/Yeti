using System.Runtime.InteropServices;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M20 S1 (D-074; docs/design/sdl3-backend.md 3, 2.6, 2.7): the SDL3 shader toolchain on every engine program, with no
/// GPU (glslang and SPIRV-Cross only, so it runs on Linux CI).
/// </summary>
public class ShaderToolchainTests
{
    private static readonly Lazy<Dictionary<string, Sdl3CompiledProgram>> Engine = new(() =>
    {
        var programs = new Dictionary<string, Sdl3CompiledProgram>(StringComparer.Ordinal);
        foreach (var p in EnginePrograms.All())
        {
            var result = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(p, EnginePrograms.Include));
            Assert.True(result.Ok, $"{p.Name}: {result.Log}");
            programs[p.Name] = result.Program!;
        }
        return programs;
    });

    /// <summary>The light limits the design measured lit at (past what <c>Lighting</c>'s budget allows together).</summary>
    private const string MaxLightDefines = "#define YETI_SURFACE 1\n#define MAX_DIRECTIONAL 16\n#define MAX_POINT 64\n#define MAX_SPOT 64\n"
        + "#define MAX_SHADOW_SPOT 16\n#define MAX_SHADOW_POINT 16\n#define MAX_CASCADES 4\n";

    private static Sdl3ShaderResult Compile(string vertex, string fragment, string defines = "") =>
        Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(new Sdl3SeedProgram("test", vertex, fragment, defines), _ => null));

    private static uint[] Words(Sdl3CompiledStage stage) => MemoryMarshal.Cast<byte, uint>(stage.Code).ToArray();

    [Fact]
    public void Declared_but_unused_vertex_inputs_are_reflected_so_the_device_can_feed_them()
    {
        // Vulkan needs an attribute for every declared vertex input (VUID-...-Input-07904); lavapipe's validation caught an
        // unused instanceColor that "active only" reflection had left out.
        const string vertex = """
            #version 330
            in vec3 vertexPosition;
            in vec4 instanceColor;
            void main() { gl_Position = vec4(vertexPosition, 1.0); }
            """;
        const string fragment = """
            #version 330
            out vec4 finalColor;
            void main() { finalColor = vec4(1.0); }
            """;
        var result = Compile(vertex, fragment);
        Assert.True(result.Ok, result.Log);
        Assert.Contains(result.Program!.Reflection.Inputs, i => i.Location == AttributeLocations.InstanceColor);
    }

    // ------------------------------------------------------------------ every program

    [Fact]
    public void Every_engine_program_compiles_and_each_stage_reads_at_most_4_kb_of_uniforms()
    {
        // M22: + sky capture and IBL filter (S2), + particles gpu (S6), + GTAO, 3 exposure meter and 2 depth-of-field passes (S3),
        // + 3 foliage programs (S7), + the TAA resolve and sharpening (S4; the reflection trace is a kernel, not seeded),
        // + the occlusion's temporal accumulation (the GTAO flicker fix)
        Assert.Equal(33, Engine.Value.Count);
        foreach (var (name, p) in Engine.Value)
        {
            Assert.True(p.Vertex.Code.Length > 20 && p.Fragment.Code.Length > 20, name);
            Assert.Equal(0x07230203u, Words(p.Vertex)[0]); // the SPIR-V magic
            Assert.True(p.Vertex.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes, name);
            Assert.True(p.Fragment.UniformBytes <= Sdl3ShaderCompiler.MaxStageUniformBytes, name);
        }
    }

    /// <summary>
    /// SDL 3.4 binds 4 KB of uniforms per stage (MAX_UBO_SECTION_SIZE). Lighting caps its light arrays at 160 vec4 slots
    /// (2 per directional, 3 per point, 5 per spot, 5 per shadowed spot, 1 per shadowed point light), so lit at any
    /// configuration it accepts fits; these saturate the budget each way. Every limit at its maximum at once (which
    /// Lighting refuses) doesn't, and fails with the light settings named.
    /// </summary>
    [Theory]
    [InlineData(1, 51, 1, 0, 0)]   // 160 slots: point lights
    [InlineData(16, 1, 24, 1, 0)]  // 160: directional and spot lights
    [InlineData(1, 21, 1, 16, 8)]  // 158: every shadowed light
    [InlineData(4, 8, 4, 2, 1)]    // the defaults
    public void Lit_at_any_lighting_budget_fits_in_4_kb_per_stage(int directional, int point, int spot, int shadowedSpot, int shadowedPoint)
    {
        var defines = $"#define YETI_SURFACE 1\n#define MAX_DIRECTIONAL {directional}\n#define MAX_POINT {point}\n#define MAX_SPOT {spot}\n"
            + $"#define MAX_SHADOW_SPOT {Math.Max(1, shadowedSpot)}\n#define MAX_SHADOW_POINT {Math.Max(1, shadowedPoint)}\n#define MAX_CASCADES 4\n";
        foreach (var variant in new[] { ("", "lit"), (EnginePrograms.SkinningDefine, "lit skinned") })
        {
            var result = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(
                new Sdl3SeedProgram(variant.Item2, EnginePrograms.Read("lit.vert"), EnginePrograms.Read("lit.frag"), defines, variant.Item1),
                EnginePrograms.Include));
            Assert.True(result.Ok, result.Log);
            Assert.InRange(result.Program!.Fragment.UniformBytes, 1, Sdl3ShaderCompiler.MaxStageUniformBytes);
            Assert.InRange(result.Program.Vertex.UniformBytes, 1, Sdl3ShaderCompiler.MaxStageUniformBytes);
        }
    }

    [Fact]
    public void Lit_with_every_limit_at_its_maximum_fails_naming_the_light_settings()
    {
        var result = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(
            new Sdl3SeedProgram("lit", EnginePrograms.Read("lit.vert"), EnginePrograms.Read("lit.frag"), MaxLightDefines), EnginePrograms.Include));
        Assert.False(result.Ok);
        Assert.Contains("fragment stage reads", result.Log, StringComparison.Ordinal);
        Assert.Contains("MaxPointLights", result.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void Reflection_matches_the_engines_unit_contract_and_inputs()
    {
        var e = Engine.Value;
        var lit = e["lit"].Reflection;
        Assert.Equal(TextureUnits.ShadowMap, lit.FindTexture("shadowMap"));
        Assert.Equal(TextureUnits.LocalShadowMap, lit.FindTexture("localShadowMap"));
        Assert.Equal(AttributeLocations.Position, lit.FindInput("vertexPosition"));
        Assert.True(lit.Find("matModel") >= 0 && lit.Find("flipFacing") >= 0); // vertex-only and fragment-only members in one block

        // The bone indices are a uvec4 input under the old name; the widening macro reads them.
        var skinned = e["lit (skinned)"];
        Assert.Equal(AttributeLocations.BoneIndices, skinned.Reflection.FindInput("vertexBoneIndices"));
        Assert.Contains(SpirvReflector.Reflect(Words(skinned.Vertex)).Inputs, i => i.Name == "yeti_vertexBoneIndices_u" && i.Location == AttributeLocations.BoneIndices);
        // M22 S4: the vertex stage also reads the motion data (unit 9) and last frame's bones (unit 10) for the motion vectors.
        Assert.Equal([TextureUnits.MotionData, TextureUnits.PreviousBones, TextureUnits.Bones], skinned.Vertex.SamplerUnits);
        Assert.Equal(TextureUnits.Ssr, lit.FindTexture("yetiSsr"));
        Assert.True(lit.Find("yetiMotion") >= 0); // the motion uniform: one ivec4, the rest in the motion data texture

        var decal = e["decal"].Reflection;
        Assert.Equal((0, 1, 2), (decal.FindTexture("texture0"), decal.FindTexture("normalMap"), decal.FindTexture("depthCopy")));
        Assert.Equal(0, e["batch2d"].Reflection.FindTexture("texture0"));
        Assert.Equal(64, e["ssao.frag"].Reflection.Members[e["ssao.frag"].Reflection.Find("kernel")].ArrayLength);
    }

    // ------------------------------------------------------------------ one block, shared

    [Fact]
    public void Each_programs_uniform_block_is_shared_by_both_stages_with_identical_offsets_in_sdls_sets()
    {
        foreach (var (name, p) in Engine.Value)
        {
            var vs = SpirvReflector.Reflect(Words(p.Vertex));
            var fs = SpirvReflector.Reflect(Words(p.Fragment));
            Assert.True(vs.BlockCount <= 1 && fs.BlockCount <= 1, name);
            if (vs.BlockCount == 1 && fs.BlockCount == 1)
            {
                Assert.Equal(vs.BlockSize, fs.BlockSize);
                var fragment = fs.Members.ToDictionary(m => m.Name);
                foreach (var m in vs.Members)
                    if (fragment.TryGetValue(m.Name, out var f)) Assert.True(m == f, $"{name}: {m} vs {f}");
            }
            // Every reflected member is in the program's block at its SPIR-V offset.
            foreach (var m in vs.Members.Concat(fs.Members))
                Assert.Equal(m, p.Reflection.Members[p.Reflection.Find(m.Name)]);

            // SDL's layout: vertex block set 1, fragment block set 3, binding 0; samplers in sets 0 and 2.
            AssertBlock(vs, Words(p.Vertex), Sdl3ShaderCompiler.VertexUniformSet, p.Vertex, name);
            AssertBlock(fs, Words(p.Fragment), Sdl3ShaderCompiler.FragmentUniformSet, p.Fragment, name);
            foreach (var s in vs.Samplers) Assert.Equal((uint)Sdl3ShaderCompiler.VertexSamplerSet, Words(p.Vertex)[s.SetWord]);
            foreach (var s in fs.Samplers) Assert.Equal((uint)Sdl3ShaderCompiler.FragmentSamplerSet, Words(p.Fragment)[s.SetWord]);
        }
    }

    private static void AssertBlock(SpirvStageInfo info, uint[] words, int set, Sdl3CompiledStage stage, string name)
    {
        if (info.BlockCount == 0)
        {
            Assert.Equal(0, stage.UniformBytes);
            return;
        }
        Assert.Equal((uint)set, words[info.BlockSetWord]);
        Assert.Equal(0u, words[info.BlockBindingWord]);
        Assert.True(stage.UniformBytes % 16 == 0 && stage.UniformBytes <= UniformLayout.Align(info.BlockSize, 16), name);
    }

    [Fact]
    public void Each_stage_pushes_only_the_bytes_it_reads()
    {
        var lit = Engine.Value["lit"];
        Assert.True(lit.Vertex.UniformBytes > 0 && lit.Vertex.UniformBytes < lit.Reflection.BlockSize / 2,
            $"lit's vertex stage pushes {lit.Vertex.UniformBytes} of {lit.Reflection.BlockSize} bytes"); // 328 of 2,128 in the spike
        Assert.Equal(1, lit.Vertex.NumUniformBuffers);
        Assert.True(lit.Fragment.UniformBytes > lit.Vertex.UniformBytes);
    }

    // ------------------------------------------------------------------ varyings

    [Fact]
    public void Varyings_match_by_name_across_the_stages_of_every_program()
    {
        foreach (var (name, p) in Engine.Value)
        {
            var outputs = SpirvReflector.Reflect(Words(p.Vertex)).Outputs.ToDictionary(o => o.Name, o => o.Location);
            foreach (var input in SpirvReflector.Reflect(Words(p.Fragment)).Inputs)
            {
                Assert.True(outputs.TryGetValue(input.Name, out var location), $"{name}: the fragment input '{input.Name}' has no vertex output");
                Assert.True(location == input.Location && location >= 0, $"{name}: '{input.Name}' is at {location} in the vertex stage, {input.Location} in the fragment stage");
            }
        }
    }

    [Fact]
    public void Varyings_declared_in_a_different_order_still_meet()
    {
        var result = Compile(
            "#version 330\nin vec3 vertexPosition;\nout vec2 a;\nout vec4 b;\nout float c;\nvoid main() { a = vec2(1.0); b = vec4(2.0); c = 3.0; gl_Position = vec4(vertexPosition, 1.0); }\n",
            "#version 330\nin float c;\nin vec4 b;\nin vec2 a;\nout vec4 o;\nvoid main() { o = b * c + vec4(a, 0.0, 0.0); }\n");
        Assert.True(result.Ok, result.Log);
        var vs = SpirvReflector.Reflect(Words(result.Program!.Vertex)).Outputs.ToDictionary(o => o.Name, o => o.Location);
        foreach (var i in SpirvReflector.Reflect(Words(result.Program.Fragment)).Inputs) Assert.Equal(vs[i.Name], i.Location);
    }

    // ------------------------------------------------------------------ samplers: slots, aliasing, arrays

    [Fact]
    public void Terrain_fits_in_16_sampler_slots_with_normal_maps_aliasing_the_albedo_units()
    {
        var terrain = Engine.Value["terrain"];
        var fs = SpirvReflector.Reflect(Words(terrain.Fragment));
        Assert.True(fs.Samplers.Count > Sdl3ShaderCompiler.MaxSamplersPerStage, $"terrain.frag declares {fs.Samplers.Count} samplers"); // 17
        Assert.True(terrain.Fragment.NumSamplers <= Sdl3ShaderCompiler.MaxSamplersPerStage);
        Assert.Equal(terrain.Fragment.SamplerUnits.Order().Distinct(), terrain.Fragment.SamplerUnits); // ascending, one slot per unit

        var words = Words(terrain.Fragment);
        int Binding(string sampler) => (int)words[fs.Samplers.Single(s => s.Name == sampler).BindingWord];
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(Binding("layerAlbedo" + (i + 4)), Binding("layerNormal" + i));
            Assert.Equal(TextureUnits.TerrainNormal + i, terrain.Fragment.SamplerUnits[Binding("layerNormal" + i)]);
        }
        foreach (var s in fs.Samplers)
            Assert.Equal(terrain.Reflection.FindTexture(s.Name), terrain.Fragment.SamplerUnits[Binding(s.Name)]);

        // The height map is read in both stages: its own slot table per stage.
        Assert.Contains(TextureUnits.TerrainHeight, terrain.Vertex.SamplerUnits);
    }

    [Fact]
    public void Sampler_arrays_are_split_into_consecutive_units_and_keep_their_reflection()
    {
        var sky = Engine.Value["sky"];
        Assert.Contains(new TextureSlot("faces", TextureUnits.FirstFree, 6), sky.Reflection.Textures);
        var names = SpirvReflector.Reflect(Words(sky.Fragment)).Samplers.Select(s => s.Name).ToHashSet();
        for (var i = 0; i < 6; i++)
        {
            Assert.Contains("faces_" + i, names);
            Assert.Contains(TextureUnits.FirstFree + i, sky.Fragment.SamplerUnits);
        }

        var dynamic = Compile(PostVertex, "#version 330\nuniform sampler2D tex[2];\nuniform int i;\nout vec4 o;\nvoid main() { o = texture(tex[i], vec2(0.0)); }\n");
        Assert.False(dynamic.Ok);
        Assert.Contains("'tex' is indexed with 'i'", dynamic.Log, StringComparison.Ordinal);
        Assert.Contains("integer literal", dynamic.Log, StringComparison.Ordinal);

        var sized = Compile(PostVertex, "#version 330\n#define N 3\nuniform sampler2D tex[N];\nout vec4 o;\nvoid main() { o = texture(tex[2], vec2(0.0)) + texture(tex[0], vec2(0.0)); }\n");
        Assert.True(sized.Ok, sized.Log);
        Assert.Contains(new TextureSlot("tex", 0, 3), sized.Program!.Reflection.Textures);
        Assert.Equal([0, 2], sized.Program.Fragment.SamplerUnits); // tex_1 is never read
    }

    private const string PostVertex = "#version 330\nin vec3 vertexPosition;\nvoid main() { gl_Position = vec4(vertexPosition, 1.0); }\n";

    // ------------------------------------------------------------------ limits and errors

    [Fact]
    public void A_stage_reading_over_4_kb_fails_with_a_message_naming_the_limit_and_the_light_settings()
    {
        var ok = Compile(PostVertex, "#version 330\nuniform vec4 big[255];\nuniform int i;\nout vec4 o;\nvoid main() { o = big[i]; }\n");
        Assert.True(ok.Ok, ok.Log); // 4,084 bytes read
        var result = Compile(PostVertex, "#version 330\nuniform vec4 big[300];\nuniform int i;\nout vec4 o;\nvoid main() { o = big[i]; }\n");

        Assert.False(result.Ok);
        Assert.Equal(Sdl3ShaderOrigin.Failed, result.Origin);
        Assert.Contains("4,096 bytes", result.Log, StringComparison.Ordinal);
        Assert.Contains("4,804 bytes", result.Log, StringComparison.Ordinal);
        Assert.Contains("MaxPointLights", result.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void Glslang_errors_name_the_users_own_line()
    {
        var result = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(
            new Sdl3SeedProgram("broken", PostVertex, "#version 330\nout vec4 o;\nvoid main() { o = undeclaredThing; }\n", "#define A 1\n#define B 2\n"), _ => null));
        Assert.False(result.Ok);
        Assert.Contains("fragment stage", result.Log, StringComparison.Ordinal);
        Assert.Contains("0:3", result.Log, StringComparison.Ordinal);
        Assert.Contains("undeclaredThing", result.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void The_vertex_wrapper_writes_a_point_size_unless_the_shader_does()
    {
        var wrapped = ShaderPreprocessor.Prepare(PostVertex, ShaderStage.Vertex, "", _ => null, GpuConventions.Sdl3);
        Assert.Contains("void main()\n{\n    gl_PointSize = 1.0;\n    yeti_user_main();", Sdl3ShaderRewrites.WritePointSize(wrapped), StringComparison.Ordinal);
        var own = wrapped.Replace("gl_Position = ", "gl_PointSize = 4.0; gl_Position = ", StringComparison.Ordinal);
        Assert.Equal(own, Sdl3ShaderRewrites.WritePointSize(own));
    }

    [Fact]
    public void The_bone_rewrite_keeps_the_following_lines_at_their_numbers()
    {
        const string source = "#version 330\n#line 48 1\nlayout(location = 6) in vec4 vertexBoneIndices; // ids\nfloat next;\n";
        var text = Sdl3ShaderRewrites.WidenBoneIndices(source);
        Assert.Equal("#version 330\n#line 48 1\nlayout(location = 6) in uvec4 yeti_vertexBoneIndices_u; // ids\n"
            + "#define vertexBoneIndices vec4(yeti_vertexBoneIndices_u)\n#line 49 1\nfloat next;\n", text);
        Assert.Equal((49, 1), Sdl3ShaderRewrites.LogicalLine(text, text.IndexOf("float next", StringComparison.Ordinal)));
        Assert.Equal("vertexBoneIndices", Sdl3ShaderRewrites.InputName("yeti_vertexBoneIndices_u"));
        Assert.Equal("vertexPosition", Sdl3ShaderRewrites.InputName("vertexPosition"));
    }

    [Fact]
    public void Sampler_arrays_in_comments_are_neither_split_nor_rejected()
    {
        var arrays = new List<(string, int)>();
        const string source = "uniform sampler2D faces[2]; // was: uniform sampler2D old[3];\n"
            + "/* faces[i] in a comment */\nvoid main() { vec4 a = texture(faces[1], vec2(0.0)); } // faces[k]\n";
        var text = Sdl3ShaderRewrites.SplitSamplerArrays(source, arrays, out var error);
        Assert.True(text != null, error);
        Assert.Contains("uniform sampler2D faces_0, faces_1;", text, StringComparison.Ordinal);
        Assert.Contains("texture(faces_1,", text, StringComparison.Ordinal);
        Assert.Contains("// was: uniform sampler2D old[3];", text, StringComparison.Ordinal); // untouched
        Assert.Contains("/* faces[i] in a comment */", text, StringComparison.Ordinal);
        Assert.Contains("// faces[k]", text, StringComparison.Ordinal);
        Assert.Equal([("faces", 2)], arrays);
        Assert.Equal("ab  \n    c", Sdl3ShaderRewrites.BlankComments("ab//\n/**/c"));
    }

    // ------------------------------------------------------------------ cache and seed

    [Fact]
    public void A_program_with_values_the_compiler_never_writes_does_not_read_back()
    {
        var p = Engine.Value["lit"];
        Assert.Equal(p.Serialize(), Sdl3CompiledProgram.Deserialize(p.Serialize()).Serialize());
        Sdl3CompiledProgram[] bad =
        [
            p with { Fragment = p.Fragment with { SamplerUnits = [3, 16] } },          // unit out of 0..15
            p with { Fragment = p.Fragment with { SamplerUnits = [5, 2] } },           // not ascending
            p with { Vertex = p.Vertex with { UniformBytes = p.Vertex.UniformBytes + 8 } }, // not in 16s
            p with { Fragment = p.Fragment with { UniformBytes = Sdl3ShaderCompiler.MaxStageUniformBytes + 16 } },
            p with { Vertex = p.Vertex with { Code = new byte[p.Vertex.Code.Length] } }, // no SPIR-V magic
        ];
        foreach (var program in bad)
            Assert.Throws<InvalidDataException>(() => Sdl3CompiledProgram.Deserialize(program.Serialize()));
    }

    [Fact]
    public void The_disk_cache_round_trips_and_treats_damage_as_a_miss()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-sdl3-cache-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var desc = Sdl3ShaderSeed.Prepare(EnginePrograms.All().First(p => p.Name == "lit"), EnginePrograms.Include);
            var compiler = new Sdl3ShaderCompiler(new Sdl3ShaderCache(dir, seed: null));

            var first = compiler.Compile(desc);
            Assert.Equal(Sdl3ShaderOrigin.Compiled, first.Origin);
            var second = new Sdl3ShaderCompiler(new Sdl3ShaderCache(dir, seed: null)).Compile(desc);
            Assert.Equal(Sdl3ShaderOrigin.Disk, second.Origin);
            Assert.Equal(first.Program!.Serialize(), second.Program!.Serialize());
            Assert.Equal(first.Program.Reflection.Members, second.Program.Reflection.Members);
            Assert.Equal(first.Program.Reflection.Textures, second.Program.Reflection.Textures);
            Assert.Equal(first.Program.Reflection.Inputs, second.Program.Reflection.Inputs);
            Assert.Equal(first.Program.Reflection.BlockSize, second.Program.Reflection.BlockSize);

            // A different define is a different key.
            var other = desc with { FragmentSource = desc.FragmentSource.Replace("#define MAX_POINT 8", "#define MAX_POINT 9", StringComparison.Ordinal) };
            Assert.NotEqual(Sdl3ShaderCache.Key(desc), Sdl3ShaderCache.Key(other));

            // Damage: a truncated file is a miss, and the recompile repairs it.
            var file = Assert.Single(Directory.GetFiles(dir));
            File.WriteAllBytes(file, File.ReadAllBytes(file)[..100]);
            Assert.Equal(Sdl3ShaderOrigin.Compiled, compiler.Compile(desc).Origin);
            Assert.Equal(Sdl3ShaderOrigin.Disk, compiler.Compile(desc).Origin);
            Assert.Throws<InvalidDataException>(() => Sdl3CompiledProgram.Deserialize(new byte[] { 1, 2, 3 }));

            // Damage that keeps the length (a flipped bit in the SPIR-V) fails the entry's hash: a miss, recompiled.
            var bytes = File.ReadAllBytes(file);
            bytes[bytes.Length / 2] ^= 0x10;
            File.WriteAllBytes(file, bytes);
            Assert.Equal(Sdl3ShaderOrigin.Compiled, compiler.Compile(desc).Origin);
            Assert.Equal(Sdl3ShaderOrigin.Disk, compiler.Compile(desc).Origin);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_checked_in_seed_is_up_to_date_and_serves_the_engines_programs()
    {
        var embedded = Sdl3ShaderSeed.Embedded;
        Assert.True(embedded != null, $"No seed embedded; run tools/sdl3-shader-seed to write {Sdl3ShaderSeed.RepoPath}.");

        // What `sdl3-shader-seed --verify` checks.
        var errors = new List<string>();
        var built = Sdl3ShaderSeed.Build(EnginePrograms.All(), EnginePrograms.Include, errors);
        Assert.Empty(errors);
        var differences = Sdl3ShaderSeed.Compare(embedded!, built);
        Assert.True(differences.Count == 0, "The seed is stale; run tools/sdl3-shader-seed:\n" + string.Join("\n", differences));
        Assert.Equal(built.ToBytes(), Sdl3ShaderSeed.FromBytes(built.ToBytes()).ToBytes());

        // The device's compiler gets engine programs from it, with no disk.
        var compiler = new Sdl3ShaderCompiler(new Sdl3ShaderCache(directory: null));
        var terrain = compiler.Compile(Sdl3ShaderSeed.Prepare(EnginePrograms.All().First(p => p.Name == "terrain"), EnginePrograms.Include));
        Assert.Equal(Sdl3ShaderOrigin.Seed, terrain.Origin);
        Assert.Equal(Engine.Value["terrain"].Serialize(), terrain.Program!.Serialize());
    }

    [Fact]
    public void A_stale_seed_is_reported_by_name()
    {
        var programs = EnginePrograms.All().Where(p => p.Name is "sky" or "batch2d").ToList();
        var seed = Sdl3ShaderSeed.Build(programs, EnginePrograms.Include, []);
        var changed = Sdl3ShaderSeed.Build([programs[0] with { Fragment = programs[0].Fragment + "\n" }, programs[1] with { Name = "renamed" }], EnginePrograms.Include, []);

        var differences = Sdl3ShaderSeed.Compare(seed, changed);
        Assert.Equal(3, differences.Count);
        Assert.Contains(differences, d => d.StartsWith(programs[0].Name + ": its source or defines changed", StringComparison.Ordinal));
        Assert.Contains("renamed: missing from the seed", differences);
        Assert.Contains(programs[1].Name + ": in the seed but no longer an engine program", differences);
    }

    // ------------------------------------------------------------------ M22: compute and storage

    private const string ComputeSource = """
        #version 450
        layout(local_size_x = 8, local_size_y = 4) in;
        layout(std430, binding = 5) buffer Out { uint outValues[]; };
        layout(std430, binding = 2) readonly buffer In { uint inValues[]; };
        layout(rgba16f, binding = 3) writeonly uniform image2D written;
        layout(rgba8, binding = 1) readonly uniform image2D read;
        uniform sampler2D texture0;
        uniform int scale;
        void main()
        {
            uint i = gl_GlobalInvocationID.x;
            vec4 t = textureLod(texture0, vec2(0.5), 0.0) + imageLoad(read, ivec2(0));
            outValues[i] = inValues[i] * uint(scale) + uint(t.r);
            imageStore(written, ivec2(gl_GlobalInvocationID.xy), t);
        }
        """;

    private static ComputeShaderDesc ComputeDesc(string source) =>
        new(ShaderPreprocessor.PrepareCompute(source, "", _ => null, GpuConventions.Sdl3), "compute test");

    /// <summary>The (set, binding) of each storage resource and sampler of patched SPIR-V, by name.</summary>
    private static Dictionary<string, (uint Set, uint Binding)> Layout(byte[] code)
    {
        var words = MemoryMarshal.Cast<byte, uint>(code).ToArray();
        var info = SpirvReflector.Reflect(words);
        var layout = new Dictionary<string, (uint, uint)>(StringComparer.Ordinal);
        foreach (var s in info.Storage) layout[s.Name] = (words[s.SetWord], words[s.BindingWord]);
        foreach (var s in info.Samplers) layout[s.Name] = (words[s.SetWord], words[s.BindingWord]);
        if (info.BlockCount > 0) layout["$block"] = (words[info.BlockSetWord], words[info.BlockBindingWord]);
        return layout;
    }

    [Fact]
    public void A_compute_shader_compiles_with_its_reflection_and_sdls_compute_layout()
    {
        var result = Sdl3ShaderCompiler.CompileComputeUncached(ComputeDesc(ComputeSource));
        Assert.True(result.Ok, result.Log);
        var c = result.Shader!;
        Assert.Equal((8, 4, 1), c.Reflection.WorkgroupSize);
        Assert.True(c.Reflection.Find("scale") >= 0);
        Assert.Equal(0, c.Reflection.FindTexture("texture0"));
        Assert.Equal(
            [new StorageSlot("Out", 5, false, true), new StorageSlot("In", 2, false, false), new StorageSlot("written", 3, true, true), new StorageSlot("read", 1, true, false)],
            c.Reflection.Storage.OrderBy(s => s.Texture).ThenBy(s => !s.Writable));
        Assert.Equal([0], c.SamplerUnits);
        Assert.Equal([1], c.ReadOnlyTextures);
        Assert.Equal([2], c.ReadOnlyBuffers);
        Assert.Equal([3], c.ReadWriteTextures);
        Assert.Equal([5], c.ReadWriteBuffers);
        Assert.Equal(16, c.UniformBytes);

        // SDL's compute sets: 0 = samplers, read-only textures, read-only buffers; 1 = read-write textures, buffers; 2 = uniforms.
        var layout = Layout(c.Code);
        Assert.Equal((0u, 0u), layout["texture0"]);
        Assert.Equal((0u, 1u), layout["read"]);
        Assert.Equal((0u, 2u), layout["In"]);
        Assert.Equal((1u, 0u), layout["written"]);
        Assert.Equal((1u, 1u), layout["Out"]);
        Assert.Equal((2u, 0u), layout["$block"]);
    }

    [Fact]
    public void Storage_read_in_graphics_stages_follows_the_samplers_in_sdls_sets()
    {
        const string vertex = """
            #version 450
            layout(std430, binding = 4) readonly buffer Offsets { vec4 offsets[]; };
            in vec3 vertexPosition;
            void main() { gl_Position = vec4(vertexPosition, 1.0) + offsets[gl_InstanceIndex]; }
            """;
        const string fragment = """
            #version 450
            layout(std430, binding = 1) readonly buffer Lights { vec4 lights[]; };
            layout(std430, binding = 4) readonly buffer Offsets { vec4 offsets[]; };
            layout(r32f, binding = 2) readonly uniform image2D heights;
            uniform sampler2D texture0;
            out vec4 finalColor;
            void main() { finalColor = texture(texture0, vec2(0.5)) * lights[0] + offsets[1] + imageLoad(heights, ivec2(0)); }
            """;
        var result = Compile(vertex, fragment);
        Assert.True(result.Ok, result.Log);
        var p = result.Program!;
        Assert.Equal([4], p.Vertex.StorageBufferSlots);
        Assert.Empty(p.Vertex.StorageTextureSlots);
        Assert.Equal([1, 4], p.Fragment.StorageBufferSlots);
        Assert.Equal([2], p.Fragment.StorageTextureSlots);
        Assert.Equal(3, p.Reflection.Storage.Count); // Offsets once, program-wide
        Assert.All(p.Reflection.Storage, s => Assert.False(s.Writable));

        Assert.Equal((0u, 0u), Layout(p.Vertex.Code)["Offsets"]);
        var fragmentLayout = Layout(p.Fragment.Code);
        Assert.Equal((2u, 0u), fragmentLayout["texture0"]);
        Assert.Equal((2u, 1u), fragmentLayout["heights"]);
        Assert.Equal((2u, 2u), fragmentLayout["Lights"]);
        Assert.Equal((2u, 3u), fragmentLayout["Offsets"]);

        // The value format keeps the slot tables.
        var back = Sdl3CompiledProgram.Deserialize(p.Serialize());
        Assert.Equal(p.Fragment.StorageBufferSlots, back.Fragment.StorageBufferSlots);
        Assert.Equal(p.Reflection.Storage, back.Reflection.Storage);
    }

    [Fact]
    public void Writing_storage_in_a_graphics_stage_fails_naming_compute()
    {
        const string vertex = """
            #version 450
            in vec3 vertexPosition;
            void main() { gl_Position = vec4(vertexPosition, 1.0); }
            """;
        const string fragment = """
            #version 450
            layout(std430, binding = 0) buffer Counter { uint count; };
            out vec4 finalColor;
            void main() { atomicAdd(count, 1u); finalColor = vec4(1.0); }
            """;
        var result = Compile(vertex, fragment);
        Assert.False(result.Ok);
        Assert.Contains("only read storage", result.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void More_storage_than_sdl_binds_per_stage_fails()
    {
        var source = new System.Text.StringBuilder("#version 450\nlayout(local_size_x = 1) in;\n");
        for (var i = 0; i < StorageSlots.PerStage + 1; i++) source.Append("layout(std430, binding = ").Append(i).Append(") buffer B").Append(i).Append(" { uint v").Append(i).Append("[]; };\n");
        source.Append("void main() {");
        for (var i = 0; i < StorageSlots.PerStage + 1; i++) source.Append(" v").Append(i).Append("[0] = 1u;");
        source.Append(" }\n");
        var result = Sdl3ShaderCompiler.CompileComputeUncached(ComputeDesc(source.ToString()));
        Assert.False(result.Ok);
        Assert.Contains("SDL3 allows 8", result.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void Compute_glslang_errors_are_reported()
    {
        var result = Sdl3ShaderCompiler.CompileComputeUncached(ComputeDesc("#version 450\nlayout(local_size_x = 1) in;\nvoid main() { undefinedThing = 1; }\n"));
        Assert.False(result.Ok);
        Assert.Contains("undefinedThing", result.Log, StringComparison.Ordinal);
    }

    private const uint OpName = 5, OpTypeImage = 25, OpTypePointer = 32, OpVariable = 59;

    /// <summary>
    /// The image type of the variable <paramref name="name"/> in SPIR-V: its <c>Dim</c> (1 = 2D, 2 = 3D), <c>Sampled</c>
    /// (1 = sampled image, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE; 2 = storage image) and <c>Image Format</c> (0 = Unknown).
    /// </summary>
    private static (uint Dim, uint Sampled, uint Format) ImageOf(byte[] code, string name)
    {
        var words = MemoryMarshal.Cast<byte, uint>(code).ToArray();
        uint id = 0;
        var images = new Dictionary<uint, (uint, uint, uint)>();
        var pointers = new Dictionary<uint, uint>();
        var variables = new Dictionary<uint, uint>();
        for (var at = 5; at < words.Length;)
        {
            var count = (int)(words[at] >> 16);
            var op = words[at] & 0xFFFF;
            if (op == OpName && System.Text.Encoding.UTF8.GetString(MemoryMarshal.AsBytes(words.AsSpan(at + 2, count - 2))).TrimEnd('\0') == name) id = words[at + 1];
            else if (op == OpTypeImage) images[words[at + 1]] = (words[at + 3], words[at + 7], words[at + 8]);
            else if (op == OpTypePointer) pointers[words[at + 1]] = words[at + 3];
            else if (op == OpVariable) variables[words[at + 2]] = words[at + 1];
            at += count;
        }
        Assert.True(id != 0, $"no variable '{name}'");
        return images[pointers[variables[id]]];
    }

    private const string ReadOnlyImagesSource = """
        #version 450
        layout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;
        layout(r32f, binding = 4) readonly uniform image2D depth; // read-only 2D: imageLoad and imageSize
        layout(binding = 1, rgba16f) uniform readonly image3D volume;
        layout(rgba16f, binding = 0) writeonly uniform image3D result;
        layout(std430, binding = 2) readonly buffer In { vec4 inValues[]; };
        uniform sampler2D texture0;
        void main()
        {
            ivec3 p = ivec3(gl_GlobalInvocationID);
            ivec2 size = imageSize(depth);
            vec4 v = imageLoad(volume, clamp(p, ivec3(0), imageSize(volume) - 1))
                + imageLoad(depth, min(p.xy, size - 1)).rrrr + inValues[p.x] + textureLod(texture0, vec2(0.5), 0.0);
            imageStore(result, p, v);
        }
        """;

    [Fact]
    public void Read_only_storage_images_compile_to_sampled_images_at_sdls_compute_bindings()
    {
        // SDL_gpu binds read-only storage textures as VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE (lavapipe's validation layers:
        // VUID-VkComputePipelineCreateInfo-layout-07990), so the SPIR-V must declare sampled images, without a format.
        var result = Sdl3ShaderCompiler.CompileComputeUncached(ComputeDesc(ReadOnlyImagesSource));
        Assert.True(result.Ok, result.Log);
        var c = result.Shader!;
        Assert.Equal((1u, 1u, 0u), ImageOf(c.Code, "depth"));
        Assert.Equal((2u, 1u, 0u), ImageOf(c.Code, "volume"));
        Assert.Equal(2u, ImageOf(c.Code, "result").Sampled); // read-write (compute) storage stays a storage image
        Assert.Equal([1, 4], c.ReadOnlyTextures);
        Assert.Equal([0], c.ReadWriteTextures);
        Assert.Contains(new StorageSlot("depth", 4, true, false), c.Reflection.Storage);
        Assert.Contains(new StorageSlot("volume", 1, true, false), c.Reflection.Storage);

        // Set 0: the sampler, then the read-only textures by slot, then the read-only buffers; set 1: the written image.
        var layout = Layout(c.Code);
        Assert.Equal((0u, 0u), layout["texture0"]);
        Assert.Equal((0u, 1u), layout["volume"]);
        Assert.Equal((0u, 2u), layout["depth"]);
        Assert.Equal((0u, 3u), layout["In"]);
        Assert.Equal((1u, 0u), layout["result"]);

        // Metal: [[texture]] sampled 0, read-only 1..2 (in slot order), read-write 3.
        var msl = Sdl3ShaderCompiler.CompileComputeUncached(ComputeDesc(ReadOnlyImagesSource), Sdl3ShaderTarget.Msl);
        Assert.True(msl.Ok, msl.Log);
        var text = System.Text.Encoding.UTF8.GetString(msl.Shader!.Code);
        Assert.Matches(@"texture3d<float> volume \[\[texture\(1\)\]\]", text);
        Assert.Matches(@"texture2d<float> depth \[\[texture\(2\)\]\]", text);
        Assert.Contains("result [[texture(3)]]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_read_only_storage_image_in_a_fragment_stage_is_a_sampled_image_after_the_samplers()
    {
        const string vertex = """
            #version 330
            in vec3 vertexPosition;
            void main() { gl_Position = vec4(vertexPosition, 1.0); }
            """;
        const string fragment = """
            #version 330
            #extension GL_ARB_shading_language_420pack : require
            #extension GL_ARB_shader_image_load_store : require
            layout(rgba16f, binding = 12) readonly uniform image3D fogVolume; // as yeti_fog.glsl
            uniform sampler2D texture0;
            out vec4 finalColor;
            void main()
            {
                ivec3 size = imageSize(fogVolume);
                finalColor = texture(texture0, vec2(0.5)) * imageLoad(fogVolume, size / 2);
            }
            """;
        var result = Compile(vertex, fragment);
        Assert.True(result.Ok, result.Log);
        var p = result.Program!;
        Assert.Equal((2u, 1u, 0u), ImageOf(p.Fragment.Code, "fogVolume"));
        Assert.Equal([12], p.Fragment.StorageTextureSlots);
        Assert.Equal([new StorageSlot("fogVolume", 12, true, false)], p.Reflection.Storage);
        var layout = Layout(p.Fragment.Code);
        Assert.Equal((2u, 0u), layout["texture0"]);
        Assert.Equal((2u, 1u), layout["fogVolume"]); // SDL's fragment set 2: samplers, then read-only storage textures
    }

    [Fact]
    public void The_read_only_image_rewrite_keeps_lines_and_comments_and_refuses_other_uses()
    {
        const string source = "#version 450\n// imageLoad(a, p) in a comment stays\nlayout(r32f, binding = 3) readonly uniform highp image2D a; // trailing\n"
            + "layout(r32f, binding = 1) writeonly uniform image2D b;\nvoid main() { imageStore(b, ivec2(0), imageLoad(a, ivec2(imageSize(a).x - 1, (1 + 2))) /* imageSize(a) */); }\n";
        var text = Sdl3ShaderRewrites.ReadOnlyImagesAsTextures(source, out var error);
        Assert.True(text != null, error);
        Assert.Contains("// imageLoad(a, p) in a comment stays", text, StringComparison.Ordinal);
        Assert.Contains(Sdl3ShaderRewrites.SamplerlessExtension + "\n#line 3 0\nlayout(binding = 3) uniform highp texture2D a; // trailing\n", text, StringComparison.Ordinal);
        Assert.Contains("layout(r32f, binding = 1) writeonly uniform image2D b;", text, StringComparison.Ordinal);
        Assert.Contains("imageStore(b, ivec2(0), texelFetch(a, ivec2(textureSize(a, 0).x - 1, (1 + 2)), 0) /* imageSize(a) */)", text, StringComparison.Ordinal);
        // Without a read-only image, the source is untouched (the GL hash and other programs' SPIR-V don't change).
        var plain = ComputeSource.Replace("readonly uniform", "uniform", StringComparison.Ordinal);
        Assert.Same(plain, Sdl3ShaderRewrites.ReadOnlyImagesAsTextures(plain, out _));

        const string passed = "#version 450\nlayout(local_size_x = 1) in;\nlayout(r32f, binding = 0) readonly uniform image2D a;\n"
            + "layout(std430, binding = 1) buffer O { float o; };\nfloat f(readonly image2D i) { return imageLoad(i, ivec2(0)).r; }\nvoid main() { o = f(a); }\n";
        var refused = Sdl3ShaderCompiler.CompileComputeUncached(ComputeDesc(passed));
        Assert.False(refused.Ok);
        Assert.Contains("read-only storage image 'a'", refused.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void Compute_and_storage_programs_translate_to_msl_with_sdls_metal_indices()
    {
        var compute = Sdl3ShaderCompiler.CompileComputeUncached(ComputeDesc(ComputeSource), Sdl3ShaderTarget.Msl);
        Assert.True(compute.Ok, compute.Log);
        var text = System.Text.Encoding.UTF8.GetString(compute.Shader!.Code);
        Assert.Contains("kernel void main0(", text, StringComparison.Ordinal);
        Assert.Empty(Sdl3MslTranslator.CheckIndices(compute.Shader));
        // [[texture]]: sampled 0, read-only storage 1, read-write 2; [[buffer]]: uniforms 0, read-only 1, read-write 2.
        Assert.Contains("[[texture(2)]]", text, StringComparison.Ordinal);
        Assert.Contains("[[buffer(2)]]", text, StringComparison.Ordinal);

        foreach (var (name, shader, log) in Sdl3ShaderSeed.ComputeToMsl()) Assert.True(shader != null, $"{name}: {log}");
        var (storageName, storage, storageLog) = Sdl3ShaderSeed.StorageToMsl();
        Assert.True(storage != null, $"{storageName}: {storageLog}");
        Assert.Empty(Sdl3MslTranslator.CheckIndices(storage));
        Assert.Contains("[[buffer(0)]]", System.Text.Encoding.UTF8.GetString(storage.Fragment.Code), StringComparison.Ordinal); // no uniforms: storage from 0
    }

    [Fact]
    public void Compute_shaders_round_trip_through_the_disk_cache_and_damage_is_a_miss()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-sdl3-compute-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var desc = ComputeDesc(ComputeSource);
            var compiler = new Sdl3ShaderCompiler(new Sdl3ShaderCache(dir, seed: null));
            var first = compiler.CompileCompute(desc);
            Assert.Equal(Sdl3ShaderOrigin.Compiled, first.Origin);
            var second = new Sdl3ShaderCompiler(new Sdl3ShaderCache(dir, seed: null)).CompileCompute(desc);
            Assert.Equal(Sdl3ShaderOrigin.Disk, second.Origin);
            Assert.Equal(first.Shader!.Serialize(), second.Shader!.Serialize());
            Assert.Equal(first.Shader.Reflection.Storage, second.Shader.Reflection.Storage);
            Assert.Equal(first.Shader.Reflection.WorkgroupSize, second.Shader.Reflection.WorkgroupSize);
            // A compute key never equals a program's, and the values validate.
            Assert.NotEqual(Sdl3ShaderCache.ComputeKey(desc), Sdl3ShaderCache.Key(new ShaderDesc(desc.Source, desc.Source)));
            Assert.Throws<InvalidDataException>(() => Sdl3CompiledCompute.Deserialize((first.Shader with { ReadWriteBuffers = [7, 3] }).Serialize()));
            Assert.Throws<InvalidDataException>(() => Sdl3CompiledProgram.Deserialize(first.Shader.Serialize()));

            var file = Assert.Single(Directory.GetFiles(dir));
            File.WriteAllBytes(file, File.ReadAllBytes(file)[..64]);
            Assert.Equal(Sdl3ShaderOrigin.Compiled, compiler.CompileCompute(desc).Origin);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
