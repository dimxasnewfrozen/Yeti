using System.Globalization;
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.UI;

namespace Wildwood.Client;

/// <summary>
/// The developer panel (F1): the GPU frame, the time of day, the quality tier, anisotropy and tone mapper, the Measure
/// row, and every <see cref="Feature"/> with its GPU time beside its fallback's. It shows and edits
/// <see cref="DevLook"/> and nothing else. Its entities are made the first time it opens.
/// </summary>
internal sealed class DevPanelSystem(DevState state, InputAction toggle) : GameSystem
{
    /// <summary>Seconds between refreshes of the GPU times.</summary>
    private const double Period = 0.5;

    private const float Row = 25f, LabelWidth = 160f, CostWidth = 200f, ColumnWidth = 408f;
    private static readonly Color Quiet = new(170, 180, 195), Cost = new(150, 220, 160), Accent = new(255, 214, 140);
    private static readonly ToneMapper[] Curves = Enum.GetValues<ToneMapper>();
    private static readonly int[] Anisotropies = [1, 2, 4, 8, 16];

    private readonly FeatureCell[] _cells = new FeatureCell[Features.Rows.Length];
    private Entity _canvas, _frame, _hour, _hourLabel, _tier, _anisotropy, _curve, _measured, _measure, _result, _reset, _close;
    private int _feature;
    private double _next;

    /// <summary>One feature's widgets, and the last times measured for it and its fallback.</summary>
    private sealed class FeatureCell
    {
        public Entity Toggle, Text;
        public double LastOn = double.NaN, LastFallback = double.NaN;
    }

    protected override void OnUpdate()
    {
        if (toggle.WasPressed) state.Open = !state.Open;
        if (!state.Open && !_canvas.IsAlive) return;
        if (!_canvas.IsAlive) Build();
        if (state.Open) Read(Resources.Get<UiEvents>());
        if (state.Open == _canvas.HasTag<UiHidden>())
        {
            if (state.Open) _canvas.RemoveTag<UiHidden>();
            else
            {
                _canvas.AddTag<UiHidden>();
                Resources.Get<UiFocus>().ClearFocus();
            }
        }
        if (state.Open) Show();
    }

    /// <summary>Takes the clicks into the overrides.</summary>
    private void Read(UiEvents events)
    {
        var look = state.Look;
        var probes = Resources.Get<FrameTimeProbes>();
        if (events.WasClicked(_close)) state.Open = false;
        if (probes.Running) return; // the probe switches the feature itself
        if (events.WasClicked(_measured)) _feature = (_feature + 1) % Features.Rows.Length;
        foreach (var row in Features.Rows)
            if (events.TryGetValueChanged(_cells[(int)row.Feature].Toggle, out var on) && DevTools.Missing(App, state, row.Feature) == null)
                look[row.Feature] = on != 0f;
        if (events.TryGetValueChanged(_hour, out var hour)) look.Hour = hour;
        if (events.WasClicked(_curve)) look.Curve = Next(Curves, look.Curve ?? look.Authored.Post.ToneMapping.Mode);
        if (events.WasClicked(_anisotropy) && state.Backend != "raylib") look.Anisotropy = Next(Anisotropies, Resources.Get<RenderQuality>().Anisotropy);
        if (events.WasClicked(_tier) && Resources.TryGet<QualityTiers>(out var tiers))
        {
            look.Tier = tiers.Tiers[(tiers.Tiers.IndexOf(tiers.Current) + 1) % tiers.Tiers.Count].Name;
            look.Anisotropy = null; // each tier has its own
        }
        if (events.WasClicked(_reset)) look.Reset();
        if (events.WasClicked(_measure) && DevTools.Missing(App, state, (Feature)_feature) == null)
        {
            state.Probe = MeasureSystem.Probe(look, (Feature)_feature);
            probes.Start(state.Probe);
        }
    }

    private static T Next<T>(T[] values, T now) => values[(Array.IndexOf(values, now) + 1) % values.Length];

