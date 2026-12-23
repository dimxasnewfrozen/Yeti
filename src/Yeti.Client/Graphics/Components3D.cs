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
/// position and looks down its local <b>-Z</b> axis with local <b>+Y</b> up (right-handed, y-up, meters, D-018).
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
    [ShowIf(nameof(Projection), ProjectionMode.Perspective), Range(1, 179), Unit(FieldUnit.Degrees)]
    public float FieldOfView;

    /// <summary>Distance to the near clip plane in meters. Values &lt;= 0 are treated as 0.1.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.01)]
    public float Near;

    /// <summary>
    /// The draw distance in meters: renderables beyond it are culled, and it bounds the shadow cascades and the light
    /// clusters. On SDL3 and raylib, and for orthographic cameras, it is also the far clip plane. On the native Vulkan
    /// backend a perspective camera's depth has an infinite far plane (reverse-Z), so an object that reaches past it is
    /// drawn whole rather than cut off. Values &lt;= <see cref="Near"/> are treated as <c>Near + 1000</c>.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters), Step(1)]
    public float Far;

    /// <summary>Perspective (the default) or orthographic.</summary>
    public ProjectionMode Projection;

    /// <summary>The visible height in meters, for <see cref="ProjectionMode.Orthographic"/>. Values &lt;= 0 are treated as 10.</summary>
    [ShowIf(nameof(Projection), ProjectionMode.Orthographic), Range(0), Unit(FieldUnit.Meters)]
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
    /// Whether this camera draws shadows: the directional light's cascades (when a <see cref="DirectionalLight"/> has
    /// <see cref="DirectionalLight.CastShadows"/>) and its shadow-casting spot and point lights. Each shadowed camera
    /// renders its own shadow maps, the cascades fitted to its view,
    /// so the default, <see cref="CameraShadows.Auto"/>, gives shadows to window cameras only: a camera with a valid
    /// <see cref="Target"/> (a minimap, a mirror, a security monitor) skips its shadow pass unless set to
    /// <see cref="CameraShadows.On"/>. <see cref="CameraShadows.Off"/> turns them off for any camera.
    /// </summary>
    public CameraShadows Shadows;

    /// <summary>
    /// Per-layer maximum draw distances in meters, indexed by <see cref="DrawOrder.Layer"/> (0..31): a renderable on layer
    /// <c>i</c> whose bounding sphere is entirely farther than <c>LayerCullDistances[i]</c> from the camera isn't drawn by
    /// this camera, and doesn't cast shadows in its view. Put small props on their own layer and cull them at 50 m, say.
    /// Null (the default), a missing entry, or 0 means no limit. Applies to every 3D renderable, on top of any per-kind
    /// distance (such as an instance set's own); <see cref="Far"/> still clips everything.
    /// </summary>
    /// <remarks>
    /// An array, so copies of the component share it (like <see cref="PostProcess.Effects"/>); assign a new array to give
    /// one camera its own distances. Saved in scenes.
    /// </remarks>
    public float[]? LayerCullDistances;

    /// <summary>
    /// Whether this camera draws every <see cref="CameraOccluder"/> unfaded. Off by default. A camera always sees the
    /// fades of its own <see cref="CameraRig"/> (or of <see cref="CameraOccluders.Focus"/> calls naming it as the
    /// viewer), never another camera's, plus the fades every camera shares (cutaway groups hidden by the game, and
    /// <see cref="CameraOccluders.Focus"/> calls without a viewer); turn this on for a minimap or a render-target camera
    /// that should see the world whole.
    /// </summary>
    public bool IgnoreOccluderFades;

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
/// shadow passes use its vertex shader (its <c>.vert</c>, compiled with <c>SHADOW_PASS</c> defined) if it has one, so
/// vertex animation casts matching shadows; otherwise the engine's depth shader.</para>
/// <para>Many <see cref="MeshRenderer"/>s with the same mesh and an equal material (everything but <see cref="Albedo"/>,
/// which becomes a per-instance tint) are drawn as one instanced draw call; see <see cref="Instancing"/>.</para>
/// <para>To use one material on many objects, save it as a file and set <see cref="Shared"/> (see <see cref="Materials"/>).</para>
/// </remarks>
[Assets.DataAsset, Scenes.SceneName("yeti.material")]
public struct Material : Scenes.ISelectiveFields
{
    /// <summary>
    /// A material file to draw with instead of the values below, shared with everything else that uses it. Only the fields named
    /// in <see cref="Overrides"/> are then this object's own. <c>default</c> (none) uses the values below.
    /// </summary>
    [Scenes.OmitDefault] public SharedMaterial Shared;

    /// <summary>With <see cref="Shared"/>, the fields that keep this object's own value.</summary>
    [Scenes.OmitDefault] public MaterialFields Overrides;

    /// <summary>Base color, multiplied with <see cref="Texture"/> if one is set.</summary>
    public Color Albedo;

    /// <summary>Optional color texture (UV-mapped). <c>default</c> means none.</summary>
    public Texture Texture;

    /// <summary>How much the surface glows: 0 is fully lit, 1 shows <see cref="Albedo"/> at full brightness regardless of light.</summary>
    [Range(0)]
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

