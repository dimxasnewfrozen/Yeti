using System.Numerics;
using System.Text.Json.Nodes;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>
/// <c>--smoke-gameplay</c>: the M17 gameplay packages in a project. It makes the opened project use Physics3D,
/// Yeti.Navigation and its physics bridge (a wrapper game plugin; a few colliders, an agent and a
/// character controller made after the reload), adds an animation graph asset, then Rebuild &amp; Reload. After the reload
/// (<c>--smoke-gameplay-check</c>) it checks the editor found the packages, bakes the navmesh through the Navigation
/// panel, shows it (View &gt; Navigation), opens the graph in the Animation Graph panel, takes a screenshot of each
/// (<c>yeti-editor-navmesh.png</c>, <c>yeti-editor-animgraph.png</c>), and puts the project files back.
/// </summary>
internal sealed partial class ProjectHost
{
    private const string GameplaySmokeFile = "YetiEditorSmokeGameplay.cs";
    private const string GameplaySmokeGraph = "yeti-smoke" + Yeti.Graphics.AnimationGraph.Suffix;
    private bool _gameplaySmokeReload;
    private double _gameplaySmokeDeadline;
    private int _gameplaySmokeStage;

    /// <summary>Before the reload: switches the project to the wrapper plugin and the navigation packages.</summary>
    private void SmokeGameplayEdit()
    {
        try
        {
            var dir = Path.GetDirectoryName(_project.GameplayProjectPath)!;
            var csproj = _project.GameplayProjectPath;
            File.Copy(csproj, csproj + ".smoke-backup", overwrite: true);
            File.Copy(_project.FilePath, _project.FilePath + ".smoke-backup", overwrite: true);
            var xml = File.ReadAllText(csproj);
            const string refs = "<YetiReference Include=\"Yeti.Physics3D\" /><YetiReference Include=\"Yeti.Navigation\" /><YetiReference Include=\"Yeti.Navigation.Physics3D\" />";
            File.WriteAllText(csproj, xml.Replace("</Project>", $"  <ItemGroup>{refs}</ItemGroup>\n</Project>", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(dir, GameplaySmokeFile), WrapperSource(_project.GamePlugin));

            var json = JsonNode.Parse(File.ReadAllText(_project.FilePath))!;
            json["gamePlugin"] = "YetiEditorSmoke.GameplayPlugin";
            File.WriteAllText(_project.FilePath, json.ToJsonString(YetiProject.Json));

            File.WriteAllText(Path.Combine(_project.AssetsPath, GameplaySmokeGraph), GraphJson);
            _log.Add("Smoke: the project now uses Physics3D and Yeti.Navigation; rebuilding.");
            _gameplaySmokeReload = true;
            _state.MarkSaved();
            StartReload();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            SmokeDone(false, "couldn't edit the project: " + e.Message);
        }
    }

    /// <summary>After the reload, one step per frame.</summary>
    private void SmokeGameplayStep()
    {
        var t = _app.Time.RealElapsed;
        var nav = _state.Navigation;
        switch (_gameplaySmokeStage)
        {
            case 0:
                RestoreGameplaySmokeFiles();
                if (nav == null) { SmokeDone(false, "the reloaded editor didn't find Yeti.Navigation (NavigationTools)"); return; }
                if (_state.Controllers == null) { SmokeDone(false, "no character controller gizmos (Physics3D not found)"); return; }
                // A small level (the session restore replaces the world, so it's made here, after the reload): static
                // colliders to bake from, an agent, and a character controller, selected for its gizmo.
                var w = _app.World;
                w.CreateEntity(new Yeti.Transforms.Transform3D(new Vector3(0, -0.1f, 0)), Yeti.Physics3D.RigidBody3D.Static, Yeti.Physics3D.Collider3D.Box(new Vector3(20, 0.2f, 20)));
                w.CreateEntity(new Yeti.Transforms.Transform3D(new Vector3(3, 1, 0)), Yeti.Physics3D.RigidBody3D.Static, Yeti.Physics3D.Collider3D.Box(new Vector3(1, 2, 8)));
                w.CreateEntity(new Yeti.Transforms.Transform3D(new Vector3(-4, 1, -3)), Yeti.Physics3D.RigidBody3D.Static, Yeti.Physics3D.Collider3D.Box(new Vector3(3, 2, 1)));
                w.CreateEntity(new Yeti.Transforms.Transform3D(new Vector3(-6, 0, 4)), new Yeti.Navigation.NavAgent());
                _state.Selected = w.CreateEntity(new Yeti.Transforms.Transform3D(new Vector3(-2, 0.02f, 3)),
                    new Yeti.Physics3D.CharacterController3D { Radius = 0.4f, Height = 1.8f, Offset = new Vector3(0, 0.9f, 0) });
                _app.NotifyWorldRestored();
                _state.ShowPanel(NavigationTools.WindowTitle);
                nav.Show = true;
                _state.ShowControllers = true;
                if (!nav.Baker.Start(_state.ScenePath, nav.Settings)) { SmokeDone(false, "the bake didn't start: " + nav.Baker.Message); return; }
                _gameplaySmokeDeadline = t + 60;
                _gameplaySmokeStage = 1;
                break;
            case 1:
                var state = nav!.Baker.Poll();
                if (state == NavBakeState.Running)
                {
                    if (t > _gameplaySmokeDeadline) SmokeDone(false, "the bake didn't finish in 60 s");
                    return;
                }
                if (state != NavBakeState.Saved) { SmokeDone(false, "bake: " + nav.Baker.Message); return; }
                _gameplaySmokeDeadline = t + 5;
                _gameplaySmokeStage = 2;
                break;
            case 2:
                if (!nav!.Nav.IsReady)
                {
                    if (t > _gameplaySmokeDeadline) SmokeDone(false, "the baked navmesh wasn't applied");
                    return;
                }
                if (!nav.Baker.Use(nav.Baker.TargetPath!)) { SmokeDone(false, "use: " + nav.Baker.Message); return; }
                _gameplaySmokeDeadline = t + 1.5; // let the view settle
                _gameplaySmokeStage = 3;
                break;
            case 3 when t > _gameplaySmokeDeadline:
                _window.Screenshot("yeti-editor-navmesh.png"); // taken at the end of this frame: open the graph panel next frame
                _gameplaySmokeStage = 5;
                break;
            case 5:
                _state.ShowPanel(AnimationGraphPanel.WindowTitle);
                if (_state.AnimationGraph?.Open(GameplaySmokeGraph) is not { Graph: { } graph }) { SmokeDone(false, "the Animation Graph panel couldn't open " + GameplaySmokeGraph); return; }
                if (graph.Layers?[0].States?.Length != 3) { SmokeDone(false, "the opened graph doesn't have its 3 states"); return; }
                _gameplaySmokeDeadline = t + 1.5;
                _gameplaySmokeStage = 4;
                break;
            case 4 when t > _gameplaySmokeDeadline:
                _window.Screenshot("yeti-editor-animgraph.png");
                var triangles = nav!.Nav.Triangles.Fill();
                try { File.Delete(Path.Combine(_project.AssetsPath, GameplaySmokeGraph)); } catch (IOException) { }
                SmokeDone(true, $"gameplay packages: the project with Yeti.Navigation reloaded; baked and saved {nav.Baker.TargetPath} ({triangles} triangles); "
                    + "controllers, the navmesh view and the Animation Graph panel shown");
                break;
        }
    }

    private void RestoreGameplaySmokeFiles()
    {
        try
        {
            foreach (var file in (ReadOnlySpan<string>)[_project.GameplayProjectPath, _project.FilePath])
                if (File.Exists(file + ".smoke-backup")) File.Move(file + ".smoke-backup", file, overwrite: true);
            var source = Path.Combine(Path.GetDirectoryName(_project.GameplayProjectPath)!, GameplaySmokeFile);
            if (File.Exists(source)) File.Delete(source);
        }
        catch (IOException e) { _log.Add("Could not restore the project after the smoke: " + e.Message, OutputKind.Warning); }
    }

    private static string WrapperSource(string gamePlugin) => $$"""
        // Added by YetiEditor --smoke-gameplay; removed after the check.
        using Yeti;
        using Yeti.Navigation;
        using Yeti.Navigation.Physics3D;
        using Yeti.Physics3D;

        namespace YetiEditorSmoke;

        public sealed class GameplayPlugin : IPlugin
        {
            public void Build(App app)
            {
                app.AddPlugin(new {{gamePlugin}}());
                app.AddPlugin(new Physics3DPlugin());
                app.AddPlugin(new NavigationPlugin());
                app.AddPlugin(new NavigationPhysics3DPlugin());
            }
        }
        """;

    private const string GraphJson = """
        {
          "type": "yeti.animation-graph",
          "version": 1,
          "data": {
            "Layers": [ { "Name": "Base", "Entry": "Idle",
              "States": [ { "Name": "Idle", "Clip": "Idle" }, { "Name": "Move", "Tree": "Locomotion" }, { "Name": "Jump", "Clip": "Jump", "Loop": false } ],
              "Transitions": [
                { "From": "*", "To": "Jump", "Conditions": [ { "Parameter": "jump", "Op": "True" } ], "Duration": 0.1 },
                { "From": "Idle", "To": "Move", "Conditions": [ { "Parameter": "speed", "Op": "Greater", "Value": 0.1 } ] },
                { "From": "Move", "To": "Idle", "Conditions": [ { "Parameter": "speed", "Op": "Less", "Value": 0.1 } ] },
                { "From": "Jump", "To": "Idle", "ExitTime": 0.9 } ] } ],
            "BlendTrees": [ { "Name": "Locomotion", "Kind": "Simple1D", "ParameterX": "speed", "Children": [
              { "Clip": "Walk", "Threshold": 1 }, { "Clip": "Run", "Threshold": 4 } ] } ]
          }
        }
        """;
}
