using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Backend;
using RlColor = Raylib_cs.Color;
using RlMaterial = Raylib_cs.Material;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.Graphics;

/// <summary>
/// The uniform members of one lit-compatible shader program (the built-in lit shader, a custom surface shader, or one
/// of the engine's lit effects), plus which camera pass its per-view uniforms were last uploaded for.
/// </summary>
internal sealed class LitProgram
{
    public readonly GpuProgram Program;
    public int Stamp = -1;
    public float Emissive = float.NaN;
    public int Unlit = -1, Receive = -1;
    public readonly int ViewPos, Ambient, AmbientGround, Time, DirCount, DirDirection, DirColor, PointCount, PointPosition, PointColor,
        PointRange, SpotCount, SpotPosition, SpotDirection, SpotColor, SpotRange, SpotCone, LocEmissive, LocUnlit,
        FogEnabled, FogColor, FogStart, FogEnd, FlipFacing, ShadowLight, ReceiveShadows, LightVP, ShadowTexel,
        ShadowDepthBias, ShadowNormalBias, ShadowStrength, ShadowDistance, ShadowKernel,
        ViewDir, ShadowCascades, CascadeVP, CascadeSplits, CascadeRect, CascadeBias, ShadowAtlasTexel, ShadowBlend, ShadowDebug,
        LocalShadowGrid, LocalShadowTexel, LocalShadowBias, SpotShadowCount, SpotShadowVP, SpotShadowParams,
        PointShadowCount, PointShadowParams, PointShadowScale, Instancing, BoneOffset, AlphaCutoff, LodFade, OccluderFade;

    /// <summary>Whether the program's vertex shader takes the instancing attributes (yeti_vertex.glsl).</summary>
    public readonly bool CanInstance;

    /// <summary>Whether this is a skinned variant that also reads the per-instance bone offset (location 15).</summary>
    public readonly bool CanInstanceSkinned;

    private int _boneOffset = int.MinValue;

    public LitProgram(GpuProgram program)
    {
        Program = program;
        ViewPos = program.Find("viewPos", UniformType.Vec3);
        Ambient = program.Find("ambient", UniformType.Vec3);
        AmbientGround = program.Find("ambientGround", UniformType.Vec3); // M18: hemispheric ambient
        Time = program.Find("time", UniformType.Float);
        DirCount = program.Find("dirCount", UniformType.Int);
        DirDirection = program.Find("dirDirection", UniformType.Vec3);
        DirColor = program.Find("dirColor", UniformType.Vec3);
        PointCount = program.Find("pointCount", UniformType.Int);
        PointPosition = program.Find("pointPosition", UniformType.Vec3);
        PointColor = program.Find("pointColor", UniformType.Vec3);
        PointRange = program.Find("pointRange", UniformType.Float);
        SpotCount = program.Find("spotCount", UniformType.Int);
        SpotPosition = program.Find("spotPosition", UniformType.Vec3);
        SpotDirection = program.Find("spotDirection", UniformType.Vec3);
        SpotColor = program.Find("spotColor", UniformType.Vec3);
        SpotRange = program.Find("spotRange", UniformType.Float);
        SpotCone = program.Find("spotCone", UniformType.Vec2);
        LocEmissive = program.Find("emissive", UniformType.Float);
        LocUnlit = program.Find("unlit", UniformType.Int);
        FogEnabled = program.Find("fogEnabled", UniformType.Int);
        FogColor = program.Find("fogColor", UniformType.Vec3);
        FogStart = program.Find("fogStart", UniformType.Float);
        FogEnd = program.Find("fogEnd", UniformType.Float);
        FlipFacing = program.Find("flipFacing", UniformType.Int);
        ShadowLight = program.Find("shadowLight", UniformType.Int);
        ReceiveShadows = program.Find("receiveShadows", UniformType.Int);
        LightVP = program.Find("lightVP", UniformType.Mat4);
        ShadowTexel = program.Find("shadowTexel", UniformType.Float);
        ShadowDepthBias = program.Find("shadowDepthBias", UniformType.Float);
        ShadowNormalBias = program.Find("shadowNormalBias", UniformType.Float);
        ShadowStrength = program.Find("shadowStrength", UniformType.Float);
        ShadowDistance = program.Find("shadowDistance", UniformType.Float);
        ShadowKernel = program.Find("shadowKernel", UniformType.Int);
        ViewDir = program.Find("viewDir", UniformType.Vec3);
        ShadowCascades = program.Find("shadowCascades", UniformType.Int);
        CascadeVP = program.Find("cascadeVP", UniformType.Mat4);
        CascadeSplits = program.Find("cascadeSplits", UniformType.Vec4);
        CascadeRect = program.Find("cascadeRect", UniformType.Vec4);
        CascadeBias = program.Find("cascadeBias", UniformType.Vec4);
        ShadowAtlasTexel = program.Find("shadowAtlasTexel", UniformType.Vec2);
        ShadowBlend = program.Find("shadowBlend", UniformType.Float);
        ShadowDebug = program.Find("shadowDebug", UniformType.Int);
        LocalShadowGrid = program.Find("localShadowGrid", UniformType.Vec4);
        LocalShadowTexel = program.Find("localShadowTexel", UniformType.Vec2);
        LocalShadowBias = program.Find("localShadowBias", UniformType.Vec4);
        SpotShadowCount = program.Find("spotShadowCount", UniformType.Int);
        SpotShadowVP = program.Find("spotShadowVP", UniformType.Mat4);
        SpotShadowParams = program.Find("spotShadowParams", UniformType.Vec4);
        PointShadowCount = program.Find("pointShadowCount", UniformType.Int);
        PointShadowParams = program.Find("pointShadowParams", UniformType.Vec4);
        PointShadowScale = program.Find("pointShadowScale", UniformType.Float);
        Instancing = program.Find("instancing", UniformType.Int);
        AlphaCutoff = program.Find("alphaCutoff", UniformType.Float);
        LodFade = program.Find("lodFade", UniformType.Int);
        OccluderFade = program.Find("occluderFade", UniformType.Float); // M18 phase B: camera occluder dither (lit.frag)
        CanInstance = InstancedDrawer.Supports(program);
        BoneOffset = program.Find("yetiBoneOffset", UniformType.Int);
        CanInstanceSkinned = CanInstance && InstancedDrawer.SupportsSkinned(program);
        // The samplers (yetiBones 13, shadowMap 14, localShadowMap 15) read their units from the device's table.
    }