    /// <summary>
    /// Alpha cutout (alpha test): above 0, pixels whose alpha (texture alpha times <see cref="Albedo"/> alpha) is below
    /// this threshold are not drawn, in the lit pass and in every shadow pass (cascades, spot and point lights). For
    /// leaves, grass, fences. A cutout surface is opaque: it writes depth, batches and casts shadows even when its
    /// albedo alpha is below 255. 0 (the default) turns it off. Typical value 0.5.
    /// </summary>
    /// <remarks>The built-in shaders honour it. A custom surface shader reads it as <c>uniform float alphaCutoff</c> and
    /// discards itself; its shadow variant (own <c>.vert</c>) casts without the cutout.</remarks>
    [Range(0, 1)]
    public float AlphaCutoff;

    /// <summary>
    /// Draws both faces (no back-face culling, also in shadow passes) and lights the back face with the flipped normal:
    /// for single-sheet leaves, cloth and paper. Off by default.
    /// </summary>
    public bool TwoSided;

    /// <summary>
    /// How metallic the surface is under <see cref="LightingModel.Pbr"/>: 0 (the default) a dielectric (plastic, wood,
    /// stone), 1 a metal, whose <see cref="Albedo"/> tints its reflections. Multiplies <see cref="MetallicRoughnessMap"/>'s
    /// blue channel. <see cref="LightingModel.Classic"/> ignores it.
    /// </summary>
    [Range(0, 1)]
    public float Metallic;

    /// <summary>
    /// Perceptual roughness under <see cref="LightingModel.Pbr"/>, 0 (a mirror) .. 1 (fully matte). The constructors set
    /// <see cref="DefaultRoughness"/>. Multiplies <see cref="MetallicRoughnessMap"/>'s green channel.
    /// </summary>
    [Range(0, 1)]
    public float Roughness;

    /// <summary>
    /// Optional tangent-space normal map (OpenGL convention, +Y up, as glTF), UV-mapped like <see cref="Texture"/>.
    /// Meshes with tangents use them; others get a per-pixel tangent frame from the UV derivatives.
    /// </summary>
    public Texture NormalMap;

    /// <summary>Scales the normal map's XY (glTF's <c>normalTexture.scale</c>). The constructors set 1.</summary>
    public float NormalScale;

    /// <summary>Optional metallic-roughness map in glTF's packing: roughness in green, metalness in blue.</summary>
    public Texture MetallicRoughnessMap;

    /// <summary>Optional ambient occlusion map (red channel): darkens the indirect (ambient and image-based) light.</summary>
    public Texture OcclusionMap;

    /// <summary>How strongly <see cref="OcclusionMap"/> applies, 0..1. The constructors set 1.</summary>
    [Range(0, 1)]
    public float OcclusionStrength;

    /// <summary>Optional emission map, multiplied by <see cref="EmissiveColor"/> (set a colour, or nothing glows).</summary>
    public Texture EmissiveMap;

    /// <summary>
    /// Light the surface emits, added on top of its lighting (with <see cref="EmissiveMap"/> if set): black (the default)
    /// for none. Unlike <see cref="Emissive"/>, which blends towards the albedo, this adds, and it blooms when
    /// <see cref="EmissiveIntensity"/> is above 1.
    /// </summary>
    public Color EmissiveColor;

    /// <summary>Multiplies <see cref="EmissiveColor"/> (HDR). The constructors set 1.</summary>
    [Range(0)]
    public float EmissiveIntensity;

    /// <summary>
    /// How much directional light (the sun) passes through the surface under <see cref="LightingModel.Pbr"/>, for thin
    /// leaves, grass blades, paper and cloth: 0 (the default) none, an opaque surface; 1 lets through as much as the
    /// lit side reflects. The surface glows with the light behind it, softly through its back face and most when the
    /// viewer looks towards the light through it, tinted by its albedo and <see cref="TranslucencyColor"/>, dimmed by
    /// <see cref="Thickness"/>, and shadowed where its lit side is. Clamped to 0..<see cref="MaxTranslucency"/>. Point and
    /// spot lights don't pass through; <see cref="LightingModel.Classic"/> and the OpenGL backend ignore it.
    /// </summary>
    /// <remarks>
    /// A translucent surface (above 0) is also shaded as foliage: its <see cref="OcclusionMap"/> darkens its reflections
    /// by view angle and roughness (specular occlusion), not only its ambient light. Pair it with <see cref="TwoSided"/>
    /// for single-sheet geometry, so both faces draw and each is lit with the normal facing the viewer.
    /// </remarks>
    [Range(0, Material.MaxTranslucency)]
    public float Translucency;

    /// <summary>
    /// Tints the light that passes through (<see cref="Translucency"/>), multiplied with the albedo: white (what the
    /// constructors set) lets the albedo's colour through, a warm yellow-green makes sunlit leaves glow. Its alpha is
    /// ignored.
    /// </summary>
    public Color TranslucencyColor;

    /// <summary>
    /// How thick the surface is for <see cref="Translucency"/>, 0..1: 0 (the default) paper-thin, all of it through; 1 lets
    /// nothing through. The forward glow towards a viewer looking into the light fades twice as fast as the soft back
    /// light.
    /// </summary>
    [Range(0, 1)]
    public float Thickness;

    /// <summary>
    /// How the surface moves in the world's <see cref="Graphics.Wind"/>: trunk sway, branch bend and leaf flutter,
    /// weighted by height or by the mesh's vertex colours (<see cref="WindResponse"/>). Off (the default) for ordinary
    /// meshes. Native Vulkan backend only; shadows move with it, ray-traced effects see the surface at rest.
    /// </summary>
    public WindResponse Wind;

    /// <summary>The largest <see cref="Translucency"/>: 4.</summary>
    public const float MaxTranslucency = 4f;

