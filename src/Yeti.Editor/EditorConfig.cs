using ImGuiNET;
using Yeti.Input;

namespace Yeti.Editor;

/// <summary>Options for <see cref="EditorPlugin"/>. Every value has a default; set only what your game needs to change.</summary>
public sealed class EditorConfig
{
    /// <summary>Open in edit mode (paused, editor panels shown) instead of the game view. The <c>--editor</c> command-line flag does the same.</summary>
    public bool StartInEditMode { get; init; }

    /// <summary>
    /// The scene path the toolbar's scene button starts with, relative to <see cref="Assets.AssetServer.Root"/>.
    /// Default <c>editor.scene.json</c>.
    /// </summary>
    public string ScenePath { get; init; } = "editor.scene.json";

    /// <summary>
    /// The 2D grid step and position snap, in world units (pixels). Default 8. Snapping is absolute: positions
    /// land on multiples of the step. The arrow next to the toolbar's snap button changes it at runtime.
    /// </summary>
    public float SnapMove2D { get; init; } = 8f;

    /// <summary>The 3D grid step and position snap, in world units. Default 0.25.</summary>
    public float SnapMove3D { get; init; } = 0.25f;

    /// <summary>Rotation snap, in degrees: rotations land on multiples of it. Default 15.</summary>
    public float SnapAngleDegrees { get; init; } = 15f;

    /// <summary>Scale snap: scales land on multiples of it. Default 0.1.</summary>
    public float SnapScale { get; init; } = 0.1f;

    /// <summary>Whether the edit view starts with the grid shown (View &gt; Grid). Default true.</summary>
    public bool ShowGrid { get; init; } = true;

    /// <summary>
    /// Whether snapping starts on (toolbar toggle). Default false. Holding Ctrl while dragging a gizmo or placing a
    /// prefab inverts it for that drag.
    /// </summary>
    public bool Snap { get; init; }

    /// <summary>The 2D grid draws a brighter major line every this many steps. Default 8.</summary>
    public int GridMajorEvery2D { get; init; } = 8;

    /// <summary>
    /// The 3D ground grid is a disc around the editor camera's target, of this many times the camera's distance to it.
    /// Default 2.
    /// </summary>
    public float GridRadius3D { get; init; } = 2f;

    /// <summary>
    /// Whether the gizmo pivot starts at the selection's centre (true) or the active entity's origin (false, toolbar
    /// toggle). Default true.
    /// </summary>
    public bool PivotAtCenter { get; init; } = true;

    /// <summary>Whether the gizmo starts with the active entity's own axes (true) or the world's. Default false.</summary>
    public bool GizmoLocalAxes { get; init; }

    /// <summary>The gizmo's axis length on screen, in pixels at 100% UI scale (see <see cref="UiScale"/>). Default 90.</summary>
    public float GizmoSize { get; init; } = 90f;

    /// <summary>
    /// Whether the game's immediate <c>Draw.Screen</c> drawing (HUD text) starts hidden in the edit view (View &gt;
    /// Hide HUD). Game UI canvases stay visible either way. Default true.
    /// </summary>
    public bool HideScreenDrawWhileEditing { get; init; } = true;

    /// <summary>How many edits the undo history keeps; older ones are dropped. Default 256.</summary>
    public int UndoLimit { get; init; } = 256;

    /// <summary>The largest clipboard text paste accepts, in UTF-8 bytes. Default 4 MiB.</summary>
    public int ClipboardMaxBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>The most entities one paste instantiates. Default 20 000.</summary>
    public int ClipboardMaxEntities { get; init; } = 20_000;

    /// <summary>
    /// The 3D editor camera's vertical field of view in degrees, used until it takes the game camera's own. Default 60.
    /// </summary>
    public float Camera3DFieldOfView { get; init; } = 60f;

    /// <summary>The 3D editor camera's near clip distance. Default 0.05.</summary>
    public float Camera3DNear { get; init; } = 0.05f;

    /// <summary>The 3D editor camera's far clip distance. Default 2000.</summary>
    public float Camera3DFar { get; init; } = 2000f;

    /// <summary>
    /// Whether the 3D edit view starts with the sky and post-processing of the game's camera, so that a level looks as it will in the
    /// game (View &gt; Camera's Look switches it). Default true.
    /// </summary>
    public bool ShowCameraLook { get; init; } = true;

    /// <summary>Whether the 3D view is kept above the ground of terrains. Default true.</summary>
    public bool Camera3DStaysAboveTerrain { get; init; } = true;