    /// <summary>Writes the overrides (or the level's look) into the widgets each frame, and the texts twice a second or after a click.</summary>
    private void Show()
    {
        var look = state.Look;
        foreach (var row in Features.Rows)
            _cells[(int)row.Feature].Toggle.Get<UiToggle>().Value = look[row.Feature] && DevTools.Missing(App, state, row.Feature) == null;
        _hour.Get<UiSlider>().Value = look.Hour ?? look.Authored.Hours;
        var events = Resources.Get<UiEvents>();
        if (App.Time.RealElapsed < _next && events.Clicked.IsEmpty && events.ValueChanged.IsEmpty) return;
        _next = App.Time.RealElapsed + Period;

        var minute = (int)MathF.Round(_hour.Get<UiSlider>().Value * 60f);
        Set(_hourLabel, string.Create(CultureInfo.InvariantCulture, $"Time of day {minute / 60:00}:{minute % 60:00}"));
        Set(_curve, (look.Curve ?? look.Authored.Post.ToneMapping.Mode).ToString());
        Set(_anisotropy, state.Backend == "raylib" ? "not on this backend" : string.Create(CultureInfo.InvariantCulture, $"{Resources.Get<RenderQuality>().Anisotropy}x"));
        Set(_tier, Resources.TryGet<QualityTiers>(out var tiers) ? tiers.Current.Name : "no tiers in this run");
        Set(_measured, Features.Rows[_feature].Label);
        ShowMeasurement();
        ShowTimes();
    }

    private void ShowMeasurement()
    {
        var gpu = Resources.Get<GpuPassTimings>().Supported;
        var text = state.Probe switch
        {
            { Running: true } p => string.Create(CultureInfo.InvariantCulture, $"Measuring {p.Feature}... {(int)(p.Progress * 100)}%"),
            _ when DevTools.Missing(App, state, (Feature)_feature) is { } missing => missing,
            { Result: { } r } => string.Create(CultureInfo.InvariantCulture,
                $"{r.Feature} {r.Label}: {r.DeltaMilliseconds:+0.000;-0.000;0.000} ms +/-{r.SpreadMilliseconds:0.000} (on {r.OnMilliseconds:0.000}, off {r.OffMilliseconds:0.000})"),
            _ => gpu ? "GPU time against the fallback; hold still" : "Frame time delta; hold still",
        };
        Set(_result, text);
    }

    private void ShowTimes()
    {
        var timings = Resources.Get<GpuPassTimings>();
        Set(_frame, timings.Supported
            ? $"GPU frame {Features.Ms(timings.FrameMilliseconds)} ms; camera pass (cam) {Features.Ms(timings.Median(FeatureRow.Camera))} ms"
            : "No GPU timestamps here: Measure gives the frame time delta");
        foreach (var row in Features.Rows)
        {
            var cell = _cells[(int)row.Feature];
            var missing = DevTools.Missing(App, state, row.Feature);
            Set(cell.Text, missing ?? (timings.Supported ? Time(row, cell, timings) : ""));
            cell.Text.Get<UiText>().Color = missing != null ? Quiet : Cost;
        }
    }

    /// <summary>A feature's cell: its passes' rolling median, or its fallback's, and the last one measured of the other.</summary>
    private string Time(FeatureRow row, FeatureCell cell, GpuPassTimings timings)
    {
        var look = state.Look;
        var on = look[row.Feature];
        // SSR and GTAO don't run while their ray-traced twins do.
        if (on && ((row.Feature == Feature.Ssr && look[Feature.RtReflections]) || (row.Feature == Feature.Occlusion && look[Feature.RtOcclusion]))) return "RT instead";
        var passes = on ? row.Passes : row.FallbackPasses;
        var value = passes is { Length: > 0 } ? timings.Median(passes) : double.NaN;
        if (on && !double.IsNaN(value)) cell.LastOn = value;
        else if (!double.IsNaN(value)) cell.LastFallback = value;
        return Features.Cell(row, on, value, cell.LastOn, cell.LastFallback);
    }

    private static void Set(Entity label, string text)
    {
        ref var t = ref label.Get<UiText>();
        if (t.Text != text) t.Text = text;
    }

