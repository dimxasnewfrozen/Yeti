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

    private static uint[] Words(Sdl3CompiledStage stage) => MemoryMarshal.Cast<byte, uint>(stage.Spirv).ToArray();

    // ------------------------------------------------------------------ every program

    [Fact]
    public void Every_engine_program_and_variant_compiles_and_the_max_limit_lit_fits()
    {
        Assert.Equal(18, Engine.Value.Count);
        foreach (var (name, p) in Engine.Value)
        {
            Assert.True(p.Vertex.Spirv.Length > 20 && p.Fragment.Spirv.Length > 20, name);
            Assert.Equal(0x07230203u, Words(p.Vertex)[0]); // the SPIR-V magic
            Assert.True(p.Reflection.BlockSize <= Sdl3ShaderCompiler.MaxUniformBlockBytes, name);
        }

        foreach (var variant in new[] { ("", "lit"), (EnginePrograms.SkinningDefine, "lit skinned") })
        {
            var result = Sdl3ShaderCompiler.CompileUncached(Sdl3ShaderSeed.Prepare(
                new Sdl3SeedProgram(variant.Item2, EnginePrograms.Read("lit.vert"), EnginePrograms.Read("lit.frag"), MaxLightDefines, variant.Item1),
                EnginePrograms.Include));
            Assert.True(result.Ok, result.Log);
            Assert.InRange(result.Program!.Reflection.BlockSize, 8_000, Sdl3ShaderCompiler.MaxUniformBlockBytes); // 11,360 in the design spike
        }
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
        Assert.Equal(TextureUnits.Bones, skinned.Vertex.SamplerUnits.Single());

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
    public void A_block_over_16_kb_fails_with_a_message_naming_the_limit_and_the_light_settings()
    {
        var ok = Compile(PostVertex, "#version 330\nuniform vec4 big[1000];\nuniform int i;\nout vec4 o;\nvoid main() { o = big[i]; }\n");
        Assert.True(ok.Ok, ok.Log); // 16,004 bytes
        var result = Compile(PostVertex, "#version 330\nuniform vec4 big[1100];\nuniform int i;\nout vec4 o;\nvoid main() { o = big[i]; }\n");

        Assert.False(result.Ok);
        Assert.Equal(Sdl3ShaderOrigin.Failed, result.Origin);
        Assert.Contains("16,384 bytes", result.Log, StringComparison.Ordinal);
        Assert.Contains("17,604 bytes", result.Log, StringComparison.Ordinal);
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

    // ------------------------------------------------------------------ cache and seed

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
}
