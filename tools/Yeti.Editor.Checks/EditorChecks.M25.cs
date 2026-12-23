using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Editor.Checks;

/// <summary>--editor-m25test: the scene's look, and several objects in the inspector.</summary>
internal sealed partial class EditorChecks
{
    /// <summary>Runs the check (set by the plugin from <c>--editor-m25test</c>).</summary>
    public bool M25 { get; init; }

    private Entity _m25Look;
    private Entity[] _m25Lights = [];
    private double _m25Wait;
    private int _m25Cascades;

    private void RunM25Test()
    {
        const string check = "M25test";
        var now = _app.Time.RealElapsed;
        if (now < _m25Wait) return;
        var lighting = _app.Resources.Get<Lighting>();
        var window = _app.Resources.Get<Window>();
        _m25Wait = now + 0.5;
        _log.LogInformation("{Check} step {Step}: {Frame:0} ms a frame", check, _testPhase, _app.Time.RealDelta * 1000);
        switch (_testPhase++)
        {
            case 0:
                _m25Wait = now + 1.5;
                break;
            case 1:
                _m25Cascades = lighting.Shadows.Cascades;
                _m25Look = SceneSettings.Create(_ui.Context);
                _ui.Context.SetComponent(_m25Look, new SceneLook
                {
                    ShadowCascades = 3,
                    ShadowResolution = 1024,
                    ContactShadows = new ContactShadows(),
                    WindDirection = new Vector2(1, 0.35f),
                    WindStrength = 1.4f,
                    RayTracing = false,
                });
                _ui.Context.SetComponent(_m25Look, new PostProcess
                {
                    TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = true },
                    Bloom = new Bloom { Enabled = true },
                    ColorGrading = new ColorGrading { Enabled = true, Saturation = 0.2f, Vignette = 0.8f }, // plain to see in the edit view
                });
                Check(check, "the Lighting panel opens", State.ShowPanel("Lighting"));
                break;
            case 2:
                Check(check, "the scene's look applies", lighting.Shadows is { Cascades: 3, Resolution: 1024 } && lighting.ContactShadows.Enabled);
                window.Screenshot("editor-m25-lighting.png");
                State.Play();
                break;
            case 3:
                foreach (var chunk in _app.World.Query<SceneLook>().Chunks) chunk.Span1[0].ShadowCascades = 1;
                break;
            case 4:
                Check(check, "a change while playing applies", lighting.Shadows.Cascades == 1);
                State.Stop();
                break;
            case 5:
                Check(check, "Stop gives the authored look back", lighting.Shadows.Cascades == 3);
                _m25Lights = new Entity[3];
                for (var i = 0; i < 3; i++)
                    _m25Lights[i] = _app.World.CreateEntity(new Name($"Lamp {i + 1}"),
                        new Transform3D { Position = new Vector3(i * 2, 3, 0), Rotation = Quaternion.Identity, Scale = Vector3.One },
                        new SpotLight { Color = Color.White, Intensity = 1 + i, Range = 12, InnerAngle = 20, OuterAngle = 35 });
                _ui.Context.RecordCreated(_m25Lights);
                State.Selected = _m25Lights[0];
                _ui.Context.Gui.FocusWindow(EditorUi.InspectorWindow);
                Ui.HelpShownFor = nameof(SpotLight.OuterAngle);
                break;
            case 6:
                window.Screenshot("editor-m25-fields.png");
                break;
            case 7:
                Ui.HelpShownFor = null;
                foreach (var light in _m25Lights) State.AddToSelection(light);
                break;
            case 8:
                window.Screenshot("editor-m25-mixed.png");
                break;
            case 9:
            {
                var steps = Undo.Count;
                _ui.Inspector.CopyComponent(_m25Lights[0], typeof(SpotLight));
                _ui.Inspector.PasteComponent();
                Check(check, "pasting onto the selection reaches every object", Array.TrueForAll(_m25Lights, static l => l.Get<SpotLight>().Intensity == 1f));
                Check(check, "as one undo step", Undo.Count == steps + 1);
                _ui.Context.Undo();
                Check(check, "which undoes", _m25Lights[2].Get<SpotLight>().Intensity == 3f);
                foreach (var chunk in _app.World.Query<SceneLook>().Chunks) _m25Look = chunk.Entities[0]; // Stop recreated it
                _ui.Context.Delete(_m25Look);
                break;
            }
            case 10:
                Check(check, "without the look the renderer has its own values back", lighting.Shadows.Cascades == _m25Cascades && !lighting.ContactShadows.Enabled);
                Finish(check);
                break;
        }
    }
}
