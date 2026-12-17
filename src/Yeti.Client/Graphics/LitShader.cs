using System.Numerics;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using RlColor = Raylib_cs.Color;
using RlMaterial = Raylib_cs.Material;
using RlShader = Raylib_cs.Shader;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// The uniform locations of one lit-compatible shader program (the built-in lit shader, a custom surface shader, or a
/// model's own), plus which camera pass its per-view uniforms were last uploaded for.
/// </summary>
internal sealed unsafe class LitProgram
{
    public readonly RlShader Shader;
    public int Stamp = -1;
    public float Emissive = float.NaN;
    public int Unlit = -1, Receive = -1;
    public readonly int ViewPos, Ambient, Time, DirCount, DirDirection, DirColor, PointCount, PointPosition, PointColor,
        PointRange, SpotCount, SpotPosition, SpotDirection, SpotColor, SpotRange, SpotCone, LocEmissive, LocUnlit,
        FogEnabled, FogColor, FogStart, FogEnd, FlipFacing, ShadowLight, ReceiveShadows, ShadowMap, LightVP, ShadowTexel,
        ShadowDepthBias, ShadowNormalBias, ShadowStrength, ShadowDistance, ShadowKernel;
    private readonly Dictionary<string, int> _named = new(StringComparer.Ordinal);

    public LitProgram(RlShader shader)
    {
        Shader = shader;
        ViewPos = Location("viewPos");
        Ambient = Location("ambient");
        Time = Location("time");
        DirCount = Location("dirCount");
        DirDirection = Location("dirDirection");
        DirColor = Location("dirColor");
        PointCount = Location("pointCount");
        PointPosition = Location("pointPosition");
        PointColor = Location("pointColor");
        PointRange = Location("pointRange");
        SpotCount = Location("spotCount");
        SpotPosition = Location("spotPosition");
        SpotDirection = Location("spotDirection");
        SpotColor = Location("spotColor");
        SpotRange = Location("spotRange");
        SpotCone = Location("spotCone");
        LocEmissive = Location("emissive");
        LocUnlit = Location("unlit");
        FogEnabled = Location("fogEnabled");
        FogColor = Location("fogColor");
        FogStart = Location("fogStart");
        FogEnd = Location("fogEnd");
        FlipFacing = Location("flipFacing");
        ShadowLight = Location("shadowLight");
        ReceiveShadows = Location("receiveShadows");
        ShadowMap = Location("shadowMap");
        LightVP = Location("lightVP");
        ShadowTexel = Location("shadowTexel");
        ShadowDepthBias = Location("shadowDepthBias");
        ShadowNormalBias = Location("shadowNormalBias");
        ShadowStrength = Location("shadowStrength");
        ShadowDistance = Location("shadowDistance");
        ShadowKernel = Location("shadowKernel");
        var slot = LitShader.ShadowSlot;
        Set(ShadowMap, &slot, ShaderUniformDataType.Int);
    }

    private int Location(string name) => Raylib.GetShaderLocation(Shader, name);

    /// <summary>A material uniform's location, looked up once per name.</summary>
    public int Named(string name)
    {
        if (!_named.TryGetValue(name, out var location))
        {
            location = Location(name);
            _named[name] = location;
        }
        return location;
    }

    public void Set(int location, void* value, ShaderUniformDataType type)
    {
        if (location >= 0) Raylib.SetShaderValue(Shader, location, value, type);
    }

    public void SetArray(int location, void* value, ShaderUniformDataType type, int count)
    {
        if (location >= 0 && count > 0) Raylib.SetShaderValueV(Shader, location, value, type, count);
    }

    /// <summary>Sets the per-surface uniforms, skipping unchanged values.</summary>
    public void SetSurface(float emissive, bool unlit, bool receiveShadows)
    {
        var r = receiveShadows ? 1 : 0;
        if (r != Receive)
        {
            Receive = r;
            Set(ReceiveShadows, &r, ShaderUniformDataType.Int);
        }
        if (emissive != Emissive)
        {
            Emissive = emissive;
            Set(LocEmissive, &emissive, ShaderUniformDataType.Float);
        }
        var u = unlit ? 1 : 0;
        if (u != Unlit)
        {
            Unlit = u;
            Set(LocUnlit, &u, ShaderUniformDataType.Int);
        }
    }
}

