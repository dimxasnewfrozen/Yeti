using Microsoft.Extensions.Logging;
using Raylib_cs;
using RlMaterial = Raylib_cs.Material;
using RlShader = Raylib_cs.Shader;

namespace Yeti.Graphics;

/// <summary>One depth-pass program: the built-in shadow shader, or a surface shader's shadow variant (its own .vert).</summary>
internal sealed unsafe class DepthProgram
{
    public readonly RlShader Shader;
    public readonly int Instancing, Time, BoneOffset, AlphaCutoff;
    public readonly bool CanInstance, CanInstanceSkinned;
    public int Stamp = -1;
    private int _boneOffset = int.MinValue;
    private readonly Dictionary<string, int> _named = new(StringComparer.Ordinal);

    public DepthProgram(RlShader shader)
    {
        Shader = shader;
        Instancing = Raylib.GetShaderLocation(shader, "instancing");
        Time = Raylib.GetShaderLocation(shader, "time");
        CanInstance = InstancedDrawer.Supports(shader);
        CanInstanceSkinned = CanInstance && InstancedDrawer.SupportsSkinned(shader);
        BoneOffset = Raylib.GetShaderLocation(shader, "yetiBoneOffset");
        AlphaCutoff = Raylib.GetShaderLocation(shader, "alphaCutoff");
        var bones = GpuSkinning.BoneSlot;
        var sampler = Raylib.GetShaderLocation(shader, "yetiBones");
        if (sampler >= 0) Raylib.SetShaderValue(shader, sampler, &bones, ShaderUniformDataType.Int);
    }

    /// <summary>Sets a skinned variant's first bone in the bone texture (non-instanced draws), skipping unchanged values.</summary>
    public void SetBoneOffset(int offset)
    {
        if (offset == _boneOffset || BoneOffset < 0) return;
        _boneOffset = offset;
        Raylib.SetShaderValue(Shader, BoneOffset, &offset, ShaderUniformDataType.Int);
    }

    public int Named(string name)
    {
        if (!_named.TryGetValue(name, out var location))
        {
            location = Raylib.GetShaderLocation(Shader, name);
            _named[name] = location;
        }
        return location;
    }
}

/// <summary>
/// The programs that draw shadow casters: the built-in depth shader, and for a surface shader with its own vertex
/// shader, its shadow variant (compiled by <see cref="ShaderLoader"/> with <c>SHADOW_PASS</c>), so vertex animation
/// casts matching shadows. Uploads <c>time</c> and a material's numeric uniforms to the variants.
/// </summary>
internal sealed unsafe class DepthShaders(Lighting lighting, Shaders shaders, Time time)
{
    private readonly Dictionary<uint, DepthProgram> _programs = [];
    private DepthProgram? _builtIn, _builtInSkinned, _cutout;
    private RlMaterial _cutoutMaterial;
    private int _skinnedState; // 0 not compiled yet, 1 compiled, -1 failed
    private string _defines = "";
    private ILogger? _log;
    private RlMaterial _material;
    private bool _loaded;
    private int _stamp;

    /// <summary>Whether the built-in depth shader compiled (shadows are off without it).</summary>
    public bool Ok { get; private set; }

    public DepthProgram BuiltIn => _builtIn!;

    public void Load(ILogger log)
    {
        _defines = lighting.FreezeDefines();
        _log = log;
        var shader = Raylib.LoadShaderFromMemory(LitShader.Preprocess(LitShader.ReadResource("shadow.vert"), _defines),
            LitShader.ReadResource("shadow.frag"));
        Ok = shader.Id != 0 && shader.Id != Rlgl.GetShaderIdDefault();
        if (!Ok) log.LogWarning("The built-in shadow depth shader failed to compile; shadows are off.");
        _builtIn = new DepthProgram(shader);
        _material = Raylib.LoadMaterialDefault();
        _material.Shader = shader;
        var cutout = Raylib.LoadShaderFromMemory(LitShader.Preprocess(LitShader.ReadResource("shadow.vert"), _defines),
            LitShader.ReadResource("shadow_cutout.frag"));
        if (cutout.Id == 0 || cutout.Id == Rlgl.GetShaderIdDefault())
            log.LogWarning("The alpha-cutout shadow shader failed to compile; cutout surfaces cast solid shadows.");
        else _cutout = new DepthProgram(cutout);
        _cutoutMaterial = Raylib.LoadMaterialDefault();
        _loaded = true;
    }

    /// <summary>The alpha-cutout depth program (shadow.vert with shadow_cutout.frag); null if it failed to compile.</summary>
    public DepthProgram? Cutout => _cutout;

    /// <summary>
    /// The depth program and material for a surface with <paramref name="cutoff"/> &gt; 0 drawn with the built-in depth
    /// shader: the cutout program, with the surface's texture and albedo alpha in the material. Falls back to
    /// <paramref name="program"/> (solid) when the cutout program is missing or the surface has its own shadow variant.
    /// </summary>
    public RlMaterial CutoutMaterial(ref DepthProgram program, float cutoff, Raylib_cs.Texture2D texture, byte alpha)
    {
        if (!(cutoff > 0) || _cutout == null || (program != _builtIn)) return _material;
        program = _cutout;
        var c = cutoff;
        if (_cutout.AlphaCutoff >= 0) Raylib.SetShaderValue(_cutout.Shader, _cutout.AlphaCutoff, &c, ShaderUniformDataType.Float);
        _cutoutMaterial.Shader = _cutout.Shader;
        if (texture.Id == 0) texture = new Raylib_cs.Texture2D { Id = Rlgl.GetTextureIdDefault(), Width = 1, Height = 1, Mipmaps = 1, Format = PixelFormat.UncompressedR8G8B8A8 };
        _cutoutMaterial.Maps[0].Texture = texture;
        _cutoutMaterial.Maps[0].Color = new Raylib_cs.Color((byte)255, (byte)255, (byte)255, alpha);
        return _cutoutMaterial;
    }

