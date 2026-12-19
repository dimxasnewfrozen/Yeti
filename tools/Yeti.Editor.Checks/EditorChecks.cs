using System.Numerics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Editor.Checks;

/// <summary>
/// The editor self-checks, moved out of the engine in M11. They drive the editor's internal tools directly (through
/// <c>InternalsVisibleTo</c>) from an <see cref="EditorExtensions.AddUpdate"/> hook, one step per frame, log what
/// happened, and exit the app. Each assertion logs <c>PASS</c> or <c>FAIL</c>; a failure sets the exit code to 1. See README.md.
/// </summary>
internal sealed partial class EditorChecks(App app, double? playtest, bool undotest, bool leveltest, bool m8test, bool reftest, double timeout = 120)
{
    private readonly App _app = app;
    private readonly ILogger _log = app.CreateLogger<EditorChecks>();
    private readonly List<Entity> _rootMost = [];
    private EditorUi _ui = null!;
    private int _testPhase;
    private double _testStart;
    private int _failures;
    private bool _finished;

    /// <summary>Logs one assertion (<c>&lt;Check&gt; check &lt;what&gt;: PASS|FAIL</c>) and counts a failure.</summary>
    private void Check(string check, string what, bool ok, string? detail = null)
    {
        if (!ok) _failures++;
        if (ok) _log.LogInformation("{Check} check {What}: PASS", check, what);
        else _log.LogError("{Check} check {What}: FAIL{Detail}", check, what, detail == null ? "" : " (" + detail + ")");
    }

    /// <summary>Ends the run: logs <c>&lt;Check&gt; done: PASS|FAIL</c>, sets the exit code on a failure and exits the app.</summary>
    private void Finish(string check, string? note = null)
    {
        if (_finished) return;
        _finished = true;
        var pass = _failures == 0;
        if (pass) _log.LogInformation("{Check} done: PASS ({Failures} failed){Note}", check, _failures, note == null ? "" : "; " + note);
        else _log.LogError("{Check} done: FAIL ({Failures} failed){Note}", check, _failures, note == null ? "" : "; " + note);
        if (!pass) Environment.ExitCode = 1;
        _app.RequestExit();
    }

    /// <summary>A failure that ends the check at once.</summary>
    private void Fail(string check, string what)
    {
        Check(check, what, false);
        Finish(check);
    }

    private static bool Near(Vector3 a, Vector3 b, float tolerance = 1e-3f) => Vector3.DistanceSquared(a, b) <= tolerance * tolerance;

    /// <summary>A root entity's position (2D as x, y, 0), or null without a transform.</summary>
    private static Vector3? Pos(Entity e)
    {
        if (!e.IsAlive) return null;
        if (e.TryGet<Transform2D>(out var t2)) return new Vector3(t2.Position, 0);
        if (e.TryGet<Transform3D>(out var t3)) return t3.Position;
        return null;
    }

    private static bool SamePos(Vector3? a, Vector3? b) => a is { } x && b is { } y ? Near(x, y) : a == null && b == null;

    /// <summary>Whether <paramref name="value"/> is a whole multiple of <paramref name="step"/>.</summary>
    private static bool OnStep(float value, float step) =>
        step <= 0 || MathF.Abs(value / step - MathF.Round(value / step)) < 1e-3f;

    // The editor's tools, as the checks used them when they lived inside EditorUi.
    private EditorState _state => _ui.Context.State;
    private UndoStack _undo => _ui.History;
    private EditorCamera _camera => _ui.Camera;
    private GridSettings _grid => _ui.Grid;
    private Placement _placement => _ui.PlacementTool;
    private Gizmo _gizmo => _ui.GizmoTool;
    private SceneClipboard _clipboard => _ui.Clipboard;
    private Aligner _aligner => _ui.Aligner;
    private HierarchyPanel _hierarchy => _ui.Hierarchy;
    private UiLayoutTool _uiTool => _ui.UiTool;
    private SceneSettingsPanel _sceneSettings => _ui.SceneSettings;
    private Picking _picking => _ui.Picking;
    private EntityLabels _labels => _ui.Labels;

    /// <summary>Runs every frame in the editor's UI frame (before its panels), as the checks did in M6 to M8.</summary>
    public void Update(EditorContext context)
    {
        _ui ??= context.State.Ui ?? throw new InvalidOperationException("The editor UI isn't running.");
        if (_finished) return;
        if (_app.Time.RealElapsed > timeout)
        {
            // A step that waits for something that never happens: fail instead of running until a CI job's timeout.
            Fail("Editor checks", $"finished within {timeout:0.#} s");
            return;
        }
        if (playtest is { } seconds) RunPlaytest(seconds);
        if (undotest) RunUndoTest();
        if (leveltest) RunLevelTest();
        if (m8test) RunM8Test();
        if (reftest) RunRefTest();
        if (M17) RunM17Test();
    }


