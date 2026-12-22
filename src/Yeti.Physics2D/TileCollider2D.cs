using Yeti.Scenes;

namespace Yeti.Physics2D;

/// <summary>
/// Collision settings for a <see cref="Tilemaps.TileMap2D"/>'s tile collision. Optional: a tile map collides as soon as
/// one of its layers has <see cref="Tilemaps.TileMapLayer.Collision"/> set, with these defaults; add this component to
/// the map entity to change the material, filtering, or to make the tiles a trigger.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is built:</b> one static body per map entity, at the entity's world position and rotation (scale is
/// ignored), with one box per merged rectangle of solid tiles (<see cref="Tilemaps.TileCollision.BuildRects"/>). Contacts,
/// triggers, raycasts and overlaps report the map entity. The body is runtime state: it isn't an entity, so it is
/// never saved, and it is rebuilt whenever the cells, the layers, the tileset (<see cref="Tilemaps.TileSet.Revision"/>
/// or a reload), the cell size or these settings change, at the next physics step or world restore (an editor undo,
/// stroke or Stop).
/// </para>
/// <para>Turn the whole mechanism off with <see cref="Physics2DConfig.TileCollision"/>.</para>
/// </remarks>
[SceneName("yeti.tile-collider-2d")]
public struct TileCollider2D : IComponent
{
    /// <summary>Coulomb friction. 0.6 by default.</summary>
    [Range(0)]
    public float Friction;

    /// <summary>Bounciness, 0 to 1. 0 by default.</summary>
    [Range(0, 1)]
    public float Restitution;

    /// <summary>If true, the tiles are triggers: they report overlaps instead of colliding.</summary>
    public bool IsTrigger;

    /// <summary>The collision categories the tiles belong to (bit flags). 1 by default.</summary>
    public uint Category;

    /// <summary>The categories the tiles collide with (bit flags). All by default.</summary>
    public uint Mask;

    /// <summary>Default settings: friction 0.6, category 1, all categories in the mask.</summary>
    public TileCollider2D()
    {
        Friction = 0.6f;
        Category = 1;
        Mask = uint.MaxValue;
    }

    internal static readonly TileCollider2D Default = new();

    internal readonly bool SameAs(in TileCollider2D o) =>
        Friction.Equals(o.Friction) && Restitution.Equals(o.Restitution) && IsTrigger == o.IsTrigger
        && Category == o.Category && Mask == o.Mask;
}
