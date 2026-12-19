using System.Numerics;
using Yeti;
using Yeti.Scenes;
using Yeti.UI;

/// <summary>Small helpers that build the game's retained UI out of entities (a canvas per screen).</summary>
internal static class Ui
{
    public static readonly Color PanelColor = new(20, 24, 34, 230);
    public static readonly Color Dim = new(0, 0, 0, 140);

    /// <summary>A hidden, persistent canvas (it survives scene switches) with a centered column panel.</summary>
    public static Entity Screen(World world, int order, Vector2 size, out Entity column, bool dim = false)
    {
        var canvas = world.CreateEntity(new UiCanvas { SortOrder = order });
        canvas.AddTag<Persistent>();
        canvas.AddTag<UiHidden>();
        if (dim) canvas.Add(new UiPanel(Dim));
        column = Child(canvas, UiRect.Center(size), new UiPanel(PanelColor));
        column.Add(new UiStack(UiAxis.Vertical, 14, UiAlignment.Center) { Padding = new Vector4(24) });
        return canvas;
    }

    public static Entity Child(Entity parent, in UiRect rect)
    {
        var e = parent.World.CreateEntity(rect);
        parent.AddChild(e);
        return e;
    }

    public static Entity Child<T>(Entity parent, in UiRect rect, in T component) where T : struct, IComponent
    {
        var e = parent.World.CreateEntity(rect, component);
        parent.AddChild(e);
        return e;
    }

    public static Entity Text(Entity parent, string text, float size, Vector2 box, TextAlign align = TextAlign.Center) =>
        Child(parent, UiRect.Sized(box), new UiText(text, size, align));

    public static Entity Button(Entity parent, string label)
    {
        var e = Child(parent, UiRect.Sized(new Vector2(340, 50)), new UiButton());
        e.Add(new UiText(label, 26));
        return e;
    }

    public static Entity Toggle(Entity parent, string label, bool value)
    {
        var e = Child(parent, UiRect.Sized(new Vector2(420, 32)), new UiToggle { Value = value });
        e.Add(new UiText(label, 24, TextAlign.Left));
        return e;
    }

    /// <summary>A row with a label left of a 0..1 slider; returns the slider.</summary>
    public static Entity Slider(Entity parent, string label, float value)
    {
        var row = Child(parent, UiRect.Sized(new Vector2(420, 34)), new UiStack(UiAxis.Horizontal, 16, UiAlignment.Center));
        Text(row, label, 24, new Vector2(150, 34), TextAlign.Left);
        return Child(row, UiRect.Sized(new Vector2(250, 22)), new UiSlider(0, 1, value, 0.05f));
    }

    public static void Show(Entity e, bool show)
    {
        if (show) e.RemoveTag<UiHidden>();
        else e.AddTag<UiHidden>();
    }

    public static void Enable(Entity e, bool enabled)
    {
        if (enabled) e.RemoveTag<UiDisabled>();
        else e.AddTag<UiDisabled>();
    }
}
