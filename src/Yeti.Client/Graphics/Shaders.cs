using System.Text;
using Yeti.Assets;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a GLSL shader loaded by <see cref="Shaders"/>: a screen shader (<see cref="PostEffect"/>s, 2D draws in a
/// <see cref="RenderPass"/>) or a 3D surface shader (<see cref="Material.Shader"/>, <see cref="Lighting.Shader"/>). Copy
/// it freely; <c>default</c> is invalid.
/// </summary>
/// <remarks>The handle wraps the shader's <see cref="AssetServer"/> id, so hot reloads swap the new code in under the same handle and scenes save it as its path.</remarks>
public readonly struct Shader : IEquatable<Shader>, IAssetHandle<Shader>
{
    internal Shader(int id) => Id = id;

    /// <summary>The shader's <see cref="AssetServer"/> id; 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Shaders"/> (it may not be loaded).</summary>
    public bool IsValid => Id > 0;

    /// <summary>The <see cref="AssetServer"/> id; 0 for invalid handles.</summary>
    public int AssetId => Id;

    /// <summary>The asset type shaders are registered under.</summary>
    public static Type AssetType => typeof(ShaderAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>.</summary>
    public static Shader FromAssetId(int id) => new(id > 0 ? id : 0);

    /// <inheritdoc />
    public bool Equals(Shader other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Shader other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same shader.</summary>
    public static bool operator ==(Shader left, Shader right) => left.Equals(right);

    /// <summary>Whether two handles refer to different shaders.</summary>
    public static bool operator !=(Shader left, Shader right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"Shader({Id})" : "Shader(invalid)";
}

/// <summary>
/// A shader asset: its GLSL source and its compiled programs on the device, one per <see cref="ShaderVariant"/> (M19
/// S5): the base program (a screen shader, or a surface shader's lit program), and for surface shaders the shadow and
/// GPU-skinning variants.
/// </summary>
internal sealed class ShaderAsset
{
    public string Source = "";
    public string? VertexSource;
    public bool Surface;

    /// <summary>The compiled variants.</summary>
    public readonly ShaderVariantCache Variants = new();

    /// <summary>The base program, once compiled.</summary>
    public GpuProgram? Program => Variants.TryGet(ShaderVariant.None, out var p) ? p : null;
}

/// <summary>
/// Reads GLSL source on a worker (through the file provider) and compiles it on the main thread. A path ending in
/// <c>?surface</c> is a 3D surface shader: compiled with a sibling <c>.vert</c> file if there is one (else the built-in lit
/// vertex shader) and with <see cref="Lighting"/>'s light-limit defines and the engine's <c>#include</c>s expanded; with
/// its own <c>.vert</c> it also gets a shadow variant (the <c>.vert</c> with <c>SHADOW_PASS</c> defined, and the depth
/// fragment shader). Otherwise it is a screen shader, compiled with the full-screen vertex shader. Every variant goes
/// through <see cref="GpuProgram.Compile(IGpuDevice, string, string, string, string, out string)"/> (the
/// preprocessor, then the device).
/// </summary>
internal sealed class ShaderLoader(Window window, Lighting lighting, Action<GpuProgram> unloaded, Action<string> warn) : IAssetLoader<ShaderAsset>
{
    /// <summary>The query that marks a surface shader's asset path.</summary>
    public const string SurfaceSuffix = "?surface";

    private static readonly string[] FragmentExtensions = [".frag", ".fs", ".glsl"];

    public IReadOnlyList<string> Extensions => []; // the ?surface suffix hides the extension; checked below

    public ShaderAsset LoadOnWorker(AssetLoadContext context)
    {
        var path = context.Path;
        var surface = path.EndsWith(SurfaceSuffix, StringComparison.Ordinal);
        var file = surface ? path[..^SurfaceSuffix.Length] : path;
        if (Array.IndexOf(FragmentExtensions, Path.GetExtension(file).ToLowerInvariant()) < 0)
            throw new NotSupportedException($"Can't load '{Path.GetExtension(file)}' files as shaders ({file}); expected .frag, .fs or .glsl.");
        var full = surface ? context.Dependency(file) : file; // the real file, so editing it hot-reloads the surface variant
        var asset = new ShaderAsset { Surface = surface, Source = Encoding.UTF8.GetString(context.ReadAllBytes(full)) };
        if (surface)
        {
            var vert = Path.ChangeExtension(full, ".vert");
            if (context.Exists(vert)) asset.VertexSource = Encoding.UTF8.GetString(context.ReadAllBytes(context.Dependency(vert)));
        }
        return asset;
    }

    /// <summary>
    /// Compiles one variant of <paramref name="asset"/> on <paramref name="device"/>: a screen shader over the
    /// full-screen vertex shader; a surface shader's lit program over its own <c>.vert</c> or the built-in lit one;
    /// with <see cref="ShaderVariant.Shadow"/> its own <c>.vert</c> with <c>SHADOW_PASS</c> and the depth fragment
    /// shader; with <see cref="ShaderVariant.Skinned"/> also <c>YETI_SKINNING</c> in the vertex stage. Null on failure,
    /// with the GLSL log in <paramref name="log"/>. M23b B5c: the sources go to the device as v1 text
    /// (<see cref="UserShaders2.ForV1"/>: GLSL 330 unchanged), and on the native full tier the program also gets its v2
    /// twin (<see cref="UserShaders2"/>), which it draws with. M23b B5c part 2: the native device has no v1 drawing path,
    /// so there a twin that can't be made (a sampler array, a non-2D sampler, a uniform block) fails the variant like any
    /// compile error: null, with <see cref="UserShaders2.NoNativeForm"/> in <paramref name="log"/>.
    /// </summary>
    internal static GpuProgram? CompileVariant(IGpuDevice device, ShaderAsset asset, ShaderVariant key, string lightDefines, string name, out string log)
    {
        var fragment = UserShaders2.ForV1(asset.Source);
        var vertexSource = asset.VertexSource;
        var v1Defines = UserShaders2.FormOf(asset.Source) == UserShaderForm.Interface2
            || (vertexSource != null && UserShaders2.FormOf(vertexSource) == UserShaderForm.Interface2) ? UserShaders2.V1Defines : "";
        var ownVertex = vertexSource == null ? null : UserShaders2.ForV1(vertexSource);
        string twinLog;
        if (!asset.Surface)
        {
            var screen = GpuProgram.Compile(device, LitShader.ReadResource("post.vert"), fragment, v1Defines, name, out log);
            if (screen != null && !UserShaders2.AttachScreen(device, screen, asset.Source, name, out twinLog) && twinLog.Length > 0)
                return UserShaders2.Untranslatable(screen, name, twinLog, out log);
            return screen;
        }
        var skinned = (key & ShaderVariant.Skinned) != 0;
        var skinning = skinned ? LitShader.SkinningDefine : "";
        GpuProgram? program;
        if ((key & ShaderVariant.Shadow) != 0)
        {
            if (ownVertex == null) throw new InvalidOperationException("Only a surface shader with its own .vert has a shadow variant.");
            program = GpuProgram.Compile(device, LitShader.InjectDefines(ownVertex, UserShaders2.ShadowDefine + skinning),
                LitShader.ReadResource("shadow.frag"), lightDefines + v1Defines, name, out log);
            if (program != null && !UserShaders2.AttachSurface(device, program, vertexSource, null, shadow: true, skinned, lightDefines, name, out twinLog)
                && twinLog.Length > 0)
                return UserShaders2.Untranslatable(program, name, twinLog, out log);
            return program;
        }
        var vertex = ownVertex ?? LitShader.ReadResource("lit.vert");
        program = GpuProgram.Compile(device, skinning.Length > 0 ? LitShader.InjectDefines(vertex, skinning) : vertex, fragment, lightDefines + v1Defines, name, out log);
        if (program != null && !UserShaders2.AttachSurface(device, program, vertexSource, asset.Source, shadow: false, skinned, lightDefines, name, out twinLog)
            && twinLog.Length > 0)
            return UserShaders2.Untranslatable(program, name, twinLog, out log);
        return program;
    }

    public bool FinishOnMainThread(ShaderAsset asset, AssetLoadContext context)
    {
        if (!window.IsOpen)
            throw new InvalidOperationException("Shaders need the window: load them in app.OnStartup or in a system, not while building the app.");
        var device = GpuInterop.Device;
        var defines = asset.Surface ? lighting.FreezeDefines() : "";
        if ((UserShaders2.FormOf(asset.Source) == UserShaderForm.Glsl330 || (asset.VertexSource != null && UserShaders2.FormOf(asset.VertexSource) == UserShaderForm.Glsl330))
            && UserShaders2.WarnOnce(context.Path))
            warn(UserShaders2.DeprecationMessage(context.Path)); // M23b B5c (D-077 Q5): once per file and process, on every backend
        var program = CompileVariant(device, asset, ShaderVariant.None, defines, context.Path, out var log)
            ?? throw new InvalidDataException($"The shader '{context.Path}' failed to compile: {log}");
        asset.Variants.Set(ShaderVariant.None, program);
        if (asset.Surface && asset.VertexSource != null)
        {
            var shadow = CompileVariant(device, asset, ShaderVariant.Shadow, defines, context.Path + " (shadow)", out log);
            if (shadow == null)
                warn($"The shadow variant of '{context.Path}' (its .vert with SHADOW_PASS) failed to compile; its casters use the built-in depth shader. {log}");
            asset.Variants.Set(ShaderVariant.Shadow, shadow);
        }
        return true;
    }

    public void Unload(ShaderAsset asset) => asset.Variants.Clear(program =>
    {
        unloaded(program);
        program.Release();
    });

    /// <summary>
    /// Compiles a surface shader's GPU-skinning variants once: its vertex shader (own <c>.vert</c>, which must call
    /// <c>yetiDeform</c> from yeti_vertex.glsl, or the built-in) with <c>YETI_SKINNING</c>, and with an own <c>.vert</c>
    /// also the skinned shadow variant. A failure is logged once and leaves the shader to CPU skinning.
    /// </summary>
    public void CompileSkinned(ShaderAsset asset, string path)
    {
        if (asset.Variants.Tried(ShaderVariant.Skinned) || !asset.Surface || asset.Program == null) return;
        if (!SkinningPolicy.VertexShaderSkins(asset.VertexSource))
        {
            asset.Variants.Set(ShaderVariant.Skinned, null);
            warn($"'{path}' has its own .vert without the yetiDeform hook (#include \"yeti_vertex.glsl\"); models drawn with it skin on the CPU.");
            return;
        }
        var defines = lighting.FreezeDefines();
        var device = GpuInterop.Device;
        var skinned = asset.Variants.GetOrCompile(ShaderVariant.Skinned, () => CompileVariant(device, asset, ShaderVariant.Skinned, defines, path + " (skinned)", out var log) is { } p
            ? p
            : Failed($"The skinned variant of '{path}' (YETI_SKINNING) failed to compile; models drawn with it skin on the CPU. {log}"));
        if (skinned == null || asset.VertexSource == null) return; // without an own .vert its casters use the built-in skinned depth shader
        asset.Variants.GetOrCompile(ShaderVariant.Shadow | ShaderVariant.Skinned,
            () => CompileVariant(device, asset, ShaderVariant.Shadow | ShaderVariant.Skinned, defines, path + " (skinned shadow)", out var log) is { } p
                ? p
                : Failed($"The skinned shadow variant of '{path}' failed to compile; its animated casters use the built-in skinned depth shader. {log}"));
    }

    private GpuProgram? Failed(string message)
    {
        warn(message);
        return null;
    }
}

/// <summary>
/// Loads GLSL shaders through the <see cref="AssetServer"/> (so they hot reload). A resource added by
/// <see cref="Client.ClientPlugin"/>. Two kinds:
/// <list type="bullet">
/// <item><b>Screen shaders</b> (<see cref="Load"/>): a fragment shader over a textured quad, for <see cref="PostEffect"/>s
/// and for 2D draws inside a <see cref="RenderPass"/> (<see cref="RenderPass.BeginShader"/>).</item>
/// <item><b>Surface shaders</b> (<see cref="LoadSurface"/>): how 3D meshes are shaded, for <see cref="Material.Shader"/>,
/// <see cref="ModelRenderer.Shader"/> and <see cref="Lighting.Shader"/>. The engine gives them the camera, lights,
/// shadows and fog; <see cref="Lighting"/> lists the uniforms.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>A screen shader is a GLSL 330 fragment shader that reads the image so far and writes the new one:</para>
/// <code>
/// #version 330
/// in vec2 fragTexCoord;          // 0..1 over the source image
/// in vec4 fragColor;
/// uniform sampler2D texture0;    // the image so far (linear HDR color before tone mapping is applied, else 0..1)
/// uniform vec2 resolution;       // optional: the source size in pixels
/// uniform float time;            // optional: seconds since start
/// out vec4 finalColor;
/// void main() { finalColor = texture(texture0, fragTexCoord); }
/// </code>
/// <para><c>#include "yeti_platform.glsl"</c> (after <c>#version</c>) gives <c>vec4 yetiFragCoord()</c>: the pixel's window
/// position with a lower-left origin on every GPU backend. Use it rather than <c>gl_FragCoord</c>, whose origin differs
/// between backends.</para>
/// <para>Files ending in <c>.frag</c>, <c>.fs</c> or <c>.glsl</c>. A shader that fails to compile fails to load; the GLSL
/// error is in the log. Shaders need the window: load them in <c>app.OnStartup</c> callbacks or in systems.</para>
/// <para><b>A surface shader's own <c>.vert</c> and instancing.</b> To be batched (<see cref="Instancing"/>) and drawn
/// with <see cref="RenderPass.MeshInstanced"/>, it must <c>#include "yeti_vertex.glsl"</c> and take its position from
/// the include: <c>world = yetiModelMatrix() * vec4(position, 1.0)</c> and
/// <c>gl_Position = yetiClipPosition(position, world.xyz)</c>. A <c>.vert</c> that writes
/// <c>gl_Position = mvp * ...</c> itself would draw every instance at the first one's place, so the engine only batches
/// a shader whose <c>instanceTransform</c>, <c>instancing</c>, <c>matView</c> and <c>matProjection</c> are all active
/// (which <c>yetiClipPosition</c> guarantees); any other is drawn one renderer at a time, correctly.</para>
/// </remarks>
public sealed class Shaders
{
    private readonly Window _window;
    private readonly AssetServer _assets;
    private readonly ShaderLoader _loader;

    internal Shaders(Window window, AssetServer assets, Lighting lighting)
    {
        _window = window;
        _assets = assets;
        _loader = new ShaderLoader(window, lighting, program => Unloaded?.Invoke(program), message => Warning?.Invoke(message));
        assets.Register(_loader);
    }

    /// <summary>Called with a warning to log (a surface shader's shadow variant didn't compile).</summary>
    internal Action<string>? Warning { get; set; }

    /// <summary>Called with a program just before it is freed (the renderers forget what they cached for it).</summary>
    internal Action<GpuProgram>? Unloaded { get; set; }

    /// <summary>Loads and compiles a screen (fragment) shader now, or returns the handle of the same file. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The shader didn't compile.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Shader Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        EnsureWindow();
        return new Shader(_assets.LoadNow<ShaderAsset>(path));
    }

    /// <summary>Starts loading a screen shader in the background and returns its handle at once. Adds a reference. Effects using it are skipped until it is loaded.</summary>
    public Shader LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new Shader(_assets.Load<ShaderAsset>(path));
    }

    /// <summary>
    /// Loads and compiles a 3D surface shader now, or returns the handle of the same file. Adds a reference.
    /// <paramref name="path"/> is the fragment shader; a vertex shader with the same name and the <c>.vert</c> extension
    /// is used if it exists, otherwise the built-in lit vertex shader. Both get <see cref="Lighting"/>'s light limits as
    /// <c>#define</c>s and may <c>#include "yeti_lighting.glsl"</c> / <c>"yeti_vertex.glsl"</c>. An own <c>.vert</c> is
    /// also compiled for the shadow passes, with <c>#define SHADOW_PASS 1</c>. The asset's path is <c>path?surface</c>,
    /// so the same file can also be a screen shader.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The shader didn't compile.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public Shader LoadSurface(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        EnsureWindow();
        return new Shader(_assets.LoadNow<ShaderAsset>(path + ShaderLoader.SurfaceSuffix));
    }

    /// <summary>Starts loading a surface shader (see <see cref="LoadSurface"/>) in the background. Adds a reference. Surfaces use the default shader until it is loaded.</summary>
    public Shader LoadSurfaceAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new Shader(_assets.Load<ShaderAsset>(path + ShaderLoader.SurfaceSuffix));
    }

    /// <summary>The shader's load state.</summary>
    public LoadState GetState(Shader shader) => _assets.GetState(shader.Id);

    /// <summary>Whether <paramref name="shader"/> is valid and compiled.</summary>
    public bool IsLoaded(Shader shader) => TryGetProgram(shader.Id, out _);

    /// <summary>Drops a reference added by a load; the shader is freed when none are left.</summary>
    public void Release(Shader shader)
    {
        if (shader.Id > 0) _assets.Release(shader.Id);
    }

    /// <summary>A loaded shader's program (screen shader, or a surface shader's lit program).</summary>
    internal bool TryGetProgram(int id, out GpuProgram program)
    {
        if (id > 0 && _assets.TryGet<ShaderAsset>(id, out var asset) && asset.Program is { } p)
        {
            program = p;
            return true;
        }
        program = null!;
        return false;
    }

    /// <summary>A loaded surface shader's shadow variant (it has its own vertex shader and the variant compiled).</summary>
    internal bool TryGetShadow(int id, out GpuProgram program)
    {
        program = null!;
        return id > 0 && _assets.TryGet<ShaderAsset>(id, out var asset) && asset.Variants.TryGet(ShaderVariant.Shadow, out program);
    }

    /// <summary>A loaded surface shader's GPU-skinning lit variant, compiled on first request; false if it has none.</summary>
    internal bool TryGetSkinned(int id, out GpuProgram program)
    {
        program = null!;
        if (id <= 0 || !_assets.TryGet<ShaderAsset>(id, out var asset)) return false;
        if (!asset.Variants.Tried(ShaderVariant.Skinned)) _loader.CompileSkinned(asset, _assets.GetPath(id) ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return asset.Variants.TryGet(ShaderVariant.Skinned, out program);
    }

    /// <summary>A loaded surface shader's skinned shadow variant (it has its own .vert and the variant compiled).</summary>
    internal bool TryGetSkinnedShadow(int id, out GpuProgram program)
    {
        program = null!;
        return TryGetSkinned(id, out _) && _assets.TryGet<ShaderAsset>(id, out var asset)
            && asset.Variants.TryGet(ShaderVariant.Shadow | ShaderVariant.Skinned, out program);
    }

    /// <summary>Frees every shader. Called at shutdown, before the window closes.</summary>
    internal void UnloadAll() => _assets.UnloadAll<ShaderAsset>();

    private void EnsureWindow()
    {
        if (!_window.IsOpen)
            throw new InvalidOperationException("Shaders need the window: load them in app.OnStartup or in a system, not while building the app.");
    }
}
