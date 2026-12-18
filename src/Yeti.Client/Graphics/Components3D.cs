using System.Numerics;

namespace Yeti.Graphics;

/// <summary>How a <see cref="Camera3D"/> projects the world onto the screen.</summary>
public enum ProjectionMode
{
    /// <summary>Perspective: distant things look smaller. Uses <see cref="Camera3D.FieldOfView"/>.</summary>
    Perspective,

    /// <summary>Orthographic: no foreshortening. Uses <see cref="Camera3D.OrthoSize"/>.</summary>
    Orthographic,
}

/// <summary>
/// Makes an entity a 3D camera. Put it on an entity with a <c>Transform3D</c>: the camera sits at the entity's
/// position and looks down its local <b>-Z</b> axis with local <b>+Y</b> up (right-handed, y-up, meters; D-018).
/// The view comes from the entity's <c>RenderMatrix</c>; its scale is ignored.
/// </summary>
/// <remarks>
/// <para>2D and 3D cameras draw together in ascending <see cref="Order"/>. A typical game has a 3D camera at order 0
/// and UI on top, through a <see cref="Camera2D"/> with a higher order or <see cref="Draw.Screen"/>. Each 3D camera
/// clears the depth buffer inside its viewport before drawing.</para>
/// <para>Create it with <c>new Camera3D()</c> or an object initializer, which run the parameterless constructor's
/// defaults. <c>default(Camera3D)</c> has <see cref="LayerMask"/> = 0 and draws nothing.</para>
/// </remarks>
public struct Camera3D : IComponent
{
    /// <summary>Vertical field of view in degrees, for <see cref="ProjectionMode.Perspective"/>. Clamped to 1..179.</summary>
    public float FieldOfView;

    /// <summary>Distance to the near clip plane in meters. Values &lt;= 0 are treated as 0.1.</summary>
    public float Near;

    /// <summary>Distance to the far clip plane in meters. Values &lt;= <see cref="Near"/> are treated as <c>Near + 1000</c>.</summary>
    public float Far;

    /// <summary>Perspective (the default) or orthographic.</summary>
    public ProjectionMode Projection;

    /// <summary>The visible height in meters, for <see cref="ProjectionMode.Orthographic"/>. Values &lt;= 0 are treated as 10.</summary>
    public float OrthoSize;

    /// <summary>Draw order between cameras (2D and 3D together): higher draws later (on top).</summary>
    public int Order;

    /// <summary>
    /// Bit mask of the <see cref="DrawOrder.Layer"/>s this camera draws (renderables without a <see cref="DrawOrder"/>
    /// are on layer 0). The constructor sets all layers; 0 draws nothing.
    /// </summary>
    public uint LayerMask;

    /// <summary>
    /// The part of the window the camera draws into, normalized (0..1). Defaults to <see cref="Rect.Unit"/>, the
    /// full window; an empty rect is also treated as the full window. The aspect ratio follows the viewport.
    /// </summary>
    public Rect Viewport;

    /// <summary>If set, the viewport is filled with this color before the camera draws.</summary>
    public Color? ClearColor;

    /// <summary>
    /// If valid, the camera draws into this <see cref="RenderTarget"/> instead of the window; <see cref="Viewport"/> is
    /// then relative to the target. Cameras with a target render before window cameras. A released target draws
    /// nothing. Scenes save a target loaded from a <c>.rendertarget.data.json</c> asset (<see cref="RenderTargets.Load"/>)
    /// as its path, and create it on load; a target made with <see cref="RenderTargets.Create"/> saves as none.
    /// </summary>
    public RenderTarget Target;

    /// <summary>
    /// Whether this camera draws directional-light shadows (when a <see cref="DirectionalLight"/> has
    /// <see cref="DirectionalLight.CastShadows"/>). Each shadowed camera renders its own shadow map fitted to its view,
    /// so the default, <see cref="CameraShadows.Auto"/>, gives shadows to window cameras only: a camera with a valid
    /// <see cref="Target"/> (a minimap, a mirror, a security monitor) skips its shadow pass unless set to
    /// <see cref="CameraShadows.On"/>. <see cref="CameraShadows.Off"/> turns them off for any camera.
    /// </summary>
    public CameraShadows Shadows;

