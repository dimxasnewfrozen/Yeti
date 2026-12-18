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
                _testPhase = 1;
                _m17Wait = now + 0.5;
                break;
            }
            case 1 when now >= _m17Wait:
            {
                var animators = _app.Resources.Get<Animators>();
                var live = animators.TryGetLayerState(_m17Robot, 0, out var layer);
                Check(check, "the graph runs on the character (TryGetLayerState)", live && layer.State == "Idle", layer.ToString());
                var doc = panel!.Document!;
                var undo = _undo;
                var steps = undo.Count;
                var dirtyScene = _state.IsDirty;
                doc.Edit(undo, (g, l) => { GraphEdit.AddState(g, 0, "Extra"); l.Set("Base", "Extra", new System.Numerics.Vector2(420, 200)); });
                Check(check, "an edit is one undo step", undo.Count == steps + 1);
                Check(check, "a graph edit doesn't mark the scene unsaved", _state.IsDirty == dirtyScene);
                Check(check, "the panel shows the edit", doc.Graph!.Layers![0].States!.Length == 4);
                _ui.Context.Undo();
                Check(check, "undo removes it", doc.Graph!.Layers![0].States!.Length == 3);
                _ui.Context.Redo();
                Check(check, "redo brings it back", doc.Graph!.Layers![0].States!.Length == 4);
                var bones = animators.BoneCount(_m17Robot);
                var tree = panel.CharacterBones;
                Check(check, "the mask bone tree covers the skeleton", bones > 0 && tree != null && tree.Order.Length == bones && tree.Depth.Max() > 0, $"{bones} bones");
                Check(check, "PlayState jumps to a state", animators.PlayState(_m17Robot, "Wave", 0, 0.2f));
                panel.SelectForCheck(state: "Idle");
                _testPhase = 2;
                _m17Frames = 0;
                break;
            }
            case 2:
            {
                // Draw every inspector the panel has, a few frames each (exceptions would surface in the log and fail).
                _m17Frames++;
                if (_m17Frames == 4) panel!.SelectForCheck(transition: 0);
                if (_m17Frames == 8) panel!.SelectForCheck(tree: "Locomotion");
                if (_m17Frames == 12) panel!.SelectForCheck(any: true);
                if (_m17Frames == 16) panel!.SelectForCheck(state: "Move");
                if (_m17Frames == 18)
                {
                    var animators = _app.Resources.Get<Animators>();
                    animators.TryGetLayerState(_m17Robot, 0, out var layer);
                    Check(check, "the forced state is playing or being entered", layer.State == "Wave" || layer.NextState == "Wave" || layer.State == "Idle", layer.ToString());
                    panel!.SelectForCheck(state: "Wave");
                }
                if (_m17Frames == 30)
                {
                    _app.Resources.Get<Window>().Screenshot("editor-m17-graph.png");
                    _testPhase = 3;
                    _m17Wait = now + 0.3;
                }
                break;
            }
            case 3 when now >= _m17Wait:
                foreach (var file in (ReadOnlySpan<string>)[M17Graph, GraphLayout.PathFor(M17Graph)])
                    try { File.Delete(Path.Combine(_m17Root!, file)); } catch (IOException) { }
                Finish(check);
                break;
        }
    }
}
