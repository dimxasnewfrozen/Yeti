using System.Numerics;
using ImGuiNET;
using Yeti.Transforms;

namespace Yeti.Editor;

/// <summary>
/// The toolbar: menus, then the transform tools, Play and Step, and at the right the host's buttons and the scene. What
/// is used rarely is in the menus. When the window is too narrow for all of it, the menus and the extensions' buttons
/// fold into one menu, so nothing is cut off.
/// </summary>
internal sealed partial class EditorUi
{
    /// <summary>The Edit menu's shortcut texts, built once.</summary>
    private sealed class EditKeys(EditorKeys keys)
    {
        public readonly string Undo = keys.Undo.ToString(), Redo = keys.Redo.ToString(), Cut = keys.Cut.ToString(), Copy = keys.Copy.ToString(),
            Paste = keys.Paste.ToString(), Duplicate = keys.Duplicate.ToString(), Delete = keys.Delete.ToString(), GameView = keys.ToggleEditMode.ToString();
    }

    private const string FileMenu = "File", EditMenu = "Edit", ViewMenu = "View", WindowMenu = "Window";
    private readonly EditKeys _editKeys;
    private string _sceneLabel = "", _sceneLabelPath = "";
    private bool _sceneLabelDirty;
    private FittedText _statusText;

    private static string Tip(string what, EditorShortcut key) => key.Key == Input.Key.None ? what : $"{what} ({key})";

    // ---------------------------------------------------------------- the bar (shared with a host's own menus)

    /// <summary>
    /// Begins the toolbar (the main menu bar, at the theme's height). A host's layer that draws before the editor's puts its
    /// menus first, with <see cref="BeginBarMenu"/>. Pair with <see cref="EndBar"/> when it returns true.
    /// </summary>
    internal static bool BeginBar()
    {
        PushBarPadding();
        var open = ImGui.BeginMainMenuBar(); // the padding sets the bar's height, and centres the menus' names in it
        ImGui.PopStyleVar();
        return open;
    }

    /// <summary>Ends a <see cref="BeginBar"/> that returned true.</summary>
    internal static void EndBar() => ImGui.EndMainMenuBar();

    /// <summary>A menu in the bar; when it returns true, draw its items and call <c>ImGui.EndMenu</c>.</summary>
    internal static bool BeginBarMenu(string label)
    {
        PushBarPadding();
        var open = ImGui.BeginMenu(label);
        ImGui.PopStyleVar();
        return open;
    }