    /// <summary>
    /// Creates a perspective camera: 60° vertical field of view, near 0.1, far 1000, all layers, full window, and
    /// <see cref="CameraShadows.Auto"/> shadows (on unless it draws into a <see cref="Target"/>).
    /// </summary>
    public Camera3D()
    {
        FieldOfView = 60f;
        Near = 0.1f;
        Far = 1000f;
        Projection = ProjectionMode.Perspective;
        OrthoSize = 10f;
        LayerMask = uint.MaxValue;
        Viewport = Rect.Unit;
    }
}

/// <summary>Whether a <see cref="Camera3D"/> renders directional-light shadows (<see cref="Camera3D.Shadows"/>).</summary>
public enum CameraShadows
{
    /// <summary>Shadows for cameras that draw to the window; off for cameras with a valid <see cref="Camera3D.Target"/>.</summary>
    Auto,

    /// <summary>Always render a shadow map for this camera, including one that draws into a render target.</summary>
    On,

    /// <summary>Never render shadows for this camera.</summary>
    Off,
}

/// <summary>
/// How a <see cref="MeshRenderer"/> surface looks: under the built-in lighting shader by default, or under a custom
/// surface <see cref="Shader"/> with its own <see cref="Uniforms"/>.
/// </summary>
/// <remarks>
/// <para><c>new Material()</c> is opaque white; <c>default(Material)</c> has a transparent black <see cref="Albedo"/> and draws
/// nothing visible. Albedo alpha below 255 draws the object in the transparent pass (sorted back to front). Texture alpha alone does not: a textured material with an opaque albedo is drawn in the opaque pass, unsorted, so give it an albedo alpha of 254 or less when its texture has transparency.</para>
/// <para>A custom shader is a surface shader loaded with <see cref="Shaders.LoadSurface"/>; the engine still gives it the
/// camera, lights, shadow map and fog (see <see cref="Lighting"/> for the uniform list), and <see cref="Albedo"/>,
/// <see cref="Texture"/>, <see cref="Emissive"/> and <see cref="Unlit"/> still arrive as <c>colDiffuse</c>,
/// <c>texture0</c>, <c>emissive</c> and <c>unlit</c>. A shader that isn't loaded (yet) draws with the default one. The
/// shadow pass ignores it: casters are drawn with the engine's depth shader.</para>
/// </remarks>
public struct Material
{
    /// <summary>Base color, multiplied with <see cref="Texture"/> if one is set.</summary>
    public Color Albedo;

    /// <summary>Optional color texture (UV-mapped). <c>default</c> means none.</summary>
    public Texture Texture;

    /// <summary>How much the surface glows: 0 is fully lit, 1 shows <see cref="Albedo"/> at full brightness regardless of light.</summary>
    public float Emissive;

    /// <summary>Ignore lighting and draw the plain albedo (fog still applies).</summary>
    public bool Unlit;

    /// <summary>
    /// Optional surface shader (from <see cref="Shaders.LoadSurface"/>) used instead of the default lit shader
    /// (<see cref="Lighting.Shader"/> or the built-in one). <c>default</c> means the default.
    /// </summary>
    public Shader Shader;

    /// <summary>Extra named values for <see cref="Shader"/>: up to <see cref="MaterialUniforms.Capacity"/> floats, vectors, colors or textures.</summary>
    public MaterialUniforms Uniforms;

    /// <summary>Creates an opaque white material.</summary>
    public Material() : this(Color.White) { }

    /// <summary>Creates a lit material with a color and an optional texture.</summary>
    public Material(Color albedo, Texture texture = default)
    {
        Albedo = albedo;
        Texture = texture;
    }
}

