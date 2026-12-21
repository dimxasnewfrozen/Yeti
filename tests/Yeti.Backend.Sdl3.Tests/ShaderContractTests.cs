using System.Globalization;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M20 T0 (D-074 addendum; docs/design/sdl3-backend.md 2.1, 2.7, 3.1, 3.4): the shared shader contract for SDL3's
/// conventions. SDL3 keeps GL's framebuffer layout, so it gets GL's <c>yeti_platform.glsl</c>, and its vertex wrapper
/// negates clip Y before the depth fix-up. Injected text is followed by <c>#line</c> directives so errors name the
/// user's line. GL's text is unchanged (<c>ShaderPipelineTests.Gl_preprocessing_of_every_engine_shader_is_byte_identical_to_m19</c>).
/// </summary>
public class ShaderContractTests
{
    private static readonly GpuConventions Gl = GpuConventions.OpenGl;
    private static readonly GpuConventions Sdl3 = GpuConventions.Sdl3;

    // ------------------------------------------------------------------ conventions and yeti_platform.glsl

    [Fact]
    public void Sdl3_conventions_keep_gls_layout_and_flip_clip_y()
    {
        Assert.Equal(new GpuConventions(OffscreenFlipY: true, ClipDepthZeroToOne: true, FragCoordOriginTopLeft: false, FlipClipY: true), Sdl3);
        Assert.False(Gl.FlipClipY);
        Assert.Equal(new GpuConventions(true, false, false), Gl); // the M19 three-argument form still means "no clip-Y flip"
    }

    [Fact]
    public void Sdl3_gets_gls_platform_include_and_layouts_no_backend_has_are_rejected()
    {
        Assert.Equal(ShaderPreprocessor.PlatformSource(Gl), ShaderPreprocessor.PlatformSource(Sdl3));
        Assert.Contains("return gl_FragCoord;", ShaderPreprocessor.PlatformSource(Sdl3), StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => ShaderPreprocessor.PlatformSource(new GpuConventions(false, true, true, true)));
        Assert.Throws<NotSupportedException>(() => ShaderPreprocessor.PlatformSource(new GpuConventions(true, true, true, true)));
        Assert.Throws<NotSupportedException>(() => ShaderPreprocessor.PlatformSource(new GpuConventions(false, true, false, true)));
    }

