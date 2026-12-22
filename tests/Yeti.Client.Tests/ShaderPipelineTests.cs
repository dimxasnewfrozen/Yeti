using System.Numerics;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M19 S5 (D-073): shaders and uniforms through the device, without a GPU. The preprocessor (defines, includes,
/// vertex input locations, the logical texture-unit table, the <c>main</c> wrapper, <c>yeti_platform.glsl</c>), the
/// reflection and <see cref="UniformWriter"/> layout, the variant cache, and a user surface shader, a
/// <see cref="PostEffect"/> shader and every engine shader compiled through the same path on the
/// <see cref="RecordingDevice"/>. The GL side (sampler units set at link, raylib's location table on the transitional
/// raylib shader, no stale uniform after raylib changed one) is checked on a real GPU by the device self-test
/// (Sandbox3D <c>--device-selftest</c>, gated GUI test).
/// </summary>
public class ShaderPipelineTests
{
    private static readonly GpuConventions Gl = GpuConventions.OpenGl;

    // ------------------------------------------------------------------ preprocessor

    [Fact]
    public void Stage_define_and_caller_defines_go_right_after_the_version_line()
    {
        var vs = ShaderPreprocessor.Prepare("#version 330\nvoid main() {}\n", ShaderStage.Vertex, "#define MAX_POINT 3\n", _ => null, Gl);
        var fs = ShaderPreprocessor.Prepare("#version 330\nvoid main() {}\n", ShaderStage.Fragment, "", _ => null, Gl);

        Assert.StartsWith("#version 330\n#define YETI_VERTEX 1\n#define MAX_POINT 3\n", vs, StringComparison.Ordinal);
        Assert.StartsWith("#version 330\n#define YETI_FRAGMENT 1\n", fs, StringComparison.Ordinal);
        Assert.StartsWith("#define YETI_FRAGMENT 1\n", ShaderPreprocessor.Prepare("void main() {}", ShaderStage.Fragment, "", _ => null, Gl),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Includes_expand_recursively_once_each_and_leave_comments_and_unknown_names()
    {
        var files = new Dictionary<string, string>
        {
            ["a.glsl"] = "// a\n#include \"b.glsl\"\nfloat a;\n",
            ["b.glsl"] = "float b;\n",
        };
        const string source = """
            #include "a.glsl"
            #include "b.glsl"   // already in through a.glsl
            /*
            #include "a.glsl"
            */
            #include "missing.glsl"
            """;
        var text = ShaderPreprocessor.ExpandIncludes(source, name => files.GetValueOrDefault(name));

        Assert.Equal(1, Count(text, "float a;"));
        Assert.Equal(1, Count(text, "float b;"));
        Assert.Contains("/*\n#include \"a.glsl\"\n*/", text, StringComparison.Ordinal); // inside a block comment: as written
        Assert.Contains("#include \"missing.glsl\"", text, StringComparison.Ordinal);  // nobody knows it: the compiler rejects it

        // Too deep (17 distinct levels) is an error rather than a stack overflow.
        Assert.Throws<InvalidDataException>(() => ShaderPreprocessor.ExpandIncludes("#include \"0\"\n",
            name => int.Parse(name, System.Globalization.CultureInfo.InvariantCulture) is var n && n < 30 ? $"#include \"{n + 1}\"\n" : ""));
    }

    [Fact]
    public void An_include_cycle_is_cut_by_the_once_rule()
    {
        var files = new Dictionary<string, string> { ["x"] = "#include \"y\"\nint x;\n", ["y"] = "#include \"x\"\nint y;\n" };
        var text = ShaderPreprocessor.ExpandIncludes("#include \"x\"\n", name => files.GetValueOrDefault(name));

        Assert.Equal(1, Count(text, "int x;"));
        Assert.Equal(1, Count(text, "int y;"));
    }

    [Fact]
    public void The_platform_include_is_generated_from_the_conventions()
    {
        var fs = ShaderPreprocessor.Prepare("#version 330\n#include \"yeti_platform.glsl\"\nout vec4 c;\nvoid main() { c = yetiFragCoord(); }\n",
            ShaderStage.Fragment, "", _ => null, Gl);

        Assert.Contains("vec4 yetiFragCoord()", fs, StringComparison.Ordinal);
        Assert.Contains("return gl_FragCoord;", fs, StringComparison.Ordinal);               // GL: lower-left origin already
        Assert.Contains("return ndc * 0.5 + 0.5;", fs, StringComparison.Ordinal);           // today's NDC -> uv expression
        Assert.Contains("gl_FrontFacing != (flipFacing != 0)", fs, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => ShaderPreprocessor.PlatformSource(new GpuConventions(false, true, true)));
    }

    [Fact]
    public void Known_vertex_inputs_get_raylibs_locations_and_others_are_left_alone()
    {
        const string source = """
            #version 330
            in vec3 vertexPosition;
              in highp vec2 vertexTexCoord;
            layout(location = 9) in vec3 vertexNormal;
            in vec4 vertexColor;
            in vec4 myOwnInput;
            in mat4 instanceTransform;
            float f(in vec3 vertexTangent) { return 0.0; }
            void main() {}
            """;
        var vs = ShaderPreprocessor.Prepare(source, ShaderStage.Vertex, "", _ => null, Gl);

        Assert.Contains("layout(location = 0) in vec3 vertexPosition;", vs, StringComparison.Ordinal);
        Assert.Contains("  layout(location = 1) in highp vec2 vertexTexCoord;", vs, StringComparison.Ordinal);
        Assert.Contains("layout(location = 9) in vec3 vertexNormal;", vs, StringComparison.Ordinal); // its own layout wins
        Assert.Contains("layout(location = 3) in vec4 vertexColor;", vs, StringComparison.Ordinal);
        Assert.Contains("\nin vec4 myOwnInput;", vs, StringComparison.Ordinal);
        Assert.Contains("layout(location = 10) in mat4 instanceTransform;", vs, StringComparison.Ordinal);
        Assert.Contains("float f(in vec3 vertexTangent)", vs, StringComparison.Ordinal); // a parameter, not an input

        // Fragment inputs are varyings: never given vertex locations.
        var fs = ShaderPreprocessor.Prepare("#version 330\nin vec4 vertexColor;\nvoid main() {}\n", ShaderStage.Fragment, "", _ => null, Gl);
        Assert.DoesNotContain("layout", fs, StringComparison.Ordinal);
    }

    [Fact]
    public void Main_is_renamed_and_wrapped()
    {
        var fs = ShaderPreprocessor.Prepare("#version 330\nout vec4 c;\nvoid main(void)\n{\n    c = vec4(1.0);\n}\n", ShaderStage.Fragment, "", _ => null, Gl);

        Assert.Contains("void " + ShaderPreprocessor.UserMain + "()\n{\n    c = vec4(1.0);", fs, StringComparison.Ordinal);
        Assert.EndsWith("void main()\n{\n    " + ShaderPreprocessor.UserMain + "();\n}\n", fs, StringComparison.Ordinal);
        Assert.Equal(1, Count(fs, "void main()"));
        Assert.Equal("float f();", ShaderPreprocessor.WrapMain("float f();", Gl)); // no main: unchanged

        // A backend with 0..1 clip depth (SDL3, M20) gets the depth fix-up in the vertex stage, after the user's main.
        var sdl = ShaderPreprocessor.WrapMain("void main() { gl_Position = vec4(0.0); }", new GpuConventions(false, true, true));
        Assert.Contains("gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;", sdl, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ unit table, reflection, writer

    [Fact]
    public void The_texture_unit_table_keeps_the_documented_contract()
    {
        Assert.Equal(0, TextureUnits.Fixed("texture0"));
        Assert.Equal((1, 4), (TextureUnits.FirstMaterial, TextureUnits.LastMaterial));
        Assert.Equal(13, TextureUnits.Fixed("yetiBones"));
        Assert.Equal(14, TextureUnits.Fixed("shadowMap"));
        Assert.Equal(15, TextureUnits.Fixed("localShadowMap"));
        Assert.Equal(GpuSkinning.BoneSlot, TextureUnits.Bones);
        Assert.Equal(LitShader.ShadowSlot, TextureUnits.ShadowMap);
        Assert.Equal(LitShader.LocalShadowSlot, TextureUnits.LocalShadowMap);
        Assert.Equal(SkyRenderer.FirstUnit, TextureUnits.Fixed("panorama"));
        Assert.Equal(-1, TextureUnits.Fixed("myNoise"));
    }

    [Fact]
    public void Reflection_gives_sampler_arrays_consecutive_units_and_unknown_samplers_the_lowest_free_ones()
    {
        var r = ShaderReflection.Build([("tint", UniformType.Vec4, 1)],
            [("texture0", 1), ("faces", 6), ("noise", 1), ("ramp", 2), ("shadowMap", 1)], [new VertexInput("vertexPosition", 0)]);

        Assert.Equal(new TextureSlot("faces", 5, 6), r.Textures[1]);  // the sky's units 5..10
        Assert.Equal(1, r.FindTexture("noise"));
        Assert.Equal(new TextureSlot("ramp", 2, 2), r.Textures[3]);    // two free units in a row: 2 and 3
        Assert.Equal(14, r.FindTexture("shadowMap"));
        Assert.Equal(0, r.FindInput("vertexPosition"));
        Assert.Equal(-1, r.FindInput("vertexNormal"));
        Assert.Equal(-1, ShaderReflection.Empty.Find("anything"));
        Assert.Equal(0, ShaderReflection.Empty.BlockSize);
    }

    [Fact]
    public void The_writer_clamps_arrays_to_the_programs_length_and_ignores_empty_ones()
    {
        var r = ShaderReflection.Build([("lights", UniformType.Vec3, 2), ("count", UniformType.Int, 1)], [], []);
        var block = new byte[r.BlockSize];
        var w = new UniformWriter(new GpuShader(1), r, block);
        w.SetArray(r.Find("lights"), [new Vector3(1, 2, 3), new Vector3(4, 5, 6), new Vector3(7, 8, 9)]); // a driver may report fewer elements
        w.SetArray(r.Find("count"), ReadOnlySpan<int>.Empty);
        var done = w.Done();

        Assert.True(done.IsSet(r.Find("lights")));
        Assert.False(done.IsSet(r.Find("count")));                // nothing given: the member stays as it was
        var lights = r.Members[r.Find("lights")];
        Assert.Equal(4f, BitConverter.ToSingle(block, lights.Offset + lights.Stride));
        Assert.Equal(32, lights.Size);                            // two std140 elements, nothing written past them
    }

    // ------------------------------------------------------------------ the variant cache

    [Fact]
    public void The_variant_cache_compiles_each_key_once_and_remembers_failures()
    {
        var device = new RecordingDevice();
        var cache = new ShaderVariantCache();
        var compiles = 0;
        GpuProgram? Compile(bool ok)
        {
            compiles++;
            return ok ? GpuProgram.Compile(device, "#version 330\nvoid main() {}\n", "#version 330\nvoid main() {}\n", "", "v", out _) : null;
        }

        var lit = cache.GetOrCompile(ShaderVariant.None, () => Compile(true));
        Assert.Same(lit, cache.GetOrCompile(ShaderVariant.None, () => Compile(true)));
        Assert.Null(cache.GetOrCompile(ShaderVariant.Skinned, () => Compile(false)));
        Assert.Null(cache.GetOrCompile(ShaderVariant.Skinned, () => Compile(true))); // a failure isn't retried
        Assert.Equal(2, compiles);
        Assert.True(cache.Tried(ShaderVariant.Skinned));
        Assert.False(cache.TryGet(ShaderVariant.Skinned, out _));
        Assert.False(cache.Tried(ShaderVariant.Shadow | ShaderVariant.Skinned));

        var released = new List<GpuProgram>();
        cache.Clear(released.Add);
        Assert.Equal([lit!], released);
        Assert.Equal(0, cache.Count);
    }

    // ------------------------------------------------------------------ user and engine shaders on the recording device

    private const string UserSurfaceFragment = """
        #version 330
        #include "yeti_lighting.glsl"
        in vec3 fragPosition;
        in vec2 fragTexCoord;
        in vec3 fragNormal;
        uniform sampler2D texture0;
        uniform sampler2D noise;      // a MaterialUniforms texture
        uniform vec4 colDiffuse;
        uniform float strength;       // a MaterialUniforms value
        out vec4 finalColor;
        void main()
        {
            vec3 n = yetiFacingNormal(fragNormal);
            vec3 albedo = texture(texture0, fragTexCoord).rgb * colDiffuse.rgb * texture(noise, fragTexCoord).r * strength;
            finalColor = vec4(yetiFog(yetiLight(albedo, fragPosition, n), fragPosition), 1.0);
        }
        """;

    private const string UserSurfaceVertex = """
        #version 330
        #include "yeti_vertex.glsl"
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        in vec3 vertexNormal;
        uniform float time;
        out vec3 fragPosition;
        out vec2 fragTexCoord;
        out vec3 fragNormal;
        void main()
        {
            vec3 position = vertexPosition + vec3(sin(time), 0.0, 0.0);
            vec4 world = yetiModelMatrix() * vec4(position, 1.0);
            fragPosition = world.xyz;
            fragTexCoord = vertexTexCoord;
            fragNormal = vertexNormal;
            gl_Position = yetiClipPosition(position, world.xyz);
        }
        """;

    [Fact]
    public void A_user_surface_shader_and_its_variants_compile_through_the_device()
    {
        var device = new RecordingDevice();
        var asset = new ShaderAsset { Surface = true, Source = UserSurfaceFragment, VertexSource = UserSurfaceVertex };
        var defines = new Lighting().FreezeDefines();

        var lit = ShaderLoader.CompileVariant(device, asset, ShaderVariant.None, defines, "user", out var log);
        Assert.True(lit != null, log);
        var r = lit!.Reflection;
        Assert.Equal(new Lighting().MaxPointLights, r.Members[r.Find("pointColor")].ArrayLength); // the light-limit defines
        Assert.True(r.Find("viewPos") >= 0 && r.Find("strength") >= 0 && r.Find("flipFacing") >= 0);
        Assert.Equal(0, r.FindTexture("texture0"));
        Assert.Equal(1, r.FindTexture("noise"));     // material textures land on units 1..4
        Assert.Equal(14, r.FindTexture("shadowMap"));
        Assert.Equal(15, r.FindTexture("localShadowMap"));
        Assert.Equal(10, r.FindInput("instanceTransform"));
        Assert.True(InstancedDrawer.Supports(lit));
        Assert.True(lit.Find("strength", UniformType.Float) >= 0);
        Assert.Equal(-1, lit.Find("strength", UniformType.Vec4)); // declared otherwise: skipped, as GL skips it

        var shadow = ShaderLoader.CompileVariant(device, asset, ShaderVariant.Shadow, defines, "user (shadow)", out log);
        Assert.True(shadow != null, log);
        Assert.True(shadow!.Find("time") >= 0);       // the .vert's animation runs in the shadow pass too
        var skinned = ShaderLoader.CompileVariant(device, asset, ShaderVariant.Skinned, defines, "user (skinned)", out log);
        Assert.True(skinned != null, log);
        Assert.Equal(13, skinned!.Reflection.FindTexture("yetiBones"));
        Assert.Equal(15, skinned.Reflection.FindInput("instanceBoneOffset"));
        Assert.True(InstancedDrawer.SupportsSkinned(skinned));
    }

    [Fact]
    public void A_post_effect_shader_compiles_through_the_device_with_its_loose_uniforms()
    {
        const string effect = """
            #version 330
            #include "yeti_platform.glsl"
            in vec2 fragTexCoord;
            in vec4 fragColor;
            uniform sampler2D texture0;
            uniform sampler2D lut;        // a PostEffect texture uniform
            uniform vec2 resolution;
            uniform float time;
            uniform vec4 tint;
            out vec4 finalColor;
            void main()
            {
                vec2 px = yetiFragCoord().xy / resolution;
                finalColor = texture(texture0, fragTexCoord) * tint * texture(lut, px) + vec4(sin(time));
            }
            """;
        var device = new RecordingDevice();
        var program = ShaderLoader.CompileVariant(device, new ShaderAsset { Source = effect }, ShaderVariant.None, "", "effect", out var log);

        Assert.True(program != null, log);
        Assert.True(program!.Find("resolution", UniformType.Vec2) >= 0);
        Assert.True(program.Find("time", UniformType.Float) >= 0);
        Assert.True(program.Find("tint", UniformType.Vec4) >= 0);
        Assert.Equal(0, program.FindTexture("texture0"));
        Assert.Equal(1, program.FindTexture("lut"));
        Assert.Equal(AttributeLocations.Position, program.FindInput("vertexPosition")); // post.vert, with its locations
    }

    [Fact]
    public void Every_engine_shader_compiles_through_the_preprocessor()
    {
        var device = new RecordingDevice();
        var defines = new Lighting().FreezeDefines();
        (string Vertex, string Fragment, string Defines)[] pairs =
        [
            ("lit.vert", "lit.frag", defines),
            ("shadow.vert", "shadow.frag", defines),
            ("shadow.vert", "shadow_cutout.frag", defines),
            ("terrain.vert", "terrain.frag", defines),
            ("decal.vert", "decal.frag", defines),
            ("impostor.vert", "impostor.frag", defines),
            ("impostor.vert", "impostor_depth.frag", defines),
            ("impostor_bake.vert", "impostor_bake.frag", ""),
            ("sky.vert", "sky.frag", ""),
            ("post.vert", "post_final.frag", ""),
            ("post.vert", "bloom_down.frag", ""),
            ("post.vert", "bloom_up.frag", ""),
            ("post.vert", "ssao.frag", ""),
            ("post.vert", "ssao_blur.frag", ""),
            // M22 S3: GTAO, the fragment auto-exposure meter and depth of field
            ("post.vert", "gtao.frag", ""),
            ("post.vert", "exposure_lum.frag", ""),
            ("post.vert", "exposure_reduce.frag", ""),
            ("post.vert", "exposure_adapt.frag", ""),
            ("post.vert", "dof_prepare.frag", ""),
            ("post.vert", "dof_bokeh.frag", ""),
        ];
        var programs = new Dictionary<string, GpuProgram>();
        foreach (var (vertex, fragment, d) in pairs)
        {
            var program = GpuProgram.Compile(device, LitShader.ReadResource(vertex), LitShader.ReadResource(fragment), d, fragment, out var log);
            Assert.True(program != null, $"{vertex} + {fragment}: {log}");
            programs[fragment] = program!;
        }

        var sky = programs["sky.frag"].Reflection;
        Assert.Contains(new TextureSlot("faces", 5, 6), sky.Textures);
        Assert.Equal(5, sky.FindTexture("panorama"));
        var decal = programs["decal.frag"].Reflection;
        Assert.Equal((0, 1, 2), (decal.FindTexture("texture0"), decal.FindTexture("normalMap"), decal.FindTexture("depthCopy")));
        var terrain = programs["terrain.frag"].Reflection;
        Assert.Equal(0, terrain.FindTexture("terrainHeight"));
        Assert.Equal(3, terrain.FindTexture("layerAlbedo0"));
        Assert.Equal(7, terrain.FindTexture("layerNormal0"));
        Assert.Equal(1, programs["impostor.frag"].Reflection.FindTexture("texture1")); // the normal atlas, raylib's map 1
        // The engine writes these with fixed types: the declarations must agree, or the writer would reject them.
        var post = programs["post_final.frag"];
        Assert.True(post.Find("tint", UniformType.Vec3) >= 0 && post.Find("toneMapper", UniformType.Int) >= 0);
        Assert.Equal(64, programs["ssao.frag"].Reflection.Members[programs["ssao.frag"].Find("kernel")].ArrayLength);
        // M20: the sky takes the scene's fog (below the horizon), SSAO fades with fog and depth precision, and the blur
        // reads depth by texel.
        Assert.True(programs["sky.frag"].Find("fog", UniformType.Vec4) >= 0);
        Assert.True(programs["ssao.frag"].Find("fog", UniformType.Vec3) >= 0 && programs["ssao.frag"].Find("depthStep", UniformType.Float) >= 0);
        Assert.True(programs["ssao_blur.frag"].Find("depthTexel", UniformType.Vec2) >= 0);
        // M22 S3: the composite's new inputs, with the types PostProcessor writes.
        Assert.True(post.Find("dofLens", UniformType.Vec4) >= 0 && post.Find("autoExposure", UniformType.Int) >= 0
            && post.Find("bloomScale", UniformType.Float) >= 0 && post.Find("invProjection", UniformType.Mat4) >= 0);
        Assert.True(post.Reflection.FindTexture("exposureTex") >= 0 && post.Reflection.FindTexture("dirtTex") >= 0);
        Assert.True(programs["exposure_adapt.frag"].Find("speed", UniformType.Vec3) >= 0);
    }

    /// <summary>
    /// M20 T0 (D-074): the SDL3 conventions (clip-Y negation, <c>#line</c> directives) must not touch GL. The hash is of
    /// the GL text of every engine program as M19 prepared it, measured before T0's preprocessor change, and updated
    /// for the shader changes of the M20 parity pass (SSAO fades and texel fetches, the fixed-point dither, the fogged sky
    /// below the horizon, the SSAO texel clamp), M22 S2 (PBR, image-based lighting, the sky capture) and M22 S3 (the
    /// post stack: the composite's linear decode, exposure, AgX and ACES fitted, depth of field and lens dirt; bloom's
    /// decode; and the new GTAO, exposure and depth-of-field shaders, added to the list) and M22 S5 (clustered lighting:
    /// yeti_lighting.glsl's cluster loop and debug overlay behind <c>#ifdef YETI_CLUSTERS</c>, which GL never defines, and
    /// the <c>yeti_clusters.glsl</c> include, empty on GL), and M22 S4 (the motion vectors' and reflections' blocks in
    /// yeti_vertex.glsl, lit.vert, lit.frag and foliage.vert, the specular hook in yeti_lighting.glsl: all inside
    /// <c>#ifdef YETI_GBUFFER</c>, which GL never defines), and M22 S8 (volumetric fog: the <c>yeti_fog.glsl</c> include,
    /// empty on GL, in yeti_lighting.glsl and sky.frag, yetiFog's and the sky's volume lookups behind <c>#ifdef
    /// YETI_FOG_VOLUME</c>, which GL never defines, and sky.frag including yeti_brdf.glsl in both variants), and M22 S9 (normal maps
    /// rebuild Z from X and Y in lit.frag, terrain.frag and decal.frag, for two-channel BC5 maps), which change the sources,
    /// not the preprocessing. Updated deliberately for M23 A6b (D-077): <c>yeti_platform.glsl</c> gained <c>yetiDepth</c>
    /// (the identity on GL and SDL3; reverse-Z decoding on the native backend), every depth-texture read goes through it,
    /// and the post shaders that read depth include <c>yeti_platform.glsl</c>; lit.frag's and impostor.frag's dithers read
    /// <c>yetiFragCoord()</c> (GL: <c>gl_FragCoord</c>): GL's text changes, its output doesn't. Updated for M23b B2: lit.frag's
    /// discards go through <c>YETI_DISCARD</c> (yeti_lighting.glsl: <c>discard</c>, or <c>demote</c> in the native ray-traced
    /// shadows variant); GL's text changes, its output doesn't (GL captures identical to B1's). Updated for M23b B3a:
    /// yeti_lighting.glsl gained the <c>YETI_RT_GI</c> blocks (the probe volume's include and its use in yetiShadePbr), which
    /// GL never defines; GL's text changes, its output doesn't. Updated for M23b B7a: the <c>YETI_RT_GI</c> blocks gained the
    /// specular occlusion (and <c>yetiEnvSkyShare</c>); GL's text changes, its output doesn't. Updated for M24 A1: yeti_lighting.glsl
    /// gained <c>yetiShadePbrFoliage</c> (yetiShadePbr calls it with no translucency and no foliage), lit.frag its coverage
    /// modes (behind <c>#ifdef YETI_V2</c>) and translucency (a zero constant on GL, which has no <c>YETI_CLUSTERS</c>), and
    /// foliage.vert the blade width; GL's text changes, its output doesn't. Updated for M24 A3: lit.vert and shadow.vert
    /// gained the wind (yeti_wind.glsl and its use, all behind <c>#ifdef YETI_V2</c>, which GL never defines); GL's text
    /// changes, its output doesn't. Updated for M24 crisp: terrain.frag gained the layers' anti-tiling, which GL draws with
    /// an amount of 0 (<c>TerrainKind.AntiTiling</c>), so each layer still reads its texture once; GL's text changes, its
    /// output doesn't. Updated for M24 A4: yeti_lighting.glsl gained the contact shadows (<c>yetiContactShadow</c>, behind
    /// <c>#ifdef YETI_V2</c>) and split <c>yetiDirectionalShadowMapped</c> out of <c>yetiDirectionalShadow</c>, which on GL
    /// returns it unchanged; GL's text changes, its output doesn't.
    /// </summary>
    [Fact]
    public void Gl_preprocessing_of_every_engine_shader_is_byte_identical_to_m19()
    {
        var defines = new Lighting().FreezeDefines();
        string[] sources =
        [
            "lit.vert", "lit.frag", "shadow.vert", "shadow.frag", "shadow_cutout.frag", "terrain.vert", "terrain.frag",
            "decal.vert", "decal.frag", "impostor.vert", "impostor.frag", "impostor_depth.frag", "impostor_bake.vert",
            "impostor_bake.frag", "sky.vert", "sky.frag", "post.vert", "post_final.frag", "bloom_down.frag", "bloom_up.frag",
            "ssao.frag", "ssao_blur.frag", "ibl_filter.frag",
            "gtao.frag", "exposure_lum.frag", "exposure_reduce.frag", "exposure_adapt.frag", "dof_prepare.frag", "dof_bokeh.frag",
        ];
        var all = new System.Text.StringBuilder();
        foreach (var name in sources)
        {
            var stage = name.EndsWith(".vert", StringComparison.Ordinal) ? ShaderStage.Vertex : ShaderStage.Fragment;
            all.Append(ShaderPreprocessor.Prepare(LitShader.ReadResource(name), stage, defines, GpuProgram.EngineInclude, Gl)).Append('\0');
        }
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(all.ToString())));

        Assert.Equal(GlEngineShadersHash, hash);
    }

    private const string GlEngineShadersHash = "3E833D65C58DEB3E15A052056DF7A52CE4DDA0B2E09633F4856119F1D802553B";

    [Fact]
    public void The_convention_sensitive_sites_go_through_yeti_platform()
    {
        var lighting = LitShader.ReadResource("yeti_lighting.glsl");
        Assert.Contains("#include \"yeti_platform.glsl\"", lighting, StringComparison.Ordinal);
        Assert.Contains("yetiFrontFacing()", lighting, StringComparison.Ordinal);
        Assert.Equal(3, Count(lighting, "yetiNdcToUv("));
        Assert.DoesNotContain("uniform int flipFacing", lighting, StringComparison.Ordinal); // declared by yeti_platform.glsl
        Assert.Contains("yetiNdcToUv(", LitShader.ReadResource("ssao.frag"), StringComparison.Ordinal);
        var decal = LitShader.ReadResource("decal.frag");
        Assert.Equal(2, Count(decal, "yetiFragCoord()"));
        Assert.DoesNotContain("gl_FragCoord", decal, StringComparison.Ordinal);
        // M23 A6b: the dithers that can draw on the window read yetiFragCoord, so the native window (drawn flipped) keeps them.
        Assert.DoesNotContain("gl_FragCoord", LitShader.ReadResource("lit.frag"), StringComparison.Ordinal);
        Assert.DoesNotContain("gl_FragCoord", LitShader.ReadResource("impostor.frag"), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_depth_texture_read_decodes_through_yeti_depth()
    {
        // M23 A6b (D-077 A6 answer 3): depth targets hold reverse-Z on the native backend; each read of one (shadow atlases,
        // the scene depth and its copies) goes through yetiDepth, the identity elsewhere. M24: the TAA resolve reads it twice
        // (plain TAA and the temporal-upscaling path).
        (string File, int Reads)[] sites =
        [
            ("yeti_lighting.glsl", 2), ("decal.frag", 1), ("dof_prepare.frag", 1), ("gtao.frag", 2), ("ssao.frag", 2), ("ssao_blur.frag", 1),
            ("post_final.frag", 1), ("taa_resolve.frag", 2), ("fog_scatter.comp", 1), ("particles_simulate.comp", 2), ("ssr_trace.comp", 1),
            ("foliage_hiz_depth.comp", 1),
        ];
        foreach (var (file, reads) in sites)
        {
            var source = LitShader.ReadResource(file);
            Assert.True(reads == Count(source, "yetiDepth("), $"{file}: {Count(source, "yetiDepth(")} yetiDepth reads, expected {reads}");
            var include = file == "decal.frag" ? "#include \"yeti_lighting.glsl\"" : "#include \"yeti_platform.glsl\""; // the decal gets it through yeti_lighting
            Assert.True(source.Contains(include, StringComparison.Ordinal), $"{file} has {include}");
        }
    }

    [Theory]
    [InlineData("lit.frag")]
    [InlineData("terrain.frag")]
    [InlineData("decal.frag")]
    public void Normal_maps_rebuild_z_so_two_channel_bc5_maps_work(string name)
    {
        // BC5 (and RG8) store only X and Y; reading Z from the blue channel gave blotchy surfaces (M22 S9).
        var source = LitShader.ReadResource(name);
        Assert.Contains("sqrt(max(0.0, 1.0 - dot(", source, StringComparison.Ordinal);
        Assert.DoesNotContain(".xyz * 2.0 - 1.0", source, StringComparison.Ordinal);
    }

    private static int Count(string text, string what)
    {
        var n = 0;
        for (var i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