    private int _playCount;
    private Vector3? _playSelected;
    private bool _playPaused;

    /// <summary>--editor-playtest: Play, wait, Stop; the entity count, the selection's position and pause come back.</summary>
    private void RunPlaytest(double seconds)
    {
        var now = _app.Time.RealElapsed;
        switch (_testPhase)
        {
            case 0 when now >= 0.5:
                _log.LogInformation("Playtest before Play: {Count} entities, selected {Pos}", _app.World.Count, Describe(_state.Selected));
                _playCount = _app.World.Count;
                _playSelected = Pos(_state.Selected);
                _playPaused = _app.Time.Paused;
                _state.Play();
                Check("Playtest", "playing after Play", _state.IsPlaying);
                _testStart = now;
                _testPhase = 1;
                break;
            case 1 when now >= _testStart + seconds:
                _log.LogInformation("Playtest before Stop: {Count} entities, selected {Pos}", _app.World.Count, Describe(_state.Selected));
                _state.Stop();
                _log.LogInformation("Playtest after Stop: {Count} entities, selected {Pos}, paused {Paused}",
                    _app.World.Count, Describe(_state.Selected), _app.Time.Paused);
                Check("Playtest", "editing after Stop", !_state.IsPlaying && _state.EditMode);
                Check("Playtest", "entity count restored", _app.World.Count == _playCount, $"{_playCount} before Play, {_app.World.Count} after Stop");
                Check("Playtest", "selection restored in place", SamePos(Pos(_state.Selected), _playSelected),
                    $"{_playSelected?.ToString() ?? "none"} before Play, {Describe(_state.Selected)} after Stop");
                Check("Playtest", "paused state restored", _app.Time.Paused == _playPaused);
                _testPhase = 2;
                Finish("Playtest");
                break;
        }
    }

    /// <summary>
    /// --editor-undotest: moves the selection like a gizmo drag would (one merged command over several steps), then
    /// undoes and redoes it, logging the position each time; also deletes and restores it. Exits afterwards.
    /// </summary>
    private void RunUndoTest()
    {
        if (_testPhase != 0 || _app.Time.RealElapsed < 0.5) return;
        _testPhase = 1;
        var e = _state.Selected;
        if (!e.IsAlive)
        {
            // Nothing selected (e.g. a game that starts at its menu): use the first top-level entity with a transform.
            foreach (var root in EditorState.CollectRoots(_app.World))
                if (root.Has<Transform3D>() || root.Has<Transform2D>()) { e = root; break; }
            if (!e.IsAlive)
            {
                Fail("Undotest", "an entity with a transform to move");
                return;
            }
        }
        _log.LogInformation("Undotest selected {Pos}", Describe(e));
        if (Pos(e) is not { } start)
        {
            Fail("Undotest", $"the selected {Describe(e)} has a transform");
            return;
        }
        var steps = _undo.Count;
        Vector3 delta;
        if (e.TryGet<Transform3D>(out var t3))
        {
            var info = ComponentInfo.For(typeof(Transform3D))!;
            var key = new object();
            for (var i = 1; i <= 5; i++) // a drag: five merged steps of +0.5 on X
                _undo.Execute(new SetComponentCommand(e, info, t3, t3 with { Position = t3.Position + new Vector3(0.5f * i, 0, 0) }, key));
            delta = new Vector3(2.5f, 0, 0);
        }
        else
        {
            var t2 = e.Get<Transform2D>();
            var info = ComponentInfo.For(typeof(Transform2D))!;
            var key = new object();
            for (var i = 1; i <= 5; i++)
                _undo.Execute(new SetComponentCommand(e, info, t2, t2 with { Position = t2.Position + new Vector2(8f * i, 0) }, key));
            delta = new Vector3(40f, 0, 0);
        }
        _undo.CloseMerge();
        var moved = start + delta;
        _log.LogInformation("Undotest after move: {Pos} ({Steps} undo step(s))", Describe(e), _undo.Count);
        Check("Undotest", "the drag moved it", SamePos(Pos(e), moved), $"expected {moved}, got {Describe(e)}");
        Check("Undotest", "five steps merged into one undo step", _undo.Count == steps + 1, $"{_undo.Count - steps} steps");
        _undo.Undo();
        _log.LogInformation("Undotest after undo: {Pos}", Describe(e));
        Check("Undotest", "undo restores the start", SamePos(Pos(e), start), Describe(e));
        _undo.Redo();
        _log.LogInformation("Undotest after redo: {Pos}", Describe(e));
        Check("Undotest", "redo moves it again", SamePos(Pos(e), moved), Describe(e));
        var count = _app.World.Count;
        _undo.Execute(SubtreeCommand.Delete(e));
        var afterDelete = _app.World.Count;
        Check("Undotest", "delete removes it", !e.IsAlive && afterDelete < count, $"{count} -> {afterDelete} entities");
        _undo.Undo();
        var restored = _undo.Resolve(e);
        _log.LogInformation("Undotest delete: {Before} -> {Deleted} -> undo {Restored} entities; restored {Pos}",
            count, afterDelete, _app.World.Count, Describe(restored));
        Check("Undotest", "undo of the delete restores it", restored.IsAlive && _app.World.Count == count && SamePos(Pos(restored), moved),
            $"{_app.World.Count} entities, {Describe(restored)}");
        _undo.Undo();
        _log.LogInformation("Undotest undo of the move on the restored entity: {Pos}", Describe(restored));
        Check("Undotest", "undo of the move applies to the restored entity", SamePos(Pos(restored), start), Describe(restored));
        Finish("Undotest");
    }

