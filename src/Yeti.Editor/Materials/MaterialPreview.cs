using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>
/// A material on a turning ball, box or sheet in the inspector, lit by a sun and a plain sky. It has its own small shader, not the
/// scene's lighting, so it looks the same in every scene; a custom surface shader isn't run in it. Drawn only while it shows.
/// </summary>
internal sealed class MaterialPreview(App app, ILogger log)
{
    private const string Vertex = """
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        in vec3 vertexNormal;
        out vec2 fragTexCoord;
        out vec3 fragNormal;
        out vec3 fragPosition;
        void main()
        {
            fragTexCoord = vertexTexCoord;
            fragNormal = mat3(matNormal) * vertexNormal;
            fragPosition = (matModel * vec4(vertexPosition, 1.0)).xyz;
            gl_Position = mvp * vec4(vertexPosition, 1.0);
        """;

    private const string Fragment = """
        in vec2 fragTexCoord;
        in vec3 fragNormal;
        in vec3 fragPosition;
        out vec4 finalColor;

        const vec3 Eye = vec3(0.0, 0.45, 1.45);

        vec3 linear(vec3 c) { return pow(max(c, vec3(0.0)), vec3(2.2)); }

        vec3 sky(vec3 d, float blur)
        {
            float t = smoothstep(-0.05 - blur, 0.05 + blur, d.y);
            return mix(vec3(0.10, 0.09, 0.08), mix(vec3(0.75, 0.80, 0.88), vec3(0.28, 0.42, 0.68), clamp(d.y, 0.0, 1.0)), t);
        }

        vec3 light(vec3 n, vec3 v, vec3 l, vec3 color, vec3 albedo, vec3 f0, float metal, float a)
        {
            float nl = max(dot(n, l), 0.0);
            vec3 h = normalize(v + l);
            float nv = max(dot(n, v), 1e-3), nh = max(dot(n, h), 0.0);
            float a2 = a * a;
            float d = nh * nh * (a2 - 1.0) + 1.0;
            float k = a * 0.5;
            vec3 f = f0 + (1.0 - f0) * pow(1.0 - max(dot(v, h), 0.0), 5.0);
            vec3 spec = f * (a2 / (3.14159 * d * d)) * 0.25 / ((nl * (1.0 - k) + k) * (nv * (1.0 - k) + k));
            return ((1.0 - f) * (1.0 - metal) * albedo / 3.14159 + spec) * nl * color * 3.14159;
        }

        void main()
        {
            vec4 base = texture(texture0, fragTexCoord) * colDiffuse;
            if (alphaCutoff > 0.0 && base.a < alphaCutoff) discard;
            float alpha = alphaCutoff > 0.0 ? 1.0 : base.a;
            vec3 albedo = linear(base.rgb);
            float metal = yetiPbr.x, rough = yetiPbr.y, ao = 1.0;
            if ((yetiPbrMaps & 2) != 0) metal *= texture(yetiMetalnessMap, fragTexCoord).b;
            if ((yetiPbrMaps & 8) != 0) rough *= texture(yetiRoughnessMap, fragTexCoord).g;
            if ((yetiPbrMaps & 16) != 0) ao = mix(1.0, texture(yetiOcclusionMap, fragTexCoord).r, yetiPbr.w);
            vec3 v = normalize(Eye - fragPosition);
            vec3 n = normalize(fragNormal);
            if (dot(n, v) < 0.0) n = -n;
            if ((yetiPbrMaps & 4) != 0)
            {
                vec3 m = texture(yetiNormalMap, fragTexCoord).xyz * 2.0 - 1.0;
                vec3 p1 = dFdx(fragPosition), p2 = dFdy(fragPosition);
                vec2 u1 = dFdx(fragTexCoord), u2 = dFdy(fragTexCoord);
                vec3 q1 = cross(p2, n), q2 = cross(n, p1);
                vec3 t = q1 * u1.x + q2 * u2.x, b = q1 * u1.y + q2 * u2.y;
                float s = inversesqrt(max(max(dot(t, t), dot(b, b)), 1e-12));
                n = normalize(t * s * m.x * yetiPbr.z + b * s * m.y * yetiPbr.z + n * max(m.z, 0.01));
            }
            float a = max(rough * rough, 0.002);
            vec3 f0 = mix(vec3(0.04), albedo, metal);
            vec3 sun = normalize(vec3(0.55, 0.75, 0.55));
            vec3 color = light(n, v, sun, vec3(2.6, 2.5, 2.3), albedo, f0, metal, a)
                + light(n, v, normalize(vec3(-0.8, 0.2, 0.3)), vec3(0.35, 0.42, 0.55), albedo, f0, metal, a);
            vec3 fr = f0 + (max(vec3(1.0 - rough), f0) - f0) * pow(1.0 - max(dot(n, v), 0.0), 5.0);
            color += (albedo * (1.0 - metal) * sky(n, 0.9) * 0.55 + sky(reflect(-v, n), rough) * fr) * ao;
            vec3 through = yetiTranslucency.rgb * (1.0 - yetiTranslucency.w);
            color += albedo * through * max(dot(-n, sun), 0.0) * 0.8;
            color = mix(color, albedo, clamp(emissive, 0.0, 1.0));
            vec3 glow = yetiEmission.rgb;
            if ((yetiPbrMaps & 32) != 0) glow *= linear(texture(yetiEmissionMap, fragTexCoord).rgb);
            color += glow;
            if (unlit != 0) color = albedo;
            else color = color / (1.0 + max(color.r, max(color.g, color.b)) * 0.25);
            finalColor = vec4(pow(max(color, vec3(0.0)), vec3(1.0 / 2.2)), alpha);
        }
        """;