    /// <summary>Whether the wheel zooms the 3D view towards the surface under the cursor; off, always towards what the view turns around. Default true.</summary>
    public bool Camera3DZoomsToCursor { get; init; } = true;

    /// <summary>
    /// The editor's UI scale, multiplied by the display's content scale and <see cref="DebugOverlayConfig.UiScale"/>,
    /// and by the user's zoom (View menu, <see cref="EditorKeys.ZoomIn"/>/<see cref="EditorKeys.ZoomOut"/>, 0.5–3).
    /// It sizes the panels' text and widgets and the viewport's gizmos, handles, pick radii and grid lines. Default 1.
    /// </summary>
    public float UiScale { get; init; } = 1f;

    /// <summary>
    /// Where the editor's own preferences (the UI zoom) are saved, relative to the working directory, like
    /// <see cref="DebugOverlayConfig.LayoutFile"/>; null to not save them. Default <c>yeti-editor.json</c>. Never in game
    /// saves.
    /// </summary>
    public string? PreferencesFile { get; init; } = "yeti-editor.json";

    /// <summary>
    /// Whether a scene dragged from the asset browser into the view is placed as a <b>linked</b> instance (true: it
    /// follows its source file) or as a flat copy of its entities (false). Holding Alt while dropping places the
    /// other kind. Default true.
    /// </summary>
    public bool PlaceLinkedByDefault { get; init; } = true;

    /// <summary>
    /// Whether opening another scene, switching projects or reloading with unsaved changes asks Save / Don't Save /
    /// Cancel first. Default true.
    /// </summary>
    public bool ConfirmUnsavedChanges { get; init; } = true;

    /// <summary>
    /// Whether the toolbar shows the editor's File menu: New Scene, Save Scene (<see cref="EditorKeys.SaveScene"/>) and
    /// Save Scene As. Default true. A host with its own File menu (YetiEditor) turns it off and offers the same commands
    /// there.
    /// </summary>
    public bool ShowFileMenu { get; init; } = true;

    /// <summary>How many recently added component, tag and script types the Add menus list at the top. 0 hides the list. Default 6.</summary>
    public int RecentTypeCount { get; init; } = 6;

    /// <summary>
    /// The edge of the asset preview in the inspector (texture thumbnails, the model turntable's render target), in
    /// pixels at 100% UI scale. Default 192.
    /// </summary>
    public int AssetPreviewSize { get; init; } = 192;

    /// <summary>How many lines of a text or JSON file the asset preview shows. Default 24.</summary>
    public int AssetPreviewTextLines { get; init; } = 24;

    /// <summary>The model preview's turntable speed, in degrees per second (0 holds it still). Default 30.</summary>
    public float AssetPreviewTurntableSpeed { get; init; } = 30f;

    /// <summary>The editor's keyboard shortcuts.</summary>
    public EditorKeys Keys { get; init; } = new();

    /// <summary>The tile map editor's shortcuts and options (painting <c>TileMap2D</c> layers).</summary>
    public TileEditorConfig Tiles { get; init; } = new();

    /// <summary>The terrain tools' shortcuts, brush rates and colours, and the defaults for new terrains.</summary>
    public TerrainEditorConfig Terrain { get; init; } = new();
    /// <summary>The scatter brush's shortcuts and options (painting a <c>ScatterRenderer</c>'s instances).</summary>
    public Scatter.ScatterEditorConfig Scatter { get; init; } = new();

    /// <summary>The colours of the editor's viewport drawing (selection, gizmos, grid, background).</summary>
    public EditorColors Colors { get; init; } = new();

    /// <summary>
    /// The options for the <see cref="DebugOverlayPlugin"/> that <see cref="EditorPlugin"/> adds. Ignored if the game
    /// added its own <see cref="DebugOverlayPlugin"/> first (that one's options apply).
    /// </summary>
    public DebugOverlayConfig Overlay { get; init; } = new();
}

