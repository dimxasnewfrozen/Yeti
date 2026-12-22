using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Editor.Checks;

/// <summary>--editor-prefabtest: a prefab instance with overrides, and a material file.</summary>
internal sealed partial class EditorChecks
{
    /// <summary>Runs the check (set by the plugin from <c>--editor-prefabtest</c>).</summary>
    public bool Prefab { get; init; }

    private const string CheckFolder = "editor-check"; // under the asset root; deleted at the end

    private Entity _instance;
    private double _prefabWait;
    private SharedMaterial _checkMaterial;

    private Entity Bulb => _instance.Children[0].Children[0];

    private void RunPrefabTest()
    {
        const string check = "Prefabtest";
        var now = _app.Time.RealElapsed;
        if (now < _prefabWait) return;
        var window = _app.Resources.Get<Window>();
        var assets = _app.Resources.Get<AssetServer>();
        var folder = Path.Combine(assets.Root, CheckFolder);
        _prefabWait = now + 0.6;
        _log.LogInformation("{Check} step {Step}: {Frame:0} ms a frame, {Entities} entities", check, _testPhase, _app.Time.RealDelta * 1000, _app.World.Count);
        switch (_testPhase++)
        {
            case 0:
                _prefabWait = now + 1.5;
                break;
            case 1:
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                var meshes = _app.Resources.Get<Meshes>();
                var post = _app.World.CreateEntity(new Name("Lamp"), new Transform3D { Position = new Vector3(0, 0, 6), Rotation = Quaternion.Identity, Scale = Vector3.One },
                    new MeshRenderer(meshes.Cylinder(0.1f, 2f), new Material(Color.Gray)), new Authored());
                var bulb = _app.World.CreateEntity(new Name("Bulb"), new Transform3D { Position = new Vector3(0, 2.4f, 0), Rotation = Quaternion.Identity, Scale = Vector3.One },
                    new MeshRenderer(meshes.Sphere(0.5f, 32, 32), new Material(Color.White)), new PointLight { Color = Color.White, Intensity = 1, Range = 8 }, new Authored());
                post.AddChild(bulb);
                _ui.Context.RecordCreated(post);
                _instance = State.SaveAsPrefab(post, CheckFolder + "/lamp.prefab.json");
                Check(check, "a prefab is saved and linked in place", _instance.Has<SceneLink>() && Bulb.Has<PointLight>());
                break;
            }
            case 2:
            {
                var tools = _app.Resources.Get<EditorExtensions>().MaterialTools!;
                var texture = _app.Resources.Get<Textures>().Load("terrain_rock.png");
                Check(check, "a material file is created", tools.Create(CheckFolder + "/rock.material.json",
                    new Material(new Color(235, 190, 140), texture) { Roughness = 0.35f, Metallic = 0.1f }, out _checkMaterial, out var error), error);
                Check(check, "and dropped on a part of the instance", tools.Assign(Bulb, 0, CheckFolder + "/rock.material.json"));
                var light = Bulb.Get<PointLight>();
                _ui.Context.SetComponent(Bulb, light with { Intensity = 3, Color = new Color(255, 214, 150) });
                Undo.CloseMerge();
                Check(check, "a component is added to it", _ui.Inspector.AddComponent(Bulb, typeof(Trail)));
                Check(check, "the instance lists what differs", OverrideView.ItemsOf(_instance).Length == 4, string.Join("; ", OverrideView.ItemsOf(_instance).Select(static o => o.ToString())));
                State.Selected = Bulb;
                _ui.Context.Gui.FocusWindow(EditorUi.InspectorWindow);
                break;
            }
            case 3:
                window.Screenshot("editor-prefab-part.png");
                break;
            case 4:
                State.Selected = _instance;
                break;
            case 5:
                window.Screenshot("editor-prefab-instance.png");
                break;
            case 6:
                State.SelectedAsset = CheckFolder + "/rock.material.json";
                break;
            case 7:
                window.Screenshot("editor-prefab-material.png");
                break;
            case 8:
            {
                // The file changes: the object that uses it draws with the new values, without being touched.
                var materials = _app.Resources.Get<Materials>();
                Check(check, "the material is loaded", materials.TryGet(_checkMaterial, out var rock));
                materials.Set(_checkMaterial, rock with { Roughness = 0.9f });
                Check(check, "an edit of the file reaches its users", materials.Resolve(Bulb.Get<MeshRenderer>().Material).Roughness == 0.9f);

                State.Selected = Bulb;
                _ui.Inspector.Overrides!.Apply(Bulb, static o => o.Field == nameof(PointLight.Intensity));
                Check(check, "one override goes into the prefab", File.ReadAllText(Path.Combine(folder, "lamp.prefab.json")).Contains("\"Intensity\": 3", StringComparison.Ordinal)
                    && OverrideView.ItemsOf(_instance).Length == 3);
                _ui.Inspector.Overrides!.Revert(_instance, static _ => true);
                Check(check, "the rest goes back to the prefab", Bulb.Get<PointLight>() is { Intensity: 3, Color.G: 255 } && !Bulb.Has<Trail>());
                _ui.Context.Undo();
                Check(check, "and undo brings it back", Bulb.Has<Trail>() && OverrideView.ItemsOf(_instance).Length == 3);
                break;
            }
            case 9:
                Check(check, "the selection followed the reload", State.Selected == Bulb);
                Undo.Clear();
                _instance.DeleteTree();
                Directory.Delete(folder, recursive: true);
                Finish(check);
                break;
        }
    }
}
