using System.Numerics;
using Yeti.Graphics;

namespace Yeti.UI;

/// <summary>The interactive kind of a UI node.</summary>
internal enum UiWidget : byte { None, Button, Toggle, Slider, TextField }

/// <summary>One laid-out UI element, in draw order. Rebuilt by <see cref="UiLayoutSystem"/> every frame.</summary>
internal struct UiNode
{
    public Entity Entity;
    public Rect Rect;     // window pixels
    public Rect Clip;     // window pixels; Width < 0 means unclipped
    public float Scale;   // pixels per layout unit
    public UiWidget Widget;
    public bool Blocks;
    public bool Disabled; // own UiDisabled/Interactable, or inherited from a UiDisabled ancestor
    public int Canvas;    // index of the root canvas, in draw order (higher is on top)

    public readonly bool HasClip => Clip.Width >= 0;

    public readonly bool Hit(Vector2 p) => Rect.Contains(p) && (!HasClip || Clip.Contains(p));

    public readonly bool Selectable => Widget != UiWidget.None && !Disabled;
}

/// <summary>The frame's laid-out nodes, shared by the layout, interaction and render systems. Reused across frames.</summary>
internal sealed class UiFrame
{
    private UiNode[] _nodes = new UiNode[128];

    public int Count { get; private set; }

    public Span<UiNode> Nodes => _nodes.AsSpan(0, Count);

    public void Clear()
    {
        Array.Clear(_nodes, 0, Count); // drop entity references
        Count = 0;
    }

    public void Add(in UiNode node)
    {
        if (Count == _nodes.Length) Array.Resize(ref _nodes, _nodes.Length * 2);
        _nodes[Count++] = node;
    }

    /// <summary>The index of <paramref name="entity"/>'s node, or -1.</summary>
    public int IndexOf(Entity entity)
    {
        if (!entity.IsAlive) return -1;
        for (var i = 0; i < Count; i++)
            if (_nodes[i].Entity == entity) return i;
        return -1;
    }

    public static readonly Rect NoClip = new(0, 0, -1, -1);
}

/// <summary>
/// Lays out every <see cref="UiCanvas"/> tree in <see cref="Phase.PostUpdate"/>: resolves <see cref="UiRect"/>s and
/// <see cref="UiStack"/>s into <see cref="UiComputedRect"/> (window pixels) and rebuilds the draw-ordered
/// <see cref="UiFrame"/>. Allocation-free in steady state; it adds <see cref="UiComputedRect"/> and
/// <see cref="UiInteractable"/> to new elements (a structural change only the first frame they exist).
/// </summary>
internal sealed class UiLayoutSystem(UiFrame frame, Window window, IUiTextMeasure? measure = null) : GameSystem
{
    private Query<UiCanvas> _canvases = null!;
    private Entity[] _roots = new Entity[8];
    private int[] _rootOrder = new int[8];
    private int _canvas; // root canvas being laid out

    protected override void OnAttach() => _canvases = World.Query<UiCanvas>();

    protected override void OnUpdate()
    {
        frame.Clear();

        // Collect root canvases, sorted by SortOrder then id (insertion sort: there are few).
        var count = 0;
        foreach (var chunk in _canvases.Chunks)
        {
            var canvases = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < canvases.Length; i++)
            {
                var e = entities[i];
                if (e.HasTag<UiHidden>()) continue;
                var parent = e.Parent;
                if (parent.IsAlive && (parent.Has<UiRect>() || parent.Has<UiCanvas>())) continue; // nested: laid out as a child
                if (count == _roots.Length)
                {
                    Array.Resize(ref _roots, count * 2);
                    Array.Resize(ref _rootOrder, count * 2);
                }
                var order = canvases[i].SortOrder;
                var j = count++;
                while (j > 0 && (_rootOrder[j - 1] > order || _rootOrder[j - 1] == order && _roots[j - 1].Id > e.Id))
                {
                    _roots[j] = _roots[j - 1];
                    _rootOrder[j] = _rootOrder[j - 1];
                    j--;
                }
                _roots[j] = e;
                _rootOrder[j] = order;
            }
        }