    // The names the native backend's draw record gives a mesh program; elsewhere they are plain uniforms.
    private const string Uniforms = """
        uniform vec4 colDiffuse;
        uniform vec4 yetiPbr;
        uniform vec4 yetiEmission;
        uniform vec4 yetiTranslucency;
        uniform int yetiPbrMaps;
        uniform float emissive;
        uniform float alphaCutoff;
        uniform int unlit;
        uniform sampler2D texture0;
        uniform sampler2D yetiMetalnessMap;
        uniform sampler2D yetiNormalMap;
        uniform sampler2D yetiRoughnessMap;
        uniform sampler2D yetiOcclusionMap;
        uniform sampler2D yetiEmissionMap;

        """;

    private const string Version = "#version 330\n", Record = "#include \"yeti_v2_draw.glsl\"\n";
    internal const string VertexSource = Version + "uniform mat4 mvp;\nuniform mat4 matModel;\nuniform mat4 matNormal;\n" + Vertex + "\n}\n";
    internal const string FragmentSource = Version + Uniforms + Fragment;
    internal const string VertexSource2 = Version + Record + Vertex + "\n    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;\n}\n";
    internal const string FragmentSource2 = Version + Record + Fragment;

    private static readonly string[] Shapes = ["Ball", "Box", "Sheet"];
    private readonly MeshDraw _draw = new();
    private GpuProgram? _program;
    private bool _tried;
    private int _shape;
    private RenderTarget _target;
    private float _angle;

    /// <summary>Draws <paramref name="material"/> on the chosen shape, <paramref name="size"/> pixels wide.</summary>
    public void Draw(in Material material, float size)
    {
        if (!app.Resources.TryGet<Meshes>(out var meshes) || !app.Resources.TryGet<Textures>(out var textures) || !app.Resources.TryGet<RenderTargets>(out var targets)) return;
        for (var i = 0; i < Shapes.Length; i++)
        {
            if (i > 0) ImGui.SameLine();
            if (Ui.RadioButton(Shapes[i], _shape == i)) _shape = i;
        }
        var px = Math.Max(32, (int)size);
        if (!_target.IsValid) _target = targets.Create(px, px);
        else if (targets.Size(_target).X != px) targets.Resize(_target, px, px);
        if (!targets.TryGet(_target.Id, out var target) || !GpuInterop.HasDevice) return;
        _angle = (_angle + 20f * (float)app.Time.RealDelta) % 360f;
        var mesh = _shape switch { 0 => meshes.Sphere(0.5f, 48, 48), 1 => meshes.Cube(0.7f), _ => meshes.Plane() };
        if (Program() is { } program && meshes.TryGet(mesh.Id, out var data, out _) && data.Gpu is { } gpu) Render(GpuInterop.Device, program, gpu, target, material, textures);
        if (!target.Color.IsNull) ImGui.Image(ImGuiRenderer.TextureId(target.Color), new Vector2(target.Width, target.Height));
        if (material.Shader.IsValid) Ui.Dim("Without its surface shader, which only runs in the scene.");
    }