    /// <summary>
    /// --editor-leveltest: one step per frame (so world matrices catch up): place a prefab through the drop code path,
    /// select 3 entities, move them with snapping, align, copy, paste, undo, redo; logs positions throughout, then
    /// keeps the pasted selection, saves editor-leveltest.png and exits.
    /// </summary>
    private void RunLevelTest()
    {
        if (_app.Time.RealElapsed < 1.0 || !_camera.Active) return;
        var is3D = _camera.Is3D;
        var view = _camera.View;
        switch (_testPhase++)
        {
            case 0:
            {
                var path = FindPrefab();
                _log.LogInformation("Leveltest: snap {Snap}, steps 2D {Step2D} / 3D {Step3D}, {Mode} view; placing {Path}",
                    _grid.Snap, _grid.Step2D, _grid.Step3D, is3D ? "3D" : "2D", path ?? "(none found)");
                if (path == null) { Fail("Leveltest", "a prefab or scene to place"); return; }
                if (!_placement.Begin(path, is3D)) { Fail("Leveltest", $"placement of {path} begins"); return; }
                var viewport = _ui.Context.Viewport; // the editor camera as of the last frame, like _camera.View
                var screen = viewport.Position + viewport.Size * 0.5f + new Vector2(37, 23);
                _placement.MoveTo(_placement.PlacementPoint(in view, is3D, screen, snap: true));
                var steps = _undo.Count;
                _testEntity = _placement.Commit();
                _log.LogInformation("Leveltest placed: {Entity} at {Pos} (undo steps {Steps})", _labels.Label(_testEntity), Placement.Position(_testEntity), _undo.Count);
                Check("Leveltest", "placement creates an entity as one undo step", _testEntity.IsAlive && _undo.Count == steps + 1);
                break;
            }
            case 1:
            {
                // The placed one plus the two lowest-id roots with visuals.
                var picked = new List<Entity>();
                foreach (var root in EditorState.CollectRoots(_app.World))
                {
                    if (picked.Count == 2) break;
                    if (root == _testEntity || (is3D ? !root.Has<Transform3D>() : !root.Has<Transform2D>())) continue;
                    if (is3D && root.Get<Transform3D>().Position.Y < 0) continue; // not the ground
                    if (root.Has<Yeti.Graphics.MeshRenderer>() || root.Has<Yeti.Graphics.ModelRenderer>() || root.Has<Yeti.Graphics.Sprite>()
                        || root.Has<Yeti.Graphics.RectShape>() || root.Has<Yeti.Graphics.CircleShape>())
                        picked.Add(root);
                }
                picked.Add(_testEntity);
                _state.SetSelection(picked, _testEntity);
                LogSelection("selected");
                Check("Leveltest", "three entities selected", _state.Selection.Count == 3, $"{_state.Selection.Count}");
                break;
            }
            case 2:
            {
                _state.RootMost(_rootMost, _labels);
                if (!_gizmo.Resolve(_rootMost, _state.Selected, is3D, out var reference, out var pivot))
                {
                    Fail("Leveltest", "the gizmo resolves the selection");
                    return;
                }
                var before = SelectionPositions();
                var steps = _undo.Count;
                _gizmo.Transform.Begin(_gizmo.Targets, reference, is3D, pivot);
                var key = new object();
                Vector3[] axes = is3D ? [Vector3.UnitX, Vector3.UnitZ] : [Vector3.UnitX, Vector3.UnitY];
                var raw = is3D ? new Vector3(0.37f, 0, 0.61f) : new Vector3(13f, 5f, 0);
                for (var i = 1; i <= 4; i++) _gizmo.Transform.Move(raw * i / 4f, axes, snap: true, key); // a drag: merged
                _undo.CloseMerge();
                _log.LogInformation("Leveltest snapped move by raw {Raw} (pivot {Pivot}, reference {Ref}): {Steps} undo steps", raw, pivot, _labels.Label(reference), _undo.Count);
                LogSelection("after move");
                var after = SelectionPositions();
                var step = is3D ? _grid.Step3D : _grid.Step2D;
                var d = after[0] - before[0];
                var same = before.Count == after.Count;
                for (var i = 0; same && i < after.Count; i++) same = Near(after[i] - before[i], d);
                Check("Leveltest", "the drag is one undo step", _undo.Count == steps + 1, $"{_undo.Count - steps} steps");
                Check("Leveltest", "every selected entity moves by the same delta", same && d != Vector3.Zero, $"delta {d}");
                Check("Leveltest", "the delta is snapped to the grid", OnStep(d.X, step) && OnStep(d.Y, step) && OnStep(d.Z, step), $"delta {d}, step {step}");
                break;
            }
            case 3:
            {
                var steps = _undo.Count;
                var aligned = _aligner.Align(0, AlignTo.Min, is3D);
                LogSelection("after align X min");
                var once = SelectionPositions();
                var afterAlign = _undo.Count;
                Check("Leveltest", "align X min is one undo step", aligned && afterAlign == steps + 1, $"{afterAlign - steps} steps");
                // Aligning an aligned selection again moves nothing.
                _aligner.Align(0, AlignTo.Min, is3D);
                var twice = SelectionPositions();
                var stable = once.Count == twice.Count;
                for (var i = 0; stable && i < once.Count; i++) stable = Near(once[i], twice[i]);
                Check("Leveltest", "aligning again moves nothing", stable);
                if (_undo.Count > afterAlign) _undo.Undo(); // the no-op align, if it was recorded
                break;
            }
            case 4:
            {
                var before = _app.World.Count;
                var selected = _state.Selection.Count;
                var copied = _clipboard.Copy();
                var pasted = _clipboard.Paste(null, is3D);
                var afterPaste = _app.World.Count;
                _log.LogInformation("Leveltest copy {Copied}, paste {Pasted}: entities {Before} -> {After}", copied, pasted?.Count ?? 0, before, _app.World.Count);
                LogSelection("pasted");
                Check("Leveltest", "copy and paste every selected root", copied == selected && pasted?.Count == copied && afterPaste > before,
                    $"selected {selected}, copied {copied}, pasted {pasted?.Count ?? 0}");
                _undo.Undo();
                _log.LogInformation("Leveltest undo paste: entities {Count}", _app.World.Count);
                Check("Leveltest", "undo paste", _app.World.Count == before, $"{_app.World.Count} entities");
                _undo.Redo();
                _state.ResolveSelection(_undo);
                _log.LogInformation("Leveltest redo paste: entities {Count}", _app.World.Count);
                LogSelection("after redo");
                Check("Leveltest", "redo paste", _app.World.Count == afterPaste && _state.Selection.Count == copied, $"{_app.World.Count} entities");
                // A non-scene clipboard is ignored.
                var none = _clipboard.PasteText("hello, not a scene", null, is3D); // what Paste does with the clipboard's text
                _log.LogInformation("Leveltest paste of plain text: {Result}", none == null ? "ignored" : "PASTED (wrong)");
                Check("Leveltest", "plain text isn't pasted", none == null);
                break;
            }
            case 40:
                _app.Resources.Get<Yeti.Graphics.Window>().Screenshot("editor-leveltest.png");
                _log.LogInformation("Leveltest: screenshot editor-leveltest.png");
                break;
            case 43:
                Finish("Leveltest");
                break;
        }
    }