    /// <summary>The roughness the constructors give a material: 0.8, a matte finish (the closest to the Classic look; set less for satin or gloss).</summary>
    public const float DefaultRoughness = 0.8f;

    /// <summary>Whether the surface draws in the transparent pass: albedo alpha below 255 and no <see cref="AlphaCutoff"/>.</summary>
    public readonly bool IsTransparent => Albedo.A < 255 && !(AlphaCutoff > 0);

    /// <summary>Creates an opaque white material.</summary>
    public Material() : this(Color.White) { }

    /// <summary>Creates a material that draws with a material file.</summary>
    public Material(SharedMaterial shared) : this(Color.White) => Shared = shared;

    /// <summary>Files hold what is used: without a shared material every field, with one only the overridden ones.</summary>
    readonly bool Scenes.ISelectiveFields.Saves(string field) =>
        !Shared.IsValid || field is nameof(Shared) or nameof(Overrides) || (Overrides & Materials.FieldOf(field)) != 0;

    /// <summary>Creates a lit material with a color and an optional texture: a dielectric of <see cref="DefaultRoughness"/>.</summary>
    public Material(Color albedo, Texture texture = default)
    {
        Albedo = albedo;
        Texture = texture;
        Roughness = DefaultRoughness;
        NormalScale = 1f;
        OcclusionStrength = 1f;
        EmissiveIntensity = 1f;
        TranslucencyColor = Color.White;
    }

    /// <summary>Whether the PBR inputs (everything <see cref="LightingModel.Pbr"/> adds) of two materials are equal.</summary>
    internal readonly bool SamePbr(in Material other) =>
        Metallic.Equals(other.Metallic) && Roughness.Equals(other.Roughness) && NormalMap.Id == other.NormalMap.Id
        && NormalScale.Equals(other.NormalScale) && MetallicRoughnessMap.Id == other.MetallicRoughnessMap.Id
        && OcclusionMap.Id == other.OcclusionMap.Id && OcclusionStrength.Equals(other.OcclusionStrength)
        && EmissiveMap.Id == other.EmissiveMap.Id && EmissiveColor == other.EmissiveColor && EmissiveIntensity.Equals(other.EmissiveIntensity)
        && Translucency.Equals(other.Translucency) && TranslucencyColor == other.TranslucencyColor && Thickness.Equals(other.Thickness);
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
/// buffer from a custom renderable (<see cref="Renderable3D"/>). Textures are bound to units 1..4: each to the unit its
/// sampler reads (a shader's own samplers get the lowest free units after <c>texture0</c>).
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

    /// <summary>Whether the mesh casts shadows (directional, spot and point). On by default.</summary>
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

    /// <summary>Whether the model casts shadows (directional, spot and point). On by default.</summary>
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

    /// <summary>
    /// Alpha cutout for every mesh of the model (see <see cref="Material.AlphaCutoff"/>). 0 (the default) uses the
    /// file's: glTF materials with <c>"alphaMode": "MASK"</c> cut out at their <c>alphaCutoff</c> (0.5 if unset).
    /// </summary>
    [Range(0, 1)]
    public float AlphaCutoff;

    /// <summary>
    /// Draws every mesh two-sided (see <see cref="Material.TwoSided"/>). Off (the default) uses the file's: glTF
    /// <c>"doubleSided"</c> is honoured on cutout (<c>MASK</c>) materials.
    /// </summary>
    public bool TwoSided;

    /// <summary>
    /// How the model's meshes move in the world's <see cref="Graphics.Wind"/>: trunk sway, branch bend and leaf
    /// flutter, weighted by height (up to the top of the model's bounds when <see cref="WindResponse.Height"/> is 0) or by
    /// its vertex colours. Off (the default). Native Vulkan backend only; animated models and LOD groups ignore it.
    /// </summary>
    public WindResponse Wind;

    /// <summary>
    /// Materials to draw parts of the model with instead of the file's own, by the index of the file's material
    /// (<see cref="Models.MaterialCount"/>). Null (the default) keeps them all. <see cref="Tint"/> still multiplies them;
    /// <see cref="Shader"/>, <see cref="Uniforms"/>, <see cref="AlphaCutoff"/>, <see cref="TwoSided"/> and <see cref="Wind"/>
    /// are the material's own there. Whether the model is transparent still goes by <see cref="Tint"/>.
    /// </summary>
    /// <remarks>An array, so copies of the component share it; assign a new array to change one object.</remarks>
    [Scenes.OmitDefault] public MaterialSlot[]? Materials;

    /// <summary>
    /// Whether the model draws in the transparent pass: tint alpha below 255 and no <see cref="AlphaCutoff"/>, the same
    /// rule as <see cref="Material.IsTransparent"/> (a cut-out model fades through its cutout, not by blending).
    /// </summary>
    public readonly bool IsTransparent => Tint.A < 255 && !(AlphaCutoff > 0);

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
    [Range(0)]
    public float Intensity;

    /// <summary>
    /// Whether this light casts shadows (cascaded shadow maps, tuned by <see cref="Lighting.Shadows"/>). Only one
    /// directional light casts: the first one found with this set. Off by default.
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
/// With <see cref="CastShadows"/>, it casts shadows in every direction (six shadow-map faces).
/// </summary>
public struct PointLight : IComponent
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier at the light's center.</summary>
    [Range(0)]
    public float Intensity;

    /// <summary>Distance in meters at which the light reaches zero.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Range;