    private static void PushBarPadding() => ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,
        new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Floor((UiScaling.Px(EditorTheme.Current.BarHeight) - ImGui.GetFontSize()) * 0.5f)));

    // ---------------------------------------------------------------- layout

    private static float MenuWidth(string label) => ImGui.CalcTextSize(label).X + ImGui.GetStyle().ItemSpacing.X * 2f;

    private static float ButtonWidth(string label) => ImGui.CalcTextSize(label, true).X + ImGui.GetStyle().FramePadding.X * 2f;

    /// <summary>Starts a group of buttons at <paramref name="x"/>: its background, <paramref name="width"/> wide, and the cursor in it.</summary>
    private static void BeginGroup(float x, float width)
    {
        var theme = EditorTheme.Current;
        ImGui.SetCursorPos(new Vector2(x, ButtonY()));
        var at = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddRectFilled(at, at + new Vector2(width, UiScaling.Px(theme.BarButton)), ImGui.GetColorU32(theme.Field), ImGui.GetStyle().FrameRounding);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
    }

    private static void EndGroup() => ImGui.PopStyleVar();

    private static float ButtonY() => MathF.Floor(UiScaling.Px((EditorTheme.Current.BarHeight - EditorTheme.Current.BarButton) * 0.5f));

    /// <summary>An icon button of the bar. The bar puts widgets side by side, at its own height: each sets its row again.</summary>
    private static bool BarIcon(string label, string tooltip, bool on = false)
    {
        ImGui.SetCursorPosY(ButtonY());
        return Ui.IconButton(label, tooltip, on, EditorTheme.Current.BarButton);
    }

    private static bool BarButton(string label, string tooltip, bool on = false)
    {
        ImGui.SetCursorPosY(ButtonY());
        var clicked = Ui.FlatButton(label, on, height: EditorTheme.Current.BarButton);
        Ui.Tooltip(tooltip);
        return clicked;
    }

    private void DrawToolbar()
    {
        if (!BeginBar()) return;
        var theme = EditorTheme.Current;
        var icon = UiScaling.Px(theme.IconButton);
        var gap = UiScaling.Px(theme.Gap);
        var start = ImGui.GetCursorPosX(); // after a host's menus
        var width = ImGui.GetWindowWidth();

        // How much room everything takes, to decide whether the menus fold.
        var tools = icon * 3;
        var axes = ButtonWidth("World") + ButtonWidth("Centre");
        var steps = ButtonWidth(Icons.Down);
        var snap = icon + steps;
        var view = ButtonWidth("3D");
        var playText = !_state.IsPlaying ? PlayLabel : _state.Kept.Count > 0 ? StopKeepLabel : StopLabel;
        var play = ButtonWidth(playText);
        var run = play + icon * 2;
        var scene = SceneLabel();
        var sceneWidth = ButtonWidth(scene) + icon;
        var right = ExtensionButtonsWidth() + sceneWidth + gap;
        var fixedWidth = tools + axes + snap + view + run + gap * 7;
        var fold = start + MenusWidth() + fixedWidth + right > width;
        if (fold) right = sceneWidth + gap;

        if (!fold) DrawMenus();
        else if (BeginBarMenu(Icons.Menu + "##menus"))
        {
            DrawMenus();
            DrawExtensionButtonItems();
            ImGui.EndMenu();
        }

        var x = ImGui.GetCursorPosX() + gap;
        BeginGroup(x, tools);
        ModeButton(Icons.Move + "##move", GizmoMode.Move, _moveTip);
        ModeButton(Icons.Rotate + "##rotate", GizmoMode.Rotate, _rotateTip);
        ModeButton(Icons.Scale + "##scale", GizmoMode.Scale, _scaleTip);
        EndGroup();

        x += tools + gap;
        BeginGroup(x, axes);
        if (BarButton(_gizmo.Local ? "Local###axes" : "World###axes", "Gizmo axes: the active entity's own (Local) or the world's.")) _gizmo.Local = !_gizmo.Local;
        ImGui.SetCursorPosX(x + ButtonWidth("World"));
        if (BarButton(_grid.PivotCenter ? "Centre###pivot" : "Active###pivot", "Gizmo pivot: the selection's centre, or the active entity's origin."))
            _grid.PivotCenter = !_grid.PivotCenter;
        EndGroup();

        x += axes + gap;
        BeginGroup(x, snap);
        if (BarIcon(Icons.Snap + "##snap", "Snap: positions, rotations and scales land on multiples of their steps.\nHold Ctrl while dragging a gizmo (or placing) to invert it.", _grid.Snap))
            _grid.Snap = !_grid.Snap;
        if (BarButton(Icons.Down + "##steps", "Snap steps")) ImGui.OpenPopup("##snap-steps");
        EndGroup();
        DrawSteps();

        x += snap + gap;
        BeginGroup(x, view);
        if (BarButton(_camera.Is3D ? "3D###dimension" : "2D###dimension", _cameraTip)) _camera.Toggle();
        EndGroup();

        // Play in the middle of the window, or right after the tools where they reach that far.
        x = MathF.Floor(Math.Clamp((width - run) * 0.5f, x + view + gap, MathF.Max(x + view + gap, width - right - run - gap)));
        DrawPlay(x, run, playText);
        DrawStatus(x + run + gap, width - right - gap);

        x = width - right;
        if (!fold && _extensions.ToolbarButtons.Count > 0)
        {
            var buttons = ExtensionButtonsWidth() - gap;
            BeginGroup(x, buttons);
            DrawExtensionButtons();
            EndGroup();
            x += buttons + gap;
        }
        BeginGroup(x, sceneWidth);
        if (BarButton(scene, _state.IsDirty ? "The open scene: it has unsaved changes. Click to open another." : "The open scene. Click to open another."))
            ImGui.OpenPopup("##scene-path");
        if (BarIcon(_state.IsDirty ? Icons.Save + "*###save" : Icons.Save + "###save", _saveTip, _state.IsDirty)) Save();
        EndGroup();
        DrawScenePath();
        EndBar();
    }

    /// <summary>The open scene's file name, with a star while it has unsaved changes; rebuilt when either changes.</summary>
    private string SceneLabel()
    {
        var (path, dirty) = (_state.ScenePath, _state.IsDirty);
        if (_sceneLabel.Length > 0 && ReferenceEquals(path, _sceneLabelPath) && dirty == _sceneLabelDirty) return _sceneLabel;
        (_sceneLabelPath, _sceneLabelDirty) = (path, dirty);
        var name = AssetBrowser.ShortNameOf(path[(path.Replace('\\', '/').LastIndexOf('/') + 1)..]);
        if (name.Length > 24) name = name[..23] + "…";
        return _sceneLabel = $"{Icons.Scene} {name}{(dirty ? "*" : "")}###scene";
    }

    // ---------------------------------------------------------------- play and status

    private const string PlayLabel = Icons.Play + " Play###play", StopLabel = Icons.Stop + " Stop###play", StopKeepLabel = Icons.Stop + " Stop (keep)###play";

    private void DrawPlay(float x, float width, string label)
    {
        var theme = EditorTheme.Current;
        var time = _app.Time;
        var blocked = _state.PlayBlockedReason;
        var why = blocked ?? _state.PlayWaitReason; // networked, or a scene switch in flight in edit mode
        BeginGroup(x, width);
        ImGui.BeginDisabled(why != null);
        if (Ui.FilledButton(label, _state.IsPlaying ? theme.StopFill : theme.AccentFill, height: theme.BarButton))
        {
            if (_state.IsPlaying) _state.Stop();
            else _state.Play();
        }
        ImGui.EndDisabled();
        if (why != null) Ui.Tooltip(why);
        else if (!_state.IsPlaying) Ui.Tooltip("Play: run the game from the edited world");
        else if (_state.Kept.Count == 0) Ui.Tooltip("Stop: go back to the edited world");
        else if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
            ImGui.SetTooltip($"Stop restores the edited world, then re-applies {_state.Kept.Count} kept item(s) as one undoable step (listed in the Inspector).");

        // Before Play there is nothing to pause or resume: Play is the way to run (and the only way Stop can return).
        ImGui.BeginDisabled(!_state.IsPlaying && blocked == null);
        if (BarIcon(time.Paused && (_state.IsPlaying || blocked != null) ? Icons.Play + "###pause" : Icons.Pause + "###pause", time.Paused ? "Resume" : "Pause"))
            _state.SetPausedByEditor(!time.Paused);
        ImGui.EndDisabled();
        ImGui.BeginDisabled(!time.Paused);
        if (BarIcon(Icons.Step + "##step", "Step: run one fixed step while paused"))
        {
            _state.TakeSnapshot(); // Step before Play snapshots first, so Stop can still restore the edited world
            time.StepOnce();
        }
        ImGui.EndDisabled();
        EndGroup();
    }

    /// <summary>What the game is doing, and the last action's message, between Play and the right-hand group.</summary>
    private void DrawStatus(float left, float right)
    {
        ImGui.SetCursorPos(new Vector2(left, 0)); // the bar centres plain text itself, as it does the menus
        var state = _state.NetworkRole != null && _state.PlayBlockedReason != null ? "networked (inspect only)"
            : !_state.IsPlaying ? "" : _app.Time.Paused ? "paused" : "playing";
        if (state.Length > 0 && left + ImGui.CalcTextSize(state).X < right)
        {
            Ui.Colored(EditorTheme.Current.Warning, state);
            if (_state.NetworkRole is { } role && ImGui.IsItemHovered()) ImGui.SetTooltip(role);
        }
        var room = right - ImGui.GetCursorPosX();
        if (_context.Status.Length == 0 || room < UiScaling.Px(40)) return;
        Ui.Dim(_statusText.Get(_context.Status, room));
        Ui.Tooltip(_context.Status);
    }

    // ---------------------------------------------------------------- popups

    private void DrawSteps()
    {
        if (!ImGui.BeginPopup("##snap-steps")) return;
        var gui = _context.Gui;
        Step("2D step (px)", ref _grid.Step2D, 0.5f, 0.5f, 1024f);
        Step("3D step (m)", ref _grid.Step3D, 0.01f, 0.01f, 100f);
        Step("Angle (deg)", ref _grid.AngleDegrees, 0.5f, 0.5f, 180f);
        Step("Scale step", ref _grid.ScaleStep, 0.01f, 0.01f, 10f);
        ImGui.EndPopup();

        // A plain field: how full a step's range is says nothing.
        static void Step(string label, ref float value, float speed, float min, float max)
        {
            ImGui.SetNextItemWidth(UiScaling.Px(90));
            var edited = value;
            if (Ui.Number(label, ref edited, speed)) value = Math.Clamp(edited, min, max);
        }
    }

    /// <summary>The path of the scene to open (or save to), under the scene's button.</summary>
    private void DrawScenePath()
    {
        if (!ImGui.BeginPopup("##scene-path")) return;
        Ui.Dim("Scene, relative to the asset folder");
        ImGui.SetNextItemWidth(UiScaling.Px(280));
        var path = _state.ScenePath;
        if (ImGui.InputText("##scene", ref path, 260)) _state.ScenePath = path;
        ImGui.SameLine();
        if (ImGui.Button("Open"))
        {
            var target = _state.ScenePath;
            ImGui.CloseCurrentPopup();
            _state.ConfirmUnsaved("open " + target, () => OpenScene(target));
        }
        ImGui.SameLine();
        if (ImGui.Button(_state.IsDirty ? "Save*###save" : "Save###save"))
        {
            ImGui.CloseCurrentPopup();
            Save();
        }
        Ui.Tooltip(_saveTip);
        ImGui.EndPopup();
    }

    private void ModeButton(string label, GizmoMode mode, string tooltip)
    {
        if (BarIcon(label, tooltip, _gizmo.Mode == mode)) _gizmo.Mode = mode;
    }

    // ---------------------------------------------------------------- menus

    /// <summary>The width of the editor's and the extensions' menus in the bar.</summary>
    private float MenusWidth()
    {
        var width = (_showFileMenu ? MenuWidth(FileMenu) : 0f) + MenuWidth(EditMenu) + MenuWidth(ViewMenu) + MenuWidth(WindowMenu);
        var items = _extensions.MenuItems;
        for (var i = 0; i < items.Count; i++)
            if (!IsBuiltInMenu(items[i].Path[0]) && IsFirstOf(i, 1)) width += MenuWidth(items[i].Path[0]);
        return width;
    }

    private bool IsBuiltInMenu(string name) => name is EditMenu or ViewMenu or WindowMenu || (_showFileMenu && name == FileMenu);

    /// <summary>File, Edit, View and Window, then the extensions' menus. In the bar, or inside the folded menu.</summary>
    private void DrawMenus()
    {
        if (_showFileMenu && BeginBarMenu(FileMenu))
        {
            DrawSceneFileMenuItems();
            DrawExtensionItems(FileMenu);
            ImGui.EndMenu();
        }
        if (BeginBarMenu(EditMenu)) DrawEditMenu();
        if (BeginBarMenu(ViewMenu)) DrawViewMenu();
        if (BeginBarMenu(WindowMenu))
        {
            var panels = _extensions.Panels;
            for (var i = 0; i < panels.Count; i++)
            {
                var p = panels[i];
                if (ImGui.MenuItem(p.Panel.Title, "", p.Open)) p.Open = !p.Open;
            }
            DrawExtensionItems(WindowMenu);
            ImGui.EndMenu();
        }
        DrawMenuLevel(null, 0);
    }

    private void DrawEditMenu()
    {
        if (ImGui.MenuItem("Undo", _editKeys.Undo, false, _undo.CanUndo)) Undo();
        if (ImGui.MenuItem("Redo", _editKeys.Redo, false, _undo.CanRedo)) Redo();
        ImGui.Separator();
        var any = _state.Selection.Count > 0;
        if (ImGui.MenuItem("Cut", _editKeys.Cut, false, any)) Cut();
        if (ImGui.MenuItem("Copy", _editKeys.Copy, false, any)) Copy();
        if (ImGui.MenuItem("Paste", _editKeys.Paste)) Paste(atCursor: false);
        if (ImGui.MenuItem("Duplicate", _editKeys.Duplicate, false, any)) _hierarchy.DuplicateSelected();
        if (ImGui.MenuItem("Delete", _editKeys.Delete, false, any)) _hierarchy.DeleteSelected();
        ImGui.Separator();
        DrawAlignMenu();
        if (ImGui.MenuItem("Align With View", "", false, CanAlignWithView)) AlignWithView();
        Ui.Tooltip("Moves and turns the selected object, such as the game's camera, to look where you are looking now");
        DrawExtensionItems(EditMenu);
        ImGui.EndMenu();
    }

    private bool CanAlignWithView => _camera.Is3D && _state.Selected is { IsAlive: true } entity && entity.Has<Transform3D>() && !_context.IsReadOnly(entity);

    /// <summary>Puts the selected object where the 3D view is, looking the same way; it keeps its scale. One undo step.</summary>
    internal void AlignWithView()
    {
        if (!CanAlignWithView) return;
        var entity = _state.Selected;
        var transform = entity.Get<Transform3D>();
        var parent = entity.Parent.IsAlive ? entity.Parent.ComputeWorldMatrix() : Matrix4x4.Identity;
        if (!Matrix4x4.Invert(parent, out var inverse) || !Matrix4x4.Decompose(_camera.Placement3D * inverse, out _, out transform.Rotation, out transform.Position)) return;
        _context.SetComponent(entity, transform);
    }

    /// <summary>What the view shows, the game view, and the editor UI zoom.</summary>
    private void DrawViewMenu()
    {
        ImGui.MenuItem("Grid", "", ref _grid.Show);
        ImGui.MenuItem("Hide HUD", "", ref _hideScreenDraw);
        Ui.Tooltip("Hide the game's Draw.Screen drawing in the edit view.\nGame UI canvases stay visible: click them to select, drag to move, handles to resize.");
        if (ImGui.MenuItem("Camera's Look", "", _camera.ShowsGameLook)) _camera.ShowsGameLook = !_camera.ShowsGameLook;
        Ui.Tooltip("Shows the sky and post-processing of the game's camera in the 3D view");
        ImGui.MenuItem("Moving Effects", "", ref _playEffects);
        Ui.Tooltip("Lets particles such as fire and smoke move while you edit");
        if ((_state.Joints != null || _state.Controllers != null) && ImGui.BeginMenu("Physics"))
        {
            var joints = _state.ShowJoints;
            if (_state.Joints != null && ImGui.MenuItem("Joints", "", ref joints)) _state.ShowJoints = joints;
            var controllers = _state.ShowControllers;
            if (_state.Controllers != null && ImGui.MenuItem("Controllers", "", ref controllers)) _state.ShowControllers = controllers;
            ImGui.EndMenu();
        }
        if (_state.Navigation is { } nav)
        {
            var show = nav.Show;
            if (ImGui.MenuItem("Navigation", "", ref show)) nav.Show = show;
        }
        DrawExtensionItems(ViewMenu);
        ImGui.Separator();
        if (ImGui.MenuItem("Game View", _editKeys.GameView, false, _keys.ToggleEditMode.Key != Yeti.Input.Key.None)) _state.EditMode = false;
        ImGui.Separator();
        var zoom = _prefs.UiZoom;
        if (ImGui.MenuItem("Zoom In", _zoomInKeys, false, zoom < EditorPreferences.MaxZoom)) SetZoom(zoom + EditorPreferences.ZoomStep);
        if (ImGui.MenuItem("Zoom Out", _zoomOutKeys, false, zoom > EditorPreferences.MinZoom)) SetZoom(zoom - EditorPreferences.ZoomStep);
        if (ImGui.MenuItem("Reset Zoom", _zoomResetKeys, false, zoom != 1f)) SetZoom(1f);
        if (_zoomLabelScale != UiScaling.Current) // rebuilt only when the scale changes
        {
            _zoomLabelScale = UiScaling.Current;
            _zoomLabel = $"Zoom {zoom * 100:0}%  (UI scale {UiScaling.Current * 100:0}%)";
        }
        Ui.Dim(_zoomLabel);
        ImGui.EndMenu();
    }

    /// <summary>Align and distribute for a multi-selection, each one undo step.</summary>
    private void DrawAlignMenu()
    {
        if (!ImGui.BeginMenu("Align", _state.Selection.Count >= 2)) return;
        var is3D = _camera.Is3D;
        if (!is3D)
        {
            // "Top" is the smaller y when +y points down the screen.
            AlignItem("Left", 0, AlignTo.Min);
            AlignItem("Centre", 0, AlignTo.Center);
            AlignItem("Right", 0, AlignTo.Max);
            ImGui.Separator();
            AlignItem("Top", 1, _yDown ? AlignTo.Min : AlignTo.Max);
            AlignItem("Middle", 1, AlignTo.Center);
            AlignItem("Bottom", 1, _yDown ? AlignTo.Max : AlignTo.Min);
            ImGui.Separator();
            DistributeItem("Distribute horizontally", 0);
            DistributeItem("Distribute vertically", 1);
        }
        else
        {
            for (var axis = 0; axis < 3; axis++)
            {
                var name = AxisNames[axis];
                AlignItem($"{name} min", axis, AlignTo.Min);
                AlignItem($"{name} centre", axis, AlignTo.Center);
                AlignItem($"{name} max", axis, AlignTo.Max);
                ImGui.Separator();
            }
            for (var axis = 0; axis < 3; axis++) DistributeItem($"Distribute along {AxisNames[axis]}", axis);
        }
        ImGui.EndMenu();

        void AlignItem(string label, int axis, AlignTo edge)
        {
            if (ImGui.MenuItem(label)) _context.Status = _aligner.Align(axis, edge, is3D) ? $"Aligned {label}" : "Select 2 or more entities with transforms";
        }

        void DistributeItem(string label, int axis)
        {
            if (ImGui.MenuItem(label, "", false, _state.Selection.Count >= 3))
                _context.Status = _aligner.Distribute(axis, is3D) ? "Distributed" : "Select 3 or more entities with transforms";
        }
    }

    private static readonly string[] AxisNames = ["X", "Y", "Z"];

    // ---------------------------------------------------------------- extensions

    /// <summary>The extensions' items for one of the editor's own menus ("View/...").</summary>
    private void DrawExtensionItems(string menu)
    {
        var items = _extensions.MenuItems;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Path[0] != menu) continue;
            DrawMenuLevel(items[i], 1);
            return;
        }
    }

    /// <summary>
    /// The items and submenus whose path starts with <paramref name="owner"/>'s first <paramref name="depth"/> parts. At
    /// the top (no owner), the menus that aren't the editor's own.
    /// </summary>
    private void DrawMenuLevel(EditorExtensions.MenuEntry? owner, int depth)
    {
        var items = _extensions.MenuItems;
        for (var i = 0; i < items.Count; i++)
        {
            var e = items[i];
            if (owner != null ? !SamePrefix(e, owner, depth) : IsBuiltInMenu(e.Path[0])) continue;
            if (e.Path.Length == depth + 1)
            {
                var enabled = e.Enabled == null || e.Enabled(_context);
                if (ImGui.MenuItem(e.Path[depth], e.ShortcutText, false, enabled)) e.OnClick(_context);
                if (e.Tooltip != null) Ui.Tooltip(e.Tooltip);
                continue;
            }
            // A (sub)menu opens once, at its first item, and holds every item that shares its path.
            if (!IsFirstOf(i, depth + 1) || !(depth == 0 ? BeginBarMenu(e.Path[0]) : ImGui.BeginMenu(e.Path[depth]))) continue;
            DrawMenuLevel(e, depth + 1);
            ImGui.EndMenu();
        }
    }

    /// <summary>Whether item <paramref name="index"/> is the first under the menu its first <paramref name="depth"/> path parts name.</summary>
    private bool IsFirstOf(int index, int depth)
    {
        var items = _extensions.MenuItems;
        for (var j = 0; j < index; j++)
            if (items[j].Path.Length > depth && SamePrefix(items[j], items[index], depth)) return false;
        return true;
    }

    /// <summary>Whether the first <paramref name="count"/> path parts of <paramref name="a"/> and <paramref name="b"/> match.</summary>
    private static bool SamePrefix(EditorExtensions.MenuEntry a, EditorExtensions.MenuEntry b, int count)
    {
        if (a.Path.Length < count || b.Path.Length < count) return false;
        for (var k = 0; k < count; k++)
            if (a.Path[k] != b.Path[k]) return false;
        return true;
    }

    /// <summary>The width of the buttons added with <see cref="EditorExtensions.AddToolbarButton"/> and the gap after them.</summary>
    private float ExtensionButtonsWidth()
    {
        var buttons = _extensions.ToolbarButtons;
        if (buttons.Count == 0) return 0f;
        var width = UiScaling.Px(EditorTheme.Current.Gap);
        for (var i = 0; i < buttons.Count; i++) width += ButtonWidth(buttons[i].Label);
        return width;
    }

    private void DrawExtensionButtons()
    {
        var buttons = _extensions.ToolbarButtons;
        for (var i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            if (BarButton(b.Label, b.Tooltip ?? "", b.IsOn != null && b.IsOn(_context))) b.OnClick(_context);
        }
    }

    /// <summary>The extensions' buttons as items of the folded menu.</summary>
    private void DrawExtensionButtonItems()
    {
        var buttons = _extensions.ToolbarButtons;
        if (buttons.Count > 0) ImGui.Separator();
        for (var i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            if (ImGui.MenuItem(b.Name, "", b.IsOn != null && b.IsOn(_context))) b.OnClick(_context);
            if (b.Tooltip != null) Ui.Tooltip(b.Tooltip);
        }
    }
}
