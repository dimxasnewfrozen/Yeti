using System.Numerics;
using Yeti.Backend;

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
/// single-value <c>Set</c> helpers. A push goes on the open frame's command list (<see cref="GpuInterop.Push"/>); one
/// made between frames (load time) is kept in the block, and goes out with the program's next push in a frame
/// (<see cref="Begin"/> includes it).</para>
/// </remarks>
internal sealed class GpuProgram
{
    private readonly byte[] _block;
    private ulong _deferred;
    private bool _deferredHigh;

    private GpuProgram(GpuShader handle, ShaderReflection reflection, string name)
    {
        Handle = handle;
        Reflection = reflection;
        Name = name;
        _block = new byte[reflection.BlockSize];
    }

    /// <summary>The device program; null for a <see cref="Fallback"/>.</summary>
    public GpuShader Handle { get; private set; }

    /// <summary>What the program reads.</summary>
    public ShaderReflection Reflection { get; }

    /// <summary>A label for logs.</summary>
    public string Name { get; }

    /// <summary>Whether this is a compiled program (not a fallback, not released).</summary>
    public bool Ok => !Handle.IsNull;

    /// <summary>
    /// The program's v2 twin on the full tier (M23 A6c): the same engine shader compiled against shader interface v2, which
    /// <see cref="MeshDraw"/> draws instead, its records filled from this program's block. Null for every other program
    /// (custom user shaders keep the v1 path).
    /// </summary>
    public V2Twin? V2 { get; set; }

    /// <summary>
    /// Bumped when the per-view uniforms in the block change (<see cref="LitShader"/>'s upload), so a v2 twin writes its
    /// view record again (M23 A6c).
    /// </summary>
    public int ViewVersion { get; set; }

    /// <summary>The block's current values: every member as last written (what a v2 twin copies into its records).</summary>
    public ReadOnlySpan<byte> Block => _block;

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

    /// <summary>The location of an active vertex input, or -1.</summary>
    public int FindInput(string name) => Reflection.FindInput(name);

    /// <summary>
    /// Starts a block of uniform writes; finish with <see cref="Push"/> (or push <see cref="UniformWriter.Done"/> on a
    /// command list). Inside a frame, members written between frames that weren't pushed yet go out with it.
    /// </summary>
    public UniformWriter Begin()
    {
        var writer = new UniformWriter(Handle, Reflection, _block);
        if ((_deferred != 0 || _deferredHigh) && GpuInterop.HasDevice && GpuInterop.Commands(GpuInterop.Device) != null)
        {
            writer.Include(_deferred, _deferredHigh);
            _deferred = 0;
            _deferredHigh = false;
        }
        return writer;
    }

    /// <summary>Pushes the members written to <paramref name="writer"/> (nothing for a fallback); between frames they wait for the next push.</summary>
    public void Push(scoped in UniformWriter writer)
    {
        if (!Ok) return;
        var block = writer.Done();
        if (GpuInterop.Push(block)) return;
        _deferred |= block.Dirty;
        _deferredHigh |= block.DirtyHigh;
    }

