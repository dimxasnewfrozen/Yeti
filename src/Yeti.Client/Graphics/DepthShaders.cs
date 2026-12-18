using Microsoft.Extensions.Logging;
using Raylib_cs;
using RlMaterial = Raylib_cs.Material;
using RlShader = Raylib_cs.Shader;

namespace Yeti.Graphics;

/// <summary>One depth-pass program: the built-in shadow shader, or a surface shader's shadow variant (its own .vert).</summary>
internal sealed unsafe class DepthProgram
{
    public readonly RlShader Shader;
    public readonly int Instancing, Time;
    public readonly bool CanInstance;
    public int Stamp = -1;
    private readonly Dictionary<string, int> _named = new(StringComparer.Ordinal);

    public DepthProgram(RlShader shader)
    {
        Shader = shader;
        Instancing = Raylib.GetShaderLocation(shader, "instancing");
        Time = Raylib.GetShaderLocation(shader, "time");
        CanInstance = InstancedDrawer.Supports(shader);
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
    private DepthProgram? _builtIn;
    private RlMaterial _material;
    private bool _loaded;
    private int _stamp;

    /// <summary>Whether the built-in depth shader compiled (shadows are off without it).</summary>
    public bool Ok { get; private set; }

    public DepthProgram BuiltIn => _builtIn!;

    public void Load(ILogger log)
    {
        var shader = Raylib.LoadShaderFromMemory(LitShader.Preprocess(LitShader.ReadResource("shadow.vert"), lighting.FreezeDefines()),
            LitShader.ReadResource("shadow.frag"));
        Ok = shader.Id != 0 && shader.Id != Rlgl.GetShaderIdDefault();
        if (!Ok) log.LogWarning("The built-in shadow depth shader failed to compile; shadows are off.");
        _builtIn = new DepthProgram(shader);
        _material = Raylib.LoadMaterialDefault();
        _material.Shader = shader;
        _loaded = true;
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
        if (program == _builtIn || uniforms.IsEmpty) return _material;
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
        var shader = _builtIn!.Shader;
        if (shader.Id != 0 && shader.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(shader);
        _builtIn = null;
        _programs.Clear();
        _loaded = false;
    }
}