    /// <summary>The built-in depth material (what <see cref="RenderableKind3D.DrawDepth"/> receives).</summary>
    public RlMaterial Default
    {
        get
        {
            _material.Shader = _builtIn!.Shader;
            return _material;
        }
    }

    /// <summary>Starts a shadow tile: per-program values (time) are uploaded again on first use.</summary>
    public void BeginPass() => _stamp++;

    /// <summary>
    /// The depth program for a surface: <paramref name="shader"/>'s shadow variant if it has one, else
    /// <see cref="Lighting.Shader"/>'s (when <paramref name="useDefault"/>: the surface draws with the default shader),
    /// else the built-in.
    /// </summary>
    public DepthProgram Resolve(Shader shader, bool useDefault = true)
    {
        if (shader.IsValid && shaders.TryGetNative(shader.Id, out _))
            return shaders.TryGetShadowNative(shader.Id, out var own) ? Use(own) : _builtIn!;
        if (useDefault && lighting.Shader.IsValid && shaders.TryGetShadowNative(lighting.Shader.Id, out var swapped)) return Use(swapped);
        return _builtIn!;
    }

    /// <summary>The built-in depth shader's skinned variant, compiled on first use; null if it failed.</summary>
    public DepthProgram? BuiltInSkinned()
    {
        if (_skinnedState == 0 && _loaded)
        {
            var shader = Raylib.LoadShaderFromMemory(LitShader.Preprocess(LitShader.ReadResource("shadow.vert"), _defines + LitShader.SkinningDefine),
                LitShader.ReadResource("shadow.frag"));
            if (shader.Id == 0 || shader.Id == Rlgl.GetShaderIdDefault())
            {
                _skinnedState = -1;
                _log?.LogWarning("The built-in skinned shadow shader failed to compile; animated models skin on the CPU.");
            }
            else
            {
                _skinnedState = 1;
                _builtInSkinned = new DepthProgram(shader);
            }
        }
        return _builtInSkinned;
    }

    /// <summary>
    /// The skinned depth program for a surface: <paramref name="shader"/>'s skinned shadow variant (its own .vert), else
    /// <see cref="Lighting.Shader"/>'s, else the built-in skinned one. Null only if the built-in one failed.
    /// </summary>
    public DepthProgram? ResolveSkinned(Shader shader)
    {
        if (shader.IsValid && shaders.TryGetNative(shader.Id, out _))
            return shaders.TryGetSkinnedShadow(shader.Id, out var own) ? Use(own) : BuiltInSkinned();
        if (lighting.Shader.IsValid && shaders.TryGetSkinnedShadow(lighting.Shader.Id, out var swapped)) return Use(swapped);
        return BuiltInSkinned();
    }

    private DepthProgram Use(RlShader native)
    {
        if (!_programs.TryGetValue(native.Id, out var program) || program.Shader.Locs != native.Locs)
        {
            program = new DepthProgram(native);
            _programs[native.Id] = program;
        }
        if (program.Stamp != _stamp)
        {
            program.Stamp = _stamp;
            var t = (float)time.Elapsed;
            if (program.Time >= 0) Raylib.SetShaderValue(native, program.Time, &t, ShaderUniformDataType.Float);
        }
        return program;
    }

    /// <summary>The shared depth material set up for <paramref name="program"/>, with a material's numeric uniforms uploaded to a variant.</summary>
    public RlMaterial Material(DepthProgram program, in MaterialUniforms uniforms)
    {
        _material.Shader = program.Shader;
        if (program == _builtIn || program == _builtInSkinned || uniforms.IsEmpty) return _material;
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            var u = uniforms[i];
            if (string.IsNullOrEmpty(u.Name) || u.Kind is MaterialUniformKind.None or MaterialUniformKind.Texture) continue;
            var location = program.Named(u.Name);
            if (location < 0) continue;
            var value = u.Value;
            switch (u.Kind)
            {
                case MaterialUniformKind.Float: Raylib.SetShaderValue(program.Shader, location, &value, ShaderUniformDataType.Float); break;
                case MaterialUniformKind.Vec2: Raylib.SetShaderValue(program.Shader, location, &value, ShaderUniformDataType.Vec2); break;
                case MaterialUniformKind.Vec3: Raylib.SetShaderValue(program.Shader, location, &value, ShaderUniformDataType.Vec3); break;
                case MaterialUniformKind.Vec4: Raylib.SetShaderValue(program.Shader, location, &value, ShaderUniformDataType.Vec4); break;
                case MaterialUniformKind.Int:
                    var n = (int)value.X;
                    Raylib.SetShaderValue(program.Shader, location, &n, ShaderUniformDataType.Int);
                    break;
            }
        }
        return _material;
    }

    /// <summary>Forgets a shader's cached locations (it was unloaded).</summary>
    public void Forget(uint id) => _programs.Remove(id);

    public void Unload()
    {
        if (!_loaded) return;
        Raylib.MemFree(_material.Maps);
        _material = default;
        Raylib.MemFree(_cutoutMaterial.Maps);
        _cutoutMaterial = default;
        if (_cutout != null) Raylib.UnloadShader(_cutout.Shader);
        _cutout = null;
        var shader = _builtIn!.Shader;
        if (shader.Id != 0 && shader.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(shader);
        _builtIn = null;
        if (_builtInSkinned != null) Raylib.UnloadShader(_builtInSkinned.Shader);
        _builtInSkinned = null;
        _skinnedState = 0;
        _programs.Clear();
        _loaded = false;
    }
}