/// <summary>The type of a <see cref="MaterialUniform"/>, which decides the GLSL type it is uploaded as.</summary>
public enum MaterialUniformKind : byte
{
    /// <summary>An empty slot.</summary>
    None,
    /// <summary><c>float</c>, from <see cref="MaterialUniform.Value"/>.X.</summary>
    Float,
    /// <summary><c>vec2</c>.</summary>
    Vec2,
    /// <summary><c>vec3</c>.</summary>
    Vec3,
    /// <summary><c>vec4</c> (a color is a <c>vec4</c> with channels 0..1).</summary>
    Vec4,
    /// <summary><c>int</c>, from <see cref="MaterialUniform.Value"/>.X.</summary>
    Int,
    /// <summary><c>sampler2D</c>, from <see cref="MaterialUniform.Texture"/>. Bound to texture units 1..4.</summary>
    Texture,
}

/// <summary>One named shader value in <see cref="MaterialUniforms"/>.</summary>
public struct MaterialUniform
{
    /// <summary>The GLSL uniform name. Null or empty marks an empty slot.</summary>
    public string? Name;

    /// <summary>The value's type.</summary>
    public MaterialUniformKind Kind;

    /// <summary>The value for numeric kinds (unused components are ignored).</summary>
    public Vector4 Value;

    /// <summary>The texture for <see cref="MaterialUniformKind.Texture"/>. A missing or loading texture binds the magenta checker.</summary>
    public Texture Texture;
}

/// <summary>
/// A fixed block of <see cref="Capacity"/> named uniforms for a custom material shader, so <see cref="Material"/> stays
/// plain data that scenes can save. Fill it with the <c>Set</c> methods; setting a name again overwrites it.
/// </summary>
/// <remarks>
/// Need more values? Pack them (four floats in one <c>vec4</c>, a lookup texture), or give the shader its own uniform
/// buffer from a custom renderable (<see cref="Renderable3D"/>). Textures are bound to units 1..4 in slot order.
/// </remarks>
public struct MaterialUniforms
{
    /// <summary>The number of slots: 4.</summary>
    public const int Capacity = 4;

    /// <summary>Slot 0.</summary>
    public MaterialUniform Uniform0;
    /// <summary>Slot 1.</summary>
    public MaterialUniform Uniform1;
    /// <summary>Slot 2.</summary>
    public MaterialUniform Uniform2;
    /// <summary>Slot 3.</summary>
    public MaterialUniform Uniform3;

    /// <summary>Slot <paramref name="index"/> (0..3).</summary>
    public readonly MaterialUniform this[int index] => index switch
    {
        0 => Uniform0,
        1 => Uniform1,
        2 => Uniform2,
        3 => Uniform3,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    /// <summary>Whether no slot is used.</summary>
    public readonly bool IsEmpty => string.IsNullOrEmpty(Uniform0.Name) && string.IsNullOrEmpty(Uniform1.Name)
                                    && string.IsNullOrEmpty(Uniform2.Name) && string.IsNullOrEmpty(Uniform3.Name);

    /// <summary>Sets a <c>float</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All slots hold other names.</exception>
    public void Set(string name, float value) => Put(name, MaterialUniformKind.Float, new Vector4(value, 0, 0, 0), default);

    /// <summary>Sets a <c>vec2</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All slots hold other names.</exception>
    public void Set(string name, Vector2 value) => Put(name, MaterialUniformKind.Vec2, new Vector4(value, 0, 0), default);

    /// <summary>Sets a <c>vec3</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All slots hold other names.</exception>
    public void Set(string name, Vector3 value) => Put(name, MaterialUniformKind.Vec3, new Vector4(value, 0), default);

    /// <summary>Sets a <c>vec4</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All slots hold other names.</exception>
    public void Set(string name, Vector4 value) => Put(name, MaterialUniformKind.Vec4, value, default);

    /// <summary>Sets a <c>vec4</c> uniform to a color, each channel 0..1.</summary>
    /// <exception cref="InvalidOperationException">All slots hold other names.</exception>
    public void Set(string name, Color value) =>
        Put(name, MaterialUniformKind.Vec4, new Vector4(value.R, value.G, value.B, value.A) / 255f, default);

    /// <summary>Sets an <c>int</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All slots hold other names.</exception>
    public void Set(string name, int value) => Put(name, MaterialUniformKind.Int, new Vector4(value, 0, 0, 0), default);

    /// <summary>Sets a <c>sampler2D</c> uniform.</summary>
    /// <exception cref="InvalidOperationException">All slots hold other names.</exception>
    public void Set(string name, Texture value) => Put(name, MaterialUniformKind.Texture, default, value);

    /// <summary>Empties the slot holding <paramref name="name"/>, if any.</summary>
    public void Remove(string name)
    {
        for (var i = 0; i < Capacity; i++)
            if (string.Equals(Slot(i).Name, name, StringComparison.Ordinal)) Slot(i) = default;
    }

    private void Put(string name, MaterialUniformKind kind, Vector4 value, Texture texture)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var free = -1;
        for (var i = 0; i < Capacity; i++)
        {
            ref var slot = ref Slot(i);
            if (string.Equals(slot.Name, name, StringComparison.Ordinal))
            {
                free = i;
                break;
            }
            if (free < 0 && string.IsNullOrEmpty(slot.Name)) free = i;
        }
        if (free < 0)
            throw new InvalidOperationException($"A material has only {Capacity} uniform slots; '{name}' doesn't fit. Pack values into a vec4 or a texture.");
        Slot(free) = new MaterialUniform { Name = name, Kind = kind, Value = value, Texture = texture };
    }