    [Fact]
    public void The_native_conventions_get_the_v2_target_define_and_decode_reverse_z_depth()
    {
        // M23 A6b (D-077 A6 answer 3): the native backend's v1 programs read depth targets that hold reverse-Z; yetiDepth
        // gives back the standard depth their math expects. The window is drawn like an off-screen target there, and
        // yetiFragCoord keeps counting its rows from the bottom through a uniform the device fills. GL and SDL3 keep the
        // identity and gl_FragCoord, so their output is unchanged.
        var native = ShaderPreprocessor.PlatformSource(GpuConventions.Native);
        Assert.Contains("#define YETI_V2_TARGET 1", native, StringComparison.Ordinal);
        Assert.Contains("return 1.0 - stored;", native, StringComparison.Ordinal);
        Assert.Contains("uniform vec2 yetiFragCoordFlip;", native, StringComparison.Ordinal);
        Assert.Contains("gl_FragCoord.y * yetiFragCoordFlip.x + yetiFragCoordFlip.y, yetiDepth(gl_FragCoord.z)", native, StringComparison.Ordinal);
        Assert.Contains("return ndc * 0.5 + 0.5;", native, StringComparison.Ordinal); // atlases are drawn unflipped everywhere
        var gl = ShaderPreprocessor.PlatformSource(Gl);
        Assert.DoesNotContain("YETI_V2_TARGET", gl, StringComparison.Ordinal);
        Assert.DoesNotContain("yetiFragCoordFlip", gl, StringComparison.Ordinal);
        Assert.Contains("return stored;", gl, StringComparison.Ordinal);
        Assert.Contains("return gl_FragCoord;", gl, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the main wrapper

    [Fact]
    public void The_sdl3_wrapper_negates_clip_y_then_maps_depth_in_the_vertex_stage_only()
    {
        var wrapped = ShaderPreprocessor.WrapMain("void main() { gl_Position = vec4(0.0); }\n", Sdl3);

        Assert.Equal("void yeti_user_main() { gl_Position = vec4(0.0); }\nvoid main()\n{\n    yeti_user_main();\n#ifdef YETI_VERTEX\n"
            + "    gl_Position.y = -gl_Position.y;\n    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;\n#endif\n}\n", wrapped);
        // GL: no fix-up at all; clip Y alone (no backend today) is still wrapped for the vertex stage.
        Assert.EndsWith("void main()\n{\n    yeti_user_main();\n}\n", ShaderPreprocessor.WrapMain("void main() {}\n", Gl), StringComparison.Ordinal);
        Assert.EndsWith("#ifdef YETI_VERTEX\n    gl_Position.y = -gl_Position.y;\n#endif\n}\n",
            ShaderPreprocessor.WrapMain("void main() {}\n", new GpuConventions(true, false, false, true)), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ #line directives

    private const string Include = """
        // inc.glsl line 1
        float incTwo;
        #include "nested.glsl"
        float incFour;
        """;

    private const string Nested = "float nestedOne;\nfloat nestedTwo;\n";

    private const string User = """
        #version 330
        float userTwo;
        #include "inc.glsl"
        float userFour;
        #include "yeti_platform.glsl"
        #include "inc.glsl"
        float userSeven;
        /*
        #include "nested.glsl"
        */
        float userEleven;
        out vec4 c;
        void main() { c = vec4(userTwo); }
        """;

    private static string? Resolve(string name) => name switch { "inc.glsl" => Include, "nested.glsl" => Nested, _ => null };

    /// <summary>
    /// The (source string, line) a GLSL 330 compiler gives each line of <paramref name="text"/>: lines count from 1 in
    /// string 0, and the line after <c>#line N S</c> is line N of string S. Directive lines are left out.
    /// </summary>
    private static Dictionary<string, (int String, int Line)> Numbering(string text)
    {
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        var (s, l) = (0, 1);
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("#line ", StringComparison.Ordinal))
            {
                var parts = t[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                l = int.Parse(parts[0], CultureInfo.InvariantCulture);
                if (parts.Length > 1) s = int.Parse(parts[1], CultureInfo.InvariantCulture);
                continue;
            }
            result.TryAdd(t, (s, l));
            l++;
        }
        return result;
    }

    [Fact]
    public void Sdl3_line_directives_keep_every_user_and_include_line_at_its_own_number()
    {
        var fs = ShaderPreprocessor.Prepare(User, ShaderStage.Fragment, "#define A 1\n#define B 2", Resolve, Sdl3);
        var n = Numbering(fs);

        // M22 S4: every backend but GL also defines YETI_GBUFFER (the G-buffer outputs), after the stage.
        Assert.StartsWith("#version 330\n#define YETI_FRAGMENT 1\n#define YETI_GBUFFER 1\n#define A 1\n#define B 2\n#line 2 0\nfloat userTwo;\n", fs, StringComparison.Ordinal);
        // The user's source is string 0, at its own line numbers, after the defines and every include.
        Assert.Equal((0, 2), n["float userTwo;"]);
        Assert.Equal((0, 4), n["float userFour;"]);
        Assert.Equal((0, 7), n["float userSeven;"]);
        Assert.Equal((0, 11), n["float userEleven;"]);
        Assert.Equal((0, 13), n["void yeti_user_main() { c = vec4(userTwo); }"]);
        // Includes are numbered in the order they are first expanded, from line 1, nested ones too.
        Assert.Equal((1, 2), n["float incTwo;"]);
        Assert.Equal((2, 1), n["float nestedOne;"]);
        Assert.Equal((2, 2), n["float nestedTwo;"]);
        Assert.Equal((1, 4), n["float incFour;"]);
        Assert.Equal(3, n["vec2 yetiNdcToUv(vec2 ndc)"].String); // yeti_platform.glsl
        // Repeats are empty lines and an include in a block comment stays as written: no directives for them.
        Assert.Equal(1, Count(fs, "float incTwo;"));
        Assert.Equal((0, 9), n["#include \"nested.glsl\""]);
        Assert.Equal(7, Count(fs, "#line "));
    }

    [Fact]
    public void Line_directives_follow_the_users_own_and_cover_a_source_without_a_version()
    {
        var vs = ShaderPreprocessor.Prepare("#version 330\n#line 40\nfloat forty;\n#include \"nested.glsl\"\nfloat fortyTwo;\nvoid main() {}\n",
            ShaderStage.Vertex, "", Resolve, Sdl3);
        var n = Numbering(vs);
        Assert.Equal((0, 40), n["float forty;"]);
        Assert.Equal((0, 42), n["float fortyTwo;"]);

        var noVersion = ShaderPreprocessor.Prepare("float one;\nvoid main() {}\n", ShaderStage.Fragment, "", Resolve, Sdl3);
        Assert.StartsWith("#define YETI_FRAGMENT 1\n#define YETI_GBUFFER 1\n#line 1 0\nfloat one;\n", noVersion, StringComparison.Ordinal);
        Assert.Equal((0, 1), Numbering(noVersion)["float one;"]);
    }

    [Fact]
    public void On_sdl3_a_fragment_shader_with_one_output_writes_zero_to_the_gbuffer_targets_and_gl_is_untouched()
    {
        const string fragment = "#version 330\nout vec4 finalColor;\nvoid main() { finalColor = vec4(1.0); }\n";
        var sdl = ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, "", Resolve, Sdl3);
        // The one output gets location 0; the defaults at 1 and 2 are written after the shader's own main (zero: no
        // motion of its own, not reflective; zero alpha leaves a blended target as it was).
        Assert.Contains("layout(location = 0) out vec4 finalColor;", sdl, StringComparison.Ordinal);
        Assert.Contains("layout(location = 1) out vec4 yetiGBufferVelocity;", sdl, StringComparison.Ordinal);
        Assert.Contains("layout(location = 2) out vec4 yetiGBufferSurface;", sdl, StringComparison.Ordinal);
        Assert.EndsWith("    yetiGBufferVelocity = vec4(0.0);\n    yetiGBufferSurface = vec4(0.0);\n}\n", sdl, StringComparison.Ordinal);
        Assert.True(Sdl3ShaderCompiler.CompileUncached(new ShaderDesc(
            ShaderPreprocessor.Prepare("#version 330\nvoid main() { gl_Position = vec4(0.0); }\n", ShaderStage.Vertex, "", Resolve, Sdl3), sdl, "defaults")).Ok);
        // A shader that places its outputs itself (lit.frag, the clear program) or has several is left alone, and so is GL.
        var own = ShaderPreprocessor.Prepare("#version 330\nlayout(location = 0) out vec4 c;\nvoid main() { c = vec4(1.0); }\n", ShaderStage.Fragment, "", Resolve, Sdl3);
        Assert.DoesNotContain("yetiGBuffer", own, StringComparison.Ordinal);
        var two = ShaderPreprocessor.Prepare("#version 330\nout vec4 a;\nout vec4 b;\nvoid main() { a = b = vec4(1.0); }\n", ShaderStage.Fragment, "", Resolve, Sdl3);
        Assert.DoesNotContain("yetiGBuffer", two, StringComparison.Ordinal);
        var gl = ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, "", Resolve, GpuConventions.OpenGl);
        Assert.DoesNotContain("YETI_GBUFFER", gl, StringComparison.Ordinal);
        Assert.DoesNotContain("location", gl, StringComparison.Ordinal);
    }

    [Fact]
    public void Gl_gets_no_line_directives()
    {
        Assert.False(ShaderPreprocessor.LineDirectives(Gl));
        Assert.True(ShaderPreprocessor.LineDirectives(Sdl3));
        var fs = ShaderPreprocessor.Prepare(User, ShaderStage.Fragment, "#define A 1\n", Resolve, Gl);
        Assert.DoesNotContain("#line", fs, StringComparison.Ordinal);
        Assert.StartsWith("#version 330\n#define YETI_FRAGMENT 1\n#define A 1\nfloat userTwo;\n", fs, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ reflection from explicit offsets

    [Fact]
    public void Reflection_from_a_compilers_layout_keeps_its_offsets_and_assigns_units_as_build_does()
    {
        // A layout std140-by-declaration-order would not give: the compiler is the authority (SPIRV-Cross on SDL3).
        UniformMember[] members =
        [
            new("mvp", UniformType.Mat4, 1, 0, 64),
            new("lights", UniformType.Vec3, 2, 80, 16),
            new("count", UniformType.Int, 1, 64, 4),
        ];
        var r = ShaderReflection.FromLayout(members, 120, [("texture0", 1), ("noise", 1), ("shadowMap", 1)], [new VertexInput("vertexPosition", 0)]);
        var built = ShaderReflection.Build([], [("texture0", 1), ("noise", 1), ("shadowMap", 1)], []);

        Assert.Equal(members, r.Members);
        Assert.Equal(128, r.BlockSize);                     // rounded up to 16
        Assert.Equal(2, r.Find("count"));
        Assert.Equal(built.Textures, r.Textures);           // texture0 0, noise 1, shadowMap 14
        Assert.Equal(0, r.FindInput("vertexPosition"));

        var block = new byte[r.BlockSize];
        var w = new UniformWriter(new GpuShader(1), r, block);
        w.Set(r.Find("count"), 7);
        w.SetArray(r.Find("lights"), [new System.Numerics.Vector3(1, 2, 3), new System.Numerics.Vector3(4, 5, 6)]);
        w.Done();
        Assert.Equal(7, BitConverter.ToInt32(block, 64));
        Assert.Equal(4f, BitConverter.ToSingle(block, 96));
    }

    [Fact]
    public void Reflection_from_a_layout_rejects_members_that_dont_fit()
    {
        Assert.Throws<ArgumentException>(() => ShaderReflection.FromLayout([new("a", UniformType.Vec4, 1, 8, 16)], 16, [], []));
        Assert.Throws<ArgumentException>(() => ShaderReflection.FromLayout([new("a", UniformType.Vec4, 2, 0, 8)], 64, [], []));
        Assert.Throws<ArgumentException>(() => ShaderReflection.FromLayout([new("a", UniformType.Float, 1, -4, 4)], 16, [], []));
        Assert.Throws<ArgumentException>(() =>
            ShaderReflection.FromLayout([new("a", UniformType.Float, 1, 0, 4), new("a", UniformType.Float, 1, 4, 4)], 16, [], []));
        Assert.Equal(0, ShaderReflection.FromLayout([], 0, [], []).BlockSize);
    }

    private static int Count(string text, string what)
    {
        var n = 0;
        for (var i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
