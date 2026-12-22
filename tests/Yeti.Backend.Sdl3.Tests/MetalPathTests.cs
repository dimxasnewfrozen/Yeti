using System.Text;
using System.Text.RegularExpressions;
using SDL3;
using Yeti.Tools.Sdl3ShaderSeed;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M21 MO1 (D-075; docs/design/shipping-essentials.md 6.1): the SDL3 Metal path with no Mac. SPIRV-Cross emits MSL on any
/// OS, so every engine program is translated here and its argument indices checked against SDL's documented Metal layout
/// (SDL_CreateGPUShader; SDL_gpu_metal.m in release-3.4.20); the cache key's language dimension; and the device on a fake
/// SDL layer that reports the Metal driver. Whether Metal compiles the MSL is checked by the macOS CI job (xcrun metal);
/// whether it renders needs a real Mac.
/// </summary>
public class MetalPathTests
{
    private static readonly Lazy<List<(string Name, Sdl3CompiledProgram? Program, string Log)>> Msl =
        new(() => Sdl3ShaderSeed.ToMsl(EnginePrograms.All(), EnginePrograms.Include));

    private static readonly Regex TextureArg = new(@"(\w+) \[\[texture\((\d+)\)\]\]", RegexOptions.CultureInvariant);
    private static readonly Regex SamplerArg = new(@"(\w+)Smplr \[\[sampler\((\d+)\)\]\]", RegexOptions.CultureInvariant);
    private static readonly Regex Attribute = new(@"\[\[attribute\((\d+)\)\]\]", RegexOptions.CultureInvariant);

    private static string Text(Sdl3CompiledStage stage) => Encoding.UTF8.GetString(stage.Code);

    [Fact]
    public void Every_engine_program_and_clear_program_translates_to_msl_with_sdls_metal_indices()
    {
        var all = Msl.Value;
        // The seeded engine programs (M22: + sky capture and IBL filter, + particles gpu; S3: + GTAO, the 3 exposure meter
        // passes, the 2 depth-of-field passes; S7: + foliage, foliage depth and foliage depth cutout; S4: + the TAA resolve
        // and sharpening; the GTAO flicker fix: + the occlusion's temporal pass) and the device's clear programs (0..4 colour
        // targets; S4: targets after the first clear to zero).
        Assert.Equal(33 + 5, all.Count);
        foreach (var (name, program, log) in all)
        {
            Assert.True(program != null, $"{name}: {log}");
            Assert.Equal(Sdl3ShaderTarget.Msl, program!.Target);
            Assert.Empty(Sdl3MslTranslator.CheckIndices(program));
            foreach (var (stage, kind) in new[] { (program.Vertex, "vertex"), (program.Fragment, "fragment") })
            {
                Assert.Equal(Sdl3MslTranslator.EntryPoint, stage.EntryPoint);
                var text = Text(stage);
                Assert.Contains("#include <metal_stdlib>", text, StringComparison.Ordinal);
                Assert.Contains($"{kind} ", text, StringComparison.Ordinal);
                // Vertex buffers are SDL's, at [[buffer(14 + slot)]]: shaders never name them, they read [[stage_in]]. Storage
                // buffers (M22 S6: particles gpu) take SDL's lower indices, which CheckIndices verified above.
                if (program.Reflection.Storage.Count == 0) Assert.DoesNotMatch(@"\[\[buffer\(([1-9]|1\d)\)\]\]", text);
            }
        }
    }