    [System.Diagnostics.CodeAnalysis.UnscopedRef]
    private ref MaterialUniform Slot(int i)
    {
        switch (i)
        {
            case 0: return ref Uniform0;
            case 1: return ref Uniform1;
            case 2: return ref Uniform2;
            default: return ref Uniform3;
        }
    }
}

/// <summary>Draws a <see cref="Graphics.Mesh"/> at the entity's <c>Transform3D</c> (scale included).</summary>
/// <remarks>
/// <para>The optional <see cref="DrawOrder"/> component's layer is tested against <see cref="Camera3D.LayerMask"/>.</para>
/// <para>The constructors set <see cref="CastShadows"/> and <see cref="ReceiveShadows"/>; <c>default(MeshRenderer)</c>
/// has both off. Transparent materials (albedo alpha below 255) never cast shadows.</para>
/// </remarks>
public struct MeshRenderer : IComponent
{
    /// <summary>The mesh, from <see cref="Meshes"/>. An invalid or unloaded mesh draws nothing.</summary>
    public Mesh Mesh;

    /// <summary>The surface material.</summary>
    public Material Material;

    /// <summary>Whether the mesh casts directional-light shadows. On by default.</summary>
    public bool CastShadows;

    /// <summary>Whether shadows darken the mesh. On by default.</summary>
    public bool ReceiveShadows;

    /// <summary>Creates a mesh renderer with no mesh, an opaque white material, casting and receiving shadows.</summary>
    public MeshRenderer() : this(default, new Material()) { }

    /// <summary>Creates a mesh renderer that casts and receives shadows.</summary>
    public MeshRenderer(Mesh mesh, Material material)
    {
        Mesh = mesh;
        Material = material;
        CastShadows = true;
        ReceiveShadows = true;
    }
}

/// <summary>Draws a <see cref="Graphics.Model"/> (all its meshes and materials) at the entity's <c>Transform3D</c>.</summary>
/// <remarks>
/// The constructors set <see cref="CastShadows"/> and <see cref="ReceiveShadows"/>; <c>default(ModelRenderer)</c> has
/// both off (and a transparent tint, so it draws nothing). A tint with alpha below 255 never casts shadows.
/// </remarks>
public struct ModelRenderer : IComponent
{
    /// <summary>The model, from <see cref="Models"/>. An invalid or unloaded model draws nothing.</summary>
    public Model Model;

    /// <summary>Multiplied with every material color of the model. <see cref="Color.White"/> keeps the file's colors.</summary>
    public Color Tint;

    /// <summary>Whether the model casts directional-light shadows. On by default.</summary>
    public bool CastShadows;

    /// <summary>Whether shadows darken the model. On by default.</summary>
    public bool ReceiveShadows;

    /// <summary>
    /// Optional surface shader (from <see cref="Shaders.LoadSurface"/>) for every mesh of the model. <c>default</c>
    /// keeps each material's own shader if the model file brought one, else uses the default lit shader
    /// (<see cref="Lighting.Shader"/> or the built-in one).
    /// </summary>
    public Shader Shader;