    /// <summary>The raylib view of the program (transitional: raylib materials and DrawMesh).</summary>
    public Raylib_cs.Shader Shader => Program.Native;

    /// <summary>Sets a skinned variant's first bone in the bone texture (non-instanced draws), skipping unchanged values.</summary>
    public void SetBoneOffset(int offset)
    {
        if (offset == _boneOffset) return;
        _boneOffset = offset;
        Program.Set(BoneOffset, offset);
    }

    private float _cutoff;
    private int _fade;
    private float _occluder;

    /// <summary>
    /// Sets the camera-occluder dither (lit.frag's <c>occluderFade</c>: the fraction of pixels removed, 0 none), skipping
    /// unchanged values. Draw paths that set it to a non-zero value set it back to 0 after the draw, so the program never
    /// keeps an occluder's fade for the next surface.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void SetOccluderFade(float fade)
    {
        if (!(fade > 0)) fade = 0;
        if (fade == _occluder) return;
        _occluder = fade;
        Program.Set(OccluderFade, fade);
    }

    /// <summary>
    /// Sets the alpha cutout threshold (0 off) and whether the instance alpha is a LOD crossfade code (lit.frag),
    /// skipping unchanged values. Every draw path sets both, so a program never keeps another surface's.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void SetCutout(float cutoff, bool fade)
    {
        if (!(cutoff > 0)) cutoff = 0;
        var w = Program.Begin();
        var any = false;
        if (cutoff != _cutoff)
        {
            _cutoff = cutoff;
            w.Set(AlphaCutoff, cutoff);
            any = AlphaCutoff >= 0;
        }
        var f = fade ? 1 : 0;
        if (f != _fade)
        {
            _fade = f;
            w.Set(LodFade, f);
            any |= LodFade >= 0;
        }
        if (any) Program.Push(w);
    }

    /// <summary>Sets the per-surface uniforms, skipping unchanged values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public void SetSurface(float emissive, bool unlit, bool receiveShadows, float cutoff = 0f, bool fade = false)
    {
        SetCutout(cutoff, fade);
        var w = Program.Begin();
        var any = false;
        var r = receiveShadows ? 1 : 0;
        if (r != Receive)
        {
            Receive = r;
            w.Set(ReceiveShadows, r);
            any = ReceiveShadows >= 0;
        }
        if (emissive != Emissive)
        {
            Emissive = emissive;
            w.Set(LocEmissive, emissive);
            any |= LocEmissive >= 0;
        }
        var u = unlit ? 1 : 0;
        if (u != Unlit)
        {
            Unlit = u;
            w.Set(LocUnlit, u);
            any |= LocUnlit >= 0;
        }
        if (any) Program.Push(w);
    }
}

