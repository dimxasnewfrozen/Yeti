using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M23b B5c (D-077 Q5): <see cref="UserShaders2"/>, which gives user shaders their native (v2) form: the two source forms
/// (GLSL 330, deprecated; shader interface v2), the declarations both are read from, the v1 text SDL3 and raylib compile
/// (GLSL 330 unchanged), the v2 text and the draw records. The device tests (Yeti.Backend.Sdl3.Tests, VulkanUserShaderDeviceTests)
/// draw them on the native device against the v1 path.
/// </summary>
public class UserShaderTests
{
    private const string Toon = """
        #version 330
        in vec3 fragPosition;
        in vec2 fragTexCoord;
        uniform sampler2D texture0;
        uniform sampler2D ramp;      // a material texture: a v1 unit of its own
        uniform vec4 colDiffuse;     // the mesh record's
        uniform vec3 viewPos;        // a view value: the user's record carries it
        uniform int dirCount;
        uniform vec3 dirDirection[MAX_DIRECTIONAL];
        uniform float bands, rim = 0.5; // two names, one with an initializer
        uniform bool banded;
        /* uniform float commented; */
        // uniform float alsoCommented;
        layout(std140) uniform Block { vec4 notLoose; };
        out vec4 finalColor;
        void main()
        {
            if (texture(ramp, fragTexCoord).a < 0.5) discard;
            finalColor = texture(texture0, fragTexCoord) * colDiffuse * (banded ? bands : rim) + vec4(viewPos, float(dirCount)) + vec4(dirDirection[0], 0.0);
        }
        """;

    [Fact]
    public void The_form_follows_the_version_line()
    {
        Assert.Equal(UserShaderForm.Glsl330, UserShaders2.FormOf("#version 330\nvoid main() {}"));
        Assert.Equal(UserShaderForm.Glsl330, UserShaders2.FormOf("void main() {}"));
        Assert.Equal(UserShaderForm.Interface2, UserShaders2.FormOf("// a comment\n#version 460\nvoid main() {}"));
    }

    [Fact]
    public void Glsl330_declarations_are_read_with_their_arrays_and_without_comments_or_blocks()
    {
        var declarations = UserShaders2.Declarations(Toon, UserShaderForm.Glsl330);
        Assert.Equal(["texture0", "ramp", "colDiffuse", "viewPos", "dirCount", "dirDirection", "bands", "rim", "banded"], declarations.Select(d => d.Name));
        var array = declarations.Single(d => d.Name == "dirDirection");
        Assert.Equal(("vec3", "MAX_DIRECTIONAL"), (array.Type, array.Count));
        Assert.True(declarations.Single(d => d.Name == "ramp").IsSampler);
        Assert.Equal(0, declarations.Single(d => d.Name == "rim").Length); // the statement goes with its first name
    }

    [Fact]
    public void Interface2_sources_become_glsl330_for_v1_devices_and_glsl330_sources_stay_as_written()
    {
        const string source = """
            #version 460
            in vec2 fragTexCoord;
            YETI_TEXTURE(texture0)
            YETI_UNIFORM(vec4, tint);
            YETI_UNIFORM_ARRAY(vec3, offsets, MAX_POINT)
            out vec4 finalColor;
            void main() { finalColor = texture(texture0, fragTexCoord) * tint + vec4(offsets[0], 0.0); }
            """;
        Assert.Same(Toon, UserShaders2.ForV1(Toon)); // SDL3 and raylib compile exactly what they did before B5c
        var v1 = UserShaders2.ForV1(source);
        Assert.StartsWith("#version 330\n", v1, StringComparison.Ordinal);
        Assert.Contains("uniform sampler2D texture0;", v1, StringComparison.Ordinal);
        Assert.Contains("uniform vec4 tint;", v1, StringComparison.Ordinal);
        Assert.Contains("uniform vec3 offsets[MAX_POINT];", v1, StringComparison.Ordinal);
        Assert.DoesNotContain("YETI_", v1, StringComparison.Ordinal);
        Assert.Equal(["texture0", "tint", "offsets"], UserShaders2.Declarations(source, UserShaderForm.Interface2).Select(d => d.Name));
    }