    /// <summary>Extra named values for <see cref="Shader"/> (see <see cref="MaterialUniforms"/>).</summary>
    public MaterialUniforms Uniforms;

    /// <summary>Creates a model renderer with no model and a white tint, casting and receiving shadows.</summary>
    public ModelRenderer() : this(default, Color.White) { }

    /// <summary>Creates a model renderer with a white tint.</summary>
    public ModelRenderer(Model model) : this(model, Color.White) { }

    /// <summary>Creates a model renderer that casts and receives shadows.</summary>
    public ModelRenderer(Model model, Color tint)
    {
        Model = model;
        Tint = tint;
        CastShadows = true;
        ReceiveShadows = true;
    }
}

/// <summary>
/// A light shining in one direction everywhere, like the sun. Its direction is the entity's forward axis (local -Z) from
/// its <c>Transform3D</c>; position doesn't matter. Up to <see cref="Lighting.MaxDirectionalLights"/> (4 by default) are used.
/// </summary>
public struct DirectionalLight : IComponent
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier; 1 is full strength.</summary>
    public float Intensity;

    /// <summary>
    /// Whether this light casts shadows (shadow mapping, tuned by <see cref="Lighting.Shadows"/>). Only one light casts:
    /// the first one found with this set (D-030: one shadow map per camera, no cascades); point and spot lights never
    /// cast. Off by default.
    /// </summary>
    public bool CastShadows;

    /// <summary>Creates a directional light.</summary>
    public DirectionalLight(Color color, float intensity = 1f, bool castShadows = false)
    {
        Color = color;
        Intensity = intensity;
        CastShadows = castShadows;
    }
}

/// <summary>
/// A light at the entity's position, fading smoothly to zero at <see cref="Range"/>. At most
/// <see cref="Lighting.MaxPointLights"/> (8 by default) affect a camera: those in view, preferring bright and near ones.
/// Casts no shadows.
/// </summary>
public struct PointLight : IComponent
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier at the light's center.</summary>
    public float Intensity;

    /// <summary>Distance in meters at which the light reaches zero.</summary>
    public float Range;

    /// <summary>Creates a point light.</summary>
    public PointLight(Color color, float intensity = 1f, float range = 10f)
    {
        Color = color;
        Intensity = intensity;
        Range = range;
    }
}

/// <summary>
/// A cone of light from the entity's position along its forward axis (local -Z), like a flashlight or a stage light:
/// full brightness inside <see cref="InnerAngle"/>, fading to nothing at <see cref="OuterAngle"/>, and with distance to
/// zero at <see cref="Range"/>. At most <see cref="Lighting.MaxSpotLights"/> (4 by default) affect a camera: those in
/// view, preferring bright and near ones. Casts no shadows.
/// </summary>
public struct SpotLight : IComponent
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier at the light's center.</summary>
    public float Intensity;

    /// <summary>Distance in meters at which the light reaches zero.</summary>
    public float Range;

    /// <summary>Angle in degrees between the axis and the edge of the fully lit core, 0..<see cref="OuterAngle"/>.</summary>
    public float InnerAngle;

    /// <summary>Angle in degrees between the axis and the edge of the cone, where the light reaches zero; up to 89.</summary>
    public float OuterAngle;

    /// <summary>Creates a spot light. The angles are half-angles from the axis, in degrees.</summary>
    public SpotLight(Color color, float intensity = 1f, float range = 10f, float innerAngle = 20f, float outerAngle = 30f)
    {
        Color = color;
        Intensity = intensity;
        Range = range;
        InnerAngle = innerAngle;
        OuterAngle = outerAngle;
    }
}

/// <summary>Light that reaches every surface equally, so unlit sides aren't black.</summary>
public struct AmbientLight
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier.</summary>
    public float Intensity;

    /// <summary>Creates an ambient light.</summary>
    public AmbientLight(Color color, float intensity)
    {
        Color = color;
        Intensity = intensity;
    }
}

/// <summary>Linear distance fog: surfaces fade to <see cref="Color"/> between <see cref="Start"/> and <see cref="End"/> meters from the camera.</summary>
public struct Fog
{
    /// <summary>Fog color; usually the camera's clear color.</summary>
    public Color Color;

