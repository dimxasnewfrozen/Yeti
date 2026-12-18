using Microsoft.Extensions.Logging;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Graphics;

namespace Yeti.Editor.Checks;

/// <summary>--editor-m17test: the Animation Graph panel on a live animated character.</summary>
internal sealed partial class EditorChecks
{
    private const string M17Graph = "editor-m17check" + AnimationGraph.Suffix;

    /// <summary>Runs the M17 check (set by the plugin from <c>--editor-m17test</c>).</summary>
    public bool M17 { get; init; }

    private Entity _m17Robot;
    private string? _m17Root;
    private int _m17Frames;
    private double _m17Wait;
    private string? _m17Graph, _m17Tree, _m17BakeScene;
    private bool _m17Own;
    private string[] _m17States = [];

    private void RunM17Test()
    {
        const string check = "M17test";
        var now = _app.Time.RealElapsed;
        var panel = _state.AnimationGraph;
        switch (_testPhase)
        {
            case 0 when now >= 1.0:
            {
                if (panel == null) { Fail(check, "the Animation Graph panel exists"); return; }
                foreach (var chunk in _app.World.Query<AnimationGraphPlayer>().Chunks)
                {
                    if (chunk.Length == 0 || !chunk.Entities[0].Has<Animator>()) continue;
                    _m17Robot = chunk.Entities[0];
                    break;
                }
                if (_m17Robot.IsAlive && _app.Resources.Get<AssetServer>().GetPath(_m17Robot.Get<AnimationGraphPlayer>().Graph.Id) is { } existing)
                {
                    // The sample's own character and graph (Sandbox3D's hero): edit it in memory, never saved.
                    _state.Selected = _m17Robot;
                    Check(check, "the panel opens from the Window list", _state.ShowPanel(AnimationGraphPanel.WindowTitle));
                    var opened = panel.Open(existing);
                    Check(check, "the character's graph opens", opened?.Graph?.Layers is { Length: > 0 }, existing);
                    if (opened == null) { Finish(check); return; }
                    panel.SetCharacter(_m17Robot);
                    _m17Graph = opened.Path;
                    _m17Own = false;
                    _testPhase = 1;
                    _m17Wait = now + 0.5;
                    break;
                }
                foreach (var chunk in _app.World.Query<Animator>().Chunks)
                {
                    if (chunk.Length == 0) continue;
                    _m17Robot = chunk.Entities[0];
                    break;
                }
                if (!_m17Robot.IsAlive)
                {
                    _log.LogInformation("{Check}: no animated character in this sample: skipped", check);
                    Finish(check, "skipped (no Animator)");
                    return;
                }
                var models = _app.Resources.Get<Models>();
                var clips = _m17Robot.Get<Animator>().Animations;
                string Clip(int i) => models.ClipName(clips, Math.Min(i, models.ClipCount(clips) - 1)) ?? "";
                _m17Root = _app.Resources.Get<AssetServer>().Root;
                File.WriteAllText(Path.Combine(_m17Root, M17Graph), $$"""
                    { "type": "yeti.animation-graph", "version": 1, "data": {
                      "Layers": [ { "Name": "Base", "Entry": "Idle",
                        "States": [ { "Name": "Idle", "Clip": "{{Clip(0)}}" }, { "Name": "Move", "Tree": "Locomotion" }, { "Name": "Wave", "Clip": "{{Clip(2)}}", "Loop": false } ],
                        "Transitions": [
                          { "From": "*", "To": "Wave", "Conditions": [ { "Parameter": "wave", "Op": "True" } ], "Duration": 0.1 },
                          { "From": "Idle", "To": "Move", "Conditions": [ { "Parameter": "speed", "Op": "Greater", "Value": 0.1 } ] },
                          { "From": "Wave", "To": "Idle", "ExitTime": 0.9 } ] } ],
                      "BlendTrees": [ { "Name": "Locomotion", "Kind": "Directional2D", "ParameterX": "x", "ParameterY": "y", "Children": [
                        { "Clip": "{{Clip(0)}}", "Position": [0, 0] }, { "Clip": "{{Clip(3)}}", "Position": [0, 1] }, { "Clip": "{{Clip(4)}}", "Position": [1, 0] } ] } ] } }
                    """);
                _state.Selected = _m17Robot;
                Check(check, "the panel opens from the Window list", _state.ShowPanel(AnimationGraphPanel.WindowTitle));
                var doc = panel.Open(M17Graph);
                Check(check, "the graph opens", doc?.Graph != null);
                if (doc == null) { Finish(check); return; }
                panel.SetCharacter(_m17Robot);
                var p = new AnimationParameters();
                p.SetFloat("speed", 0);
                p.SetFloat("x", 0.3f);
                p.SetFloat("y", 0.8f);
                p.SetTrigger("wave");
                p.ResetTrigger("wave");
                _ui.Context.SetComponent(_m17Robot, p);
                _ui.Context.SetComponent(_m17Robot, new AnimationGraphPlayer(_app.Resources.Get<DataAssets>().LoadNow<AnimationGraph>(M17Graph)));
                _m17Graph = M17Graph;
                _m17Own = true;
                _testPhase = 1;
                _m17Wait = now + 0.5;
                break;
            }
            case 1 when now >= _m17Wait:
            {
                var animators = _app.Resources.Get<Animators>();
                var live = animators.TryGetLayerState(_m17Robot, 0, out var layer);
                var doc = panel!.Document!;
                var states = doc.Graph!.Layers![0].States!;
                var entry = GraphEdit.EffectiveEntry(doc.Graph.Layers[0]);
                Check(check, "the graph runs on the character (TryGetLayerState)", live && layer.State != null, layer.ToString());
                _m17States = Array.ConvertAll(states, st => st.Name ?? "");
                _m17Tree = doc.Graph.BlendTrees is { Length: > 0 } trees ? trees[0].Name : null;
                var count = states.Length;
                _ = entry;
                var undo = _undo;
                var steps = undo.Count;
                var dirtyScene = _state.IsDirty;
                doc.Edit(undo, (g, l) => { GraphEdit.AddState(g, 0, "Extra"); l.Set("Base", "Extra", new System.Numerics.Vector2(420, 200)); });
                Check(check, "an edit is one undo step", undo.Count == steps + 1);
                Check(check, "a graph edit doesn't mark the scene unsaved", _state.IsDirty == dirtyScene);
                Check(check, "the panel shows the edit", doc.Graph!.Layers![0].States!.Length == count + 1);
                _ui.Context.Undo();
                Check(check, "undo removes it", doc.Graph!.Layers![0].States!.Length == count);
                _ui.Context.Redo();
                Check(check, "redo brings it back", doc.Graph!.Layers![0].States!.Length == count + 1);
                _ui.Context.Undo(); // leave the sample's graph as it was
                var bones = animators.BoneCount(_m17Robot);
                var tree = panel.CharacterBones;
                Check(check, "the mask bone tree covers the skeleton", bones > 0 && tree != null && tree.Order.Length == bones && tree.Depth.Max() > 0, $"{bones} bones");
                Check(check, "PlayState jumps to a state", animators.PlayState(_m17Robot, _m17States[^1], 0, 0.2f));
                panel.SelectForCheck(state: _m17States[0]);
                _testPhase = 2;
                _m17Frames = 0;
                break;
            }
            case 2:
            {
                // Draw every inspector the panel has, a few frames each (exceptions would surface in the log and fail).
                _m17Frames++;
                if (_m17Frames == 4) panel!.SelectForCheck(transition: 0);
                if (_m17Frames == 8 && _m17Tree != null) panel!.SelectForCheck(tree: _m17Tree);
                if (_m17Frames == 12) panel!.SelectForCheck(any: true);
                if (_m17Frames == 16) panel!.SelectForCheck(state: _m17States[Math.Min(1, _m17States.Length - 1)]);
                if (_m17Frames == 18) panel!.SelectForCheck(state: _m17States[0]);
                if (_m17Frames == 30)
                {
                    _app.Resources.Get<Window>().Screenshot("editor-m17-graph.png");
                    _testPhase = 3;
                    _m17Wait = now + 0.3;
                }
                break;
            }
            case 3 when now >= _m17Wait:
            {
                if (_m17Own)
                    foreach (var file in (ReadOnlySpan<string>)[M17Graph, GraphLayout.PathFor(M17Graph)])
                        try { File.Delete(Path.Combine(_m17Root!, file)); } catch (IOException) { }
                var nav = _state.Navigation;
                if (nav == null)
                {
                    Finish(check, "no navigation in this sample: navmesh steps skipped");
                    break;
                }
                // The navmesh view, the controller gizmos and Bake on the sample's own level.
                _state.ShowPanel(AnimationGraphPanel.WindowTitle); // keep the panel list stable; close it for the view
                foreach (var p in _app.Resources.Get<EditorExtensions>().Panels)
                    if (p.Panel.Title == AnimationGraphPanel.WindowTitle) p.Open = false;
                _state.ShowPanel(NavigationTools.WindowTitle);
                nav.Show = true;
                _state.ShowControllers = true;
                Check(check, "the sample's navmesh is there", nav.Nav.IsReady || nav.Nav.SourceCount > 0);
                _m17BakeScene = "editor-m17check.scene.json";
                Check(check, "Bake starts", nav.Baker.Start(_m17BakeScene, nav.Settings), nav.Baker.Message);
                _m17Wait = now + 60;
                _testPhase = 4;
                break;
            }
            case 4:
            {
                var nav = _state.Navigation!;
                var bake = nav.Baker.Poll();
                if (bake == NavBakeState.Running)
                {
                    if (now > _m17Wait) Fail(check, "the bake finishes within 60 s");
                    break;
                }
                Check(check, "Bake saves <scene>.navmesh", bake == NavBakeState.Saved && File.Exists(Path.Combine(_app.Resources.Get<AssetServer>().Root, "editor-m17check.navmesh")), nav.Baker.Message);
                Check(check, "Use this navmesh loads it", nav.Baker.Use("editor-m17check.navmesh"), nav.Baker.Message);
                _m17Wait = now + 1.5;
                _testPhase = 5;
                break;
            }
            case 5 when now >= _m17Wait:
            {
                var nav = _state.Navigation!;
                Check(check, "the view has triangles", nav.View.TriangleCount > 0, nav.View.TriangleCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _app.Resources.Get<Window>().Screenshot("editor-m17-navmesh.png");
                _m17Wait = now + 0.3;
                _testPhase = 6;
                break;
            }
            case 6 when now >= _m17Wait:
                // Back to the sample's own navmesh file; remove the check's.
                try { File.Delete(Path.Combine(_app.Resources.Get<AssetServer>().Root, "editor-m17check.navmesh")); } catch (IOException) { }
                Finish(check);
                break;
        }
    }
}
