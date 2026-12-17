using Yeti.Input;

namespace Yeti.Editor;

/// <summary>
/// Options for the editor's tile map tools (<see cref="EditorConfig.Tiles"/>): the brush shortcuts, the overlay's
/// colours and sizes, and the defaults for new maps. The tools work on the selected entity with a
/// <c>Yeti.Tilemaps.TileMap2D</c>; the shortcuts only act while one is selected in the edit view.
/// </summary>
public sealed class TileEditorConfig
{
    /// <summary>The paint brush (stamps the palette selection). Default B.</summary>
    public EditorShortcut Paint { get; init; } = new(Key.B);

    /// <summary>The eraser. Default E (it replaces the rotate gizmo key while a tile map is selected).</summary>
    public EditorShortcut Erase { get; init; } = new(Key.E);

    /// <summary>Rectangle fill (drag a rectangle). Default U.</summary>
    public EditorShortcut RectFill { get; init; } = new(Key.U);

    /// <summary>Flood fill (bucket). Default G.</summary>
    public EditorShortcut Fill { get; init; } = new(Key.G);

    /// <summary>The picker (eyedropper): click or drag over the map to take its tiles as the brush. Default I.</summary>
    public EditorShortcut Pick { get; init; } = new(Key.I);

    /// <summary>Back to the select tool, giving the mouse back to selection and gizmos. Default Escape.</summary>
    public EditorShortcut Select { get; init; } = new(Key.Escape);

    /// <summary>The tile size of a new tileset made by "Create Tile Map", in pixels. Default 16.</summary>
    public int DefaultTileSize { get; init; } = 16;

    /// <summary>The palette's starting zoom (image pixels to screen pixels, before UI scaling). Default 2.</summary>
    public float PaletteZoom { get; init; } = 2f;

    /// <summary>Grid lines are drawn only while a cell is at least this many screen pixels wide. Default 6.</summary>
    public float GridMinCellPixels { get; init; } = 6f;

    /// <summary>How many cells around the layer's bounds the grid overlay extends. Default 4.</summary>
    public int GridMargin { get; init; } = 4;

    /// <summary>The grid overlay's lines. Default translucent white.</summary>
    public Color GridLine { get; init; } = new(255, 255, 255, 40);

    /// <summary>The outline of the active layer's bounds. Default translucent white.</summary>
    public Color Bounds { get; init; } = new(255, 255, 255, 110);

    /// <summary>The brush footprint under the cursor. Default amber.</summary>
    public Color Hover { get; init; } = new(255, 217, 51, 220);

    /// <summary>The eraser footprint. Default red.</summary>
    public Color EraseHover { get; init; } = new(235, 66, 66, 220);

    /// <summary>Solid boxes, when the panel's "Show collision" is on. Default translucent red.</summary>
    public Color Collision { get; init; } = new(235, 66, 66, 70);

    /// <summary>The palette's selection rectangle. Default amber.</summary>
    public Color PaletteSelection { get; init; } = new(255, 217, 51, 255);
}
