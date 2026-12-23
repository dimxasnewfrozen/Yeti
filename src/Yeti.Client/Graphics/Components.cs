using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// Makes an entity a 2D camera. Put it on an entity with a <c>Transform2D</c>: the transform's position is the
/// world point the camera looks at, and its rotation rotates the view. Without any camera entity, the renderer uses a
/// screen-space camera (origin top-left, 1 world unit = 1 pixel).
/// </summary>
/// <remarks>
/// <para>Several cameras draw in ascending <see cref="Order"/>; the lowest is the main camera of <see cref="Cameras"/>.</para>
/// <para>Create it with <c>new Camera2D()</c> or an object initializer (<c>new Camera2D { Zoom = 2 }</c>), which run the
/// parameterless constructor's defaults. <c>default(Camera2D)</c> (or an uninitialized field or array element) has
/// <see cref="LayerMask"/> = 0 and draws nothing.</para>
/// </remarks>
public struct Camera2D : IComponent
{
    /// <summary>Magnification; 2 shows everything twice as large. Values &lt;= 0 are treated as 1.</summary>
    public float Zoom;

    /// <summary>
    /// The point, in pixels from the viewport's top-left corner, that the camera's position maps to.
    /// Null (the default) means the viewport center.
    /// </summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2? Offset;

    /// <summary>Draw order between cameras: higher draws later (on top).</summary>
    public int Order;

    /// <summary>
    /// Bit mask of the <see cref="DrawOrder.Layer"/>s this camera draws. The constructor sets all layers; 0 (as in
    /// <c>default(Camera2D)</c>) draws nothing.
    /// </summary>
    public uint LayerMask;

    /// <summary>
    /// The part of the window the camera draws into, normalized (0..1). Defaults to <see cref="Rect.Unit"/>, the
    /// full window; an empty rect is also treated as the full window.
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

    /// <summary>Creates a camera with zoom 1, centered offset, all layers and a full-window viewport.</summary>
    public Camera2D()
    {
        Zoom = 1f;
        LayerMask = uint.MaxValue;
        Viewport = Rect.Unit;
    }
}

/// <summary>Draws a filled circle centered on the entity's <c>Transform2D</c>. The radius is scaled by the transform's X scale.</summary>
public struct CircleShape : IComponent
{
    /// <summary>Radius in world units.</summary>
    public float Radius;

    /// <summary>Fill color.</summary>
    public Color Color;

    /// <summary>Creates a circle shape.</summary>
    public CircleShape(float radius, Color color)
    {
        Radius = radius;
        Color = color;
    }
}

/// <summary>Draws a filled rectangle at the entity's <c>Transform2D</c>, rotated and scaled with it.</summary>
public struct RectShape : IComponent
{
    /// <summary>Size in world units.</summary>
    public Vector2 Size;

    /// <summary>
    /// The point of the rectangle placed at the entity's position, normalized: (0, 0) is the top-left corner,
    /// (0.5, 0.5) the center (the default), (1, 1) the bottom-right corner. Rotation is around this point.
    /// </summary>
    public Vector2 Pivot;

    /// <summary>Fill color.</summary>
    public Color Color;

    /// <summary>Creates a rectangle shape pivoted on its center.</summary>
    public RectShape(Vector2 size, Color color)
    {
        Size = size;
        Pivot = new Vector2(0.5f, 0.5f);
        Color = color;
    }

    /// <summary>Creates a white 1x1 rectangle pivoted on its center.</summary>
    public RectShape() : this(Vector2.One, Color.White) { }
}

/// <summary>
/// Optional draw ordering for a renderable. Renderables are sorted by <see cref="Layer"/>, then <see cref="Order"/>
/// (both ascending: higher draws on top). Without this component an entity is on layer 0 with order 0.
/// </summary>
/// <remarks>
/// Tile layers (entities with Yeti.Tiled's <c>TileLayerRef</c>) take one draw order per layer: put this on a layer entity
/// to move the whole layer, e.g. a foreground layer above sprites. Tile layers use their entity's position and scale but
/// <b>not its rotation</b>: rotation is ignored when drawing, and their view culling assumes an unrotated layer.
/// </remarks>
public struct DrawOrder : IComponent
{
    /// <summary>The layer, 0..31 (clamped). It is also the bit tested against <see cref="Camera2D.LayerMask"/>.</summary>
    [Range(0, 31)]
    public int Layer;

    /// <summary>Order within the layer. Equal keys draw in a consistent, unspecified order.</summary>
    public float Order;

    /// <summary>Creates a draw order.</summary>
    public DrawOrder(int layer, float order = 0f)
    {
        Layer = layer;
        Order = order;
    }
}