    /// <summary>
    /// Whether the light casts shadows: a cube of six shadow-map tiles out to <see cref="Range"/>, the most expensive
    /// shadow there is (six depth passes). Of the point lights lighting a camera, the best
    /// <see cref="Lighting.MaxShadowedPointLights"/> (1 by default) with this set cast; the rest light without shadows.
    /// Off by default.
    /// </summary>
    public bool CastShadows;

    /// <summary>Creates a point light.</summary>
    public PointLight(Color color, float intensity = 1f, float range = 10f, bool castShadows = false)
    {
        Color = color;
        Intensity = intensity;
        Range = range;
        CastShadows = castShadows;
    }

    /// <summary>A white light of intensity 1 that reaches 10 units.</summary>
    public PointLight() : this(Color.White) { }
}

/// <summary>
/// A cone of light from the entity's position along its forward axis (local -Z), like a flashlight or a stage light:
/// full brightness inside <see cref="InnerAngle"/>, fading to nothing at <see cref="OuterAngle"/>, and with distance to
/// zero at <see cref="Range"/>. At most <see cref="Lighting.MaxSpotLights"/> (4 by default) affect a camera: those in
/// view, preferring bright and near ones. With <see cref="CastShadows"/>, it casts shadows (one perspective shadow map).
/// </summary>
public struct SpotLight : IComponent
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier at the light's center.</summary>
    [Range(0)]
    public float Intensity;

    /// <summary>Distance in meters at which the light reaches zero.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Range;

    /// <summary>Angle in degrees between the axis and the edge of the fully lit core, 0..<see cref="OuterAngle"/>.</summary>
    [Range(0, 89), Unit(FieldUnit.Degrees)]
    public float InnerAngle;

    /// <summary>Angle in degrees between the axis and the edge of the cone, where the light reaches zero; up to 89.</summary>
    [Range(0, 89), Unit(FieldUnit.Degrees)]
    public float OuterAngle;

    /// <summary>
    /// Whether the light casts shadows: one perspective shadow-map tile covering the cone out to <see cref="Range"/>. Of
    /// the spot lights lighting a camera, the best <see cref="Lighting.MaxShadowedSpotLights"/> (2 by default) with
    /// this set cast; the rest light without shadows. Off by default.
    /// </summary>
    public bool CastShadows;

    /// <summary>Creates a spot light. The angles are half-angles from the axis, in degrees.</summary>
    public SpotLight(Color color, float intensity = 1f, float range = 10f, float innerAngle = 20f, float outerAngle = 30f, bool castShadows = false)
    {
        Color = color;
        Intensity = intensity;
        Range = range;
        InnerAngle = innerAngle;
        OuterAngle = outerAngle;
        CastShadows = castShadows;
    }

    /// <summary>A white cone of intensity 1 that reaches 10 units.</summary>
    public SpotLight() : this(Color.White) { }
}

/// <summary>Light that reaches every surface equally, so unlit sides aren't black.</summary>
public struct AmbientLight
{
    /// <summary>Light color.</summary>
    public Color Color;

    /// <summary>Brightness multiplier.</summary>
    [Range(0)]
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
    [Unit(FieldUnit.Meters)]
    public float Start;