    [Fact]
    public void The_v2_text_drops_the_declarations_and_keeps_v1_discard_and_depth()
    {
        var fragment = UserShaders2.ForV2(Toon, ShaderStage.Fragment, ownVertex: false);
        Assert.DoesNotContain("#version", fragment, StringComparison.Ordinal);
        Assert.Contains("#include \"yeti_platform.glsl\"", fragment, StringComparison.Ordinal);
        Assert.Contains("#define discard demote", fragment, StringComparison.Ordinal); // GLSL 330's discard keeps the quad's helpers, as v1's OpKill did
        Assert.Contains("uniform Block", fragment, StringComparison.Ordinal); // a block isn't a loose uniform
        foreach (var name in (string[])["sampler2D texture0", "vec4 colDiffuse", "float bands", "bool banded"])
            Assert.DoesNotContain("uniform " + name, fragment, StringComparison.Ordinal);
        Assert.Equal(Toon.Count(c => c == '\n') + 2, fragment.Count(c => c == '\n')); // the version line became three; the rest keep their lines

        const string vertex = """
            #version 330
            #include "yeti_vertex.glsl"
            in vec3 vertexPosition;
            uniform float sway;
            void main() { gl_Position = matProjection * (matView * vec4(vertexPosition + vec3(sway), 1.0)); }
            """;
        var v2 = UserShaders2.ForV2(vertex, ShaderStage.Vertex, ownVertex: true);
        Assert.Contains("void yeti_compat_main()", v2, StringComparison.Ordinal);
        Assert.Contains("gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;", v2, StringComparison.Ordinal);
        Assert.DoesNotContain("uniform float sway", v2, StringComparison.Ordinal);
        Assert.DoesNotContain("p.z = (p.z + p.w) * 0.5;", UserShaders2.CompatVertexInclude(), StringComparison.Ordinal); // the wrapper applies it once
        var native = UserShaders2.ForV2(vertex.Replace("#version 330", "#version 460", StringComparison.Ordinal)
            .Replace("uniform float sway;", "YETI_UNIFORM(float, sway)", StringComparison.Ordinal), ShaderStage.Vertex, ownVertex: true);
        Assert.DoesNotContain("yeti_compat_main", native, StringComparison.Ordinal); // interface v2 calls yetiClip itself
    }

    [Fact]
    public void A_surface_shaders_record_carries_its_own_uniforms_and_leaves_the_engines_names_alone()
    {
        var declarations = UserShaders2.Declarations(Toon, UserShaderForm.Glsl330);
        var reflection = ShaderReflection.Build([], [("texture0", 1), ("ramp", 1)], []);
        var family = UserShaders2.SurfaceFamily("toon", declarations, reflection, "#define MAX_DIRECTIONAL 3\n", [Toon], out var recordNames);

        var layout = family.Layout;
        Assert.True(family.MeshPrefix);
        Assert.Equal(LitInterface2.DrawLayout.Offsets[^1], layout.Offsets[LitInterface2.DrawLayout.Members.Count - 1]); // the mesh record first
        Assert.Equal(1, layout.Members.Count(m => m.Name == "colDiffuse")); // the mesh record's own
        Assert.Equal(3, layout.Members[layout.IndexOf("dirDirection")].Count); // the light limit the program compiles with
        Assert.Equal(["banded", "bands", "dirCount", "dirDirection", "rim", "viewPos"], recordNames.Order(StringComparer.Ordinal));
        Assert.Contains("#define ramp yetiDrawTexture(1)", family.Glsl, StringComparison.Ordinal); // its v1 unit
        Assert.DoesNotContain("#define texture0 yetiDrawTexture(1)", family.Glsl, StringComparison.Ordinal);
        Assert.Contains("#define banded (yetiDraw.banded != 0)", family.Glsl, StringComparison.Ordinal);
        Assert.Contains("vec3 yetiUserView_viewPos;", LitInterface2.LitGlslWithout(recordNames), StringComparison.Ordinal); // the view block keeps its layout
        Assert.DoesNotContain("#define viewPos (yetiLitView.viewPos)", LitInterface2.LitGlslWithout(recordNames), StringComparison.Ordinal);
    }

    [Fact]
    public void A_screen_shaders_record_is_a_batch_family_with_its_samplers_by_slot()
    {
        const string effect = """
            #version 330
            in vec2 fragTexCoord;
            uniform sampler2D texture0;
            uniform sampler2D lut;
            uniform vec2 resolution;
            uniform mat3 grade;
            out vec4 finalColor;
            void main() { finalColor = texture(lut, fragTexCoord) * vec4(grade * texture(texture0, fragTexCoord / resolution).rgb, 1.0); }
            """;
        var family = UserShaders2.ScreenFamily("effect", UserShaders2.Declarations(effect, UserShaderForm.Glsl330), "", [effect]);
        Assert.False(family.MeshPrefix);
        Assert.Equal(["texture0", "lut"], family.Samplers!);
        Assert.True(family.Layout.IndexOf("mvp") >= 0 && family.Layout.IndexOf("grade") >= 0 && family.Layout.IndexOf("yetiFragCoordFlip") >= 0);
        Assert.Contains("#define lut yetiDrawTexture(1)", family.Glsl, StringComparison.Ordinal);
        Assert.Contains("yetiClip", family.Include(ShaderPreprocessor.PlatformInclude), StringComparison.Ordinal);
    }