/// <summary>
/// The 3D surface shaders: the built-in lit shader (embedded GLSL 330, compiled with <see cref="Lighting"/>'s light
/// limits), the swappable default (<see cref="Lighting.Shader"/>), custom material shaders, and the per-camera uniform
/// data every one of them gets. Per-view uniforms are uploaded to a program the first time it is used in a camera pass.
/// Also owns the shadow passes' <see cref="DepthShaders"/> and the <see cref="InstancedDrawer"/>, which both passes share.
/// </summary>
internal sealed unsafe class LitShader(Lighting lighting, Shaders shaders, Textures textures, Time time, Instancing instancing, RenderStats stats)
{
    /// <summary>The texture unit the directional shadow atlas is bound to: above raylib's material maps (0..11) and batch units (1..4).</summary>
    public const int ShadowSlot = TextureUnits.ShadowMap;

    /// <summary>The texture unit the spot/point shadow atlas is bound to.</summary>
    public const int LocalShadowSlot = TextureUnits.LocalShadowMap;

    /// <summary>
    /// The material maps (= texture units) a <see cref="MaterialUniforms"/> texture may use: 1..4 (the documented
    /// contract). The device's unit table gives a program's own samplers the lowest free units, so a surface shader's
    /// material samplers read units 1..4; a sampler outside that range isn't bound.
    /// </summary>
    internal const int FirstUniformTextureMap = TextureUnits.FirstMaterial, LastUniformTextureMap = TextureUnits.LastMaterial;

    /// <summary>The engine's GLSL includes (embedded next to the shaders).</summary>
    private static readonly string[] Includes = ["yeti_vertex.glsl", "yeti_lighting.glsl"];

    private readonly Dictionary<GpuProgram, LitProgram> _programs = [];
    private LitProgram? _builtIn, _builtInSkinned;
    private int _skinnedState; // 0 not compiled yet, 1 compiled, -1 failed
    private string _defines = "";
    private ILogger? _log;
    private RlMaterial _material;
    private RlTexture _white;
    private int _stamp;

    // The current camera pass's data, uploaded lazily per program.
    private Vector3 _viewPos, _viewDir, _ambient, _ambientGround;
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
    private LocalShadows? _local;

    // Shadow uniforms prepared once per view (raylib-order matrices).
    private readonly Matrix4x4[] _cascadeVP = new Matrix4x4[ShadowSettings.MaxCascades];
    private readonly Vector4[] _cascadeRect = new Vector4[ShadowSettings.MaxCascades];
    private readonly Vector4[] _cascadeBias = new Vector4[ShadowSettings.MaxCascades];
    private Matrix4x4 _legacyVP;
    private Matrix4x4[] _spotShadowVP = [];
    private Vector4[] _spotShadowParams = [], _pointShadowParams = [];
    private int _spotShadows, _pointShadows;

    public bool Loaded { get; private set; }

    /// <summary>The built-in program (for code that needs a shader before any pass).</summary>
    public GpuProgram? BuiltIn => _builtIn?.Program;

    /// <summary>The shadow passes' programs.</summary>
    public DepthShaders Depth { get; } = new(lighting, shaders, time);

    /// <summary>The instanced draw path, shared by the lit and shadow passes and <see cref="RenderPass.MeshInstanced"/>.</summary>
    public InstancedDrawer Instancer { get; } = new();

    /// <summary>Mesh drawing on the device inside a camera's pass (M19 S7a): what lit mesh, model and instanced draws go through.</summary>
    public MeshDraw MeshDraw { get; } = new();

    public Instancing Instancing => instancing;

    public RenderStats Stats => stats;