/// <summary>
/// The 3D surface shaders: the built-in lit shader (embedded GLSL 330, compiled with <see cref="Lighting"/>'s light
/// limits), the swappable default (<see cref="Lighting.Shader"/>), custom material shaders, and the per-camera uniform
/// data every one of them gets. Per-view uniforms are uploaded to a program the first time it is used in a camera pass.
/// </summary>
internal sealed unsafe class LitShader(Lighting lighting, Shaders shaders, Textures textures, Time time)
{
    /// <summary>The texture unit the shadow map is bound to: above raylib's material maps (0..11) and batch units (1..4).</summary>
    public const int ShadowSlot = 14;

    /// <summary>The first texture unit (material map index) used for <see cref="MaterialUniforms"/> textures.</summary>
    private const int FirstUniformTextureMap = 1;

    private readonly Dictionary<uint, LitProgram> _programs = [];
    private LitProgram? _builtIn;
    private RlMaterial _material;
    private RlTexture _white;
    private int _stamp;

    // The current camera pass's data, uploaded lazily per program.
    private Vector3 _viewPos, _ambient;
    private Vector3[] _dirDirection = [], _dirColor = [];
    private int _dirCount;
    private Vector3[] _pointPosition = [], _pointColor = [];
    private float[] _pointRange = [];
    private int _pointCount;
    private Vector3[] _spotPosition = [], _spotDirection = [], _spotColor = [];
    private float[] _spotRange = [];
    private Vector2[] _spotCone = [];
    private int _spotCount;
    private Fog? _fog;
    private int _shadowLight = -1, _flip;
    private ShadowMap? _shadowMap;

    public bool Loaded { get; private set; }

    /// <summary>The built-in program's native shader (for code that needs a shader before any pass).</summary>
    public RlShader BuiltIn => _builtIn?.Shader ?? default;

    public void Load(ILogger log)
    {
        var defines = lighting.FreezeDefines();
        var shader = Raylib.LoadShaderFromMemory(InjectDefines(ReadResource("lit.vert"), defines), InjectDefines(ReadResource("lit.frag"), defines));
        if (shader.Id == 0 || shader.Id == Rlgl.GetShaderIdDefault())
            log.LogWarning("The built-in 3D lighting shader failed to compile; 3D meshes draw unlit.");
        _builtIn = new LitProgram(shader);
        _material = Raylib.LoadMaterialDefault();
        _material.Shader = shader;
        _white = new RlTexture
        {
            Id = Rlgl.GetTextureIdDefault(),
            Width = 1,
            Height = 1,
            Mipmaps = 1,
            Format = PixelFormat.UncompressedR8G8B8A8,
        };
        Loaded = true;
    }