    private GpuProgram? Program()
    {
        if (_tried) return _program;
        _tried = true;
        _program = GpuProgram.Compile(VertexSource, FragmentSource, "", "material preview", out var message);
        if (_program == null) log.LogWarning("Editor: the material preview shader failed to compile; materials don't preview. {Log}", message);
        else LitInterface2.AttachTwinSource(_program, V2ProgramKind.Plain, false, VertexSource2, FragmentSource2, "", "material preview (v2)", log);
        return _program;
    }

    private void Render(IGpuDevice device, GpuProgram program, MeshGpu mesh, DeviceTarget target, in Material material, Textures textures)
    {
        if (GpuInterop.Commands(device) == null || _draw.InCamera) return;
        var whole = new RectI(0, 0, target.Width, target.Height);
        var view = Matrix4x4.CreateLookAt(new Vector3(0, 0.45f, 1.45f), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(45f * MathF.PI / 180f, (float)target.Width / Math.Max(1, target.Height), 0.01f, 100f);
        var state = ViewState.Create(view, projection, offscreen: true, device.Conventions, whole, null);
        if (!_draw.BeginCamera(device, target.Color, target.Depth, whole, state, fullTarget: true, clearColor: new Color(48, 52, 60, 255))) return;
        try
        {
            var maps = 0;
            Span<TextureBinding> bindings = stackalloc TextureBinding[6];
            var count = 0;
            bindings[count++] = new TextureBinding(TextureUnits.Albedo, Handle(material.Texture) is { IsNull: false } albedo ? albedo : device.White);
            Bind(1, material.MetallicRoughnessMap, bindings, ref count, ref maps);
            Bind(2, material.NormalMap, bindings, ref count, ref maps);
            Bind(3, material.MetallicRoughnessMap, bindings, ref count, ref maps);
            Bind(4, material.OcclusionMap, bindings, ref count, ref maps);
            Bind(5, material.EmissiveMap, bindings, ref count, ref maps);
            var pbr = PbrSurface.Of(material, maps);
            var w = program.Begin();
            w.Set(program.Find("yetiPbr"), pbr.Factors);
            w.Set(program.Find("yetiEmission"), pbr.Emission);
            w.Set(program.Find("yetiTranslucency"), pbr.Translucency);
            w.Set(program.Find("yetiPbrMaps"), pbr.Maps);
            w.Set(program.Find("emissive"), material.Emissive);
            w.Set(program.Find("alphaCutoff"), material.AlphaCutoff);
            w.Set(program.Find("unlit"), material.Unlit ? 1 : 0);
            program.Push(w);
            var turn = Matrix4x4.CreateRotationY(_angle * MathF.PI / 180f);
            if (_shape == 2) turn = Matrix4x4.CreateRotationX(MathF.PI * 0.4f) * turn; // the sheet stands up, both faces come round
            _draw.Draw(mesh, program, Matrix4x4.Transpose(turn), material.Albedo, bindings[..count], twoSided: _shape == 2 || material.TwoSided);
        }
        finally
        {
            _draw.EndCamera();
        }

        GpuTexture Handle(Texture texture) => texture.IsValid ? textures.Handle(texture.Id) : default;

        void Bind(int unit, Texture texture, Span<TextureBinding> into, ref int count, ref int maps)
        {
            var handle = Handle(texture);
            if (handle.IsNull) return;
            into[count++] = new TextureBinding(unit, handle);
            maps |= 1 << unit;
        }
    }
}