    public void Load(ILogger log)
    {
        var defines = lighting.FreezeDefines();
        _defines = defines;
        _log = log;
        _spotShadowVP = new Matrix4x4[lighting.MaxShadowedSpotLights];
        _spotShadowParams = new Vector4[lighting.MaxShadowedSpotLights];
        _pointShadowParams = new Vector4[lighting.MaxShadowedPointLights];
        var program = GpuProgram.Compile(ReadResource("lit.vert"), ReadResource("lit.frag"), defines, "lit", out var glsl);
        if (program == null)
            log.LogWarning("The built-in 3D lighting shader failed to compile; 3D meshes draw unlit. {Log}", glsl);
        _builtIn = new LitProgram(program ?? GpuProgram.Fallback("lit"));
        _material = Raylib.LoadMaterialDefault();
        _material.Shader = _builtIn.Shader;
        _white = new RlTexture
        {
            Id = Rlgl.GetTextureIdDefault(),
            Width = 1,
            Height = 1,
            Mipmaps = 1,
            Format = PixelFormat.UncompressedR8G8B8A8,
        };
        Depth.Load(log);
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
    internal static string InjectDefines(string source, string defines) => ShaderPreprocessor.InjectDefines(source, defines);

    /// <summary>
    /// <paramref name="defines"/> after the <c>#version</c> line and the engine's <c>#include</c>s expanded (with GL's
    /// <c>yeti_platform.glsl</c>): the source as the device compiles it, minus the stage define, the vertex input
    /// locations and the <c>main</c> wrapper (<see cref="ShaderPreprocessor.Prepare"/> adds those).
    /// </summary>
    internal static string Preprocess(string source, string defines) =>
        ShaderPreprocessor.ExpandIncludes(InjectDefines(source, defines),
            name => name == ShaderPreprocessor.PlatformInclude ? ShaderPreprocessor.PlatformSource(GpuConventions.OpenGl) : GpuProgram.EngineInclude(name));

    /// <summary>
    /// Replaces the engine's <c>#include "name"</c> lines (yeti_vertex.glsl, yeti_lighting.glsl) with
    /// <paramref name="read"/>(name), the first of each only (repeats become empty lines); other includes are left as
    /// written. Only real directive lines count (see <see cref="ShaderPreprocessor.ExpandIncludes"/>).
    /// </summary>
    internal static string ExpandIncludes(string source, Func<string, string> read) =>
        ShaderPreprocessor.ExpandIncludes(source, name => Array.IndexOf(Includes, name) >= 0 ? read(name) : null);

    /// <summary>The program for a surface: its own shader if loaded, else <see cref="Lighting.Shader"/> if loaded, else the built-in.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public LitProgram Resolve(Shader shader)
    {
        if (shader.IsValid && shaders.TryGetProgram(shader.Id, out var own)) return Use(own);
        if (lighting.Shader.IsValid && shaders.TryGetProgram(lighting.Shader.Id, out var swapped)) return Use(swapped);
        return Fresh(_builtIn!);
    }

    /// <summary>The <c>#define</c> that selects a shader's skinned variant (see yeti_vertex.glsl).</summary>
    public const string SkinningDefine = "#define YETI_SKINNING 1\n";

    /// <summary>The built-in lit shader's skinned variant, compiled on first use; null if it failed.</summary>
    private LitProgram? BuiltInSkinned()
    {
        if (_skinnedState == 0 && Loaded)
        {
            var program = GpuProgram.Compile(InjectDefines(ReadResource("lit.vert"), SkinningDefine), ReadResource("lit.frag"), _defines, "lit (skinned)", out var glsl);
            if (program == null)
            {
                _skinnedState = -1;
                _log?.LogWarning("The built-in skinned lit shader failed to compile; animated models skin on the CPU. {Log}", glsl);
            }
            else
            {
                _skinnedState = 1;
                _builtInSkinned = new LitProgram(program);
            }
        }
        return _builtInSkinned;
    }

    /// <summary>
    /// Whether a model drawn with <paramref name="custom"/> (or the default shader) can skin on the GPU: the skinned
    /// variants of its lit shader compile (compiling them now if needed). Doesn't touch per-view state.
    /// </summary>
    public bool CanSkin(Shader custom)
    {
        if (custom.IsValid && shaders.TryGetProgram(custom.Id, out _)) return shaders.TryGetSkinned(custom.Id, out _);
        if (lighting.Shader.IsValid && shaders.TryGetProgram(lighting.Shader.Id, out _)) return shaders.TryGetSkinned(lighting.Shader.Id, out _);
        return BuiltInSkinned() != null && Depth.BuiltInSkinned() != null;
    }

    /// <summary>The skinned variant of the program <see cref="Resolve"/> picks for <paramref name="custom"/>; null if it has none.</summary>
    public LitProgram? ResolveSkinned(Shader custom)
    {
        if (custom.IsValid && shaders.TryGetProgram(custom.Id, out _))
            return shaders.TryGetSkinned(custom.Id, out var own) ? Use(own) : null;
        if (lighting.Shader.IsValid && shaders.TryGetProgram(lighting.Shader.Id, out _))
            return shaders.TryGetSkinned(lighting.Shader.Id, out var swapped) ? Use(swapped) : null;
        return BuiltInSkinned() is { } builtIn ? Fresh(builtIn) : null;
    }

    /// <summary>The program for <paramref name="shader"/> if it is valid and loaded.</summary>
    public bool TryUse(Shader shader, out LitProgram program)
    {
        if (shader.IsValid && shaders.TryGetProgram(shader.Id, out var native))
        {
            program = Use(native);
            return true;
        }
        program = null!;
        return false;
    }

    /// <summary>The lit program for any compiled program, with this pass's view uniforms uploaded.</summary>
    public LitProgram Use(GpuProgram native)
    {
        if (_builtIn != null && native == _builtIn.Program) return Fresh(_builtIn);
        if (_builtInSkinned != null && native == _builtInSkinned.Program) return Fresh(_builtInSkinned);
        if (!_programs.TryGetValue(native, out var program))
        {
            program = new LitProgram(native); // first use (a hot reload compiles a new program)
            _programs[native] = program;
        }
        return Fresh(program);
    }

    private LitProgram Fresh(LitProgram program)
    {
        if (program.Stamp != _stamp) Upload(program);
        return program;
    }

    /// <summary>Forgets what was cached for a program (it is being freed).</summary>
    public void Forget(GpuProgram program)
    {
        _programs.Remove(program);
        Depth.Forget(program);
    }

    /// <summary>The shared material, set up for one mesh draw with <paramref name="program"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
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
    /// <paramref name="material"/>'s maps at the units their samplers read (<see cref="TextureUnits"/>: the
    /// program's table puts material samplers on units 1..4; raylib binds map i to unit i). Returns the maps it filled
    /// (bit i for map i), to empty with <see cref="ClearUniformTextures(ref RlMaterial, int)"/> after the draw; 0 when
    /// none.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    public int ApplyUniforms(LitProgram program, in MaterialUniforms uniforms, ref RlMaterial material)
    {
        if (uniforms.IsEmpty) return 0;
        var gpu = program.Program;
        var w = gpu.Begin();
        var values = false;
        var bound = 0;
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            var u = uniforms[i];
            if (string.IsNullOrEmpty(u.Name) || u.Kind == MaterialUniformKind.None) continue;
            if (u.Kind == MaterialUniformKind.Texture)
            {
                var unit = gpu.FindTexture(u.Name);
                if (unit < FirstUniformTextureMap || unit > LastUniformTextureMap) continue;
                var texture = textures.Resolve(u.Texture.Id);
                material.Maps[unit].Texture = texture.Id != 0 ? texture : _white;
                bound |= 1 << unit;
                continue;
            }
            var member = gpu.Find(u.Name);
            if (member < 0) continue;
            GpuProgram.SetValue(ref w, gpu.Reflection, member, u.Kind, u.Value);
            values = true;
        }
        if (values) gpu.Push(w);
        return bound;
    }