    [Fact]
    public void Each_msl_texture_and_sampler_index_is_the_slot_of_its_logical_unit()
    {
        foreach (var (name, program, _) in Msl.Value)
        {
            foreach (var stage in new[] { program!.Vertex, program.Fragment })
            {
                var text = Text(stage);
                foreach (Match m in TextureArg.Matches(text))
                {
                    // M22 S8: storage images (the fog's volume) are [[texture]] arguments too, after the samplers' slots.
                    if (program.Reflection.Storage.Any(s => s.Texture && s.Name == m.Groups[1].Value)) continue;
                    var unit = Unit(program.Reflection, m.Groups[1].Value);
                    Assert.True(unit >= 0, $"{name}: no unit for '{m.Groups[1].Value}'");
                    // SDL binds slot i (texture i, sampler i) to unit SamplerUnits[i] (Sdl3GpuDevice.RecordSamplers).
                    Assert.Equal(unit, stage.SamplerUnits[int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)]);
                }
                foreach (Match m in SamplerArg.Matches(text))
                    Assert.Contains($"{m.Groups[1].Value} [[texture({m.Groups[2].Value})]]", text, StringComparison.Ordinal); // same index as its texture
            }
        }
    }

    /// <summary>A texture argument's logical unit: by name, or a split array element (<c>faces_3</c>) as its array's unit plus 3.</summary>
    private static int Unit(ShaderReflection reflection, string name)
    {
        var unit = reflection.FindTexture(name);
        if (unit >= 0) return unit;
        var underscore = name.LastIndexOf('_');
        return underscore > 0 && int.TryParse(name.AsSpan(underscore + 1), out var k) && reflection.FindTexture(name[..underscore]) is var b and >= 0 ? b + k : -1;
    }

    [Fact]
    public void Terrains_aliasing_samplers_fold_onto_one_metal_argument_per_slot()
    {
        // Layer normals 0..3 share units with layer albedos 4..7 (TextureUnits): 18 samplers on 14 slots (M22 S2: + the IBL atlas). Metal arguments
        // need distinct indices, so the aliases read their slot's first variable.
        var terrain = Msl.Value.Single(p => p.Name == "terrain").Program!;
        Assert.Equal(14, terrain.Fragment.NumSamplers);
        // M22 S8: without the fog's storage image, which follows the sampled textures.
        var indices = TextureArg.Matches(Text(terrain.Fragment)).Where(m => m.Groups[1].Value != "yetiFogVolume").Select(m => m.Groups[2].Value).ToList();
        Assert.Equal(14, indices.Count);
        Assert.Equal(indices.Count, indices.Distinct().Count());
        Assert.DoesNotContain("layerNormal0 [[texture(", Text(terrain.Fragment), StringComparison.Ordinal);
    }

    [Fact]
    public void Uniform_blocks_are_buffer_0_and_vertex_inputs_are_stage_in_attributes_at_their_locations()
    {
        foreach (var (name, program, _) in Msl.Value)
        {
            foreach (var stage in new[] { program!.Vertex, program.Fragment })
                Assert.Equal(stage.NumUniformBuffers > 0, Text(stage).Contains("[[buffer(0)]]", StringComparison.Ordinal));
            var locations = program.Reflection.Inputs.Select(i => i.Location).ToHashSet();
            // The mat4 instance transform takes four locations; reflection lists its first (as the device feeds it).
            if (locations.Contains(AttributeLocations.InstanceTransform))
                for (var column = 1; column < 4; column++) locations.Add(AttributeLocations.InstanceTransform + column);
            foreach (Match m in Attribute.Matches(Text(program.Vertex)))
                Assert.True(locations.Contains(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)), $"{name}: attribute {m.Groups[1].Value}");
            if (locations.Count > 0) Assert.Contains("[[stage_in]]", Text(program.Vertex), StringComparison.Ordinal);
        }
        var skinned = Msl.Value.Single(p => p.Name == "lit (skinned)").Program!;
        Assert.Matches(@"uint4 \w+ \[\[attribute\(" + AttributeLocations.BoneIndices + @"\)\]\]", Text(skinned.Vertex)); // the uvec4 bone indices
    }

    [Fact]
    public void Msl_keeps_spirvs_slots_uniform_bytes_and_reflection()
    {
        var p = EnginePrograms.All().Single(p => p.Name == "lit");
        var desc = Sdl3ShaderSeed.Prepare(p, EnginePrograms.Include);
        var spirv = Sdl3ShaderCompiler.CompileUncached(desc).Program!;
        var msl = Sdl3ShaderCompiler.CompileUncached(desc, Sdl3ShaderTarget.Msl).Program!;
        Assert.Equal(spirv.Vertex.SamplerUnits, msl.Vertex.SamplerUnits);
        Assert.Equal(spirv.Fragment.SamplerUnits, msl.Fragment.SamplerUnits);
        Assert.Equal((spirv.Vertex.UniformBytes, spirv.Fragment.UniformBytes), (msl.Vertex.UniformBytes, msl.Fragment.UniformBytes));
        Assert.Same(spirv.Reflection.GetType(), msl.Reflection.GetType());
        Assert.Equal(spirv.Reflection.BlockSize, msl.Reflection.BlockSize);
        Assert.Equal(Sdl3CompiledStage.SpirvEntryPoint, spirv.Vertex.EntryPoint);
    }

    // ------------------------------------------------------------------ cache

    [Fact]
    public void The_cache_key_has_a_language_dimension()
    {
        var desc = Sdl3ShaderSeed.Prepare(EnginePrograms.All()[0], EnginePrograms.Include);
        var spirv = Sdl3ShaderCache.Key(desc, Sdl3ShaderTarget.Spirv);
        var msl = Sdl3ShaderCache.Key(desc, Sdl3ShaderTarget.Msl);
        Assert.NotEqual(spirv, msl);
        Assert.Equal(spirv, Sdl3ShaderCache.Key(desc));
        Assert.Equal(msl, Sdl3ShaderCache.Key(desc, Sdl3ShaderTarget.Msl));
        Assert.Contains(Sdl3MslTranslator.Options, Sdl3ShaderCompiler.TargetKey(Sdl3ShaderTarget.Msl), StringComparison.Ordinal);
        // The seed is SPIR-V only: it is keyed by the SPIR-V key.
        var seed = Sdl3ShaderSeed.Embedded!;
        Assert.Equal(spirv, seed.KeyOf(EnginePrograms.All()[0].Name));
    }

    [Fact]
    public void On_metal_a_seeded_program_is_translated_then_read_back_from_disk_as_msl_and_spirv_stays_apart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yeti-msl-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            var desc = Sdl3ShaderSeed.Prepare(EnginePrograms.All().Single(p => p.Name == "batch2d"), EnginePrograms.Include);
            var metal = new Sdl3ShaderCompiler(new Sdl3ShaderCache(dir), Sdl3ShaderTarget.Msl);
            var first = metal.Compile(desc);
            Assert.True(first.Ok, first.Log);
            Assert.Equal(Sdl3ShaderOrigin.Seed, first.Origin); // the seed's SPIR-V, translated: no glslang
            Assert.Equal(Sdl3ShaderTarget.Msl, first.Program!.Target);

            var again = new Sdl3ShaderCompiler(new Sdl3ShaderCache(dir), Sdl3ShaderTarget.Msl).Compile(desc);
            Assert.Equal(Sdl3ShaderOrigin.Disk, again.Origin);
            Assert.Equal(first.Program.Vertex.Code, again.Program!.Vertex.Code);
            Assert.Equal(Sdl3MslTranslator.EntryPoint, again.Program.Fragment.EntryPoint);

            var vulkan = new Sdl3ShaderCompiler(new Sdl3ShaderCache(dir), Sdl3ShaderTarget.Spirv).Compile(desc);
            Assert.Equal(Sdl3ShaderOrigin.Seed, vulkan.Origin);
            Assert.Equal(Sdl3ShaderTarget.Spirv, vulkan.Program!.Target);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void An_msl_program_round_trips_and_damaged_msl_is_refused()
    {
        var program = Msl.Value.Single(p => p.Name == "lit").Program!;
        var back = Sdl3CompiledProgram.Deserialize(program.Serialize());
        Assert.Equal(Sdl3ShaderTarget.Msl, back.Target);
        Assert.Equal(program.Fragment.Code, back.Fragment.Code);
        Assert.Equal(program.Fragment.EntryPoint, back.Fragment.EntryPoint);

        var damaged = program with { Vertex = program.Vertex with { Code = Encoding.UTF8.GetBytes("not metal") } };
        Assert.Throws<InvalidDataException>(() => Sdl3CompiledProgram.Deserialize(damaged.Serialize()));
        var renamed = program with { Fragment = program.Fragment with { EntryPoint = "elsewhere" } };
        Assert.Throws<InvalidDataException>(() => Sdl3CompiledProgram.Deserialize(renamed.Serialize()));
    }

    // ------------------------------------------------------------------ natives (every OS; on macOS the osx-* ones)

    /// <summary>
    /// The SDL3 backend's natives load on this OS without a window or GPU (M21 MO2 runs this on macOS): SDL3 itself, and
    /// raylib's audio decoding, which the SDL3 backend keeps (raudio). glslang and SPIRV-Cross load in the MSL tests
    /// above; raylib's image decoding in <see cref="ImporterTests"/>.
    /// </summary>
    [Fact]
    public void Sdl3_and_raylibs_audio_decoding_natives_load()
    {
        Assert.Equal(3_004_020, SDL.GetVersion()); // SDL3-CS 3.4.20's native: SDL_VERSIONNUM(3, 4, 20)

        // 0.1 s of 16-bit mono silence at 8 kHz as a WAV file.
        const int rate = 8000, frames = 800;
        var wav = new byte[44 + frames * 2];
        var w = new BinaryWriter(new MemoryStream(wav));
        w.Write("RIFF"u8);
        w.Write(36 + frames * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1); // PCM
        w.Write((short)1); // mono
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(frames * 2);
        var audio = new Yeti.Backend.Raylib.RaylibAudio();
        Assert.True(audio.TryDecodeWave(wav, ".wav", out var wave, out var duration));
        Assert.Equal(0.1f, duration, 3);
        audio.ReleaseWave(wave);
    }

    // ------------------------------------------------------------------ device on a fake Metal driver

    private const string Vertex = """
        #version 330
        in vec2 vertexPosition;
        in vec4 vertexColor;
        out vec4 tint;
        void main() { tint = vertexColor; gl_Position = vec4(vertexPosition, 0.0, 1.0); }
        """;

    private const string Fragment = """
        #version 330
        in vec4 tint;
        uniform sampler2D texture0;
        out vec4 finalColor;
        void main() { finalColor = texture(texture0, vec2(0.5)) * tint; }
        """;

    private static (Sdl3GpuDevice Device, FakeSdlGpu Api) MakeMetal(bool hasD24 = false)
    {
        var api = new FakeSdlGpu { DriverName = "metal", HasD24 = hasD24 };
        return (new Sdl3GpuDevice(api, null, new DeviceOptions(ShaderCacheDirectory: "")), api);
    }

    [Fact]
    public void A_metal_device_hands_sdl_msl_with_entry_main0_and_names_itself_metal()
    {
        var (device, api) = MakeMetal();
        using (device)
        {
            Assert.StartsWith("SDL3 Metal", device.Name, StringComparison.Ordinal);
            var c = device.Conventions;
            var result = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(Vertex, ShaderStage.Vertex, "", _ => null, c),
                ShaderPreprocessor.Prepare(Fragment, ShaderStage.Fragment, "", _ => null, c), "test"));
            Assert.True(result.Ok, result.Log);
            Assert.Equal(2, api.Shaders.Count);
            Assert.All(api.Shaders, s => Assert.Equal((SDL.GPUShaderFormat.MSL, "main0"), (s.Format, s.EntryPoint)));
            Assert.Contains("[[texture(0)]]", Encoding.UTF8.GetString(api.Shaders[1].Code), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Without_d24_depth24_is_d32f_as_on_apple_silicon()
    {
        var (device, api) = MakeMetal(hasD24: false);
        using (device)
        {
            device.CreateTexture(new TextureDesc(16, 16, TextureFormat.Depth24, TextureUsage.RenderTarget));
            Assert.Contains(api.Log, l => l.StartsWith("CreateTexture D32Float 16x16", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void On_metal_the_defaults_stream_steps_per_instance_and_grows_with_the_instance_count()
    {
        // SDL's Metal driver copies a pitch into MTLVertexBufferLayoutDescriptor.stride, and Metal rejects stride 0 for
        // per-vertex stepping; Vulkan keeps pitch 0 (Sdl3GpuDeviceTests).
        var (device, api) = MakeMetal();
        using (device)
        {
            var c = device.Conventions;
            var shader = device.CreateShader(new ShaderDesc(ShaderPreprocessor.Prepare(Vertex, ShaderStage.Vertex, "", _ => null, c),
                ShaderPreprocessor.Prepare(Fragment, ShaderStage.Fragment, "", _ => null, c), "test")).Shader;
            var layout = new VertexLayout(new VertexStream(8, false, new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2)));
            var pipeline = device.GetPipeline(new PipelineDesc(shader, layout, Primitive.Triangles, BlendState.None, DepthState.None, CullMode.None, true,
                ColorMask.All, new TargetFormats(TextureFormat.Rgba8)));
            var (buffers, _, _) = api.Pipelines[^1];
            Assert.Equal((1u, 48u, SDL.GPUVertexInputRate.Instance), (buffers[1].Slot, buffers[1].Pitch, buffers[1].InputRate));
            Assert.Equal(Sdl3GpuDevice.DefaultsInitialInstances, device.DefaultsCapacity);

            var target = device.CreateTexture(new TextureDesc(64, 64, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget));
            var vertices = device.CreateBuffer(new BufferDesc(24, BufferUsage.Vertex));
            var cmd = device.BeginFrame(64, 64)!;
            cmd.BeginRenderPass(new RenderPassDesc(1, new ColorAttachment(target, LoadOp.Load, StoreOp.Store, default)));
            cmd.BindPipeline(pipeline);
            cmd.BindVertexBuffers(0, [new BufferSlice(vertices, 0, 24)]);
            cmd.Draw(3);
            cmd.Draw(3, instanceCount: 100);
            cmd.EndRenderPass();
            api.Log.Clear();
            device.EndFrame(cmd);
            Assert.Equal(128, device.DefaultsCapacity);
            var defaultsBinds = api.Log.Where(l => l.StartsWith("BindVertexBuffers 1 ", StringComparison.Ordinal)).Distinct().ToList();
            Assert.Equal(2, defaultsBinds.Count); // the first buffer, then the grown one
        }
    }
}