    /// <summary>
    /// Keeps the members written to <paramref name="writer"/> for this program's next <see cref="Begin"/> inside a frame
    /// instead of pushing them now (M22 S3): for full-screen passes, whose batch pushes its matrices inside the render
    /// pass, so these values go out with them. The device contract (D-076 S1) takes uniform pushes inside a pass only.
    /// </summary>
    public void Stage(scoped in UniformWriter writer)
    {
        if (!Ok) return;
        var block = writer.Done();
        _deferred |= block.Dirty;
        _deferredHigh |= block.DirtyHigh;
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

    /// <summary>
    /// The engine's GLSL includes (embedded next to its shaders) for a device without storage buffers (GL 3.3):
    /// <c>yeti_clusters.glsl</c> is empty there (M22 S5); null for any other name.
    /// </summary>
    public static string? EngineInclude(string name) => EngineInclude(name, storageBuffers: false);

    /// <summary>The hierarchical wind's include (M24 A3, D-078): the v2 programs' <c>yetiWindOffset</c>.</summary>
    internal const string WindIncludeFile = "yeti_wind.glsl";

    /// <summary>
    /// The engine's GLSL includes for a device with or without <see cref="GpuCaps.StorageBuffers"/>: with them,
    /// <c>yeti_clusters.glsl</c> (M22 S5: the light clusters' storage buffers, which turn on clustered lighting in
    /// <c>yeti_lighting.glsl</c>); without, it is empty. Null for any other name.
    /// </summary>
    public static string? EngineInclude(string name, bool storageBuffers) => EngineInclude(name, storageBuffers, fogVolume: false);

    /// <summary>
    /// The engine's GLSL includes for a device with or without <see cref="GpuCaps.StorageBuffers"/> and
    /// <see cref="GpuCaps.StorageTextures3D"/>: <c>yeti_clusters.glsl</c> with storage buffers, <c>yeti_fog.glsl</c> (M22 S8:
    /// the volumetric fog's header and volume) with 3D storage textures too; each empty without. Null for any other name.
    /// </summary>
    public static string? EngineInclude(string name, bool storageBuffers, bool fogVolume) => name switch
    {
        "yeti_vertex.glsl" or "yeti_lighting.glsl" or "yeti_brdf.glsl" => LitShader.ReadResource(name),
        ClusteredLights.IncludeFile => storageBuffers ? LitShader.ReadResource(name) : "",
        FroxelFog.IncludeFile => storageBuffers && fogVolume ? LitShader.ReadResource(name) : "",
        RayTracedFrame.IncludeFile => "", // M23b B2: ray-traced shadows are the native v2 twins' (LitInterface2.Include), never a v1 program's
        RayTracedFrame.GiIncludeFile => "", // M23b B3a: so is the probe volume
        WindIncludeFile => "", // M24 A3: the wind is the v2 twins' (LitInterface2.Include), never a v1 program's
        _ => null,
    };

    private static string? StorageInclude(string name) => EngineInclude(name, storageBuffers: true);

    private static string? FogInclude(string name) => EngineInclude(name, storageBuffers: true, fogVolume: true);

    /// <summary>The include resolver for programs compiled on a device with <paramref name="caps"/>.</summary>
    internal static Func<string, string?> IncludeFor(in GpuCaps caps) =>
        !caps.StorageBuffers ? EngineInclude : caps.StorageTextures3D ? FogInclude : StorageInclude;

    /// <summary>
    /// Preprocesses (<see cref="ShaderPreprocessor.Prepare"/>, with <paramref name="defines"/> and the engine includes)
    /// and compiles a vertex + fragment pair on <paramref name="device"/>. Null on failure, with the GLSL log in
    /// <paramref name="log"/>.
    /// </summary>
    public static GpuProgram? Compile(IGpuDevice device, string vertex, string fragment, string defines, string name, out string log)
    {
        var conventions = device.Conventions;
        var include = IncludeFor(device.Caps);
        var result = device.CreateShader(new ShaderDesc(
            ShaderPreprocessor.Prepare(vertex, ShaderStage.Vertex, defines, include, conventions),
            ShaderPreprocessor.Prepare(fragment, ShaderStage.Fragment, defines, include, conventions), name));
        log = result.Log;
        if (!result.Ok) return null;
        return new GpuProgram(result.Shader, result.Reflection!, name);
    }

    /// <summary>Compiles on the attached device (<see cref="GpuInterop.Device"/>); see <see cref="Compile(IGpuDevice, string, string, string, string, out string)"/>.</summary>
    public static GpuProgram? Compile(string vertex, string fragment, string defines, string name, out string log) =>
        Compile(GpuInterop.Device, vertex, fragment, defines, name, out log);

    /// <summary>What an engine shader that failed to compile is replaced by: no device program, nothing to set or draw.</summary>
    public static GpuProgram Fallback(string name) => new(default, ShaderReflection.Empty, name);

    /// <summary>Destroys the device program (deferred to the end of the frame). Idempotent.</summary>
    public void Release()
    {
        if (!Handle.IsNull && GpuInterop.HasDevice) GpuInterop.Device.Destroy(Handle);
        Handle = default;
        if (V2 is { } twin && GpuInterop.HasDevice)
        {
            GpuInterop.Device.Destroy(twin.Shader);
            if (twin.Meshlet is { } meshlet) GpuInterop.Device.Destroy(meshlet); // M23 A7
            twin.DestroyRayTraced(GpuInterop.Device); // M23b B2
        }
        V2 = null;
    }
}