    /// <summary>Empties the maps <see cref="ApplyUniforms"/> filled (<paramref name="maps"/>), so later draws bind nothing there.</summary>
    public static void ClearUniformTextures(ref RlMaterial material, int maps)
    {
        for (var unit = FirstUniformTextureMap; unit <= LastUniformTextureMap; unit++)
            if ((maps & (1 << unit)) != 0) material.Maps[unit].Texture = default;
    }

    /// <summary>Clears the shared material's uniform texture maps (after a draw with <see cref="Material"/>).</summary>
    public void ClearUniformTextures(int maps) => ClearUniformTextures(ref _material, maps);

    /// <summary>
    /// Starts a camera pass: stores the camera, light, fog and shadow data that every program used in it receives.
    /// <paramref name="shadowMap"/> is null when the view has no directional shadows; <paramref name="local"/>'s counts
    /// say how many of the first spot and point lights have shadows.
    /// </summary>
    public void BeginView(Vector3 viewPos, Vector3 viewDir, Vector3 ambient,
        Vector3[] dirDirection, Vector3[] dirColor, int dirCount,
        Vector3[] pointPosition, Vector3[] pointColor, float[] pointRange, int pointCount,
        Vector3[] spotPosition, Vector3[] spotDirection, Vector3[] spotColor, float[] spotRange, Vector2[] spotCone, int spotCount,
        in Fog? fog, int shadowLight, ShadowMap? shadowMap, LocalShadows? local, bool flipFacing)
    {
        _stamp++;
        _viewPos = viewPos;
        _viewDir = viewDir;
        _ambient = ambient;
        _ambientGround = lighting.GroundAmbient is { } ground ? ToVector(ground.Color, ground.Intensity) : ambient; // M18
        (_dirDirection, _dirColor, _dirCount) = (dirDirection, dirColor, dirCount);
        (_pointPosition, _pointColor, _pointRange, _pointCount) = (pointPosition, pointColor, pointRange, pointCount);
        (_spotPosition, _spotDirection, _spotColor, _spotRange, _spotCone, _spotCount) = (spotPosition, spotDirection, spotColor, spotRange, spotCone, spotCount);
        _fog = fog;
        _shadowLight = shadowMap != null ? shadowLight : -1;
        _shadowMap = shadowMap;
        _local = local;
        _flip = flipFacing ? 1 : 0;
        if (shadowMap != null) PrepareCascades(shadowMap);
        _spotShadows = _pointShadows = 0;
        if (local != null)
        {
            _spotShadows = Math.Min(Math.Min(local.SpotCount, spotCount), _spotShadowVP.Length);
            _pointShadows = Math.Min(Math.Min(local.PointCount, pointCount), _pointShadowParams.Length);
            for (var i = 0; i < _spotShadows; i++)
            {
                ref readonly var f = ref local.Spots[i];
                _spotShadowVP[i] = Matrix4x4.Transpose(f.ViewProjection); // raylib's order
                _spotShadowParams[i] = new Vector4(f.Near, f.Far, f.TexelPerMeter, f.Tile);
            }
            for (var i = 0; i < _pointShadows; i++)
            {
                ref readonly var f = ref local.Points[i];
                _pointShadowParams[i] = new Vector4(f.Near, f.Far, f.TexelPerMeter, f.Tile);
            }
        }
    }

