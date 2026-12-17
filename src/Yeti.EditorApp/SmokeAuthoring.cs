using System.Numerics;
using Yeti.Assets;
using Yeti.Editor;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.EditorApp;

/// <summary>
/// <c>--smoke-authoring</c> (hidden test flag): drives the M12 authoring flows through the editor's own tools, one step
/// per frame, logs <c>SMOKE ...</c> lines and screenshots, and fails on the first check that doesn't hold.
/// </summary>
/// <remarks>
/// Steps: add a component and a script (and edit a script field); screenshot the Add Component list and the script
/// inspector; refuse a linked drop that would make the scene contain itself; place a linked prefab, rewrite its source
/// and see the instance refresh; Make Local (and its undo); create, edit and save a data asset; rename the prefab and
/// check the saved scene's reference followed; keep a component value across Play/Stop (and undo it); answer the
/// unsaved-changes prompt with Cancel, then Don't Save.
/// </remarks>
internal sealed partial class ProjectHost
{
    private const string SmokeFolder = "smoke";
    private const string SmokePrefab = SmokeFolder + "/SmokePrefab.prefab.json";
    private const string SmokePrefabRenamed = SmokeFolder + "/SmokePrefabRenamed.prefab.json";
    private const string SmokeData = SmokeFolder + "/SmokeData.data.json";

    private int _authoringStep;
    private double _authoringWait;
    private Entity _smokeCube, _smokeLink;
    private int _smokeCubeId;
    private bool _smokeOpened;

    private EditorUi Ui => _state.Ui ?? throw new InvalidOperationException("The editor UI isn't up.");

    private void Note(string what) => _log.Add("SMOKE step: " + what);

    private bool Check(bool ok, string what)
    {
        if (ok) Note("ok: " + what);
        else SmokeDone(false, what);
        return ok;
    }

    /// <summary>Runs one step; steps that wait return without advancing.</summary>
    private void SmokeAuthoringStep()
    {
        var t = _app.Time.RealElapsed;
        if (t < _authoringWait) return;
        try
        {
            if (RunAuthoringStep(_authoringStep, t)) _authoringStep++;
        }
        catch (Exception e)
        {
            SmokeDone(false, $"step {_authoringStep} threw: {e}");
        }
    }

    private void Wait(double seconds) => _authoringWait = _app.Time.RealElapsed + seconds;