    private void Build()
    {
        _canvas = World.CreateEntity(new UiCanvas { SortOrder = 10 }, new Name("Developer panel"));
        var root = World.CreateEntity(UiRect.TopLeft(new Vector2(12, 12), new Vector2(2 * ColumnWidth + 38, 560)), new UiPanel(new Color(14, 16, 22, 225)),
            new UiStack(UiAxis.Horizontal, 14, controlChildSize: true) { Padding = new Vector4(12) });
        _canvas.AddChild(root);
        Entity left = Column(root), right = Column(root);

        var (title, _) = Line(left, "Developer panel", 190);
        _close = Button(title, "Hide (F1)", 90);
        _reset = Button(title, "Reset", 90);
        _frame = Text(left, "", Cost);
        (var time, _hourLabel) = Line(left, "Time of day", LabelWidth);
        _hour = World.CreateEntity(UiRect.Sized(new Vector2(CostWidth, 20)), new UiSlider(0f, 24f, state.Look.Authored.Hours, 0.05f),
            new UiLayoutElement { PreferredSize = new Vector2(CostWidth, 20) });
        time.AddChild(_hour);
        _tier = Button(Line(left, "Quality tier", LabelWidth).Line, "", CostWidth);
        _anisotropy = Button(Line(left, "Anisotropy", LabelWidth).Line, "", CostWidth);
        _curve = Button(Line(left, "Tone mapper", LabelWidth).Line, "", CostWidth);
        var (measure, _) = Line(left, "Measure", 80);
        _measured = Button(measure, "", 190);
        _measure = Button(measure, "Start", 80);
        _result = Text(left, "", Quiet);

        Section(left, "Image", Feature.Taa, Feature.Exposure);
        Section(right, "Light and air", Feature.Mist, Feature.Pbr);
        Section(right, "Forest", Feature.Wind, Feature.HiZ);
        Section(right, "Shading rate and geometry", Feature.Vrs, Feature.Meshlets);
        Section(right, "Ray tracing", Feature.RtShadows, Feature.RtGi);
        Text(left, "Times: feature | fallback, in ms on the GPU", Quiet);
        Text(left, "cam: inside the camera pass (Measure gives it)", Quiet);
        Text(left, "Reset returns to the level's own look", Quiet);
    }

    private void Section(Entity column, string heading, Feature first, Feature last)
    {
        Text(column, heading, Accent, 16);
        for (var feature = first; feature <= last; feature++)
        {
            var (line, _) = Line(column, Features.Rows[(int)feature].Label, LabelWidth);
            var cell = _cells[(int)feature] = new FeatureCell
            {
                Toggle = World.CreateEntity(UiRect.Sized(new Vector2(Row, Row)), new UiToggle(), new UiLayoutElement { PreferredSize = new Vector2(Row, Row) }),
                Text = World.CreateEntity(UiRect.Sized(new Vector2(CostWidth, Row)), new UiText("", 13, TextAlign.Left) { Color = Cost },
                    new UiLayoutElement { PreferredSize = new Vector2(CostWidth, Row) }),
            };
            line.AddChild(cell.Toggle);
            line.AddChild(cell.Text);
        }
    }

    private Entity Column(Entity parent)
    {
        var column = World.CreateEntity(UiRect.Sized(new Vector2(ColumnWidth, 0)), new UiStack(UiAxis.Vertical, 3, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(ColumnWidth, 0) });
        parent.AddChild(column);
        return column;
    }

    private (Entity Line, Entity Label) Line(Entity column, string text, float width)
    {
        var line = World.CreateEntity(UiRect.Sized(new Vector2(0, Row)), new UiStack(UiAxis.Horizontal, 8, controlChildSize: true),
            new UiLayoutElement { PreferredSize = new Vector2(0, Row) });
        var label = World.CreateEntity(UiRect.Sized(new Vector2(width, Row)), new UiText(text, 16, TextAlign.Left),
            new UiLayoutElement { PreferredSize = new Vector2(width, Row) });
        line.AddChild(label);
        column.AddChild(line);
        return (line, label);
    }

    private Entity Text(Entity column, string content, Color color, float size = 13)
    {
        var text = World.CreateEntity(UiRect.Sized(new Vector2(0, size + 7)), new UiText(content, size, TextAlign.Left) { Color = color },
            new UiLayoutElement { PreferredSize = new Vector2(0, size + 7) });
        column.AddChild(text);
        return text;
    }

    private Entity Button(Entity line, string text, float width)
    {
        var button = World.CreateEntity(UiRect.Sized(new Vector2(width, Row)), new UiButton(), new UiText(text, 15),
            new UiLayoutElement { PreferredSize = new Vector2(width, Row) });
        line.AddChild(button);
        return button;
    }
}
