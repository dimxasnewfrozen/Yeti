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
    public readonly int ViewPos, Ambient, AmbientGround, Time, DirCount, DirDirection, DirColor, PointCount, PointPosition, PointColor,
        PointRange, SpotCount, SpotPosition, SpotDirection, SpotColor, SpotRange, SpotCone, LocEmissive, LocUnlit,
        FogEnabled, FogColor, FogStart, FogEnd, FlipFacing, ShadowLight, ReceiveShadows, ShadowMap, LightVP, ShadowTexel,
        ShadowDepthBias, ShadowNormalBias, ShadowStrength, ShadowDistance, ShadowKernel,
        ViewDir, ShadowCascades, CascadeSplits, CascadeRect, CascadeBias, ShadowAtlasTexel, ShadowBlend, ShadowDebug,
        LocalShadowMap, LocalShadowGrid, LocalShadowTexel, LocalShadowBias, SpotShadowCount, SpotShadowParams,
        PointShadowCount, PointShadowParams, PointShadowScale, Instancing, BoneOffset, AlphaCutoff, LodFade, OccluderFade;

    /// <summary>Locations of <c>cascadeVP[i]</c> and <c>spotShadowVP[i]</c> (matrix array elements are set one by one).</summary>
    public readonly int[] CascadeVP, SpotShadowVP;

    /// <summary>Whether the program's vertex shader takes the instancing attributes (yeti_vertex.glsl).</summary>
    public readonly bool CanInstance;

    /// <summary>Whether this is a skinned variant that also reads the per-instance bone offset (location 15).</summary>
    public readonly bool CanInstanceSkinned;

    private int _boneOffset = int.MinValue;

    private readonly Dictionary<string, int> _named = new(StringComparer.Ordinal);

    public LitProgram(RlShader shader, int spotShadowSlots)
    {
        Shader = shader;
        ViewPos = Location("viewPos");
        Ambient = Location("ambient");
        AmbientGround = Location("ambientGround"); // M18: hemispheric ambient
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
        ViewDir = Location("viewDir");
        ShadowCascades = Location("shadowCascades");
        CascadeSplits = Location("cascadeSplits");
        CascadeRect = Location("cascadeRect");
        CascadeBias = Location("cascadeBias");
        ShadowAtlasTexel = Location("shadowAtlasTexel");
        ShadowBlend = Location("shadowBlend");
        ShadowDebug = Location("shadowDebug");
        LocalShadowMap = Location("localShadowMap");
        LocalShadowGrid = Location("localShadowGrid");
        LocalShadowTexel = Location("localShadowTexel");
        LocalShadowBias = Location("localShadowBias");
        SpotShadowCount = Location("spotShadowCount");
        SpotShadowParams = Location("spotShadowParams");
        PointShadowCount = Location("pointShadowCount");
        PointShadowParams = Location("pointShadowParams");
        PointShadowScale = Location("pointShadowScale");
        Instancing = Location("instancing");
        AlphaCutoff = Location("alphaCutoff");
        LodFade = Location("lodFade");
        OccluderFade = Location("occluderFade"); // M18 phase B: camera occluder dither (lit.frag)
        CascadeVP = new int[ShadowSettings.MaxCascades];
        for (var i = 0; i < CascadeVP.Length; i++) CascadeVP[i] = Location($"cascadeVP[{i}]");
        SpotShadowVP = new int[Math.Max(1, spotShadowSlots)];
        for (var i = 0; i < SpotShadowVP.Length; i++) SpotShadowVP[i] = Location($"spotShadowVP[{i}]");
        CanInstance = InstancedDrawer.Supports(shader);
        BoneOffset = Location("yetiBoneOffset");
        CanInstanceSkinned = CanInstance && InstancedDrawer.SupportsSkinned(shader);
        var bones = GpuSkinning.BoneSlot;
        Set(Location("yetiBones"), &bones, ShaderUniformDataType.Int);
        var slot = LitShader.ShadowSlot;
        Set(ShadowMap, &slot, ShaderUniformDataType.Int);
        var local = LitShader.LocalShadowSlot;
        Set(LocalShadowMap, &local, ShaderUniformDataType.Int);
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

    /// <summary>Sets a skinned variant's first bone in the bone texture (non-instanced draws), skipping unchanged values.</summary>
    public void SetBoneOffset(int offset)
    {
        if (offset == _boneOffset) return;
        _boneOffset = offset;
        Set(BoneOffset, &offset, ShaderUniformDataType.Int);
    }

    private float _cutoff;
    private int _fade;
    private float _occluder;

    /// <summary>
    /// Sets the camera-occluder dither (lit.frag's <c>occluderFade</c>: the fraction of pixels removed, 0 none), skipping
    /// unchanged values. Draw paths that set it to a non-zero value set it back to 0 after the draw, so the program never
    /// keeps an occluder's fade for the next surface.
    /// </summary>
    public void SetOccluderFade(float fade)
    {
        if (!(fade > 0)) fade = 0;
        if (fade == _occluder) return;
        _occluder = fade;
        Set(OccluderFade, &fade, ShaderUniformDataType.Float);
    }

    /// <summary>
    /// Sets the alpha cutout threshold (0 off) and whether the instance alpha is a LOD crossfade code (lit.frag),
    /// skipping unchanged values. Every draw path sets both, so a program never keeps another surface's.
    /// </summary>
    public void SetCutout(float cutoff, bool fade)
    {
        if (!(cutoff > 0)) cutoff = 0;
        if (cutoff != _cutoff)
        {
            _cutoff = cutoff;
            Set(AlphaCutoff, &cutoff, ShaderUniformDataType.Float);
        }
        var f = fade ? 1 : 0;
        if (f != _fade)
        {
            _fade = f;
            Set(LodFade, &f, ShaderUniformDataType.Int);
        }
    }

    /// <summary>Sets the per-surface uniforms, skipping unchanged values.</summary>
    public void SetSurface(float emissive, bool unlit, bool receiveShadows, float cutoff = 0f, bool fade = false)
    {
        SetCutout(cutoff, fade);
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
/// Also owns the shadow passes' <see cref="DepthShaders"/> and the <see cref="InstancedDrawer"/>, which both passes share.
/// </summary>
internal sealed unsafe class LitShader(Lighting lighting, Shaders shaders, Textures textures, Time time, Instancing instancing, RenderStats stats)
{
    /// <summary>The texture unit the directional shadow atlas is bound to: above raylib's material maps (0..11) and batch units (1..4).</summary>
    public const int ShadowSlot = 14;

    /// <summary>The texture unit the spot/point shadow atlas is bound to.</summary>
    public const int LocalShadowSlot = 15;

    /// <summary>The first texture unit (material map index) used for <see cref="MaterialUniforms"/> textures.</summary>
    private const int FirstUniformTextureMap = 1;

    /// <summary>The engine's GLSL includes (embedded next to the shaders).</summary>
    private static readonly string[] Includes = ["yeti_vertex.glsl", "yeti_lighting.glsl"];

    private readonly Dictionary<uint, LitProgram> _programs = [];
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
    private int _spotShadows, _pointShadows, _spotShadowSlots = 1;

    public bool Loaded { get; private set; }

    /// <summary>The built-in program's native shader (for code that needs a shader before any pass).</summary>
    public RlShader BuiltIn => _builtIn?.Shader ?? default;

    /// <summary>The shadow passes' programs.</summary>
    public DepthShaders Depth { get; } = new(lighting, shaders, time);

    /// <summary>The instanced draw path, shared by the lit and shadow passes and <see cref="RenderPass.MeshInstanced"/>.</summary>
    public InstancedDrawer Instancer { get; } = new();

    public Instancing Instancing => instancing;

    public RenderStats Stats => stats;

    public void Load(ILogger log)
    {
        var defines = lighting.FreezeDefines();
        _defines = defines;
        _log = log;
        _spotShadowSlots = Math.Max(1, lighting.MaxShadowedSpotLights);
        _spotShadowVP = new Matrix4x4[lighting.MaxShadowedSpotLights];
        _spotShadowParams = new Vector4[lighting.MaxShadowedSpotLights];
        _pointShadowParams = new Vector4[lighting.MaxShadowedPointLights];
        var shader = Raylib.LoadShaderFromMemory(Preprocess(ReadResource("lit.vert"), defines), Preprocess(ReadResource("lit.frag"), defines));
        if (shader.Id == 0 || shader.Id == Rlgl.GetShaderIdDefault())
            log.LogWarning("The built-in 3D lighting shader failed to compile; 3D meshes draw unlit.");
        _builtIn = new LitProgram(shader, _spotShadowSlots);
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
    internal static string InjectDefines(string source, string defines)
    {
        var v = source.IndexOf("#version", StringComparison.Ordinal);
        if (v < 0) return defines + source;
        var end = source.IndexOf('\n', v);
        return end < 0 ? source + "\n" + defines : source[..(end + 1)] + defines + source[(end + 1)..];
    }

    /// <summary>
    /// Prepares GLSL for compiling: <paramref name="defines"/> after the <c>#version</c> line, and each line
    /// <c>#include "yeti_vertex.glsl"</c> / <c>"yeti_lighting.glsl"</c> replaced by that embedded file (other includes are
    /// left for the GLSL compiler to reject).
    /// </summary>
    internal static string Preprocess(string source, string defines) => ExpandIncludes(InjectDefines(source, defines), ReadResource);

    /// <summary>
    /// Replaces the engine's <c>#include "name"</c> lines with <paramref name="read"/>(name), the first of each only
    /// (repeats become empty lines). Only real directive lines count: the trimmed line starts with <c>#include</c>, and
    /// it is outside a <c>/* */</c> block comment. An include in a comment is left as written.
    /// </summary>
    internal static string ExpandIncludes(string source, Func<string, string> read)
    {
        if (!source.Contains("#include", StringComparison.Ordinal)) return source;
        var output = new System.Text.StringBuilder(source.Length);
        Span<bool> done = stackalloc bool[Includes.Length];
        var inBlock = false;
        var pos = 0;
        while (pos < source.Length)
        {
            var newline = source.IndexOf('\n', pos);
            var end = newline < 0 ? source.Length : newline;
            var line = source.AsSpan(pos, end - pos);
            var directive = inBlock ? -1 : IncludeOn(line);
            if (directive < 0) output.Append(line);
            else if (!done[directive])
            {
                done[directive] = true;
                output.Append(read(Includes[directive])).Append('\n');
            }
            inBlock = EndsInBlockComment(line, inBlock);
            if (newline >= 0) output.Append('\n');
            pos = end + 1;
        }
        return output.ToString();
    }

    /// <summary>Which of <see cref="Includes"/> the directive line <paramref name="line"/> includes, or -1.</summary>
    private static int IncludeOn(ReadOnlySpan<char> line)
    {
        var t = line.Trim();
        if (!t.StartsWith("#include", StringComparison.Ordinal)) return -1;
        t = t["#include".Length..].TrimStart();
        for (var i = 0; i < Includes.Length; i++)
        {
            var quoted = $"\"{Includes[i]}\"";
            if (!t.StartsWith(quoted, StringComparison.Ordinal)) continue;
            var rest = t[quoted.Length..].Trim();
            if (rest.IsEmpty || rest.StartsWith("//", StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <summary>Whether a <c>/* */</c> comment is still open after <paramref name="line"/>, given whether one was open before it.</summary>
    private static bool EndsInBlockComment(ReadOnlySpan<char> line, bool inBlock)
    {
        for (var i = 0; i < line.Length - 1; i++)
        {
            if (inBlock)
            {
                if (line[i] == '*' && line[i + 1] == '/') { inBlock = false; i++; }
            }
            else if (line[i] == '/' && line[i + 1] == '/') return false; // the rest is a line comment
            else if (line[i] == '/' && line[i + 1] == '*') { inBlock = true; i++; }
        }
        return inBlock;
    }

    /// <summary>The program for a surface: its own shader if loaded, else <see cref="Lighting.Shader"/> if loaded, else the built-in.</summary>
    public LitProgram Resolve(Shader shader)
    {
        if (shader.IsValid && shaders.TryGetNative(shader.Id, out var own)) return Use(own);
        if (lighting.Shader.IsValid && shaders.TryGetNative(lighting.Shader.Id, out var swapped)) return Use(swapped);
        return Use(_builtIn!.Shader);
    }

    /// <summary>The <c>#define</c> that selects a shader's skinned variant (see yeti_vertex.glsl).</summary>
    public const string SkinningDefine = "#define YETI_SKINNING 1\n";

    /// <summary>The built-in lit shader's skinned variant, compiled on first use; null if it failed.</summary>
    private LitProgram? BuiltInSkinned()
    {
        if (_skinnedState == 0 && Loaded)
        {
            var shader = Raylib.LoadShaderFromMemory(Preprocess(ReadResource("lit.vert"), _defines + SkinningDefine), Preprocess(ReadResource("lit.frag"), _defines));
            if (shader.Id == 0 || shader.Id == Rlgl.GetShaderIdDefault())
            {
                _skinnedState = -1;
                _log?.LogWarning("The built-in skinned lit shader failed to compile; animated models skin on the CPU.");
            }
            else
            {
                _skinnedState = 1;
                _builtInSkinned = new LitProgram(shader, _spotShadowSlots);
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
        if (custom.IsValid && shaders.TryGetNative(custom.Id, out _)) return shaders.TryGetSkinned(custom.Id, out _);
        if (lighting.Shader.IsValid && shaders.TryGetNative(lighting.Shader.Id, out _)) return shaders.TryGetSkinned(lighting.Shader.Id, out _);
        return BuiltInSkinned() != null && Depth.BuiltInSkinned() != null;
    }

    /// <summary>The skinned variant of the program <see cref="Resolve"/> picks for <paramref name="custom"/>; null if it has none.</summary>
    public LitProgram? ResolveSkinned(Shader custom)
    {
        if (custom.IsValid && shaders.TryGetNative(custom.Id, out _))
            return shaders.TryGetSkinned(custom.Id, out var own) ? Use(own) : null;
        if (lighting.Shader.IsValid && shaders.TryGetNative(lighting.Shader.Id, out _))
            return shaders.TryGetSkinned(lighting.Shader.Id, out var swapped) ? Use(swapped) : null;
        return BuiltInSkinned() is { } builtIn ? Fresh(builtIn) : null;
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
        if (_builtInSkinned != null && native.Id == _builtInSkinned.Shader.Id) return Fresh(_builtInSkinned);
        if (!_programs.TryGetValue(native.Id, out var program) || program.Shader.Locs != native.Locs)
        {
            program = new LitProgram(native, _spotShadowSlots); // first use, or a hot reload recompiled the shader under a reused GL id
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
    public void Forget(uint id)
    {
        _programs.Remove(id);
        Depth.Forget(id);
    }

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

    private void Upload(LitProgram p)
    {
        p.Stamp = _stamp;
        var viewPos = _viewPos;
        var viewDir = _viewDir;
        var ambient = _ambient;
        var t = (float)time.Elapsed;
        p.Set(p.ViewPos, &viewPos, ShaderUniformDataType.Vec3);
        p.Set(p.ViewDir, &viewDir, ShaderUniformDataType.Vec3);
        p.Set(p.Ambient, &ambient, ShaderUniformDataType.Vec3);
        var ambientGround = _ambientGround;
        p.Set(p.AmbientGround, &ambientGround, ShaderUniformDataType.Vec3);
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
        p.Set(p.FlipFacing, &flip, ShaderUniformDataType.Int);
        UploadLocalShadows(p);
        var light = _shadowLight;
        p.Set(p.ShadowLight, &light, ShaderUniformDataType.Int);
        if (light < 0 || _shadowMap == null) return;
        var map = _shadowMap;
        var cascades = map.CascadeCount;
        p.Set(p.ShadowCascades, &cascades, ShaderUniformDataType.Int);
        for (var k = 0; k < cascades; k++)
            if (p.CascadeVP[k] >= 0) Raylib.SetShaderValueMatrix(p.Shader, p.CascadeVP[k], _cascadeVP[k]);
        fixed (Vector4* r = _cascadeRect) p.SetArray(p.CascadeRect, r, ShaderUniformDataType.Vec4, cascades);
        fixed (Vector4* b = _cascadeBias) p.SetArray(p.CascadeBias, b, ShaderUniformDataType.Vec4, cascades);
        var splits = map.Splits;
        var atlasTexel = new Vector2(1f / map.Atlas.Width, 1f / map.Atlas.Height);
        float blend = map.Blend, strength = map.Strength, distance = map.Distance;
        int kernel = map.Kernel, debug = map.Debug ? 1 : 0;
        p.Set(p.CascadeSplits, &splits, ShaderUniformDataType.Vec4);
        p.Set(p.ShadowAtlasTexel, &atlasTexel, ShaderUniformDataType.Vec2);
        p.Set(p.ShadowBlend, &blend, ShaderUniformDataType.Float);
        p.Set(p.ShadowDebug, &debug, ShaderUniformDataType.Int);
        p.Set(p.ShadowStrength, &strength, ShaderUniformDataType.Float);
        p.Set(p.ShadowDistance, &distance, ShaderUniformDataType.Float);
        p.Set(p.ShadowKernel, &kernel, ShaderUniformDataType.Int);

        // The pre-cascade single-map uniforms, for surface shaders written against them.
        if (p.LightVP >= 0) Raylib.SetShaderValueMatrix(p.Shader, p.LightVP, _legacyVP);
        float texel = 1f / Math.Max(map.Atlas.Width, map.Atlas.Height), depthBias = map.Cascades[0].DepthBias, normalBias = map.Cascades[0].NormalBias;
        p.Set(p.ShadowTexel, &texel, ShaderUniformDataType.Float);
        p.Set(p.ShadowDepthBias, &depthBias, ShaderUniformDataType.Float);
        p.Set(p.ShadowNormalBias, &normalBias, ShaderUniformDataType.Float);
    }

    private void UploadLocalShadows(LitProgram p)
    {
        int spots = _spotShadows, points = _pointShadows;
        p.Set(p.SpotShadowCount, &spots, ShaderUniformDataType.Int);
        p.Set(p.PointShadowCount, &points, ShaderUniformDataType.Int);
        if ((spots == 0 && points == 0) || _local == null) return;
        var local = _local;
        var grid = new Vector4(local.Columns, local.Rows, 1f / local.Columns, 1f / local.Rows);
        var texel = new Vector2(1f / local.Atlas.Width, 1f / local.Atlas.Height);
        var bias = new Vector4(local.DepthBias, local.NormalBias, local.Strength, local.Kernel);
        var scale = ShadowMath.PointScale(local.TileResolution);
        p.Set(p.LocalShadowGrid, &grid, ShaderUniformDataType.Vec4);
        p.Set(p.LocalShadowTexel, &texel, ShaderUniformDataType.Vec2);
        p.Set(p.LocalShadowBias, &bias, ShaderUniformDataType.Vec4);
        p.Set(p.PointShadowScale, &scale, ShaderUniformDataType.Float);
        for (var i = 0; i < spots && i < p.SpotShadowVP.Length; i++)
            if (p.SpotShadowVP[i] >= 0) Raylib.SetShaderValueMatrix(p.Shader, p.SpotShadowVP[i], _spotShadowVP[i]);
        fixed (Vector4* s = _spotShadowParams) p.SetArray(p.SpotShadowParams, s, ShaderUniformDataType.Vec4, spots);
        fixed (Vector4* q = _pointShadowParams) p.SetArray(p.PointShadowParams, q, ShaderUniformDataType.Vec4, points);
    }

    public static Vector3 ToVector(Color c, float intensity) => new Vector3(c.R, c.G, c.B) * (intensity / 255f);

    /// <summary>Frees the built-in shaders, the instance buffer and the material's map array (not the shared default texture).</summary>
    public void Unload()
    {
        if (!Loaded) return;
        Raylib.MemFree(_material.Maps);
        _material = default;
        var shader = _builtIn!.Shader;
        if (shader.Id != 0 && shader.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(shader);
        _builtIn = null;
        if (_builtInSkinned != null) Raylib.UnloadShader(_builtInSkinned.Shader);
        _builtInSkinned = null;
        _skinnedState = 0;
        _programs.Clear();
        Depth.Unload();
        Instancer.Unload();
        Loaded = false;
    }
}