    private bool RunAuthoringStep(int step, double t)
    {
        var world = _app.World;
        var scenes = _app.Resources.Get<Scenes.Scenes>();
        var assets = _app.Resources.Get<AssetServer>();
        switch (step)
        {
            case 0:
            {
                Note($"scene {_state.ScenePath}, {world.Count} entities, hot reload {(assets.HotReload ? "on" : "off")}");
                _smokeCube = world.CreateEntity(new Name("SmokeCube"), new Transform3D { Position = new Vector3(1, 0, 1), Rotation = Quaternion.Identity, Scale = Vector3.One }, new Authored());
                Ui.Context.RecordCreated(_smokeCube);
                _state.Selected = _smokeCube;
                return Check(_state.IsDirty, "a created entity makes the scene dirty");
            }
            case 1:
            {
                // Add Component: the game's first component type (the template's Spin), else a mesh renderer.
                var type = GameComponent() ?? typeof(Yeti.Graphics.MeshRenderer);
                if (!Check(Ui.Inspector.AddComponent(_smokeCube, type) && ComponentHas(_smokeCube, type), $"Add Component {type.Name}")) return false;
                // Add Script: the game's first script.
                var script = GameTypes.FindScripts().FirstOrDefault(s => s.Assembly == _game);
                if (!Check(script != null, "the game has a Script class")) return false;
                if (!Check(Ui.Inspector.AddScript(_smokeCube, script!), $"Add Script {script!.Name}")) return false;
                var runner = _app.Resources.Get<ScriptRunner>();
                var scripts = runner.GetScripts(_smokeCube);
                if (!Check(scripts.Length == 1 && scripts[0]?.GetType() == script, "the script object exists in edit mode")) return false;
                if (!Check(!runner.Running, "scripts don't run in edit mode")) return false;
                // Edit a float field through the undoable command the inspector uses.
                var meta = SerializedType.For(script);
                var field = meta.Fields.FirstOrDefault(f => f.FieldType == typeof(float));
                if (field != null)
                {
                    var before = field.GetValue(scripts[0]!);
                    Ui.History.Execute(new ScriptFieldCommand(runner, _smokeCube, 0, script, field, before, 4.5f, null));
                    var data = _smokeCube.Get<Scripts>().Items![0];
                    if (!Check((float)field.GetValue(runner.GetScripts(_smokeCube)[0]!)! == 4.5f
                               && data.Fields?.Any(f => f.Name == field.Name && f.Value == "4.5") == true, $"script field {field.Name} edited and flushed")) return false;
                    Ui.History.Undo();
                    if (!Check(Equals(field.GetValue(runner.GetScripts(_smokeCube)[0]!), before), "script field edit undone")) return false;
                    Ui.History.Redo();
                }
                Ui.Inspector.OpenAddComponent();
                Wait(0.5);
                return true;
            }
            case 2:
                _window.Screenshot("yeti-editor-addcomponent.png");
                Note("screenshot yeti-editor-addcomponent.png");
                Wait(0.3);
                return true;
            case 3:
                Ui.Inspector.CloseAddComponent();
                _state.Selected = _smokeCube;
                Wait(0.5);
                return true;
            case 4:
                _window.Screenshot("yeti-editor-script.png");
                Note("screenshot yeti-editor-script.png");
                Wait(0.3);
                return true;
            case 5:
            {
                // A source prefab with one part, written as a file.
                var part = world.CreateEntity(new Name("PartA"), new Transform3D { Rotation = Quaternion.Identity, Scale = Vector3.One });
                Directory.CreateDirectory(Path.Combine(assets.Root, SmokeFolder));
                scenes.Save(world, SmokePrefab, [part]);
                part.Delete();
                // A linked drop of the open scene into itself is refused, naming the chain.
                var self = Ui.PlacementTool.Begin(_state.ScenePath, true, linked: true);
                if (!Check(!self && Ui.PlacementTool.LastError?.Contains("contain itself") == true, "linking the scene into itself is refused: " + Ui.PlacementTool.LastError)) return false;
                // Place the prefab linked (the default drop).
                if (!Check(Ui.PlacementTool.Begin(SmokePrefab, true), "placing the prefab")) return false;
                Ui.PlacementTool.MoveTo(new Vector3(-2, 0, 2));
                _smokeLink = Ui.PlacementTool.Commit();
                return Check(_smokeLink.Has<SceneLink>() && _smokeLink.Has<Authored>() && ContentCount(_smokeLink) == 1, $"linked instance placed with {ContentCount(_smokeLink)} content entity");
            }
            case 6:
            {
                // Edit and save the source: two parts now. The instance follows (hot reload, or ReloadFile when it's off).
                var a = world.CreateEntity(new Name("PartA"), new Transform3D { Rotation = Quaternion.Identity, Scale = Vector3.One });
                var b = world.CreateEntity(new Name("PartB"), new Transform3D { Position = Vector3.UnitY, Rotation = Quaternion.Identity, Scale = Vector3.One });
                scenes.Save(world, SmokePrefab, [a, b]);
                a.Delete();
                b.Delete();
                _state.AfterFileSaved(SmokePrefab);
                _smokeDeadline = t + 10;
                return true;
            }
            case 7:
                if (ContentCount(_smokeLink) == 2) return Check(true, "the linked instance refreshed after its source was saved");
                if (t > _smokeDeadline) SmokeDone(false, $"the linked instance didn't refresh ({ContentCount(_smokeLink)} content entities)");
                return false;
            case 8:
            {
                Ui.Hierarchy.MakeLocal(_smokeLink);
                var local = !_smokeLink.Has<SceneLink>() && _smokeLink.ChildCount == 2 && ContentCount(_smokeLink) == 0
                            && _smokeLink.Children.All(c => c.Has<Authored>());
                if (!Check(local, "Make Local: plain authored entities")) return false;
                Ui.History.Undo();
                var root = Ui.History.Resolve(_smokeLink);
                if (!Check(root.Has<SceneLink>() && ContentCount(root) == 2, "Make Local undone: linked again")) return false;
                Ui.History.Redo();
                return Check(!root.Has<SceneLink>(), "Make Local redone");
            }
            case 9:
            {
                // Data assets: create one of the game's types, edit a field, save, read the file back.
                var type = GameTypes.FindDataAssets().FirstOrDefault(d => d.Assembly == _game);
                if (!Check(type != null, "the game has a [DataAsset] type")) return false;
                File.Delete(Path.Combine(assets.Root, SmokeData));
                if (!Check(Ui.AssetBrowser.CreateDataAsset(type!, SmokeData, out var error), "Create Data Asset: " + (error ?? SmokeData))) return false;
                if (!Check(_state.SelectedAsset == SmokeData, "the new data asset is selected in the inspector")) return false;
                Wait(0.3);
                return true;
            }
            case 10:
            {
                var data = _app.Resources.Get<DataAssets>();
                var id = data.LoadNow(SmokeData);
                var obj = data.GetData(id)!;
                var meta = SerializedType.For(obj.GetType());
                var field = meta.Fields.FirstOrDefault(f => f.FieldType == typeof(float)) ?? meta.Fields.FirstOrDefault(f => f.FieldType == typeof(int));
                if (!Check(field != null, "the data asset has a number field")) return false;
                field!.SetValue(obj, field.FieldType == typeof(float) ? 7.25f : 7);
                data.SetData(id, obj);
                data.Save(id);
                assets.Release(id);
                var text = File.ReadAllText(Path.Combine(assets.Root, SmokeData));
                _window.Screenshot("yeti-editor-data.png");
                return Check(text.Contains(field.FieldType == typeof(float) ? "7.25" : "7"), $"data asset field {field.Name} saved");
            }
            case 11:
            {
                // Rename: a linked instance in the saved scene follows the prefab's new name.
                _state.Selected = _smokeCube;
                if (!Check(Ui.PlacementTool.Begin(SmokePrefab, true), "placing a second linked instance")) return false;
                Ui.PlacementTool.MoveTo(new Vector3(2, 0, -2));
                Ui.PlacementTool.Commit();
                _state.SaveScene(_state.ScenePath);
                if (!Check(!_state.IsDirty, "saved: not dirty")) return false;
                File.Delete(Path.Combine(assets.Root, SmokePrefabRenamed));
                var result = Ui.AssetBrowser.Move(SmokePrefab, SmokePrefabRenamed);
                var sceneText = File.ReadAllText(Path.Combine(assets.Root, _state.ScenePath));
                if (!Check(result is { References: >= 1 } && sceneText.Contains("SmokePrefabRenamed") && !sceneText.Contains("SmokePrefab.prefab")
                           && File.Exists(Path.Combine(assets.Root, SmokePrefabRenamed)) && !File.Exists(Path.Combine(assets.Root, SmokePrefab)),
                        $"rename rewrote {result?.References} reference(s) in {result?.ChangedFiles.Count} file(s), warnings {result?.Warnings.Count}")) return false;
                var links = 0;
                foreach (var chunk in world.Query<SceneLink>().Chunks)
                    foreach (var link in chunk.Span1)
                        if (assets.GetPath(link.Scene.Id)?.EndsWith("SmokePrefabRenamed.prefab.json", StringComparison.OrdinalIgnoreCase) == true) links++;
                return Check(links == 1, $"the open scene's instance follows the rename (re-keyed, no reopen) ({links})");
            }
            case 12:
            {
                // Keep changes: Play, move the cube and keep its transform; rename it without keeping; Stop.
                _smokeCube = FindByName("SmokeCube");
                if (!Check(_smokeCube.IsAlive, "the cube came back with the scene")) return false;
                _smokeCubeId = _smokeCube.Get<Authored>().Id;
                _state.Play();
                return Check(_state.IsPlaying && _app.Resources.Get<ScriptRunner>().Running, "playing, scripts running");
            }
            case 13:
            {
                _smokeCube.Teleport(_smokeCube.Get<Transform3D>() with { Position = new Vector3(5, 6, 7) });
                _smokeCube.Set(new Name("Renamed while playing"));
                if (!Check(_state.KeepComponent(_smokeCube, typeof(Transform3D)) && _state.Kept.Count == 1, "Keep component values after Stop")) return false;
                Wait(0.5);
                return true;
            }
            case 14:
            {
                _window.Screenshot("yeti-editor-keep.png");
                _state.Stop();
                var cube = FindByName("SmokeCube");
                var p = cube.IsAlive ? cube.Get<Transform3D>().Position : default;
                // X and Z as set (the cube's Bob script moves Y while playing; that is kept too).
                if (!Check(cube.IsAlive && cube.Get<Authored>().Id == _smokeCubeId && p.X == 5 && p.Z == 7,
                        $"after Stop the kept position is back ({p}) and the unkept name reverted")) return false;
                if (!Check(_state.IsDirty, "kept values make the scene dirty")) return false;
                Ui.History.Undo();
                cube = FindByName("SmokeCube");
                return Check(cube.Get<Transform3D>().Position == new Vector3(1, 0, 1), "undo reverts the kept values in one step");
            }
            case 15:
            {
                // The unsaved prompt: Cancel keeps everything, Don't Save goes on.
                _smokeOpened = false;
                _state.ConfirmUnsaved("open " + _state.ScenePath, () => _smokeOpened = true);
                if (!Check(_state.PendingUnsavedAction != null, "dirty: the prompt is up")) return false;
                Wait(0.5);
                return true;
            }
            case 16:
            {
                _window.Screenshot("yeti-editor-unsaved.png");
                _state.ResolveUnsaved(UnsavedChoice.Cancel);
                if (!Check(!_smokeOpened && _state.IsDirty, "Cancel: nothing happened, still dirty")) return false;
                var scene = _state.ScenePath;
                _state.ConfirmUnsaved("open " + scene, () => { _smokeOpened = true; _state.OpenScene(scene); });
                _state.ResolveUnsaved(UnsavedChoice.DontSave);
                return Check(_smokeOpened && !_state.IsDirty, "Don't Save: the scene opened again from disk");
            }
            case 17:
            {
                // Clean up the smoke's files and the saved scene's extra instance.
                foreach (var f in new[] { SmokePrefabRenamed, SmokeData })
                    File.Delete(Path.Combine(assets.Root, f));
                SmokeDone(true, "authoring: add component/script, linked prefab refresh, make local, data asset, rename, keep changes, unsaved prompt");
                return true;
            }
        }
        return false;
    }

    private Type? GameComponent()
    {
        foreach (var type in _game.GetTypes())
            if (type.IsValueType && typeof(IComponent).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null) return type;
        foreach (var type in _game.GetTypes())
            if (type.IsValueType && typeof(IComponent).IsAssignableFrom(type)) return type;
        return null;
    }

    private static bool ComponentHas(Entity e, Type type) =>
        (bool)typeof(Entity).GetMethod(nameof(Entity.Has))!.MakeGenericMethod(type).Invoke(e, null)!;

    private static int ContentCount(Entity root)
    {
        if (!root.IsAlive) return -1;
        var n = 0;
        foreach (var child in root.Children)
            if (child.HasTag<SceneLinkContent>()) n++;
        return n;
    }

    private Entity FindByName(string name)
    {
        foreach (var chunk in _app.World.Query<Name>().Chunks)
        {
            var names = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < names.Length; i++)
                if (names[i].Value == name) return entities[i];
        }
        return default;
    }
}
