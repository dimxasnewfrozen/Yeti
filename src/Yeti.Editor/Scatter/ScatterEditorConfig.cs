using Yeti.Input;

namespace Yeti.Editor.Scatter;

/// <summary>
/// Options for the editor's scatter brush (<see cref="EditorConfig.Scatter"/>): its shortcuts, colours and stroke
/// spacing. The brush works on the selected entity with a <c>Yeti.Graphics.ScatterRenderer</c>; the shortcuts only act
/// while one is selected in the 3D edit view.
/// </summary>
public sealed class ScatterEditorConfig
{
    /// <summary>The paint brush. Default B.</summary>
    public EditorShortcut Paint { get; init; } = new(Key.B);

    /// <summary>The eraser. Default E (it replaces the rotate gizmo key while a scatter entity is selected).</summary>
    public EditorShortcut Erase { get; init; } = new(Key.E);

    /// <summary>Back to the select tool, giving the mouse back to selection and gizmos. Default Escape.</summary>
    public EditorShortcut Select { get; init; } = new(Key.Escape);

    /// <summary>Shrinks the brush by <see cref="RadiusStep"/>. Default [.</summary>
    public EditorShortcut Smaller { get; init; } = new(Key.LeftBracket);

    /// <summary>Grows the brush by <see cref="RadiusStep"/>. Default ].</summary>
    public EditorShortcut Larger { get; init; } = new(Key.RightBracket);

    /// <summary>How much <see cref="Smaller"/> and <see cref="Larger"/> scale the radius. Default 1.25.</summary>
    public float RadiusStep { get; init; } = 1.25f;

    /// <summary>A new dab is placed once the cursor has moved this fraction of the radius since the last. Default 0.35.</summary>
    public float DabSpacing { get; init; } = 0.35f;

    /// <summary>
    /// How high above the brush center the surface probe starts (meters), and so how tall a cliff the brush can paint
    /// over. Default 200.
    /// </summary>
    public float ProbeHeight { get; init; } = 200f;

    /// <summary>The radius (meters) of the small dabs "Fill the Terrain" covers the ground with. Default 9.</summary>
    public float FillDabRadius { get; init; } = 9f;

    /// <summary>How much of the "Keep off layer" may be painted (0 to 1) where something is still placed. Default 0.25.</summary>
    public float KeepOffWeight { get; init; } = 0.25f;

    /// <summary>How far a brush ray reaches from the camera, in meters. Default 2000.</summary>
    public float MaxRayDistance { get; init; } = 2000f;

    /// <summary>The paint brush outline. Default green.</summary>
    public Color PaintColor { get; init; } = new(90, 220, 120, 230);

    /// <summary>The eraser outline. Default red.</summary>
    public Color EraseColor { get; init; } = new(235, 66, 66, 230);
}