    /// <summary>Distance where surfaces are fully fogged.</summary>
    [Unit(FieldUnit.Meters)]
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
/// One directional light can cast shadows (<see cref="DirectionalLight.CastShadows"/>, cascaded), and so can up to
/// <see cref="MaxShadowedSpotLights"/> spot lights and <see cref="MaxShadowedPointLights"/> point lights per camera
/// (<see cref="SpotLight.CastShadows"/>, <see cref="PointLight.CastShadows"/>); <see cref="Shadows"/> configures them all.</para>
/// <para><b>Light limits.</b> <see cref="MaxDirectionalLights"/>, <see cref="MaxPointLights"/>, <see cref="MaxSpotLights"/>,
/// <see cref="MaxShadowedSpotLights"/> and <see cref="MaxShadowedPointLights"/> size the shader's light arrays. They are
/// compiled into every 3D surface shader as <c>#define MAX_DIRECTIONAL</c>, <c>MAX_POINT</c>, <c>MAX_SPOT</c>,
/// <c>MAX_SHADOW_SPOT</c> and <c>MAX_SHADOW_POINT</c> (with <c>MAX_CASCADES 4</c>, inserted after the <c>#version</c>
/// line), so set them while building the app; they are fixed once the renderer starts (or a surface shader is first
/// compiled). Higher limits cost every lit pixel more.</para>
/// <para><b>Uniform budget.</b> OpenGL 3.3 only guarantees 1024 fragment uniform components (256 <c>vec4</c> slots), and
/// drivers may give each array element a whole slot. A directional light takes 2 slots, a point light 3, a spot light 5,
/// a shadowed spot light 5 more (its matrix and parameters) and a shadowed point light 1 more; together they must fit in
/// <see cref="LightUniformBudget"/> (160) slots (<see cref="LightUniformSlots(int, int, int, int, int)"/>). On top of
/// that come the engine's fixed uniforms: about 30, plus <see cref="CascadeUniformSlots"/> (25) for the cascades, about
/// 215 in all with the limits maxed, leaving the rest of the 256 for a surface shader's own. The defaults (4/8/4, 2
/// shadowed spots, 1 shadowed point) take 63. Each limit also has its own range; raising one past the budget throws, so
/// lower the others first.</para>
/// <para><b>Texture units.</b> OpenGL 3.3 guarantees 16 fragment texture units. Materials use 0 (the albedo
/// texture) and 1..4 (<see cref="MaterialUniforms"/> textures). The built-in lit shader reads its PBR maps on 1..5
/// (1 metalness, 2 normal, 3 roughness, 4 occlusion, 5 emission, raylib's material map numbers); a custom program gets
/// units 5..8 for its own textures. The directional
/// shadow atlas is on unit 14 and the spot/point shadow atlas on unit 15, whatever the number of shadowed lights: every
/// shadow-casting light is a tile in one of the two atlases. GPU skinning's bone texture is on unit 13 (bound only while
/// animated models draw). The image-based lighting atlas (<c>yetiIbl</c>) is on unit 12. Units 9..11 carry the motion
/// data, last frame's bones and the reflections while TAA or SSR is on. On SDL3, <c>yeti_lighting.glsl</c> also reads
/// storage buffers 13..15 (the light clusters) and, with 3D storage textures, storage buffer 12 and storage texture 12
/// (the volumetric fog's header and volume; no texture unit is used).</para>
/// <para><b>Lighting model and image-based lighting.</b> <c>int yetiLightModel</c> (1 PBR, 0 Classic: <see cref="Model"/>),
/// <c>sampler2D yetiIbl</c>, <c>vec4 yetiIblParams</c>, <c>int yetiProbeCount</c>, <c>vec4 yetiProbeMin[MAX_PROBES]</c>,
/// <c>vec4 yetiProbeMax[]</c>, <c>vec4 yetiProbeCenter[]</c>. <c>yeti_lighting.glsl</c>'s <c>yetiLightPbr(albedo, metallic,
/// roughness, occlusion, position, normal)</c> lights a surface with PBR inputs in the current model; <c>yetiLight</c> is
/// it for a dielectric of roughness 0.8. The PBR uniforms take about 15 <c>vec4</c> slots more than Classic's.</para>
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
/// (1 when drawing off-screen, or on the native Vulkan backend's window, where Y is flipped and <c>gl_FrontFacing</c> is reversed).</item>
/// <item>Lights: <c>vec3 ambient</c> (from above), <c>vec3 ambientGround</c> (from below: <see cref="GroundAmbient"/>, or
/// <c>ambient</c> when unset); <c>int dirCount</c>, <c>vec3 dirDirection[MAX_DIRECTIONAL]</c> (the direction
/// the light travels), <c>vec3 dirColor[]</c> (color times intensity); <c>int pointCount</c>, <c>vec3 pointPosition[MAX_POINT]</c>,
/// <c>vec3 pointColor[]</c>, <c>float pointRange[]</c>; <c>int spotCount</c>, <c>vec3 spotPosition[MAX_SPOT]</c>,
/// <c>vec3 spotDirection[]</c> (the direction it shines), <c>vec3 spotColor[]</c>, <c>float spotRange[]</c>,
/// <c>vec2 spotCone[]</c> (cosines of the inner and outer half-angles).</item>
/// <item>Fog: <c>int fogEnabled</c>, <c>vec3 fogColor</c>, <c>float fogStart</c>, <c>float fogEnd</c>.</item>
/// <item>Directional shadows: <c>int shadowLight</c> (index into the directional arrays, -1 for none), <c>sampler2D
/// shadowMap</c> (unit 14, depth in <c>.r</c>, read through <c>yetiDepth</c>: an atlas of the cascades), <c>int shadowCascades</c>, <c>mat4
/// cascadeVP[MAX_CASCADES]</c>, <c>vec4 cascadeSplits</c> (each cascade's far view depth), <c>vec4 cascadeRect[]</c> (atlas
/// uv offset and scale), <c>vec4 cascadeBias[]</c> (depth bias, normal bias in m), <c>vec2 shadowAtlasTexel</c>,
/// <c>float shadowBlend</c>, <c>int shadowDebug</c>, <c>shadowStrength</c>, <c>shadowDistance</c>, <c>int shadowKernel</c>,
/// <c>vec3 viewDir</c>. Deprecated: the pre-cascade single-map uniforms <c>mat4 lightVP</c>, <c>float shadowTexel</c>,
/// <c>shadowDepthBias</c> and <c>shadowNormalBias</c> describe cascade 0 (mapped into its atlas tile), and are exact
/// when <see cref="ShadowSettings.Cascades"/> is 1. No built-in shader reads them, and they go away with the next shader
/// interface; use the cascade uniforms, or <c>yeti_lighting.glsl</c>'s <c>yetiDirectionalShadow</c>, instead.</item>
/// <item>Spot and point shadows: the shadowed lights come first in their arrays. <c>sampler2D localShadowMap</c> (unit
/// 15), <c>int spotShadowCount</c>, <c>mat4 spotShadowVP[MAX_SHADOW_SPOT]</c>, <c>vec4 spotShadowParams[]</c>, <c>int
/// pointShadowCount</c>, <c>vec4 pointShadowParams[MAX_SHADOW_POINT]</c>, <c>vec4 localShadowGrid</c>, <c>vec2
/// localShadowTexel</c>, <c>vec4 localShadowBias</c>, <c>float pointShadowScale</c>.</item>
/// <item>Instancing (vertex): <c>int instancing</c>, attributes <c>mat4 instanceTransform</c> (location 10) and
/// <c>vec4 instanceColor</c> (location 14).</item>
/// <item>GPU skinning (vertex, only in a skinned variant, compiled with <c>#define YETI_SKINNING 1</c> when an animated
/// model first uses the shader): attributes <c>vertexBoneIndices</c> (location 6) and <c>vertexBoneWeights</c>
/// (location 7), <c>float instanceBoneOffset</c> (location 15), <c>sampler2D yetiBones</c> (unit 13) and <c>int
/// yetiBoneOffset</c>. <c>yeti_vertex.glsl</c>'s <c>yetiDeform</c> uses them; a <c>.vert</c> that calls it skins on the
/// GPU, one that doesn't makes its animated models skin on the CPU (see <see cref="Animators"/>).</item>
/// <item><c>#define YETI_SURFACE 1</c> and the light limits.</item>
/// </list>
/// <para><b>Includes.</b> Instead of declaring all that, a surface shader can <c>#include "yeti_lighting.glsl"</c> (the
/// uniforms above plus <c>yetiLight</c>, <c>yetiFog</c> and <c>yetiFacingNormal</c>; it includes
/// <c>yeti_platform.glsl</c>, which declares <c>flipFacing</c> and gives <c>vec4 yetiFragCoord()</c>, the fragment's
/// window position with a lower-left origin on every backend (use it instead of <c>gl_FragCoord</c>),
/// <c>bool yetiFrontFacing()</c> (corrected off-screen), <c>vec2 yetiNdcToUv(vec2)</c> and <c>float yetiDepth(float)</c>,
/// which turns a value read from a depth texture into standard depth (near 0, far 1): depth targets hold reverse-Z on
/// the native Vulkan backend, where the window is also drawn flipped like an off-screen target), and its <c>.vert</c> can
/// <c>#include "yeti_vertex.glsl"</c> (instancing, the model and normal matrices and the skinning hook, which must be
/// called on the object-space position and normal before the model matrix). A <c>.vert</c> without
/// <c>instanceTransform</c> still works: its draws just aren't instanced. The shadow passes compile a surface
/// shader's <c>.vert</c> a second time with <c>#define SHADOW_PASS 1</c> and a depth-only fragment shader, so vertex
/// animation (wind, waves) casts matching shadows.</para>
/// <para>The built-in <c>lit.frag</c>, <c>lit.vert</c> and the two includes (embedded in Yeti.Client,
/// <c>Graphics/Shaders</c>) are the reference implementation to copy from. Write <c>finalColor</c> (<c>out vec4</c>).</para>
/// </remarks>
public sealed class Lighting
{
    private int _maxDirectional = 4, _maxPoint = 8, _maxSpot = 4, _maxShadowedSpot = 2, _maxShadowedPoint = 1;