    /// <summary>Distance where fog begins.</summary>
    public float Start;

    /// <summary>Distance where surfaces are fully fogged.</summary>
    public float End;

    /// <summary>Creates a fog setting.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="end"/> is not greater than <paramref name="start"/>.</exception>
    public Fog(Color color, float start, float end)
    {
        if (!(end > start)) throw new ArgumentOutOfRangeException(nameof(end), "Fog end must be greater than start.");
        Color = color;
        Start = start;
        End = end;
    }
}

/// <summary>
/// Scene-wide lighting settings for the 3D shaders. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para>Lights themselves are entities (<see cref="DirectionalLight"/>, <see cref="PointLight"/>, <see cref="SpotLight"/>).
/// One directional light can cast shadows (<see cref="DirectionalLight.CastShadows"/>), configured by <see cref="Shadows"/>;
/// point and spot lights don't (D-030).</para>
/// <para><b>Light limits.</b> <see cref="MaxDirectionalLights"/>, <see cref="MaxPointLights"/> and <see cref="MaxSpotLights"/>
/// size the shader's light arrays. They are compiled into every 3D surface shader as <c>#define MAX_DIRECTIONAL</c>,
/// <c>MAX_POINT</c> and <c>MAX_SPOT</c> (inserted after the <c>#version</c> line), so set them while building the app;
/// they are fixed once the renderer starts (or a surface shader is first compiled). Higher limits cost every lit pixel more.</para>
/// <para><b>Uniform budget.</b> OpenGL 3.3 only guarantees 1024 fragment uniform components (256 <c>vec4</c> slots), and
/// drivers may give each array element a whole slot. A directional light takes 2 slots, a point light 3 and a spot light
/// 5, and together they must fit in <see cref="LightUniformBudget"/> (160) slots, leaving the rest of a 200-slot budget for
/// the engine's other uniforms (about 30) and a surface shader's own. The defaults (4/8/4) take 52. Each limit also has
/// its own range; raising one past the budget throws, so lower the others first.</para>
/// <para><b>Custom lit shaders.</b> <see cref="Shader"/> replaces the built-in lit shader for every surface without its
/// own (<see cref="Material.Shader"/>, <see cref="ModelRenderer.Shader"/>). Load it with <see cref="Shaders.LoadSurface"/>:
/// a GLSL 330 fragment shader, with an optional vertex shader of the same name ending in <c>.vert</c> (otherwise the
/// built-in one is used). The engine provides, by these names (declare the ones you use; others are skipped):</para>
/// <list type="bullet">
/// <item>Attributes (raylib's names): <c>vertexPosition</c>, <c>vertexTexCoord</c>, <c>vertexNormal</c>, <c>vertexColor</c>,
/// <c>vertexTangent</c>, <c>vertexTexCoord2</c>.</item>
/// <item>Matrices: <c>mvp</c>, <c>matModel</c>, <c>matNormal</c>, <c>matView</c>, <c>matProjection</c>. The built-in
/// vertex shader passes <c>fragPosition</c> (world), <c>fragTexCoord</c>, <c>fragColor</c> and <c>fragNormal</c> (world).</item>
/// <item>Surface: <c>sampler2D texture0</c> (<see cref="Material.Texture"/>, white if none), <c>vec4 colDiffuse</c>
/// (<see cref="Material.Albedo"/> or the model color times the tint), <c>float emissive</c>, <c>int unlit</c>,
/// <c>int receiveShadows</c>, plus the material's <see cref="MaterialUniforms"/>.</item>
/// <item>Camera: <c>vec3 viewPos</c>, <c>float time</c> (scaled seconds, <see cref="Time.Elapsed"/>), <c>int flipFacing</c>
/// (1 when drawing off-screen, where Y is flipped and <c>gl_FrontFacing</c> is reversed).</item>
/// <item>Lights: <c>vec3 ambient</c>; <c>int dirCount</c>, <c>vec3 dirDirection[MAX_DIRECTIONAL]</c> (the direction
/// the light travels), <c>vec3 dirColor[]</c> (color times intensity); <c>int pointCount</c>, <c>vec3 pointPosition[MAX_POINT]</c>,
/// <c>vec3 pointColor[]</c>, <c>float pointRange[]</c>; <c>int spotCount</c>, <c>vec3 spotPosition[MAX_SPOT]</c>,
/// <c>vec3 spotDirection[]</c> (the direction it shines), <c>vec3 spotColor[]</c>, <c>float spotRange[]</c>,
/// <c>vec2 spotCone[]</c> (cosines of the inner and outer half-angles).</item>
/// <item>Fog: <c>int fogEnabled</c>, <c>vec3 fogColor</c>, <c>float fogStart</c>, <c>float fogEnd</c>.</item>
/// <item>Shadows: <c>int shadowLight</c> (index into the directional arrays, -1 for none), <c>sampler2D shadowMap</c>
/// (unit 14, depth in <c>.r</c>), <c>mat4 lightVP</c>, <c>float shadowTexel</c>, <c>shadowDepthBias</c>,
/// <c>shadowNormalBias</c>, <c>shadowStrength</c>, <c>shadowDistance</c>, <c>int shadowKernel</c>.</item>
/// <item><c>#define YETI_SURFACE 1</c> and the three light limits.</item>
/// </list>
/// <para>The built-in <c>lit.frag</c> (embedded in Yeti.Client, <c>Graphics/Shaders</c>) is the reference implementation
/// to copy from. Write <c>finalColor</c> (<c>out vec4</c>).</para>
/// </remarks>
public sealed class Lighting
{
    private int _maxDirectional = 4, _maxPoint = 8, _maxSpot = 4;