    [Fact]
    public void What_a_record_cant_hold_is_reported()
    {
        static UserShaders2.Declaration[] Of(string line) => [.. UserShaders2.Declarations("#version 330\n" + line + "\nvoid main() {}", UserShaderForm.Glsl330)];
        var none = ShaderReflection.Empty;
        Assert.Throws<NotSupportedException>(() => UserShaders2.SurfaceFamily("cube", Of("uniform samplerCube sky;"), none, "", [], out _));
        Assert.Throws<NotSupportedException>(() => UserShaders2.SurfaceFamily("array", Of("uniform sampler2D layers[2];"), none, "", [], out _));
        Assert.Throws<NotSupportedException>(() => UserShaders2.SurfaceFamily("size", Of("uniform float values[COUNT];"), none, "", [], out _));
        Assert.Single(UserShaders2.SurfaceFamily("size", Of("#define COUNT 3\nuniform float values[COUNT];"), none, "", ["#define COUNT 3\n"], out _)
            .Layout.Members, m => m.Name == "values" && m.Count == 3);
    }

    [Fact]
    public void The_deprecation_warning_names_the_guide_and_the_removal_and_is_logged_once_per_file()
    {
        var message = UserShaders2.DeprecationMessage("toon.frag?surface");
        Assert.Contains("toon.frag?surface", message, StringComparison.Ordinal);
        Assert.Contains("M24", message, StringComparison.Ordinal);
        Assert.Contains(UserShaders2.GuidePath, message, StringComparison.Ordinal);
        var path = "warn-once-" + Guid.NewGuid().ToString("N");
        Assert.True(UserShaders2.WarnOnce(path));
        Assert.False(UserShaders2.WarnOnce(path));
    }

    [Fact]
    public void An_interface2_surface_shader_compiles_through_a_v1_device_with_its_declared_uniforms()
    {
        const string fragment = """
            #version 460
            #include "yeti_lighting.glsl"
            in vec3 fragPosition;
            in vec2 fragTexCoord;
            in vec3 fragNormal;
            YETI_TEXTURE(texture0)
            YETI_TEXTURE(ramp)
            YETI_UNIFORM(vec4, colDiffuse)
            YETI_UNIFORM(float, bands)
            out vec4 finalColor;
            void main()
            {
                vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * texture(ramp, vec2(bands, 0.5));
                finalColor = vec4(yetiFog(yetiLight(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal)), fragPosition), albedo.a);
            }
            """;
        const string vertex = """
            #version 460
            #include "yeti_vertex.glsl"
            in vec3 vertexPosition;
            in vec2 vertexTexCoord;
            in vec3 vertexNormal;
            YETI_UNIFORM(float, sway)
            out vec3 fragPosition;
            out vec2 fragTexCoord;
            out vec3 fragNormal;
            void main()
            {
                vec3 position = vertexPosition;
                vec3 normal = vertexNormal;
                yetiDeform(position, normal);
                vec4 world = yetiModelMatrix() * vec4(position, 1.0);
                world.x += sway;
                fragPosition = world.xyz;
                fragTexCoord = vertexTexCoord;
                fragNormal = normalize(yetiNormalMatrix() * normal);
                gl_Position = yetiClip(matProjection * (matView * world));
            }
            """;
        var device = new RecordingDevice();
        var asset = new ShaderAsset { Surface = true, Source = fragment, VertexSource = vertex };
        var defines = new Lighting().FreezeDefines();
        var lit = ShaderLoader.CompileVariant(device, asset, ShaderVariant.None, defines, "native", out var log);
        Assert.True(lit != null, log);
        Assert.True(lit!.Find("bands", UniformType.Float) >= 0 && lit.Find("sway", UniformType.Float) >= 0 && lit.Find("viewPos") >= 0);
        Assert.Equal(1, lit.FindTexture("ramp"));
        Assert.Null(lit.V2); // a v1 device: no twin
        var shadow = ShaderLoader.CompileVariant(device, asset, ShaderVariant.Shadow, defines, "native (shadow)", out log);
        Assert.True(shadow != null && shadow.Find("sway") >= 0, log);
    }
}
