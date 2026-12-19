using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Backend;
using RlMaterial = Raylib_cs.Material;
using RlShader = Raylib_cs.Shader;

namespace Yeti.Graphics;

/// <summary>One depth-pass program: the built-in shadow shader, or a surface shader's shadow variant (its own .vert).</summary>
internal sealed class DepthProgram
{
    public readonly GpuProgram Program;
    public readonly int Instancing, Time, BoneOffset, AlphaCutoff;
    public readonly bool CanInstance, CanInstanceSkinned;
    public int Stamp = -1;
    private int _boneOffset = int.MinValue;

    public DepthProgram(GpuProgram program)
    {
        Program = program;
        Instancing = program.Find("instancing", UniformType.Int);
        Time = program.Find("time", UniformType.Float);
        CanInstance = InstancedDrawer.Supports(program);
        CanInstanceSkinned = CanInstance && InstancedDrawer.SupportsSkinned(program);
        BoneOffset = program.Find("yetiBoneOffset", UniformType.Int);
        AlphaCutoff = program.Find("alphaCutoff", UniformType.Float);
        // yetiBones reads unit 13 from the device's unit table.
    }

    /// <summary>The raylib view of the program (transitional: raylib materials and DrawMesh).</summary>
    public RlShader Shader => Program.Native;

    /// <summary>Sets a skinned variant's first bone in the bone texture (non-instanced draws), skipping unchanged values.</summary>
    public void SetBoneOffset(int offset)
    {
        if (offset == _boneOffset || BoneOffset < 0) return;
        _boneOffset = offset;
        Program.Set(BoneOffset, offset);
    }
}

/// <summary>
/// The programs that draw shadow casters: the built-in depth shader, and for a surface shader with its own vertex
/// shader, its shadow variant (compiled by <see cref="ShaderLoader"/> with <c>SHADOW_PASS</c>), so vertex animation
/// casts matching shadows. Uploads <c>time</c> and a material's numeric uniforms to the variants.
/// </summary>
internal sealed unsafe class DepthShaders(Lighting lighting, Shaders shaders, Time time)
{
    private readonly Dictionary<GpuProgram, DepthProgram> _programs = [];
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
        var shader = GpuProgram.Compile(LitShader.ReadResource("shadow.vert"), LitShader.ReadResource("shadow.frag"), _defines, "shadow", out var glsl);
        Ok = shader != null;
        if (!Ok) log.LogWarning("The built-in shadow depth shader failed to compile; shadows are off. {Log}", glsl);
        _builtIn = new DepthProgram(shader ?? GpuProgram.Fallback("shadow"));
        _material = Raylib.LoadMaterialDefault();
        _material.Shader = _builtIn.Shader;
        var cutout = GpuProgram.Compile(LitShader.ReadResource("shadow.vert"), LitShader.ReadResource("shadow_cutout.frag"), _defines, "shadow cutout", out glsl);
        if (cutout == null)
            log.LogWarning("The alpha-cutout shadow shader failed to compile; cutout surfaces cast solid shadows. {Log}", glsl);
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
        _cutout.Program.Set(_cutout.AlphaCutoff, cutoff);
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
        if (shader.IsValid && shaders.TryGetProgram(shader.Id, out _))
            return shaders.TryGetShadow(shader.Id, out var own) ? Use(own) : _builtIn!;
        if (useDefault && lighting.Shader.IsValid && shaders.TryGetShadow(lighting.Shader.Id, out var swapped)) return Use(swapped);
        return _builtIn!;
    }

    /// <summary>The built-in depth shader's skinned variant, compiled on first use; null if it failed.</summary>
    public DepthProgram? BuiltInSkinned()
    {
        if (_skinnedState == 0 && _loaded)
        {
            var shader = GpuProgram.Compile(LitShader.InjectDefines(LitShader.ReadResource("shadow.vert"), LitShader.SkinningDefine),
                LitShader.ReadResource("shadow.frag"), _defines, "shadow (skinned)", out var glsl);
            if (shader == null)
            {
                _skinnedState = -1;
                _log?.LogWarning("The built-in skinned shadow shader failed to compile; animated models skin on the CPU. {Log}", glsl);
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
        if (shader.IsValid && shaders.TryGetProgram(shader.Id, out _))
            return shaders.TryGetSkinnedShadow(shader.Id, out var own) ? Use(own) : BuiltInSkinned();
        if (lighting.Shader.IsValid && shaders.TryGetSkinnedShadow(lighting.Shader.Id, out var swapped)) return Use(swapped);
        return BuiltInSkinned();
    }

    private DepthProgram Use(GpuProgram native)
    {
        if (!_programs.TryGetValue(native, out var program))
        {
            program = new DepthProgram(native);
            _programs[native] = program;
        }
        if (program.Stamp != _stamp)
        {
            program.Stamp = _stamp;
            program.Program.Set(program.Time, (float)time.Elapsed);
        }
        return program;
    }

    /// <summary>The shared depth material set up for <paramref name="program"/>, with a material's numeric uniforms uploaded to a variant.</summary>
    public RlMaterial Material(DepthProgram program, in MaterialUniforms uniforms)
    {
        _material.Shader = program.Shader;
        if (program == _builtIn || program == _builtInSkinned || uniforms.IsEmpty) return _material;
        var gpu = program.Program;
        var w = gpu.Begin();
        var any = false;
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
        {
            var u = uniforms[i];
            if (string.IsNullOrEmpty(u.Name) || u.Kind is MaterialUniformKind.None or MaterialUniformKind.Texture) continue;
            var member = gpu.Find(u.Name);
            if (member < 0) continue;
            GpuProgram.SetValue(ref w, gpu.Reflection, member, u.Kind, u.Value);
            any = true;
        }
        if (any) gpu.Push(w);
        return _material;
    }

    /// <summary>Forgets what was cached for a program (it is being freed).</summary>
    public void Forget(GpuProgram program) => _programs.Remove(program);

    public void Unload()
    {
        if (!_loaded) return;
        Raylib.MemFree(_material.Maps);
        _material = default;
        Raylib.MemFree(_cutoutMaterial.Maps);
        _cutoutMaterial = default;
        _cutout?.Program.Release();
        _cutout = null;
        _builtIn!.Program.Release();
        _builtIn = null;
        _builtInSkinned?.Program.Release();
        _builtInSkinned = null;
        _skinnedState = 0;
        _programs.Clear();
        _loaded = false;
    }
}