    /// <summary>Directional shadow settings (distance, resolution, biases, strength, softness).</summary>
    public ShadowSettings Shadows { get; set; } = new();

    /// <summary>Ambient light added to every lit surface. Defaults to a dim cool white.</summary>
    public AmbientLight Ambient { get; set; } = new(new Color(200, 210, 230), 0.3f);

    /// <summary>Optional distance fog. Null (the default) disables it.</summary>
    public Fog? Fog { get; set; }

    /// <summary>
    /// Whether to light the scene with <see cref="DefaultLightDirection"/> when there is no <see cref="DirectionalLight"/>,
    /// <see cref="PointLight"/> or <see cref="SpotLight"/> entity, so meshes are visible without any setup. Defaults to true.
    /// </summary>
    public bool UseDefaultLight { get; set; } = true;

    /// <summary>The direction the default light shines in (it need not be normalized). Defaults to down, forward and to the right.</summary>
    public Vector3 DefaultLightDirection { get; set; } = new(-0.4f, -1f, -0.6f);

    /// <summary>
    /// A surface shader (from <see cref="Shaders.LoadSurface"/>) that replaces the built-in lit shader for every mesh and
    /// model without a shader of its own. <c>default</c> (the default) uses the built-in one, as does a shader that isn't
    /// loaded. See the remarks for what the engine provides to it. Can change at any time.
    /// </summary>
    public Shader Shader { get; set; }

    /// <summary>
    /// The <c>vec4</c> uniform slots the light arrays may take together: 2 per directional light, 3 per point light and
    /// 5 per spot light (see the remarks). 160, which keeps a whole lit shader within about 200 of the 256 slots OpenGL
    /// 3.3 guarantees.
    /// </summary>
    public const int LightUniformBudget = 160;

    /// <summary>The <c>vec4</c> uniform slots the given light limits take (2 per directional, 3 per point, 5 per spot light).</summary>
    public static int LightUniformSlots(int directional, int point, int spot) =>
        2 * Math.Max(1, directional) + 3 * Math.Max(1, point) + 5 * Math.Max(1, spot); // arrays have at least one element

    /// <summary>How many <see cref="DirectionalLight"/>s are used at most, 1..16. Defaults to 4. Set while building the app.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 1..16, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxDirectionalLights
    {
        get => _maxDirectional;
        set => _maxDirectional = CheckLimit(value, 1, nameof(MaxDirectionalLights), 16, LightUniformSlots(value, _maxPoint, _maxSpot));
    }