        var screen = window.Size;
        for (var r = 0; r < count; r++)
        {
            var root = _roots[r];
            _canvas = r;
            var scale = CanvasScale(root.Get<UiCanvas>(), screen);
            var units = new Rect(0, 0, screen.X / scale, screen.Y / scale);
            var disabled = root.HasTag<UiDisabled>();
            Emit(root, units, scale, UiFrame.NoClip, disabled);
            LayoutChildren(root, units, scale, root.Has<UiMask>() ? new Rect(0, 0, screen.X, screen.Y) : UiFrame.NoClip, disabled);
        }
        Array.Clear(_roots, 0, count);
    }

    /// <summary>Window pixels per layout unit for <paramref name="canvas"/> on a window of <paramref name="screen"/> pixels.</summary>
    internal static float CanvasScale(in UiCanvas canvas, Vector2 screen)
    {
        if (canvas.Mode != UiScaleMode.ScaleWithScreen || canvas.ReferenceResolution.X <= 0 || canvas.ReferenceResolution.Y <= 0
            || screen.X <= 0 || screen.Y <= 0)
            return 1f;
        var logW = MathF.Log2(screen.X / canvas.ReferenceResolution.X);
        var logH = MathF.Log2(screen.Y / canvas.ReferenceResolution.Y);
        var match = Math.Clamp(canvas.Match, 0f, 1f);
        return MathF.Pow(2f, logW + (logH - logW) * match);
    }

    /// <summary>Resolves <paramref name="r"/> inside <paramref name="parent"/> (layout units).</summary>
    internal static Rect Resolve(in UiRect r, Rect parent)
    {
        var min = parent.Position + r.AnchorMin * parent.Size + r.OffsetMin;
        var max = parent.Position + r.AnchorMax * parent.Size + r.OffsetMax;
        return new Rect(min.X, min.Y, MathF.Max(0, max.X - min.X), MathF.Max(0, max.Y - min.Y));
    }

    /// <summary>A laid-out child: it has a <see cref="UiRect"/>, or is a nested <see cref="UiCanvas"/> (stretch-full without one).</summary>
    private static bool Visible(Entity e) => (e.Has<UiRect>() || e.Has<UiCanvas>()) && !e.HasTag<UiHidden>();

    /// <summary>The element's rect; a nested canvas without a <see cref="UiRect"/> fills its parent.</summary>
    private static UiRect RectOf(Entity e) => e.TryGet<UiRect>(out var r) ? r : UiRect.Stretch();

    private void LayoutChildren(Entity parent, Rect parentUnits, float scale, Rect clip, bool disabled)
    {
        if (parent.ChildCount == 0) return;
        if (parent.TryGet<UiStack>(out var stack))
        {
            LayoutStack(parent, in stack, parentUnits, scale, clip, disabled);
            return;
        }
        foreach (var child in parent.Children)
        {
            if (!Visible(child)) continue;
            Place(child, SizeToText(child, Resolve(RectOf(child), parentUnits), scale), scale, clip, disabled);
        }
    }

    private void Place(Entity e, Rect units, float scale, Rect clip, bool disabled)
    {
        disabled |= e.HasTag<UiDisabled>(); // UiDisabled applies to the whole subtree
        var px = Emit(e, units, scale, clip, disabled);
        LayoutChildren(e, units, scale, e.Has<UiMask>() ? Intersect(clip, px) : clip, disabled);
    }

    private void LayoutStack(Entity parent, in UiStack stack, Rect parentUnits, float scale, Rect clip, bool disabled)
    {
        var pad = stack.Padding;
        var content = new Rect(parentUnits.X + pad.X, parentUnits.Y + pad.Y,
            MathF.Max(0, parentUnits.Width - pad.X - pad.Z), MathF.Max(0, parentUnits.Height - pad.Y - pad.W));
        var vertical = stack.Axis == UiAxis.Vertical;
        var contentMain = vertical ? content.Height : content.Width;
        var contentCross = vertical ? content.Width : content.Height;

        // Pass 1: total preferred length and flexibility.
        float total = 0, flexTotal = 0;
        var n = 0;
        foreach (var child in parent.Children)
        {
            if (!Visible(child)) continue;
            Measure(child, content, scale, vertical, out var main, out _, out var flex);
            total += main;
            flexTotal += flex;
            n++;
        }
        if (n == 0) return;
        total += stack.Spacing * (n - 1);
        var leftover = contentMain - total;
        var grow = stack.ControlChildSize && leftover > 0 && flexTotal > 0;
        var start = grow || leftover <= 0 ? 0f : stack.Alignment switch
        {
            UiAlignment.Center => leftover * 0.5f,
            UiAlignment.End => leftover,
            _ => 0f,
        };

        // Pass 2: place.
        var cursor = start;
        foreach (var child in parent.Children)
        {
            if (!Visible(child)) continue;
            Measure(child, content, scale, vertical, out var main, out var cross, out var flex);
            if (grow) main += leftover * flex / flexTotal;
            if (stack.ControlChildSize) cross = contentCross;
            var crossOffset = stack.Alignment switch
            {
                UiAlignment.Center => (contentCross - cross) * 0.5f,
                UiAlignment.End => contentCross - cross,
                _ => 0f,
            };
            var rect = vertical
                ? new Rect(content.X + crossOffset, content.Y + cursor, cross, main)
                : new Rect(content.X + cursor, content.Y + crossOffset, main, cross);
            Place(child, rect, scale, clip, disabled);
            cursor += main + stack.Spacing;
        }
    }

    private void Measure(Entity child, Rect content, float scale, bool vertical, out float main, out float cross, out float flex)
    {
        var own = SizeToText(child, Resolve(RectOf(child), content), scale).Size;
        if (child.TryGet<UiLayoutElement>(out var le))
        {
            if (le.PreferredSize.X > 0) own.X = le.PreferredSize.X;
            if (le.PreferredSize.Y > 0) own.Y = le.PreferredSize.Y;
            own = Vector2.Max(own, le.MinSize);
            flex = MathF.Max(0, vertical ? le.Flexible.Y : le.Flexible.X);
        }
        else flex = 0;
        main = vertical ? own.Y : own.X;
        cross = vertical ? own.X : own.Y;
    }

    /// <summary>
    /// <paramref name="units"/> resized to the element's measured text when its <see cref="UiText.SizeToText"/> is set,
    /// keeping the rect's pivot point in place. Measured in window pixels at the drawn size, then converted back to
    /// layout units, so it matches what <see cref="UiRenderSystem"/> draws.
    /// </summary>
    private Rect SizeToText(Entity e, Rect units, float scale)
    {
        if (measure == null || !e.TryGet<UiText>(out var text) || !text.SizeToText || !(text.Size > 0) || scale <= 0) return units;
        var size = text.Text is { Length: > 0 } s ? measure.Measure(text.Font, s, text.Size * scale) / scale : Vector2.Zero;
        return FitToSize(units, RectOf(e).Pivot, size);
    }

    /// <summary><paramref name="units"/> with a new <paramref name="size"/>, its <paramref name="pivot"/> point kept in place.</summary>
    internal static Rect FitToSize(Rect units, Vector2 pivot, Vector2 size)
    {
        var anchor = units.Position + pivot * units.Size;
        var min = anchor - pivot * size;
        return new Rect(min.X, min.Y, size.X, size.Y);
    }

    private Rect Emit(Entity e, Rect units, float scale, Rect clip, bool inheritedDisabled)
    {
        var px = new Rect(units.X * scale, units.Y * scale, units.Width * scale, units.Height * scale);
        var computed = new UiComputedRect { Rect = px, Scale = scale };
        if (e.Has<UiComputedRect>()) e.Get<UiComputedRect>() = computed;
        else e.Add(computed);

        var widget = e.Has<UiButton>() ? UiWidget.Button
            : e.Has<UiToggle>() ? UiWidget.Toggle
            : e.Has<UiSlider>() ? UiWidget.Slider
            : e.Has<UiTextField>() ? UiWidget.TextField
            : UiWidget.None;
        var disabled = inheritedDisabled || e.HasTag<UiDisabled>() || e.TryGet<UiButton>(out var button) && !button.Interactable;
        if (widget != UiWidget.None && !e.Has<UiInteractable>()) e.Add(new UiInteractable());
        var blocks = e.TryGet<UiBlocker>(out var blocker) ? blocker.Blocks : widget != UiWidget.None || e.Has<UiPanel>();

        frame.Add(new UiNode
        {
            Entity = e,
            Rect = px,
            Clip = clip,
            Scale = scale,
            Widget = widget,
            Blocks = blocks,
            Disabled = disabled,
            Canvas = _canvas,
        });
        return px;
    }

    internal static Rect Intersect(Rect clip, Rect r)
    {
        if (clip.Width < 0) return r;
        var x0 = MathF.Max(clip.X, r.X);
        var y0 = MathF.Max(clip.Y, r.Y);
        var x1 = MathF.Min(clip.Right, r.Right);
        var y1 = MathF.Min(clip.Bottom, r.Bottom);
        return new Rect(x0, y0, MathF.Max(0, x1 - x0), MathF.Max(0, y1 - y0));
    }
}

/// <summary>Measures UI text for <see cref="UiText.SizeToText"/>; a seam so the layout can be tested without a window.</summary>
internal interface IUiTextMeasure
{
    /// <summary>The size in window pixels of <paramref name="text"/> drawn at line height <paramref name="size"/> pixels: its widest line by its line count.</summary>
    Vector2 Measure(Font font, string text, float size);
}

/// <summary>Measures with the loaded fonts, exactly as <see cref="UiRenderSystem"/> lays text out (no wrapping). Allocation-free.</summary>
internal sealed class FontTextMeasure(Fonts fonts) : IUiTextMeasure
{
    public Vector2 Measure(Font font, string text, float size)
    {
        if (size <= 0 || text.Length == 0) return Vector2.Zero;
        var native = fonts.Native(font);
        var spacing = Fonts.Spacing(font, size);
        float width = 0;
        var lines = 0;
        var pos = 0;
        while (UiTextDraw.NextLine(native, text, ref pos, size, spacing, float.PositiveInfinity, out var start, out var length))
        {
            width = MathF.Max(width, UiTextDraw.Width(native, text.AsSpan(start, length), size, spacing, '\0'));
            lines++;
        }
        return new Vector2(MathF.Ceiling(width), lines * size);
    }
}
