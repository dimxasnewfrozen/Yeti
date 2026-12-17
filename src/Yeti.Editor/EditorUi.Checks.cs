using System.Numerics;
using System.Reflection;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Editor;

/// <summary>The --editor-m8test hidden check (M8 phase 2).</summary>
internal sealed partial class EditorUi
{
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
                    var created = _sceneSettings.Create();
                    _log.LogInformation("M8test settings: created {Label} #{Id}, has SceneSettings {Has}, root {Root}, undo steps {Steps}",
                        _labels.Label(created), created.Id, created.Has<SceneSettings>(), !created.Parent.IsAlive, _undo.Count);
                    _undo.Undo();
                    _log.LogInformation("M8test settings: after undo alive {Alive}, panel source {Source}", created.IsAlive,
                        _sceneSettings.Source.IsAlive ? _labels.Label(_sceneSettings.Source) : "none");
                    _undo.Redo();
                    var back = _undo.Resolve(created);
                    _log.LogInformation("M8test settings: after redo {Label} alive {Alive}", back.IsAlive ? _labels.Label(back) : "-", back.IsAlive);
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
                _undo.Undo();
                _undo.Undo();
                var r3 = e.Get<UiRect>();
                var r0 = _m8Rect0;
                _log.LogInformation("M8test ui: after 2 undos min {Min} max {Max} (restored {Same})", r3.OffsetMin, r3.OffsetMax,
                    r3.OffsetMin == r0.OffsetMin && r3.OffsetMax == r0.OffsetMax);
                _m8Phase = 2;
                _m8Frame = 0;
                break;
            }
            case 2 when _m8Frame == 10:
                _app.Resources.Get<Window>().Screenshot("editor-m8-ui.png");
                _log.LogInformation("M8test: screenshot editor-m8-ui.png");
                break;
            case 2 when _m8Frame == 13:
                ImGui.SetWindowFocus(SceneSettingsPanel.Window);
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
                _picking.Surface(_m8Origin, -Vector3.UnitZ, 100f, default, out var point);
                _log.LogInformation("M8test pick: surface point {Point} (box face at z = 0.5)", point);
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
                _m8Phase = 8;
                _m8Frame = 0;
                break;
            }
            case 8 when _m8Frame > 3:
                _m8Phase = 9;
                break;
            case 9:
                _app.RequestExit();
                _m8Phase = 10;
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
        foreach (var handle in _app.World.Store.Entities)
        {
            var e = new Entity(handle);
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
        var failures = 0;
        void Check(string what, bool ok)
        {
            if (!ok) failures++;
            _log.LogInformation("Reftest {What}: {Result}", what, ok ? "PASS" : "FAIL");
        }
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
        if (!source.IsAlive) source = _sceneSettings.Create();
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

        _log.LogInformation("Reftest done: {Result} ({Failures} failed)", failures == 0 ? "PASS" : "FAIL", failures);
        _app.RequestExit();
    }
}