    internal static string ReadResource(string file)
    {
        var name = "Yeti.Graphics.Shaders." + file;
        using var stream = typeof(LitShader).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded shader '{name}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Inserts <paramref name="defines"/> after the <c>#version</c> line (or at the start if there is none).</summary>
    internal static string InjectDefines(string source, string defines)
    {
        var v = source.IndexOf("#version", StringComparison.Ordinal);
        if (v < 0) return defines + source;
        var end = source.IndexOf('\n', v);
        return end < 0 ? source + "\n" + defines : source[..(end + 1)] + defines + source[(end + 1)..];
    }

    /// <summary>The program for a surface: its own shader if loaded, else <see cref="Lighting.Shader"/> if loaded, else the built-in.</summary>
    public LitProgram Resolve(Shader shader)
    {
        if (shader.IsValid && shaders.TryGetNative(shader.Id, out var own)) return Use(own);
        if (lighting.Shader.IsValid && shaders.TryGetNative(lighting.Shader.Id, out var swapped)) return Use(swapped);
        return Use(_builtIn!.Shader);
    }

    /// <summary>The program for <paramref name="shader"/> if it is valid and loaded.</summary>
    public bool TryUse(Shader shader, out LitProgram program)
    {
        if (shader.IsValid && shaders.TryGetNative(shader.Id, out var native))
        {
            program = Use(native);
            return true;
        }
        program = null!;
        return false;
    }

    /// <summary>The program for any native shader, with this pass's view uniforms uploaded.</summary>
    public LitProgram Use(RlShader native)
    {
        if (_builtIn != null && native.Id == _builtIn.Shader.Id) return Fresh(_builtIn);
        if (!_programs.TryGetValue(native.Id, out var program) || program.Shader.Locs != native.Locs)
        {
            program = new LitProgram(native); // first use, or a hot reload recompiled the shader under a reused GL id
            _programs[native.Id] = program;
        }
        return Fresh(program);
    }

    private LitProgram Fresh(LitProgram program)
    {
        if (program.Stamp != _stamp) Upload(program);
        return program;
    }

    /// <summary>Forgets a shader's cached locations (it was unloaded).</summary>
    public void Forget(uint id) => _programs.Remove(id);

    /// <summary>The shared material, set up for one mesh draw with <paramref name="program"/>.</summary>
    public RlMaterial Material(LitProgram program, RlColor albedo, RlTexture texture)
    {
        _material.Shader = program.Shader;
        ref var map = ref _material.Maps[(int)MaterialMapIndex.Albedo];
        map.Color = albedo;
        map.Texture = texture.Id != 0 ? texture : _white;
        return _material;
    }

    /// <summary>
    /// Uploads a material's named uniforms to <paramref name="program"/> and puts its textures in
    /// <paramref name="material"/>'s maps 1..4 (raylib binds them to those units). Call <see cref="ClearUniformTextures()"/>
    /// after the draw when this returned true.
    /// </summary>
    public bool ApplyUniforms(LitProgram program, in MaterialUniforms uniforms, ref RlMaterial material)
    {
        if (uniforms.IsEmpty) return false;
        var bound = false;
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            var u = uniforms[i];
            if (string.IsNullOrEmpty(u.Name) || u.Kind == MaterialUniformKind.None) continue;
            var location = program.Named(u.Name);
            if (location < 0) continue;
            var value = u.Value;
            switch (u.Kind)
            {
                case MaterialUniformKind.Float: program.Set(location, &value, ShaderUniformDataType.Float); break;
                case MaterialUniformKind.Vec2: program.Set(location, &value, ShaderUniformDataType.Vec2); break;
                case MaterialUniformKind.Vec3: program.Set(location, &value, ShaderUniformDataType.Vec3); break;
                case MaterialUniformKind.Vec4: program.Set(location, &value, ShaderUniformDataType.Vec4); break;
                case MaterialUniformKind.Int:
                    var n = (int)value.X;
                    program.Set(location, &n, ShaderUniformDataType.Int);
                    break;
                case MaterialUniformKind.Texture:
                    var unit = FirstUniformTextureMap + i;
                    var texture = textures.Resolve(u.Texture.Id);
                    material.Maps[unit].Texture = texture.Id != 0 ? texture : _white;
                    program.Set(location, &unit, ShaderUniformDataType.Int);
                    bound = true;
                    break;
            }
        }
        return bound;
    }

    /// <summary>Empties the maps <see cref="ApplyUniforms"/> filled, so later draws bind nothing there.</summary>
    public void ClearUniformTextures(ref RlMaterial material)
    {
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
            material.Maps[FirstUniformTextureMap + i].Texture = default;
    }

    /// <summary>Clears the shared material's uniform texture maps (after a draw with <see cref="Material"/>).</summary>
    public void ClearUniformTextures() => ClearUniformTextures(ref _material);

    /// <summary>Starts a camera pass: stores the camera, light, fog and shadow data that every program used in it receives.</summary>
    public void BeginView(Vector3 viewPos, Vector3 ambient,
        Vector3[] dirDirection, Vector3[] dirColor, int dirCount,
        Vector3[] pointPosition, Vector3[] pointColor, float[] pointRange, int pointCount,
        Vector3[] spotPosition, Vector3[] spotDirection, Vector3[] spotColor, float[] spotRange, Vector2[] spotCone, int spotCount,
        in Fog? fog, int shadowLight, ShadowMap shadowMap, bool flipFacing)
    {
        _stamp++;
        _viewPos = viewPos;
        _ambient = ambient;
        (_dirDirection, _dirColor, _dirCount) = (dirDirection, dirColor, dirCount);
        (_pointPosition, _pointColor, _pointRange, _pointCount) = (pointPosition, pointColor, pointRange, pointCount);
        (_spotPosition, _spotDirection, _spotColor, _spotRange, _spotCone, _spotCount) = (spotPosition, spotDirection, spotColor, spotRange, spotCone, spotCount);
        _fog = fog;
        _shadowLight = shadowLight;
        _shadowMap = shadowMap;
        _flip = flipFacing ? 1 : 0;
    }