    private void PrepareCascades(ShadowMap map)
    {
        for (var k = 0; k < map.CascadeCount; k++)
        {
            ref readonly var c = ref map.Cascades[k];
            _cascadeVP[k] = Matrix4x4.Transpose(c.LightViewProjection);
            _cascadeRect[k] = ShadowMath.TileRect(k, map.Columns, map.Rows);
            _cascadeBias[k] = new Vector4(c.DepthBias, c.NormalBias, 0f, 0f);
        }
        // The single-map uniforms: cascade 0, mapped into its atlas tile (identity with one cascade).
        var r = _cascadeRect[0];
        var tile = default(Matrix4x4);
        tile.M11 = r.Z;
        tile.M22 = r.W;
        tile.M33 = 1f;
        tile.M44 = 1f;
        tile.M41 = 2f * r.X + r.Z - 1f;
        tile.M42 = 2f * r.Y + r.W - 1f;
        _legacyVP = Matrix4x4.Transpose(map.Cascades[0].LightViewProjection * tile);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // hot per draw: skip the slow first tier
    private void Upload(LitProgram p)
    {
        p.Stamp = _stamp;
        var w = p.Program.Begin();
        w.Set(p.ViewPos, _viewPos);
        w.Set(p.ViewDir, _viewDir);
        w.Set(p.Ambient, _ambient);
        w.Set(p.AmbientGround, _ambientGround);
        w.Set(p.Time, (float)time.Elapsed);

        w.Set(p.DirCount, _dirCount);
        w.SetArray(p.DirDirection, _dirDirection.AsSpan(0, Math.Min(_dirCount, _dirDirection.Length)));
        w.SetArray(p.DirColor, _dirColor.AsSpan(0, Math.Min(_dirCount, _dirColor.Length)));

        w.Set(p.PointCount, _pointCount);
        w.SetArray(p.PointPosition, _pointPosition.AsSpan(0, Math.Min(_pointCount, _pointPosition.Length)));
        w.SetArray(p.PointColor, _pointColor.AsSpan(0, Math.Min(_pointCount, _pointColor.Length)));
        w.SetArray(p.PointRange, _pointRange.AsSpan(0, Math.Min(_pointCount, _pointRange.Length)));

        w.Set(p.SpotCount, _spotCount);
        w.SetArray(p.SpotPosition, _spotPosition.AsSpan(0, Math.Min(_spotCount, _spotPosition.Length)));
        w.SetArray(p.SpotDirection, _spotDirection.AsSpan(0, Math.Min(_spotCount, _spotDirection.Length)));
        w.SetArray(p.SpotColor, _spotColor.AsSpan(0, Math.Min(_spotCount, _spotColor.Length)));
        w.SetArray(p.SpotRange, _spotRange.AsSpan(0, Math.Min(_spotCount, _spotRange.Length)));
        w.SetArray(p.SpotCone, _spotCone.AsSpan(0, Math.Min(_spotCount, _spotCone.Length)));

        w.Set(p.FogEnabled, _fog.HasValue ? 1 : 0);
        if (_fog is { } f)
        {
            w.Set(p.FogColor, ToVector(f.Color, 1f));
            w.Set(p.FogStart, f.Start);
            w.Set(p.FogEnd, f.End);
        }

        w.Set(p.FlipFacing, _flip);
        UploadLocalShadows(p, ref w);
        var light = _shadowLight;
        w.Set(p.ShadowLight, light);
        if (light >= 0 && _shadowMap != null)
        {
            var map = _shadowMap;
            var cascades = map.CascadeCount;
            w.Set(p.ShadowCascades, cascades);
            w.SetArray(p.CascadeVP, _cascadeVP.AsSpan(0, cascades));
            w.SetArray(p.CascadeRect, _cascadeRect.AsSpan(0, cascades));
            w.SetArray(p.CascadeBias, _cascadeBias.AsSpan(0, cascades));
            w.Set(p.CascadeSplits, map.Splits);
            w.Set(p.ShadowAtlasTexel, new Vector2(1f / map.Atlas.Width, 1f / map.Atlas.Height));
            w.Set(p.ShadowBlend, map.Blend);
            w.Set(p.ShadowDebug, map.Debug ? 1 : 0);
            w.Set(p.ShadowStrength, map.Strength);
            w.Set(p.ShadowDistance, map.Distance);
            w.Set(p.ShadowKernel, map.Kernel);

            // The pre-cascade single-map uniforms, for surface shaders written against them.
            w.Set(p.LightVP, _legacyVP);
            w.Set(p.ShadowTexel, 1f / Math.Max(map.Atlas.Width, map.Atlas.Height));
            w.Set(p.ShadowDepthBias, map.Cascades[0].DepthBias);
            w.Set(p.ShadowNormalBias, map.Cascades[0].NormalBias);
        }
        p.Program.Push(w);
    }

    private void UploadLocalShadows(LitProgram p, ref UniformWriter w)
    {
        int spots = _spotShadows, points = _pointShadows;
        w.Set(p.SpotShadowCount, spots);
        w.Set(p.PointShadowCount, points);
        if ((spots == 0 && points == 0) || _local == null) return;
        var local = _local;
        w.Set(p.LocalShadowGrid, new Vector4(local.Columns, local.Rows, 1f / local.Columns, 1f / local.Rows));
        w.Set(p.LocalShadowTexel, new Vector2(1f / local.Atlas.Width, 1f / local.Atlas.Height));
        w.Set(p.LocalShadowBias, new Vector4(local.DepthBias, local.NormalBias, local.Strength, local.Kernel));
        w.Set(p.PointShadowScale, ShadowMath.PointScale(local.TileResolution));
        w.SetArray(p.SpotShadowVP, _spotShadowVP.AsSpan(0, spots));
        w.SetArray(p.SpotShadowParams, _spotShadowParams.AsSpan(0, spots));
        w.SetArray(p.PointShadowParams, _pointShadowParams.AsSpan(0, points));
    }

    public static Vector3 ToVector(Color c, float intensity) => new Vector3(c.R, c.G, c.B) * (intensity / 255f);

    /// <summary>Frees the built-in shaders, the instance buffer and the material's map array (not the shared default texture).</summary>
    public void Unload()
    {
        if (!Loaded) return;
        Raylib.MemFree(_material.Maps);
        _material = default;
        _builtIn!.Program.Release();
        _builtIn = null;
        _builtInSkinned?.Program.Release();
        _builtInSkinned = null;
        _skinnedState = 0;
        _programs.Clear();
        Depth.Unload();
        Instancer.Unload();
        Loaded = false;
    }
}