    private Entity _testEntity;

    /// <summary>The selected entities' positions, in selection order.</summary>
    private List<Vector3> SelectionPositions()
    {
        var list = new List<Vector3>();
        foreach (var e in _state.Selection) list.Add(Pos(e) ?? Vector3.Zero);
        return list;
    }

    private void LogSelection(string what)
    {
        var parts = new List<string>();
        foreach (var e in _state.Selection) parts.Add($"{_labels.Label(e)}{(e == _state.Selected ? "*" : "")} {Placement.Position(e)}");
        _log.LogInformation("Leveltest {What} ({Count}): {List}", what, _state.Selection.Count, string.Join("; ", parts));
    }

    /// <summary>A prefab to place: the first *.prefab.json under the asset root, else the smallest *.scene.json.</summary>
    private string? FindPrefab()
    {
        var root = _app.Resources.Get<AssetServer>().Root;
        if (!Directory.Exists(root)) return null;
        var prefab = Directory.GetFiles(root, "*.prefab.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal).FirstOrDefault()
                     ?? Directory.GetFiles(root, "*.scene.json", SearchOption.AllDirectories).OrderBy(f => new FileInfo(f).Length).FirstOrDefault();
        return prefab == null ? null : Path.GetRelativePath(root, prefab).Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string Describe(Entity e)
    {
        if (!e.IsAlive) return "none";
        if (e.TryGet<Transform2D>(out var t2)) return $"#{e.Id} at {t2.Position}";
        if (e.TryGet<Transform3D>(out var t3)) return $"#{e.Id} at {t3.Position}";
        return $"#{e.Id}";
    }


    private int _m8Phase, _m8Frame;
    private double _m8Wait;
    private Entity _m8Button, _m8Cube, _m8Sphere, _m8Body;
    private Vector3 _m8Origin;
    private UiRect _m8Rect0;

    /// <summary>
    /// --editor-m8test, one step per frame: (1) creates scene settings if none exist, undoes and redoes it; (2) selects a
    /// laid-out UI button, resizes it from its bottom-right handle and moves it, then undoes both; saves
    /// editor-m8-ui.png and, with the Scene Settings tab in front, editor-m8-settings.png; (3) in 3D, picks a box whose
    /// face sits behind a bigger sphere's bounding sphere; (4) plays for a second, stops, and raycasts the physics world
    /// in the same frame at a restored body. Logs everything, then exits.
    /// </summary>
    private void RunM8Test()
    {
        if (_app.Time.RealElapsed < 1.0 || (!_camera.Active && _m8Phase < 7)) return; // playing (7) releases the editor camera
        _m8Frame++;
        switch (_m8Phase)
        {
            case 0: // scene settings
            {
                var existing = _sceneSettings.Source;
                _log.LogInformation("M8test settings: source before {Source}", existing.IsAlive ? _labels.Label(existing) : "none");
                if (!existing.IsAlive)
                {
                    var created = _sceneSettings.Create(_ui.Context);
                    _log.LogInformation("M8test settings: created {Label} #{Id}, has SceneSettings {Has}, root {Root}, undo steps {Steps}",
                        _labels.Label(created), created.Id, created.Has<SceneSettings>(), !created.Parent.IsAlive, _undo.Count);
                    Check("M8test", "scene settings created as a root", created.IsAlive && created.Has<SceneSettings>() && !created.Parent.IsAlive);
                    _undo.Undo();
                    _log.LogInformation("M8test settings: after undo alive {Alive}, panel source {Source}", created.IsAlive,
                        _sceneSettings.Source.IsAlive ? _labels.Label(_sceneSettings.Source) : "none");
                    Check("M8test", "undo removes the scene settings", !created.IsAlive && !_sceneSettings.Source.IsAlive);
                    _undo.Redo();
                    var back = _undo.Resolve(created);
                    _log.LogInformation("M8test settings: after redo {Label} alive {Alive}", back.IsAlive ? _labels.Label(back) : "-", back.IsAlive);
                    Check("M8test", "redo brings the scene settings back", back.IsAlive && back.Has<SceneSettings>());
                }
                _m8Phase = 1;
                _m8Wait = _app.Time.RealElapsed;
                break;
            }
            case 1: // wait (up to 5 s) for a UI button to be laid out, then resize and move it
            {
                _m8Button = FindLaidOutButton();
                if (!_m8Button.IsAlive)
                {
                    if (_app.Time.RealElapsed - _m8Wait < 5) break;
                    _log.LogInformation("M8test ui: no laid-out UiButton, skipped");
                    _m8Phase = 4;
                    break;
                }
                var e = _m8Button;
                _state.Selected = e;
                var c = e.Get<UiComputedRect>();
                var r0 = e.Get<UiRect>();
                _log.LogInformation("M8test ui: selected {Label} rect {Rect} scale {Scale:F3}; UiRect min {Min} max {Max}",
                    _labels.Label(e), c.Rect, c.Scale, r0.OffsetMin, r0.OffsetMax);
                var steps = _undo.Count;
                _uiTool.ApplyDrag(e, 4, new Vector2(60, 30), keepAspect: false, snap: true); // bottom-right handle, 60x30 screen px
                var r1 = e.Get<UiRect>();
                _log.LogInformation("M8test ui: resize by (60,30) px, snapped to {Step} units: min {Min} max {Max} (size {Before} -> {After}), undo steps {Steps}",
                    _grid.Step2D, r1.OffsetMin, r1.OffsetMax, r0.Size, r1.Size, _undo.Count - steps);
                Check("M8test", "the handle drag grows the rect as one undo step", r1.Size.X > r0.Size.X && r1.Size.Y > r0.Size.Y && _undo.Count == steps + 1,
                    $"{r0.Size} -> {r1.Size}, {_undo.Count - steps} steps");
                Check("M8test", "the resize keeps the min corner", r1.OffsetMin == r0.OffsetMin);
                _m8Rect0 = r0;
                _m8Phase = 10; // the Shift-resize next frame, once the layout has caught up
                break;
            }
            case 10:
            {
                var e = _m8Button;
                var r1 = e.Get<UiRect>();
                _uiTool.ApplyDrag(e, 4, new Vector2(60, 0), keepAspect: true, snap: false);
                var r2 = e.Get<UiRect>();
                _log.LogInformation("M8test ui: Shift-resize by (60,0) px keeps the aspect {A0:F3} -> {A1:F3} (size {S1} -> {S2})",
                    r1.Size.X / r1.Size.Y, r2.Size.X / r2.Size.Y, r1.Size, r2.Size);
                Check("M8test", "Shift-resize keeps the aspect", r2.Size.X > r1.Size.X && MathF.Abs(r1.Size.X / r1.Size.Y - r2.Size.X / r2.Size.Y) < 0.01f,
                    $"{r1.Size} -> {r2.Size}");
                _undo.Undo();
                _undo.Undo();
                var r3 = e.Get<UiRect>();
                var r0 = _m8Rect0;
                _log.LogInformation("M8test ui: after 2 undos min {Min} max {Max} (restored {Same})", r3.OffsetMin, r3.OffsetMax,
                    r3.OffsetMin == r0.OffsetMin && r3.OffsetMax == r0.OffsetMax);
                Check("M8test", "two undos restore the rect", r3.OffsetMin == r0.OffsetMin && r3.OffsetMax == r0.OffsetMax);
                _m8Phase = 2;
                _m8Frame = 0;
                break;
            }
            case 2 when _m8Frame == 10:
                _app.Resources.Get<Window>().Screenshot("editor-m8-ui.png");
                _log.LogInformation("M8test: screenshot editor-m8-ui.png");
                break;
            case 2 when _m8Frame == 13:
                _ui.Context.Gui.FocusWindow(SceneSettingsPanel.Window);
                break;
            case 2 when _m8Frame == 20:
                _app.Resources.Get<Window>().Screenshot("editor-m8-settings.png");
                _log.LogInformation("M8test: screenshot editor-m8-settings.png");
                _m8Phase = 4;
                _m8Frame = 0;
                break;
            case 4: // precise 3D picking: a box behind a bigger sphere's bounding sphere
            {
                if (!_camera.Is3D)
                {
                    _log.LogInformation("M8test pick: 2D view, skipped");
                    _m8Phase = 6;
                    break;
                }
                var meshes = _app.Resources.Get<Meshes>();
                var at = new Vector3(0, 60, 0); // above the scene, away from everything else
                _m8Cube = _app.World.CreateEntity(new Name("M8 box"), Transform3D.Identity with { Position = at }, new MeshRenderer(meshes.Cube(1f), new Material()));
                // Radius 2, 3 m to the side of the ray: the ray misses the sphere but passes through its bounding sphere
                // (radius 2 * sqrt(3) = 3.46, from its bounding box), 4 m in front of the box.
                _m8Sphere = _app.World.CreateEntity(new Name("M8 sphere"), Transform3D.Identity with { Position = at + new Vector3(3, 0, 4) }, new MeshRenderer(meshes.Sphere(2f), new Material()));
                _m8Origin = at + new Vector3(0, 0, 10);
                _m8Phase = 5;
                break;
            }
            case 5: // a frame later, with render matrices
            {
                var picked = _picking.PickRay(_m8Origin, -Vector3.UnitZ);
                var boundsT = RaySphereNear(_m8Origin, -Vector3.UnitZ, _m8Sphere.Get<WorldMatrix>().Value.Translation, 2f * MathF.Sqrt(3f));
                _log.LogInformation("M8test pick: ray hits the sphere's bounds at t={T:F2} (bounding spheres alone would pick the sphere); triangle pick: {Picked} ({Ok})",
                    boundsT, picked.IsAlive ? _labels.Label(picked) : "none", picked == _m8Cube ? "the box: OK" : "WRONG");
                Check("M8test", "triangle picking finds the box behind the sphere's bounds", picked == _m8Cube, picked.IsAlive ? _labels.Label(picked) : "none");
                _picking.Surface(_m8Origin, -Vector3.UnitZ, 100f, default, out var point);
                _log.LogInformation("M8test pick: surface point {Point} (box face at z = 0.5)", point);
                Check("M8test", "the surface point is on the box face", Near(point, new Vector3(0, 60, 0.5f), 0.01f), $"{point}");
                _m8Cube.DeleteTree();
                _m8Sphere.DeleteTree();
                _m8Phase = 6;
                break;
            }
            case 6: // physics after Stop
            {
                _m8Body = FindBody();
                if (!_m8Body.IsAlive)
                {
                    _log.LogInformation("M8test physics: no RigidBody/Collider entity, skipped");
                    _m8Phase = 9;
                    break;
                }
                _state.Play();
                _m8Wait = _app.Time.RealElapsed;
                _m8Phase = 7;
                break;
            }
            case 7 when _app.Time.RealElapsed - _m8Wait >= 1.0:
            {
                _state.Stop(); // restores the world: every entity gets a new id
                var target = FindBody(); // the restored body (the same pick rule finds it again)
                var hit = RaycastPhysics(target, out var hitEntity);
                _log.LogInformation("M8test physics: Stop then raycast the same frame at {Target}: hit {Hit}, entity {Entity} alive {Alive}, is the restored target {Same}",
                    _labels.Label(target), hit, hitEntity.IsAlive ? _labels.Label(hitEntity) : $"#{hitEntity.Id}", hitEntity.IsAlive, hitEntity == target);
                Check("M8test", "a raycast right after Stop hits the restored body", hit && hitEntity.IsAlive && hitEntity == target);
                _m8Phase = 8;
                _m8Frame = 0;
                break;
            }
            case 8 when _m8Frame > 3:
                _m8Phase = 9;
                break;
            case 9:
                _m8Phase = 11;
                Finish("M8test");
                break;
        }
    }

    private static float RaySphereNear(Vector3 o, Vector3 d, Vector3 c, float r)
    {
        var oc = o - c;
        var b = Vector3.Dot(oc, d);
        var disc = b * b - (oc.LengthSquared() - r * r);
        return disc < 0 ? float.NaN : -b - MathF.Sqrt(disc);
    }

    /// <summary>The first UiButton with a laid-out rect (its canvas visible this frame).</summary>
    private Entity FindLaidOutButton()
    {
        foreach (var chunk in _app.World.Query<UiButton>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
                if (_uiTool.LaidOut(chunk.Entities[i], out var px, out _) && px.Width > 0) return chunk.Entities[i];
        return default;
    }

    /// <summary>The physics body nothing sits on: a collider entity (found by component name) with the highest top (3D) or lowest y (2D).</summary>
    private Entity FindBody()
    {
        var best = default(Entity);
        var bestKey = float.NegativeInfinity;
        foreach (var chunk in _app.World.Query<WorldMatrix>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var e = chunk.Entities[i];
                var is3D = HasComponentNamed(e, "Collider3D");
                if (!is3D && !HasComponentNamed(e, "Collider2D")) continue;
                if (!e.TryGet<WorldMatrix>(out var m)) continue;
                var key = is3D ? m.Value.M42 : -m.Value.M42;
                if (key <= bestKey) continue;
                bestKey = key;
                best = e;
            }
        return best;
    }

    private bool HasComponentNamed(Entity e, string name)
    {
        foreach (var c in _labels.Of(e).Components)
            if (c.Name == name) return true;
        return false;
    }

    /// <summary>
    /// Raycasts the app's physics world (found by type name: the editor doesn't reference the physics packages) straight
    /// down at <paramref name="target"/> (3D: from 20 m above; 2D: from 300 px above, y-down).
    /// </summary>
    private bool RaycastPhysics(Entity target, out Entity hitEntity)
    {
        hitEntity = default;
        var is3D = HasComponentNamed(target, "Collider3D");
        var typeName = is3D ? "Yeti.Physics3D.PhysicsWorld3D, Yeti.Physics3D" : "Yeti.Physics2D.PhysicsWorld2D, Yeti.Physics2D";
        if (Type.GetType(typeName, throwOnError: false) is not { } type) return false;
        var get = typeof(Resources).GetMethod(nameof(Resources.Get))!.MakeGenericMethod(type);
        var physics = get.Invoke(_app.Resources, null)!;
        var p = target.Get<WorldMatrix>().Value.Translation;
        var method = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.Name == "Raycast" && m.GetParameters().Length == 4);
        object?[] args = is3D
            ? [p + new Vector3(0, 20, 0), -Vector3.UnitY, 40f, null]
            : [new Vector2(p.X, p.Y - 300), Vector2.UnitY, 600f, null];
        var hit = (bool)method.Invoke(physics, args)!;
        if (hit && args[3] is { } box)
            hitEntity = (Entity)box.GetType().GetField("Entity")!.GetValue(box)!;
        return hit;
    }

    // ---------------------------------------------------------------- --editor-reftest

    private bool _refDone;

    /// <summary>
    /// --editor-reftest, in one frame: two roots whose <see cref="UiNavigation"/> point at each other are copied and
    /// pasted, the paste undone and redone, then the pair multi-deleted and undone, then duplicated; after each step the
    /// pair must still point at each other. Then the scene's default camera (one is made if needed) is deleted and the
    /// delete undone: <see cref="SceneSettings.DefaultCamera"/> must name the restored entity. Logs PASS/FAIL and exits.
    /// </summary>
    private void RunRefTest()
    {
        if (_refDone || _app.Time.RealElapsed < 1.0) return;
        _refDone = true;
        void Check(string what, bool ok) => this.Check("Reftest", what, ok);
        bool Mutual(Entity a, Entity b) =>
            a.IsAlive && b.IsAlive && a != b && a.TryGet<UiNavigation>(out var na) && b.TryGet<UiNavigation>(out var nb)
            && na.Right == b && nb.Right == a;

        // Two roots that reference each other.
        var a = _app.World.CreateEntity(new Name("RefA"), Transform2D.Identity);
        var b = _app.World.CreateEntity(new Name("RefB"), Transform2D.Identity);
        a.Add(new UiNavigation { Right = b });
        b.Add(new UiNavigation { Right = a });
        _undo.Execute(SubtreeCommand.Created([a, b]));
        Check("setup mutual", Mutual(a, b));

        // Paste, undo, redo.
        _state.SetSelection([a, b], a);
        _clipboard.Copy();
        var pasted = _clipboard.Paste(null, is3D: false);
        Check("paste", pasted is { Count: 2 } && Mutual(pasted[0], pasted[1]));
        if (pasted is { Count: 2 })
        {
            _undo.Undo();
            Check("undo paste removes", !pasted[0].IsAlive && !pasted[1].IsAlive);
            _undo.Redo();
            Check("redo paste", Mutual(_undo.Resolve(pasted[0]), _undo.Resolve(pasted[1])));
        }

        // Multi-delete and undo.
        _state.SetSelection([a, b], a);
        _hierarchy.DeleteSelected();
        Check("multi-delete", !a.IsAlive && !b.IsAlive);
        _undo.Undo();
        a = _undo.Resolve(a);
        b = _undo.Resolve(b);
        Check("undo multi-delete", Mutual(a, b));
        _undo.Redo();
        _undo.Undo();
        a = _undo.Resolve(a);
        b = _undo.Resolve(b);
        Check("redo+undo multi-delete", Mutual(a, b));

        // Duplicate: the copies point at each other.
        _state.SetSelection([a, b], a);
        _hierarchy.DuplicateSelected();
        var copies = new List<Entity>(_state.Selection);
        Check("duplicate", copies.Count == 2 && Mutual(copies[0], copies[1]) && Mutual(a, b));
        _undo.Undo();
        _undo.Redo();
        Check("redo duplicate", copies.Count == 2 && Mutual(_undo.Resolve(copies[0]), _undo.Resolve(copies[1])));

        // The default camera: delete, undo, and SceneSettings.DefaultCamera is alive again.
        var source = _sceneSettings.Source;
        if (!source.IsAlive) source = _sceneSettings.Create(_ui.Context);
        var camera = source.Get<SceneSettings>().DefaultCamera;
        if (!camera.IsAlive)
        {
            camera = _app.World.CreateEntity(new Name("RefCam"), Transform2D.Identity);
            _undo.Execute(SubtreeCommand.Created(camera));
            var info = ComponentInfo.For(typeof(SceneSettings))!;
            var before = source.Get<SceneSettings>();
            _undo.Execute(new SetComponentCommand(source, info, before, before with { DefaultCamera = camera }, null));
        }
        _log.LogInformation("Reftest default camera: {Label} #{Id}", _labels.Label(camera), camera.Id);
        _state.Selected = camera;
        _hierarchy.DeleteSelected();
        Check("delete camera", !camera.IsAlive && !source.Get<SceneSettings>().DefaultCamera.IsAlive);
        _undo.Undo();
        var settings = _undo.Resolve(source).Get<SceneSettings>();
        Check("undo delete camera: DefaultCamera alive", settings.DefaultCamera.IsAlive && settings.DefaultCamera == _undo.Resolve(camera));

        // A pasted SceneSettings is stripped (one set per scene).
        _state.Selected = _undo.Resolve(source);
        _clipboard.Copy();
        var settingsCopy = _clipboard.Paste(null, is3D: false);
        Check("paste strips SceneSettings", settingsCopy is { Count: 1 } && !settingsCopy[0].Has<SceneSettings>());

        Finish("Reftest");
    }
}