    private void Upload(LitProgram p)
    {
        p.Stamp = _stamp;
        var viewPos = _viewPos;
        var ambient = _ambient;
        var t = (float)time.Elapsed;
        p.Set(p.ViewPos, &viewPos, ShaderUniformDataType.Vec3);
        p.Set(p.Ambient, &ambient, ShaderUniformDataType.Vec3);
        p.Set(p.Time, &t, ShaderUniformDataType.Float);

        var dirCount = _dirCount;
        p.Set(p.DirCount, &dirCount, ShaderUniformDataType.Int);
        fixed (Vector3* d = _dirDirection) p.SetArray(p.DirDirection, d, ShaderUniformDataType.Vec3, dirCount);
        fixed (Vector3* c = _dirColor) p.SetArray(p.DirColor, c, ShaderUniformDataType.Vec3, dirCount);

        var pointCount = _pointCount;
        p.Set(p.PointCount, &pointCount, ShaderUniformDataType.Int);
        fixed (Vector3* pp = _pointPosition) p.SetArray(p.PointPosition, pp, ShaderUniformDataType.Vec3, pointCount);
        fixed (Vector3* c = _pointColor) p.SetArray(p.PointColor, c, ShaderUniformDataType.Vec3, pointCount);
        fixed (float* r = _pointRange) p.SetArray(p.PointRange, r, ShaderUniformDataType.Float, pointCount);

        var spotCount = _spotCount;
        p.Set(p.SpotCount, &spotCount, ShaderUniformDataType.Int);
        fixed (Vector3* sp = _spotPosition) p.SetArray(p.SpotPosition, sp, ShaderUniformDataType.Vec3, spotCount);
        fixed (Vector3* sd = _spotDirection) p.SetArray(p.SpotDirection, sd, ShaderUniformDataType.Vec3, spotCount);
        fixed (Vector3* c = _spotColor) p.SetArray(p.SpotColor, c, ShaderUniformDataType.Vec3, spotCount);
        fixed (float* r = _spotRange) p.SetArray(p.SpotRange, r, ShaderUniformDataType.Float, spotCount);
        fixed (Vector2* cone = _spotCone) p.SetArray(p.SpotCone, cone, ShaderUniformDataType.Vec2, spotCount);

        var fogEnabled = _fog.HasValue ? 1 : 0;
        p.Set(p.FogEnabled, &fogEnabled, ShaderUniformDataType.Int);
        if (_fog is { } f)
        {
            var color = ToVector(f.Color, 1f);
            var start = f.Start;
            var end = f.End;
            p.Set(p.FogColor, &color, ShaderUniformDataType.Vec3);
            p.Set(p.FogStart, &start, ShaderUniformDataType.Float);
            p.Set(p.FogEnd, &end, ShaderUniformDataType.Float);
        }

        var flip = _flip;
        var light = _shadowLight;
        p.Set(p.FlipFacing, &flip, ShaderUniformDataType.Int);
        p.Set(p.ShadowLight, &light, ShaderUniformDataType.Int);
        if (light < 0 || _shadowMap == null) return;
        var map = _shadowMap;
        if (p.LightVP >= 0) Raylib.SetShaderValueMatrix(p.Shader, p.LightVP, Matrix4x4.Transpose(map.LightViewProjection)); // raylib's order
        float texel = 1f / map.Resolution, depthBias = map.DepthBias, normalBias = map.NormalBias, strength = map.Strength,
            distance = map.Distance;
        var kernel = map.Kernel;
        p.Set(p.ShadowTexel, &texel, ShaderUniformDataType.Float);
        p.Set(p.ShadowDepthBias, &depthBias, ShaderUniformDataType.Float);
        p.Set(p.ShadowNormalBias, &normalBias, ShaderUniformDataType.Float);
        p.Set(p.ShadowStrength, &strength, ShaderUniformDataType.Float);
        p.Set(p.ShadowDistance, &distance, ShaderUniformDataType.Float);
        p.Set(p.ShadowKernel, &kernel, ShaderUniformDataType.Int);
    }

    public static Vector3 ToVector(Color c, float intensity) => new Vector3(c.R, c.G, c.B) * (intensity / 255f);

    /// <summary>Frees the built-in shader and the material's map array (not the shared default texture).</summary>
    public void Unload()
    {
        if (!Loaded) return;
        Raylib.MemFree(_material.Maps);
        _material = default;
        var shader = _builtIn!.Shader;
        if (shader.Id != 0 && shader.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(shader);
        _builtIn = null;
        _programs.Clear();
        Loaded = false;
    }
}