/// <summary>
/// A key with modifiers, such as Ctrl+Z. The modifiers must match exactly: <c>W</c> doesn't fire while Ctrl is held.
/// <see cref="None"/> (the default value) is a shortcut that never fires.
/// </summary>
/// <param name="Key">The key.</param>
/// <param name="Ctrl">Whether Ctrl must be held.</param>
/// <param name="Shift">Whether Shift must be held.</param>
/// <param name="Alt">Whether Alt must be held.</param>
public readonly record struct EditorShortcut(Key Key, bool Ctrl = false, bool Shift = false, bool Alt = false)
{
    /// <summary>A shortcut that never fires (turns a binding off).</summary>
    public static EditorShortcut None => default;

    /// <summary>The key with Ctrl.</summary>
    public static EditorShortcut WithCtrl(Key key) => new(key, Ctrl: true);

    /// <summary>The shortcut as text, such as "Ctrl+Shift+Z", or "" for <see cref="None"/>.</summary>
    public override string ToString() => Key == Key.None ? ""
        : (Ctrl ? "Ctrl+" : "") + (Shift ? "Shift+" : "") + (Alt ? "Alt+" : "") + Key;

    /// <summary>Whether it was pressed this frame with exactly its modifiers, without key repeat (the viewport tools' keys).</summary>
    internal bool PressedOnce()
    {
        if (Key == Key.None) return false;
        var io = ImGui.GetIO();
        return io.KeyCtrl == Ctrl && io.KeyShift == Shift && io.KeyAlt == Alt && ImGui.IsKeyPressed(ImGuiPlatform.ToImGuiKey(Key), false);
    }
}

/// <summary>The editor's keyboard shortcuts (<see cref="EditorConfig.Keys"/>). Set one to <see cref="EditorShortcut.None"/> to turn it off.</summary>
public sealed class EditorKeys
{
    /// <summary>Switches between edit mode and the game view. Default F2.</summary>
    public EditorShortcut ToggleEditMode { get; init; } = new(Key.F2);

    /// <summary>The move gizmo. Default W.</summary>
    public EditorShortcut MoveTool { get; init; } = new(Key.W);

    /// <summary>The rotate gizmo. Default E.</summary>
    public EditorShortcut RotateTool { get; init; } = new(Key.E);

    /// <summary>The scale gizmo. Default R.</summary>
    public EditorShortcut ScaleTool { get; init; } = new(Key.R);

    /// <summary>Centres the editor camera on the active entity. Default F.</summary>
    public EditorShortcut FrameSelection { get; init; } = new(Key.F);

    /// <summary>Puts the selected objects on the ground under them (Edit &gt; Drop to Ground). Default End.</summary>
    public EditorShortcut DropToGround { get; init; } = new(Key.End);

    /// <summary>Undo. Default Ctrl+Z.</summary>
    public EditorShortcut Undo { get; init; } = EditorShortcut.WithCtrl(Key.Z);

    /// <summary>Redo. Default Ctrl+Y.</summary>
    public EditorShortcut Redo { get; init; } = EditorShortcut.WithCtrl(Key.Y);

    /// <summary>A second redo binding. Default Ctrl+Shift+Z.</summary>
    public EditorShortcut RedoAlternate { get; init; } = new(Key.Z, Ctrl: true, Shift: true);

    /// <summary>Duplicates the selection. Default Ctrl+D.</summary>
    public EditorShortcut Duplicate { get; init; } = EditorShortcut.WithCtrl(Key.D);

    /// <summary>Copies the selection to the system clipboard as scene JSON. Default Ctrl+C.</summary>
    public EditorShortcut Copy { get; init; } = EditorShortcut.WithCtrl(Key.C);

    /// <summary>Copies, then deletes the selection. Default Ctrl+X.</summary>
    public EditorShortcut Cut { get; init; } = EditorShortcut.WithCtrl(Key.X);

    /// <summary>Pastes, offset from the originals by one grid step. Default Ctrl+V.</summary>
    public EditorShortcut Paste { get; init; } = EditorShortcut.WithCtrl(Key.V);

    /// <summary>Pastes centred on the cursor (edit view only). Default Ctrl+Shift+V.</summary>
    public EditorShortcut PasteAtCursor { get; init; } = new(Key.V, Ctrl: true, Shift: true);

    /// <summary>Deletes the selection. Default Delete.</summary>
    public EditorShortcut Delete { get; init; } = new(Key.Delete);

    /// <summary>Makes the editor UI larger (<see cref="EditorConfig.UiScale"/> zoom). Default Ctrl+=.</summary>
    public EditorShortcut ZoomIn { get; init; } = EditorShortcut.WithCtrl(Key.Equal);

    /// <summary>Makes the editor UI smaller. Default Ctrl+-.</summary>
    public EditorShortcut ZoomOut { get; init; } = EditorShortcut.WithCtrl(Key.Minus);

    /// <summary>Resets the editor UI zoom to 100%. Default Ctrl+0.</summary>
    public EditorShortcut ZoomReset { get; init; } = EditorShortcut.WithCtrl(Key.Zero);

    /// <summary>Saves the open scene (File &gt; Save Scene). Default Ctrl+S.</summary>
    public EditorShortcut SaveScene { get; init; } = EditorShortcut.WithCtrl(Key.S);

