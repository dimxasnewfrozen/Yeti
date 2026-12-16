using System.Numerics;

namespace Yeti.Tiled;

/// <summary>The shape of a <see cref="TiledObject"/>.</summary>
public enum TiledObjectKind
{
    /// <summary>A rectangle from <see cref="TiledObject.Position"/> (top-left) with <see cref="TiledObject.Size"/>. Text objects load as rectangles too.</summary>
    Rect,
    /// <summary>An ellipse inside the rectangle from <see cref="TiledObject.Position"/> (top-left) with <see cref="TiledObject.Size"/>.</summary>
    Ellipse,
    /// <summary>A single point at <see cref="TiledObject.Position"/>.</summary>
    Point,
    /// <summary>A closed polygon; see <see cref="TiledObject.Points"/>.</summary>
    Polygon,
    /// <summary>An open polyline; see <see cref="TiledObject.Points"/>.</summary>
    Polyline,
    /// <summary>A tile placed as an object; see <see cref="TiledObject.Tile"/>. Tiled anchors it at its bottom-left.</summary>
    Tile,
}

/// <summary>An object from a Tiled object layer: a shape or tile with a class and properties.</summary>
public sealed class TiledObject
{
    private readonly Vector2[] _points;

    internal TiledObject(int id, string name, string className, TiledObjectKind kind, Vector2 position, Vector2 size,
        float rotation, bool visible, TileRef tile, Vector2[] points, TiledProperties properties)
    {
        Id = id;
        Name = name;
        Class = className;
        Kind = kind;
        Position = position;
        Size = size;
        Rotation = rotation;
        Visible = visible;
        Tile = tile;
        _points = points;
        Properties = properties;
    }

    /// <summary>The object's id, unique within its map.</summary>
    public int Id { get; }

    /// <summary>The object's name, or empty.</summary>
    public string Name { get; }

    /// <summary>The object's class (called "type" before Tiled 1.9), or empty.</summary>
    public string Class { get; }

    /// <summary>The object's class; same as <see cref="Class"/>.</summary>
    public string Type => Class;

    /// <summary>The object's shape.</summary>
    public TiledObjectKind Kind { get; }

    /// <summary>
    /// Position in map pixels (+Y down), including the object layer's offset. The top-left for rectangles and
    /// ellipses, the bottom-left for tiles, the origin of <see cref="Points"/> for polygons and polylines.
    /// </summary>
    public Vector2 Position { get; }

    /// <summary>Size in pixels (zero for points, polygons and polylines).</summary>
    public Vector2 Size { get; }

    /// <summary>Rotation in radians about <see cref="Position"/>, clockwise on screen (matches <c>Transform2D.Rotation</c>).</summary>
    public float Rotation { get; }

    /// <summary>Whether the object is shown.</summary>
    public bool Visible { get; }

    /// <summary>The tile, for <see cref="TiledObjectKind.Tile"/>; otherwise empty.</summary>
    public TileRef Tile { get; }

    /// <summary>Polygon or polyline points, relative to <see cref="Position"/>; empty for other kinds.</summary>
    public ReadOnlySpan<Vector2> Points => _points;

    /// <summary>The object's custom properties.</summary>
    public TiledProperties Properties { get; }

    /// <inheritdoc />
    public override string ToString() => $"TiledObject({Id}, {Kind}, '{Name}', class '{Class}')";
}

/// <summary>A layer of <see cref="TiledObject"/>s in a <see cref="TileMap"/>.</summary>
public sealed class ObjectLayer
{
    internal ObjectLayer(string name, string className, bool visible, float opacity, Vector2 offset,
        TiledProperties properties, TiledObject[] objects)
    {
        Name = name;
        Class = className;
        Visible = visible;
        Opacity = opacity;
        Offset = offset;
        Properties = properties;
        Objects = objects;
    }

    /// <summary>The layer's name.</summary>
    public string Name { get; }

    /// <summary>The layer's class, or empty.</summary>
    public string Class { get; }

    /// <summary>Whether the layer is shown.</summary>
    public bool Visible { get; }

    /// <summary>Opacity from 0 to 1.</summary>
    public float Opacity { get; }

    /// <summary>Offset in pixels. Already included in each object's <see cref="TiledObject.Position"/>.</summary>
    public Vector2 Offset { get; }

    /// <summary>The layer's custom properties.</summary>
    public TiledProperties Properties { get; }

    /// <summary>The objects, in file order.</summary>
    public IReadOnlyList<TiledObject> Objects { get; }

    /// <summary>The first object named <paramref name="name"/>, or null.</summary>
    public TiledObject? FindByName(string name)
    {
        foreach (var obj in Objects)
            if (obj.Name == name) return obj;
        return null;
    }

    /// <inheritdoc />
    public override string ToString() => $"ObjectLayer({Name}, {Objects.Count} objects)";
}