    /// <summary>How many <see cref="PointLight"/>s light each camera at most, 0..64. Defaults to 8. Set while building the app.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..64, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxPointLights
    {
        get => _maxPoint;
        set => _maxPoint = CheckLimit(value, 0, nameof(MaxPointLights), 64, LightUniformSlots(_maxDirectional, value, _maxSpot));
    }

    /// <summary>How many <see cref="SpotLight"/>s light each camera at most, 0..64. Defaults to 4. Set while building the app.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..64, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxSpotLights
    {
        get => _maxSpot;
        set => _maxSpot = CheckLimit(value, 0, nameof(MaxSpotLights), 64, LightUniformSlots(_maxDirectional, _maxPoint, value));
    }

    /// <summary>Set when the renderer starts or a surface shader is first compiled: the limits are in the shaders from then on.</summary>
    internal bool LimitsFrozen { get; set; }

    /// <summary>The <c>#define</c> lines every 3D surface shader is compiled with. Reading them freezes the limits.</summary>
    internal string FreezeDefines()
    {
        LimitsFrozen = true;
        return $"#define YETI_SURFACE 1\n#define MAX_DIRECTIONAL {Math.Max(1, _maxDirectional)}\n#define MAX_POINT {Math.Max(1, _maxPoint)}\n#define MAX_SPOT {Math.Max(1, _maxSpot)}\n";
    }

    private int CheckLimit(int value, int min, string name, int max, int slots)
    {
        if (LimitsFrozen)
            throw new InvalidOperationException($"Lighting.{name} is compiled into the 3D shaders; set it while building the app, before it starts.");
        ArgumentOutOfRangeException.ThrowIfLessThan(value, min, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, max, name);
        if (slots > LightUniformBudget)
            throw new ArgumentOutOfRangeException(name, value,
                $"Lighting.{name} = {value} makes the light arrays take {slots} vec4 uniform slots, over the budget of {LightUniformBudget} "
                + "(2 per directional, 3 per point, 5 per spot light). Lower the other limits first.");
        return value;
    }
}

/// <summary>
/// How the shadow-casting <see cref="DirectionalLight"/> draws its shadows: one shadow map per 3D camera, fitted around
/// the part of the camera's view within <see cref="Distance"/>.
/// </summary>
/// <remarks>Create it with <c>new ShadowSettings()</c> or an object initializer for the defaults; <c>default</c> disables shadows.</remarks>
public struct ShadowSettings
{
    /// <summary>Master switch: false draws no shadows even with a casting light. On by default.</summary>
    public bool Enabled;

    /// <summary>
    /// How far from the camera shadows reach, in meters (clamped to the camera's far plane). Shorter is sharper, since
    /// the shadow map covers less ground. Shadows fade out over the last 10%. Defaults to 40.
    /// </summary>
    public float Distance;

    /// <summary>The shadow map's width and height in pixels, 256..8192. Defaults to 2048.</summary>
    public int Resolution;

    /// <summary>How dark shadows are: 0 invisible, 1 removes all of the light's contribution. Defaults to 1.</summary>
    public float Strength;

    /// <summary>
    /// Depth offset against self-shadowing ("acne"), in shadow-map texels, grown on surfaces at a grazing angle to the
    /// light. Too high detaches shadows from their casters ("peter-panning"). Defaults to 1.
    /// </summary>
    public float DepthBias;

    /// <summary>How far surfaces are pushed along their normal before the lookup, in shadow-map texels. Defaults to 1.5.</summary>
    public float NormalBias;

    /// <summary>
    /// Percentage-closer filtering radius in texels: 0 is hard (1 sample), 1 is a 3x3 kernel, 2 a 5x5 kernel. Defaults to 1.
    /// </summary>
    public int Softness;

    /// <summary>Creates the default settings: on, 40 m, 2048 px, full strength, biases 1 and 1.5 texels, 3x3 filtering.</summary>
    public ShadowSettings()
    {
        Enabled = true;
        Distance = 40f;
        Resolution = 2048;
        Strength = 1f;
        DepthBias = 1f;
        NormalBias = 1.5f;
        Softness = 1;
    }
}
