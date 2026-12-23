using Yeti.Input;

namespace Yeti.Editor;

/// <summary>
/// Options for the editor's terrain tools (<see cref="EditorConfig.Terrain"/>): the brush shortcuts, rates and colours,
/// and the defaults for new terrains. The tools act on the selected entity with a <c>Yeti.Terrains.Terrain</c>; the
/// shortcuts only act while one is selected in the 3D edit view.
/// </summary>
public sealed class TerrainEditorConfig
{
    /// <summary>The raise brush. Default 1.</summary>
    public EditorShortcut Raise { get; init; } = new(Key.One);

    /// <summary>The lower brush. Default 2.</summary>
    public EditorShortcut Lower { get; init; } = new(Key.Two);

    /// <summary>The smooth brush. Default 3.</summary>
    public EditorShortcut Smooth { get; init; } = new(Key.Three);

    /// <summary>The flatten brush (towards the height where the stroke starts). Default 4.</summary>
    public EditorShortcut Flatten { get; init; } = new(Key.Four);

    /// <summary>The set-height brush (towards the panel's target height). Default 5.</summary>
    public EditorShortcut SetHeight { get; init; } = new(Key.Five);

    /// <summary>The paint brush (the panel's layer). Default 6.</summary>
    public EditorShortcut Paint { get; init; } = new(Key.Six);

    /// <summary>Back to the select tool, giving the mouse back to selection and gizmos. Default Escape.</summary>
    public EditorShortcut Select { get; init; } = new(Key.Escape);

    /// <summary>Shrinks the brush by <see cref="BrushResizeFactor"/>. Default [.</summary>
    public EditorShortcut SmallerBrush { get; init; } = new(Key.LeftBracket);

    /// <summary>Grows the brush by <see cref="BrushResizeFactor"/>. Default ].</summary>
    public EditorShortcut LargerBrush { get; init; } = new(Key.RightBracket);

    /// <summary>How much one press of the resize shortcuts changes the brush radius. Default 1.25.</summary>
    public float BrushResizeFactor { get; init; } = 1.25f;

    /// <summary>The brush radius the tools start with, in meters. Default 8.</summary>
    public float BrushRadius { get; init; } = 8f;

    /// <summary>The largest brush radius, in meters. Default 256.</summary>
    public float MaxBrushRadius { get; init; } = 256f;

    /// <summary>Meters per second the raise and lower brushes move the ground at full strength. Default 8.</summary>
    public float SculptSpeed { get; init; } = 8f;

    /// <summary>How fast smooth, flatten, set height and paint converge at full strength (per second; higher is faster). Default 4.</summary>
    public float BlendRate { get; init; } = 4f;

    /// <summary>How soft the edge of "Paint Everywhere" is at a slope limit, in degrees. Default 5.</summary>
    public float FillSlopeBlend { get; init; } = 5f;

    /// <summary>How soft the edge of "Paint Everywhere" is at a height limit, in meters; the edge also wavers by half of it. Default 8.</summary>
    public float FillHeightBlend { get; init; } = 8f;

    /// <summary>The size of a new terrain made by "Create Terrain", in meters. Default 256.</summary>
    public float DefaultSize { get; init; } = 256f;

    /// <summary>The samples per side of a new terrain (a multiple of the chunk size, plus one). Default 257.</summary>
    public int DefaultResolution { get; init; } = 257;

    /// <summary>The chunk size (cells) of a new terrain. Default 32.</summary>
    public int DefaultChunkSize { get; init; } = 32;

    /// <summary>The height range of a new terrain, in meters. Default 100.</summary>
    public float DefaultHeightScale { get; init; } = 100f;

    /// <summary>Where "Create Terrain" writes new terrain files, relative to the asset root. Default <c>terrains</c>.</summary>
    public string Folder { get; init; } = "terrains";

    /// <summary>The brush outline. Default amber.</summary>
    public Color Brush { get; init; } = new(255, 217, 51, 230);

    /// <summary>The brush's falloff ring (where the full effect ends). Default translucent amber.</summary>
    public Color BrushInner { get; init; } = new(255, 217, 51, 110);

    /// <summary>Segments of the brush circle. Default 48.</summary>
    public int BrushSegments { get; init; } = 48;
}