    /// <summary>Shadow settings: distance, cascades, resolutions, biases, strength, softness.</summary>
    public ShadowSettings Shadows { get; set; } = new();

    /// <summary>Ambient light added to every lit surface. Defaults to a dim cool white.</summary>
    public AmbientLight Ambient { get; set; } = new(new Color(200, 210, 230), 0.3f);

    /// <summary>
    /// The ambient light from below, for hemispheric ambient: surfaces facing up get <see cref="Ambient"/>, surfaces facing
    /// down get this, and the ones between a blend (by the normal's Y). Null (the default) gives flat ambient. A
    /// <see cref="Sky"/> with <see cref="Sky.AmbientFromSky"/> and a <see cref="Yeti.Atmosphere.TimeOfDay"/> set it; so can the game.
    /// </summary>
    public AmbientLight? GroundAmbient { get; set; }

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
    /// How the built-in 3D shaders light surfaces: <see cref="LightingModel.Pbr"/> (the default: metallic-
    /// roughness materials and image-based lighting) or <see cref="LightingModel.Classic"/> (the original look). Can change
    /// at any time; every built-in and <c>yeti_lighting.glsl</c> surface follows it.
    /// </summary>
    public LightingModel Model { get; set; } = LightingModel.Pbr;

    /// <summary>
    /// Image-based lighting from the sky for <see cref="LightingModel.Pbr"/> (see <see cref="ImageBasedLighting"/>).
    /// On by default. Can change at any time.
    /// </summary>
    public ImageBasedLighting Ibl { get; set; } = new();

    /// <summary>
    /// Clustered forward lighting (see <see cref="ClusteredLighting"/>): on the native Vulkan and SDL3 backends, from
    /// the High quality tier up, every lit surface takes the point and spot lights of its own cluster of the view, up
    /// to about a thousand lights in all, instead of the camera's strongest <see cref="MaxPointLights"/> and
    /// <see cref="MaxSpotLights"/>. <see cref="ClusteredLightingMode.Auto"/> by default. Can change at any time.
    /// </summary>
    public ClusteredLighting Clustered { get; set; } = new();

    /// <summary>
    /// Volumetric fog and light shafts (see <see cref="Graphics.VolumetricFog"/>): on the native Vulkan and SDL3
    /// backends, a froxel volume of height fog and <see cref="FogVolume"/>s lit by the sun through its shadows, the sky
    /// and the clustered lights, which every lit surface and the sky see through. <see cref="VolumetricFogMode.Off"/>
    /// by default; while it runs it replaces <see cref="Fog"/>, which stays the fallback elsewhere. Can change at any
    /// time.
    /// </summary>
    public VolumetricFog VolumetricFog { get; set; } = new();