    /// <summary>
    /// YetiEditor's Rebuild &amp; Reload (build the game code and reload it). Default Ctrl+R. The in-game editor has no
    /// such command and ignores it.
    /// </summary>
    public EditorShortcut RebuildAndReload { get; init; } = EditorShortcut.WithCtrl(Key.R);
}

/// <summary>The colours of the editor's viewport drawing (<see cref="EditorConfig.Colors"/>).</summary>
public sealed class EditorColors
{
    /// <summary>The active entity's outline. Default amber.</summary>
    public Color ActiveSelection { get; init; } = new(255, 217, 51, 242);

    /// <summary>The other selected entities' outlines, and selected UI rects. Default orange.</summary>
    public Color Selection { get; init; } = new(255, 153, 38, 191);

    /// <summary>The box-select rectangle's fill. Default translucent blue.</summary>
    public Color BoxSelectFill { get; init; } = new(89, 153, 255, 31);

    /// <summary>The box-select rectangle's outline. Default blue.</summary>
    public Color BoxSelectOutline { get; init; } = new(89, 153, 255, 204);

    /// <summary>The X axis: gizmo handle and grid axis line. Default red.</summary>
    public Color AxisX { get; init; } = new(235, 66, 66);

    /// <summary>The Y axis: gizmo handle and 2D grid axis line. Default green.</summary>
    public Color AxisY { get; init; } = new(92, 209, 77);

    /// <summary>The Z axis: gizmo handle and 3D grid axis line. Default blue.</summary>
    public Color AxisZ { get; init; } = new(77, 133, 242);

    /// <summary>A gizmo handle under the cursor or being dragged. Default amber.</summary>
    public Color GizmoHot { get; init; } = new(255, 217, 51);

    /// <summary>The grid's lines (their alpha fades with zoom). Default white.</summary>
    public Color GridLine { get; init; } = new(255, 255, 255);

    /// <summary>UI rect resize handles. Default blue.</summary>
    public Color Handle { get; init; } = new(64, 140, 255);

    /// <summary>Physics joints drawn by View &gt; Physics &gt; Joints. Default cyan.</summary>
    public Color Joint { get; init; } = new(64, 224, 255);

    /// <summary>Character controller shapes (selected, or all with View &gt; Physics &gt; Controllers). Default light green.</summary>
    public Color Controller { get; init; } = new(140, 255, 140);

    /// <summary>A character controller's <c>StepHeight</c> band. Default orange.</summary>
    public Color ControllerStep { get; init; } = new(255, 170, 60);

    /// <summary>A character controller's <c>SnapToGround</c> band. Default violet.</summary>
    public Color ControllerSnap { get; init; } = new(190, 120, 255);

    /// <summary>A character controller's ground normal at its ground point. Default yellow.</summary>
    public Color ControllerGround { get; init; } = new(255, 240, 80);

    /// <summary>The normals of a character controller's recent hits. Default red.</summary>
    public Color ControllerHit { get; init; } = new(255, 80, 80);

    /// <summary>The 2D edit view's background when the game's camera has no clear colour. Default dark slate.</summary>
    public Color Background2D { get; init; } = new(48, 52, 60);

    /// <summary>The 3D edit view's background when the game's camera has no clear colour. Default slate.</summary>
    public Color Background3D { get; init; } = new(60, 64, 72);
}

/// <summary>Options for <see cref="DebugOverlayPlugin"/>.</summary>
public sealed class DebugOverlayConfig
{
    /// <summary>Shows and hides the stats overlay. Default F1; <see cref="Key.None"/> turns the toggle off.</summary>
    public Key ToggleKey { get; init; } = Key.F1;

    /// <summary>Whether the stats overlay is visible at start. Default false: press <see cref="ToggleKey"/> to show it, or set this for a game that wants it up from the first frame.</summary>
    public bool StartVisible { get; init; } = false;

    /// <summary>
    /// The size of the overlay's (and the editor's) text and widgets, multiplied by the display's content scale
    /// (<c>Window.ContentScale</c>): at the default 1, a 150% display shows them 1.5 times as large. Fonts are rebuilt at
    /// the scaled size, so text stays sharp. Clamped to 0.25–8 overall.
    /// </summary>
    public float UiScale { get; init; } = 1f;

    /// <summary>The editor's dark theme (true), or Dear ImGui's own light colours. Default true.</summary>
    public bool DarkTheme { get; init; } = true;

    /// <summary>
    /// Where window positions and the dock layout are saved, relative to the working directory, or null to not save
    /// them. Default <c>imgui.ini</c>.
    /// </summary>
    public string? LayoutFile { get; init; } = "imgui.ini";
}
