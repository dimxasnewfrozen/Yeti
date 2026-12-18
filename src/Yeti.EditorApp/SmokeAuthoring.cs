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
/// unsaved-changes prompt with Cancel, then Don't Save; Save as Prefab (the file, the linked instance in place, undo and
/// redo); New Scene (the unsaved prompt, an empty world, an existing file refused) and Save Scene As. Then Rebuild &amp; Reload, and in the restored editor: Make Local
/// on the restored linked instance and Save keep its children; a rename onto a path an asset in use is cached under is
/// refused before any file changes, and one onto an unused cached asset evicts it, both keeping unsaved edits; Run
/// Server + Clients, then the editor process is killed: the supervisor checks no game survives it
/// (<c>Supervisor.SmokeCrashCheck</c>).
/// </remarks>
internal sealed partial class ProjectHost
{
    private const string SmokeFolder = "smoke";
    private const string SmokePrefab = SmokeFolder + "/SmokePrefab.prefab.json";
    private const string SmokePrefabRenamed = SmokeFolder + "/SmokePrefabRenamed.prefab.json";
    private const string SmokeData = SmokeFolder + "/SmokeData.data.json";
    private const string SmokeConflictSource = SmokeFolder + "/ConflictSource.data.json";
    private const string SmokeConflictTarget = SmokeFolder + "/ConflictTarget.data.json";
    private const string SmokeSavedPrefab = SmokeFolder + "/SavedPrefab.prefab.json";
    private const string SmokeNewScene = SmokeFolder + "/SmokeNew.scene.json";
    private const string SmokeSavedAs = SmokeFolder + "/SmokeSavedAs.scene.json";
    private Entity _smokePrefabRoot;
    private string _smokeScene = "";
    private const int AfterReloadStep = 100;
    private bool _smokeAuthoringReload;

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
                // Save as Prefab: a root with a child, through the Hierarchy's dialog (screenshot), then the command.
                var root = world.CreateEntity(new Name("PrefabRoot"), new Transform3D { Position = new Vector3(3, 0, 3), Rotation = Quaternion.Identity, Scale = Vector3.One }, new Authored());
                var child = world.CreateEntity(new Name("PrefabChild"), new Transform3D { Position = Vector3.UnitY, Rotation = Quaternion.Identity, Scale = Vector3.One }, new Authored());
                root.AddChild(child);
                Ui.Context.RecordCreated(root);
                _smokePrefabRoot = root;
                File.Delete(Path.Combine(assets.Root, SmokeSavedPrefab));
                Ui.RequestSceneFileDialog(SceneFileDialog.SavePrefab, root);
                Wait(0.5);
                return true;
            }
            case 18:
                _window.Screenshot("yeti-editor-prefab.png"); // the Save as Prefab dialog
                Note("screenshot yeti-editor-prefab.png");
                Wait(0.3);
                return true;
            case 19:
            {
                Ui.CloseSceneFileDialog();
                var instance = Ui.SavePrefab(_smokePrefabRoot, SmokeSavedPrefab);
                var file = Path.Combine(assets.Root, SmokeSavedPrefab);
                var text = File.Exists(file) ? File.ReadAllText(file) : "";
                if (!Check(text.Contains("PrefabRoot", StringComparison.Ordinal) && text.Contains("PrefabChild", StringComparison.Ordinal), "Save as Prefab wrote the subtree to " + SmokeSavedPrefab)) return false;
                if (!Check(instance.IsAlive && instance.Has<SceneLink>() && instance.Has<Authored>() && ContentCount(instance) == 1 && !_smokePrefabRoot.IsAlive
                           && instance.Get<Transform3D>().Position == new Vector3(3, 0, 3) && instance.Get<Name>().Value == "PrefabRoot" && _state.Selected == instance
                           && LinkTo(SmokeSavedPrefab) == instance,
                        "the subtree was replaced by a linked instance in its place, selected")) return false;
                var contentRoot = instance.Children.FirstOrDefault(c => c.HasTag<SceneLinkContent>());
                if (!Check(contentRoot.IsAlive && contentRoot.Get<Transform3D>().Position == Vector3.Zero && contentRoot.ChildCount == 1,
                        "the prefab's root is at the origin under the instance, with its child")) return false;
                Ui.History.Undo();
                var original = FindByName("PrefabRoot");
                if (!Check(!LinkTo(SmokeSavedPrefab).IsAlive && original.IsAlive && !original.Has<SceneLink>() && original.ChildCount == 1
                           && original.Get<Transform3D>().Position == new Vector3(3, 0, 3), "undo puts the original subtree back")) return false;
                Ui.History.Redo();
                var again = LinkTo(SmokeSavedPrefab);
                return Check(again.IsAlive && ContentCount(again) == 1 && FindByName("PrefabChild").HasTag<SceneLinkContent>(), "redo links it again");
            }
            case 20:
            {
                // New Scene: asks about the unsaved changes; Cancel keeps everything, Don't Save starts the empty scene.
                _smokeScene = _state.ScenePath;
                foreach (var f in new[] { SmokeNewScene, SmokeSavedAs }) File.Delete(Path.Combine(assets.Root, f));
                if (!Check(_state.IsDirty, "dirty before New Scene")) return false;
                Ui.StartNewScene(SmokeNewScene);
                if (!Check(_state.PendingUnsavedAction != null, "New Scene asks about unsaved changes")) return false;
                _state.ResolveUnsaved(UnsavedChoice.Cancel);
                if (!Check(_state.ScenePath == _smokeScene && world.Count > 0 && _state.IsDirty, "Cancel keeps the scene")) return false;
                Ui.StartNewScene(SmokeNewScene);
                _state.ResolveUnsaved(UnsavedChoice.DontSave);
                if (!Check(_state.ScenePath == SmokeNewScene && File.Exists(Path.Combine(assets.Root, SmokeNewScene)) && !_state.IsDirty && world.Count == 0,
                        $"New Scene: {SmokeNewScene} written, the world is empty ({world.Count}) and clean")) return false;
                var refused = false;
                try { _state.NewScene(SmokeNewScene); }
                catch (InvalidOperationException) { refused = true; }
                if (!Check(refused, "New Scene onto an existing file is refused")) return false;
                var e = world.CreateEntity(new Name("InNewScene"), new Transform3D { Rotation = Quaternion.Identity, Scale = Vector3.One }, new Authored());
                Ui.Context.RecordCreated(e);
                Ui.SaveSceneAs(SmokeSavedAs);
                var text = File.ReadAllText(Path.Combine(assets.Root, SmokeSavedAs));
                return Check(_state.ScenePath == SmokeSavedAs && !_state.IsDirty && text.Contains("InNewScene", StringComparison.Ordinal),
                    "Save Scene As wrote the new file and the editor edits it now");
            }
            case 21:
            {
                _state.OpenScene(_smokeScene);
                _state.ScenePath = _smokeScene;
                foreach (var f in new[] { SmokeSavedPrefab, SmokeNewScene, SmokeSavedAs }) File.Delete(Path.Combine(assets.Root, f));
                return Check(!_state.IsDirty && _state.ScenePath == _smokeScene, "back on " + _smokeScene);
            }
            case 22:
            {
                // The saved scene holds a linked instance of the renamed prefab. Reload the game code: the editor
                // restarts and restores the world from the session snapshot (steps from AfterReloadStep on).
                if (!Check(!_state.IsDirty && LinkTo(SmokePrefabRenamed).IsAlive, "before the reload: saved, with a linked instance")) return false;
                _smokeAuthoringReload = true;
                StartReload();
                return true;
            }
            case 23:
                return false; // the reload exits this process

            case AfterReloadStep:
            {
                // #1: after a reload the instance's content is authored like its root, so Make Local + Save keeps it.
                var root = LinkTo(SmokePrefabRenamed);
                if (!Check(root.IsAlive && root.Has<Authored>() && ContentCount(root) == 2
                           && root.Children.All(c => !c.HasTag<SceneLinkContent>() || c.Has<Authored>()),
                        $"after the reload the linked instance is back with {ContentCount(root)} authored content entities")) return false;
                Ui.Hierarchy.MakeLocal(root);
                _state.SaveScene(_state.ScenePath);
                var text = File.ReadAllText(Path.Combine(assets.Root, _state.ScenePath));
                return Check(text.Contains("PartA", StringComparison.Ordinal) && text.Contains("PartB", StringComparison.Ordinal),
                    "reload, Make Local, Save: the saved scene keeps the instance's children");
            }
            case AfterReloadStep + 1:
            {
                // #2: a rename conflict must not discard unsaved edits.
                var edit = world.CreateEntity(new Name("UnsavedEdit"), new Transform3D { Rotation = Quaternion.Identity, Scale = Vector3.One }, new Authored());
                Ui.Context.RecordCreated(edit);
                if (!Check(_state.IsDirty, "an unsaved edit")) return false;
                var type = GameTypes.FindDataAssets().First(d => d.Assembly == _game);
                foreach (var f in new[] { SmokeConflictSource, SmokeConflictTarget }) File.Delete(Path.Combine(assets.Root, f));
                if (!Check(Ui.AssetBrowser.CreateDataAsset(type, SmokeConflictSource, out var e1) && Ui.AssetBrowser.CreateDataAsset(type, SmokeConflictTarget, out var e2),
                        "two data assets created")) return false;
                _state.SelectedAsset = null;
                var data = _app.Resources.Get<DataAssets>();
                var source = data.LoadNow(SmokeConflictSource);
                var target = data.LoadNow(SmokeConflictTarget); // in use, and cached under the path the rename wants
                File.Delete(Path.Combine(assets.Root, SmokeConflictTarget));
                var refused = Ui.AssetBrowser.Move(SmokeConflictSource, SmokeConflictTarget);
                if (!Check(refused == null && FindByName("UnsavedEdit").IsAlive && _state.IsDirty && File.Exists(Path.Combine(assets.Root, SmokeConflictSource)),
                        "a rename onto an asset in use is refused before any file changes; the unsaved edit is kept")) return false;
                assets.Release(target); // unused now: the rename evicts it
                var moved = Ui.AssetBrowser.Move(SmokeConflictSource, SmokeConflictTarget);
                var ok = moved != null && FindByName("UnsavedEdit").IsAlive && _state.IsDirty && File.Exists(Path.Combine(assets.Root, SmokeConflictTarget))
                         && assets.GetPath(source)?.EndsWith("ConflictTarget.data.json", StringComparison.OrdinalIgnoreCase) == true;
                assets.Release(source);
                return Check(ok, "a rename onto an unused cached asset evicts it and re-keys; the unsaved edit is kept");
            }
            case AfterReloadStep + 2:
            {
                // Clean up the smoke's files (the scene keeps its local copy of the prefab).
                foreach (var f in new[] { SmokePrefabRenamed, SmokeData, SmokeConflictSource, SmokeConflictTarget })
                    File.Delete(Path.Combine(assets.Root, f));
                _state.SaveScene(_state.ScenePath);
                Note("authoring: add component/script, linked prefab refresh, make local, data asset, rename, keep changes, unsaved prompt, save as prefab, new scene, save scene as, reload + make local + save, rename conflict");
                // #3: games started from the editor die with it. Needs a client and a server project.
                if (_project.ClientProjectPath == null || _project.ServerProjectPath == null)
                {
                    SmokeDone(true, "authoring (no server project: crash cleanup not checked)");
                    return true;
                }
                RunServerAndClients(1, 7791, ["--smoke", "60"]);
                _smokeDeadline = t + 180;
                return true;
            }
            case AfterReloadStep + 3:
            {
                string[] names = [Path.GetFileNameWithoutExtension(_project.ServerProjectPath!), Path.GetFileNameWithoutExtension(_project.ClientProjectPath!)];
                var running = names.All(n => { var ps = System.Diagnostics.Process.GetProcessesByName(n); foreach (var x in ps) x.Dispose(); return ps.Length > 0; });
                if (!running)
                {
                    if (t > _smokeDeadline) SmokeDone(false, "the server and client didn't start");
                    return false;
                }
                File.WriteAllLines(Path.Combine(_project.StateDirectory, "smoke-crash.txt"), names);
                Note($"server and client running ({_processes.RunningCount} tracked); killing the editor process to simulate a crash");
                Console.Out.Flush();
                System.Diagnostics.Process.GetCurrentProcess().Kill(); // no shutdown handlers run: a crash as far as cleanup goes
                return true;
            }
        }
        return false;
    }

    /// <summary>The linked instance whose source path ends with <paramref name="file"/>, or none.</summary>
    private Entity LinkTo(string file)
    {
        var assets = _app.Resources.Get<AssetServer>();
        foreach (var chunk in _app.World.Query<SceneLink>().Chunks)
        {
            var links = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < links.Length; i++)
                if (assets.GetPath(links[i].Scene.Id)?.EndsWith(file, StringComparison.OrdinalIgnoreCase) == true) return entities[i];
        }
        return default;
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