    /// <summary>
    /// Whether cut-out edges (<see cref="Material.AlphaCutoff"/>) and thin foliage are anti-aliased on the native
    /// Vulkan backend. On (the default): a camera drawing into the multisampled window turns the cut-out's alpha into
    /// sample coverage (alpha-to-coverage); a camera with temporal anti-aliasing
    /// (<see cref="PostProcess.TemporalAntiAliasing"/>) dithers the edge, which it averages (the dither moves every frame), and widens
    /// foliage blades that would be thinner than <see cref="FoliageSettings.MinBladePixels"/>
    /// (<see cref="FoliagePrototype.BladeWidth"/>). Off, or on other backends and other cameras: the plain alpha test.
    /// </summary>
    public bool AntiAliasCutouts { get; set; } = true;

    /// <summary>
    /// Screen-space contact shadows for the shadow-casting <see cref="DirectionalLight"/> (see
    /// <see cref="Graphics.ContactShadows"/>): short rays through the depth buffer that resolve the small contacts its
    /// cascades miss, on the native Vulkan backend. Off by default (<c>new ContactShadows { Enabled = false }</c>); turn
    /// them on with <c>new ContactShadows()</c>. Can change at any time.
    /// </summary>
    public ContactShadows ContactShadows { get; set; } = new() { Enabled = false };

    /// <summary>
    /// The <c>vec4</c> uniform slots the light arrays may take together: 2 per directional light, 3 per point light, 5
    /// per spot light, 5 per shadowed spot light and 1 per shadowed point light (see the remarks). 160, which keeps a
    /// whole lit shader within about 215 of the 256 slots OpenGL 3.3 guarantees.
    /// </summary>
    public const int LightUniformBudget = 160;

    /// <summary>The fixed <c>vec4</c> uniform slots of the directional shadow cascades (4 matrices, 4 tiles, 4 biases, the splits): 25, outside <see cref="LightUniformBudget"/>.</summary>
    public const int CascadeUniformSlots = 25;

    /// <summary>The <c>vec4</c> uniform slots the given light limits take without shadowed spot or point lights (2 per directional, 3 per point, 5 per spot light).</summary>
    public static int LightUniformSlots(int directional, int point, int spot) => LightUniformSlots(directional, point, spot, 0, 0);

    /// <summary>
    /// The <c>vec4</c> uniform slots the given light limits take: 2 per directional, 3 per point, 5 per spot, 5 per
    /// shadowed spot and 1 per shadowed point light. The light arrays have at least one element each.
    /// </summary>
    public static int LightUniformSlots(int directional, int point, int spot, int shadowedSpot, int shadowedPoint) =>
        2 * Math.Max(1, directional) + 3 * Math.Max(1, point) + 5 * Math.Max(1, spot)
        + 5 * Math.Max(0, shadowedSpot) + Math.Max(0, shadowedPoint); // with a limit of 0, the shadow arrays' one element counts as fixed cost

    /// <summary>How many <see cref="DirectionalLight"/>s are used at most, 1..16. Defaults to 4. Set while building the app.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 1..16, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxDirectionalLights
    {
        get => _maxDirectional;
        set => _maxDirectional = CheckLimit(value, 1, nameof(MaxDirectionalLights), 16, LightUniformSlots(value, _maxPoint, _maxSpot, _maxShadowedSpot, _maxShadowedPoint));
    }

    /// <summary>How many <see cref="PointLight"/>s light each camera at most, 0..64. Defaults to 8. Set while building the app.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..64, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxPointLights
    {
        get => _maxPoint;
        set => _maxPoint = CheckLimit(value, 0, nameof(MaxPointLights), 64, LightUniformSlots(_maxDirectional, value, _maxSpot, _maxShadowedSpot, _maxShadowedPoint));
    }

    /// <summary>How many <see cref="SpotLight"/>s light each camera at most, 0..64. Defaults to 4. Set while building the app.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..64, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxSpotLights
    {
        get => _maxSpot;
        set => _maxSpot = CheckLimit(value, 0, nameof(MaxSpotLights), 64, LightUniformSlots(_maxDirectional, _maxPoint, value, _maxShadowedSpot, _maxShadowedPoint));
    }

    /// <summary>
    /// How many <see cref="SpotLight"/>s with <see cref="SpotLight.CastShadows"/> cast shadows in each camera at most,
    /// 0..16: the best of the camera's spot lights. Each is one tile of the spot/point shadow atlas and one depth pass.
    /// Defaults to 2. Set while building the app.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..16, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxShadowedSpotLights
    {
        get => _maxShadowedSpot;
        set => _maxShadowedSpot = CheckLimit(value, 0, nameof(MaxShadowedSpotLights), 16,
            LightUniformSlots(_maxDirectional, _maxPoint, _maxSpot, value, _maxShadowedPoint));
    }

    /// <summary>
    /// How many <see cref="PointLight"/>s with <see cref="PointLight.CastShadows"/> cast shadows in each camera at most,
    /// 0..8: the best of the camera's point lights. Each is six tiles of the spot/point shadow atlas and six depth
    /// passes. Defaults to 1. Set while building the app.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 0..8, or the limits together would exceed <see cref="LightUniformBudget"/>.</exception>
    /// <exception cref="InvalidOperationException">The renderer has started.</exception>
    public int MaxShadowedPointLights
    {
        get => _maxShadowedPoint;
        set => _maxShadowedPoint = CheckLimit(value, 0, nameof(MaxShadowedPointLights), 8,
            LightUniformSlots(_maxDirectional, _maxPoint, _maxSpot, _maxShadowedSpot, value));
    }

    /// <summary>Set when the renderer starts or a surface shader is first compiled: the limits are in the shaders from then on.</summary>
    internal bool LimitsFrozen { get; set; }

