using System.Numerics;
using Raylib_cs;
using Yeti.Backend;
using RlShader = Raylib_cs.Shader;

namespace Yeti.Graphics;

/// <summary>
/// A compiled shader program on the device (M19 S5, D-073): the <see cref="GpuShader"/>, its
/// <see cref="ShaderReflection"/> (uniforms addressed by member index, samplers on their logical units), and a block to
/// write uniforms into. Every engine and user shader is compiled through <see cref="Compile(IGpuDevice, string, string, string, string, out string)"/>, which runs
/// <see cref="ShaderPreprocessor"/> first. Main thread only.
/// </summary>
/// <remarks>
/// <para><b>Uniforms.</b> Look a member up once with <see cref="Find(string)"/> (-1 when the program doesn't have it; writes to
/// -1 are ignored, as GL ignores location -1), then write with <see cref="Begin"/> + <see cref="Push"/> or the
/// single-value <c>Set</c> helpers. Until the renderers draw on the device (S6–S8), a push is applied at once for
/// raylib to draw with (<see cref="GpuInterop.Push"/>).</para>
/// <para><b>Transitional (removed by S11).</b> <see cref="Native"/> is a raylib <c>Shader</c> over the device program,
/// with <c>locs</c> filled the way raylib's <c>LoadShaderFromMemory</c> fills them, so <c>DrawMesh</c>,
/// <c>BeginShaderMode</c> and raylib materials draw with it.</para>
/// </remarks>
internal sealed unsafe class GpuProgram
{
    /// <summary>raylib's <c>RL_MAX_SHADER_LOCATIONS</c>.</summary>
    private const int MaxLocations = 32;

    private readonly byte[] _block;
    private bool _ownsLocs;
    private Dictionary<string, int>? _glLocations;

    private GpuProgram(GpuShader handle, ShaderReflection reflection, RlShader native, bool ownsLocs, string name)
    {
        Handle = handle;
        Reflection = reflection;
        Native = native;
        _ownsLocs = ownsLocs;
        Name = name;
        _block = new byte[reflection.BlockSize];
    }

    /// <summary>The device program; null for a <see cref="Fallback"/>.</summary>
    public GpuShader Handle { get; private set; }

    /// <summary>What the program reads.</summary>
    public ShaderReflection Reflection { get; }

    /// <summary>The raylib view of the program (transitional): its GL id and raylib's location table. raylib's default shader for a fallback.</summary>
    public RlShader Native { get; private set; }

    /// <summary>A label for logs.</summary>
    public string Name { get; }

    /// <summary>Whether this is a compiled program (not a fallback, not released).</summary>
    public bool Ok => !Handle.IsNull;

    /// <summary>The member index of a uniform, or -1.</summary>
    public int Find(string name) => Reflection.Find(name);

    /// <summary>
    /// The member index of a uniform declared as <paramref name="type"/>, or -1 when it is missing or declared otherwise.
    /// For values the engine writes into shaders it didn't write (user surface and screen shaders): a mismatched
    /// declaration is skipped, as GL skips a mismatched <c>glUniform</c> call.
    /// </summary>
    public int Find(string name, UniformType type)
    {
        var member = Reflection.Find(name);
        return member >= 0 && Reflection.Members[member].Type == type ? member : -1;
    }

    private MeshUniformMembers? _meshUniforms;

    /// <summary>The members a mesh draw sets (<see cref="MeshDraw"/>), looked up once.</summary>
    public MeshUniformMembers MeshUniforms => _meshUniforms ??= MeshUniformMembers.Of(this);

    /// <summary>The logical texture unit a sampler reads, or -1.</summary>
    public int FindTexture(string name) => Reflection.FindTexture(name);

    /// <summary>A uniform's GL location, looked up once per name (transitional: raylib's batch texture binding).</summary>
    internal int GlLocation(Backend.Raylib.GlDevice gl, string name)
    {
        _glLocations ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (!_glLocations.TryGetValue(name, out var location)) _glLocations[name] = location = gl.GlUniformLocation(Handle, name);
        return location;
    }

    /// <summary>The location of an active vertex input, or -1.</summary>
    public int FindInput(string name) => Reflection.FindInput(name);

    /// <summary>Starts a block of uniform writes; finish with <see cref="Push"/>.</summary>
    public UniformWriter Begin() => new(Handle, Reflection, _block);

    /// <summary>Applies the members written to <paramref name="writer"/> (nothing for a fallback).</summary>
    public void Push(scoped in UniformWriter writer)
    {
        if (Ok) GpuInterop.Push(writer.Done());
    }

