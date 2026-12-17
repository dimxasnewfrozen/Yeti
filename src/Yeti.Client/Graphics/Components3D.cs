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
    /// nothing. Not saved in scenes: set it in code.
    /// </summary>
    [Scenes.Transient]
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
/// How a <see cref="MeshRenderer"/> surface looks under the built-in lighting shader.
/// </summary>
/// <remarks>
/// <c>new Material()</c> is opaque white; <c>default(Material)</c> has a transparent black <see cref="Albedo"/> and draws
/// nothing visible. Albedo alpha below 255 draws the object in the transparent pass (sorted back to front). Texture alpha alone does not: a textured material with an opaque albedo is drawn in the opaque pass, unsorted, so give it an albedo alpha of 254 or less when its texture has transparency.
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

    /// <summary>Creates an opaque white material.</summary>
    public Material() : this(Color.White) { }

    /// <summary>Creates a lit material with a color and an optional texture.</summary>
    public Material(Color albedo, Texture texture = default)
    {
        Albedo = albedo;
        Texture = texture;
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
/// its <c>Transform3D</c>; position doesn't matter. Up to 4 are used.
/// </summary>
public struct DirectionalLight : IComponent
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier; 1 is full strength.</summary>
    public float Intensity;

    /// <summary>
    /// Whether this light casts shadows (shadow mapping, tuned by <see cref="Lighting.Shadows"/>). Only one light casts:
    /// the first one found with this set. Off by default.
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
/// A light at the entity's position, fading smoothly to zero at <see cref="Range"/>. At most 8 point lights affect a
/// camera: those in view, preferring bright and near ones.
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
/// Scene-wide lighting settings for the built-in 3D shader. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// Lights themselves are entities (<see cref="DirectionalLight"/>, <see cref="PointLight"/>). One directional light can
/// cast shadows (<see cref="DirectionalLight.CastShadows"/>), configured by <see cref="Shadows"/>.
/// </remarks>
public sealed class Lighting
{
    /// <summary>Directional shadow settings (distance, resolution, biases, strength, softness).</summary>
    public ShadowSettings Shadows { get; set; } = new();

    /// <summary>Ambient light added to every lit surface. Defaults to a dim cool white.</summary>
    public AmbientLight Ambient { get; set; } = new(new Color(200, 210, 230), 0.3f);

    /// <summary>Optional distance fog. Null (the default) disables it.</summary>
    public Fog? Fog { get; set; }

    /// <summary>
    /// Whether to light the scene with <see cref="DefaultLightDirection"/> when there is no <see cref="DirectionalLight"/>
    /// and no <see cref="PointLight"/> entity, so meshes are visible without any setup. Defaults to true.
    /// </summary>
    public bool UseDefaultLight { get; set; } = true;

    /// <summary>The direction the default light shines in (it need not be normalized). Defaults to down, forward and to the right.</summary>
    public Vector3 DefaultLightDirection { get; set; } = new(-0.4f, -1f, -0.6f);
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