    /// <summary>The <c>#define</c> lines every 3D surface shader is compiled with. Reading them freezes the limits.</summary>
    internal string FreezeDefines()
    {
        LimitsFrozen = true;
        return $"#define YETI_SURFACE 1\n#define MAX_DIRECTIONAL {Math.Max(1, _maxDirectional)}\n#define MAX_POINT {Math.Max(1, _maxPoint)}\n#define MAX_SPOT {Math.Max(1, _maxSpot)}\n"
               + $"#define MAX_SHADOW_SPOT {Math.Max(1, _maxShadowedSpot)}\n#define MAX_SHADOW_POINT {Math.Max(1, _maxShadowedPoint)}\n#define MAX_CASCADES {ShadowSettings.MaxCascades}\n"
               + $"#define MAX_PROBES {ReflectionProbes.MaxPerView}\n";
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
                + "(2 per directional, 3 per point, 5 per spot, 5 per shadowed spot, 1 per shadowed point light). Lower the other limits first.");
        return value;
    }
}

/// <summary>
/// How lights draw their shadows. The shadow-casting <see cref="DirectionalLight"/> renders, per 3D camera,
/// <see cref="Cascades"/> shadow maps fitted around consecutive slices of the camera's view within <see cref="Distance"/>;
/// shadowed spot and point lights render into a shared atlas of <see cref="LocalResolution"/> tiles.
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
    [Range(0), Unit(FieldUnit.Meters)]
    public float Distance;

    /// <summary>The width and height in pixels of each directional cascade's shadow map, 256..8192. Defaults to 2048.</summary>
    [Range(256, 8192), Unit(FieldUnit.Pixels), Step(256)]
    public int Resolution;

    /// <summary>How dark shadows are: 0 invisible, 1 removes all of the light's contribution. Defaults to 1.</summary>
    [Range(0, 1)]
    public float Strength;

    /// <summary>
    /// Depth offset against self-shadowing ("acne"), in shadow-map texels, grown on surfaces at a grazing angle to the
    /// light. Too high detaches shadows from their casters ("peter-panning"). Defaults to 1.
    /// </summary>
    [Range(0)]
    public float DepthBias;

    /// <summary>How far surfaces are pushed along their normal before the lookup, in shadow-map texels. Defaults to 1.5.</summary>
    [Range(0)]
    public float NormalBias;

    /// <summary>
    /// Percentage-closer filtering radius in texels: 0 is hard (1 sample), 1 is a 3x3 kernel, 2 a 5x5 kernel. Defaults to 1.
    /// </summary>
    [Range(0, 2)]
    public int Softness;

    /// <summary>
    /// How many cascades the directional shadow uses, 1..<see cref="MaxCascades"/>. Each covers a slice of the view,
    /// nearer slices with smaller, sharper maps; each costs one more depth pass over the casters it overlaps. The
    /// cascades share one atlas of <see cref="Resolution"/>-sized tiles. Defaults to 1, the single map fitted to the whole
    /// distance: at the default 40 m it is sharp enough, and every extra cascade re-draws the casters. Use 3 or 4 for long
    /// shadow distances (and a smaller <see cref="Resolution"/> to keep the memory: 4 cascades of 1024 cost what one 2048
    /// map does). Values outside the range are clamped.
    /// </summary>
    [Range(1, ShadowSettings.MaxCascades)]
    public int Cascades;

    /// <summary>
    /// How the cascade splits are spread, 0..1 (the "practical" split scheme): 0 spaces them evenly, 1 logarithmically
    /// (much more detail up close). Defaults to 0.75.
    /// </summary>
    [Range(0, 1)]
    public float CascadeSplitLambda;

    /// <summary>
    /// The fraction (0..0.5) of each cascade's depth range, at its far end, over which it blends into the next one, so
    /// the change in sharpness doesn't show as a line. Costs a second lookup in that band. Defaults to 0.1.
    /// </summary>
    [Range(0, 0.5)]
    public float CascadeBlend;

    /// <summary>Tints each cascade (red, green, blue, yellow) to show where the splits fall. Off by default.</summary>
    public bool DebugCascades;

    /// <summary>
    /// The size in pixels of one spot-light shadow tile and of each of a point light's six cube faces, 128..4096; the
    /// shared atlas holds <see cref="Lighting.MaxShadowedSpotLights"/> + 6 × <see cref="Lighting.MaxShadowedPointLights"/>
    /// tiles (shrunk if it would pass 8192 pixels a side). Defaults to 512.
    /// </summary>
    [Range(128, 4096), Unit(FieldUnit.Pixels), Step(128)]
    public int LocalResolution;

    /// <summary>The near plane of spot and point light shadow cameras, in meters: casters closer to the light than this cast nothing. Defaults to 0.1.</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(0.01)]
    public float LocalNear;

    /// <summary>The most cascades <see cref="Cascades"/> accepts: 4.</summary>
    public const int MaxCascades = 4;

    /// <summary>
    /// Creates the default settings: on, 40 m, one 2048 px cascade (split lambda 0.75, blend 0.1), full strength, biases 1
    /// and 1.5 texels, 3x3 filtering, 512 px spot/point tiles with a 0.1 m near plane.
    /// </summary>
    public ShadowSettings()
    {
        Enabled = true;
        Distance = 40f;
        Resolution = 2048;
        Strength = 1f;
        DepthBias = 1f;
        NormalBias = 1.5f;
        Softness = 1;
        Cascades = 1;
        CascadeSplitLambda = 0.75f;
        CascadeBlend = 0.1f;
        LocalResolution = 512;
        LocalNear = 0.1f;
    }
}