    /// <summary>
    /// <see cref="Push"/> for a program the caller has already made current with <c>Rlgl.EnableShader</c> and draws
    /// with through raw rlgl (transitional: the GL device doesn't bind it again, see <see cref="GpuInterop.Push"/>).
    /// </summary>
    public void PushCurrent(scoped in UniformWriter writer)
    {
        if (Ok) GpuInterop.Push(writer.Done(), current: true);
    }

    /// <summary>Sets one <c>float</c>.</summary>
    public void Set(int member, float value)
    {
        if (member < 0 || !Ok) return;
        var w = Begin();
        w.Set(member, value);
        Push(w);
    }

    /// <summary>Sets one <c>int</c> (or <c>bool</c>).</summary>
    public void Set(int member, int value)
    {
        if (member < 0 || !Ok) return;
        var w = Begin();
        w.Set(member, value);
        Push(w);
    }

    /// <summary>Sets one <c>vec2</c>.</summary>
    public void Set(int member, Vector2 value)
    {
        if (member < 0 || !Ok) return;
        var w = Begin();
        w.Set(member, value);
        Push(w);
    }

    /// <summary>Sets one <c>vec3</c>.</summary>
    public void Set(int member, Vector3 value)
    {
        if (member < 0 || !Ok) return;
        var w = Begin();
        w.Set(member, value);
        Push(w);
    }

    /// <summary>Sets one <c>vec4</c>.</summary>
    public void Set(int member, Vector4 value)
    {
        if (member < 0 || !Ok) return;
        var w = Begin();
        w.Set(member, value);
        Push(w);
    }

    /// <summary>Sets one <c>mat4</c> (the matrix raylib's <c>SetShaderValueMatrix</c> would take).</summary>
    public void Set(int member, in Matrix4x4 value)
    {
        if (member < 0 || !Ok) return;
        var w = Begin();
        w.Set(member, value);
        Push(w);
    }

    /// <summary>
    /// Sets a uniform from a <see cref="MaterialUniform"/>'s numeric value, by its declared kind (textures are not
    /// values: see <see cref="FindTexture"/>). A kind that doesn't match the GLSL declaration is ignored, as GL ignores a
    /// mismatched <c>glUniform</c> call.
    /// </summary>
    public static void SetValue(ref UniformWriter w, ShaderReflection reflection, int member, MaterialUniformKind kind, Vector4 value)
    {
        if (member < 0) return;
        var type = reflection.Members[member].Type;
        switch (kind)
        {
            case MaterialUniformKind.Float when type == UniformType.Float: w.Set(member, value.X); break;
            case MaterialUniformKind.Vec2 when type == UniformType.Vec2: w.Set(member, new Vector2(value.X, value.Y)); break;
            case MaterialUniformKind.Vec3 when type == UniformType.Vec3: w.Set(member, new Vector3(value.X, value.Y, value.Z)); break;
            case MaterialUniformKind.Vec4 when type == UniformType.Vec4: w.Set(member, value); break;
            case MaterialUniformKind.Int when type == UniformType.Int: w.Set(member, (int)value.X); break;
        }
    }

    /// <summary>The engine's GLSL includes (embedded next to its shaders); null for any other name.</summary>
    public static string? EngineInclude(string name) =>
        name is "yeti_vertex.glsl" or "yeti_lighting.glsl" ? LitShader.ReadResource(name) : null;

    /// <summary>
    /// Preprocesses (<see cref="ShaderPreprocessor.Prepare"/>, with <paramref name="defines"/> and the engine includes)
    /// and compiles a vertex + fragment pair on <paramref name="device"/>. Null on failure, with the GLSL log in
    /// <paramref name="log"/>.
    /// </summary>
    public static GpuProgram? Compile(IGpuDevice device, string vertex, string fragment, string defines, string name, out string log)
    {
        var conventions = device.Conventions;
        var result = device.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare(vertex, ShaderStage.Vertex, defines, EngineInclude, conventions),
            ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, defines, EngineInclude, conventions), name));
        log = result.Log;
        if (!result.Ok) return null;
        var native = default(RlShader);
        var owns = false;
        if (device is Backend.Raylib.GlDevice gl)
        {
            native = RaylibView(gl, result.Shader, result.Reflection!);
            owns = true;
        }
        return new GpuProgram(result.Shader, result.Reflection!, native, owns, name);
    }

    /// <summary>Compiles on the attached device (<see cref="GpuInterop.Device"/>); see <see cref="Compile(IGpuDevice, string, string, string, string, out string)"/>.</summary>
    public static GpuProgram? Compile(string vertex, string fragment, string defines, string name, out string log) =>
        Compile(GpuInterop.Device, vertex, fragment, defines, name, out log);

    /// <summary>
    /// What an engine shader that failed to compile is replaced by: no device program, nothing to set, and raylib's
    /// default shader for raylib to draw with (what raylib's own loader returned on failure).
    /// </summary>
    public static GpuProgram Fallback(string name)
    {
        var native = GpuInterop.Gl != null ? new RlShader { Id = Rlgl.GetShaderIdDefault(), Locs = Rlgl.GetShaderLocsDefault() } : default;
        return new GpuProgram(default, ShaderReflection.Empty, native, ownsLocs: false, name);
    }

    /// <summary>Destroys the device program (deferred to the end of the frame) and frees the raylib view. Idempotent.</summary>
    public void Release()
    {
        if (!Handle.IsNull && GpuInterop.HasDevice) GpuInterop.Device.Destroy(Handle);
        Handle = default;
        if (_ownsLocs && Native.Locs != null) Raylib.MemFree(Native.Locs);
        _ownsLocs = false;
        Native = default;
    }

    /// <summary>
    /// raylib's <c>Shader</c> over a device program: its GL id and the location table raylib's
    /// <c>LoadShaderFromMemory</c> builds (attribute and uniform locations by raylib's default names, -1 elsewhere).
    /// </summary>
    private static RlShader RaylibView(Backend.Raylib.GlDevice gl, GpuShader shader, ShaderReflection reflection)
    {
        var locs = (int*)Raylib.MemAlloc(MaxLocations * sizeof(int));
        for (var i = 0; i < MaxLocations; i++) locs[i] = -1;
        void Attribute(ShaderLocationIndex index, string name) => locs[(int)index] = reflection.FindInput(name);
        void Uniform(ShaderLocationIndex index, string name) => locs[(int)index] = gl.GlUniformLocation(shader, name);
        Attribute(ShaderLocationIndex.VertexPosition, "vertexPosition");
        Attribute(ShaderLocationIndex.VertexTexcoord01, "vertexTexCoord");
        Attribute(ShaderLocationIndex.VertexTexcoord02, "vertexTexCoord2");
        Attribute(ShaderLocationIndex.VertexNormal, "vertexNormal");
        Attribute(ShaderLocationIndex.VertexTangent, "vertexTangent");
        Attribute(ShaderLocationIndex.VertexColor, "vertexColor");
        Attribute(ShaderLocationIndex.VertexBoneIds, "vertexBoneIndices");
        Attribute(ShaderLocationIndex.VertexBoneWeights, "vertexBoneWeights");
        Attribute(ShaderLocationIndex.VertexInstanceTransform, "instanceTransform");
        Uniform(ShaderLocationIndex.MatrixMvp, "mvp");
        Uniform(ShaderLocationIndex.MatrixView, "matView");
        Uniform(ShaderLocationIndex.MatrixProjection, "matProjection");
        Uniform(ShaderLocationIndex.MatrixModel, "matModel");
        Uniform(ShaderLocationIndex.MatrixNormal, "matNormal");
        Uniform(ShaderLocationIndex.MatrixBoneTransforms, "boneMatrices");
        Uniform(ShaderLocationIndex.ColorDiffuse, "colDiffuse");
        Uniform(ShaderLocationIndex.MapAlbedo, "texture0");
        Uniform(ShaderLocationIndex.MapMetalness, "texture1");
        Uniform(ShaderLocationIndex.MapNormal, "texture2");
        return new RlShader { Id = gl.GlId(shader), Locs = locs };
    }

    /// <summary>
    /// Checks the raylib view against raylib's own loader on the current GL context: compiles the same (already
    /// preprocessed) sources with <c>LoadShaderFromMemory</c> and compares the location tables. Used by the device
    /// self-test; returns null when they match, else a description of the first difference.
    /// </summary>
    internal static string? CompareWithRaylib(Backend.Raylib.GlDevice gl, string vertex, string fragment)
    {
        var conventions = gl.Conventions;
        var vs = ShaderPreprocessor.Prepare(vertex, ShaderStage.Vertex, "", EngineInclude, conventions);
        var fs = ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, "", EngineInclude, conventions);
        var raylib = Raylib.LoadShaderFromMemory(vs, fs);
        var ours = Compile(gl, vertex, fragment, "", "raylib comparison", out var log);
        try
        {
            if (ours == null) return "the device didn't compile it: " + log;
            if (raylib.Id == 0 || raylib.Id == Rlgl.GetShaderIdDefault()) return "raylib didn't compile it";
            for (var i = 0; i < MaxLocations; i++)
                if (ours.Native.Locs[i] != raylib.Locs[i])
                    return $"locs[{(ShaderLocationIndex)i}] is {ours.Native.Locs[i]}; raylib's is {raylib.Locs[i]}";
            return null;
        }
        finally
        {
            ours?.Release();
            if (raylib.Id != 0 && raylib.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(raylib);
        }
    }
}
