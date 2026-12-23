using System.Numerics;
using Yeti.Graphics;

namespace Yeti.UI;

/// <summary>The interactive kind of a UI node.</summary>
internal enum UiWidget : byte { None, Button, Toggle, Slider, TextField, Grid }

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
    public float Alpha;   // fade from world-space anchors (1: opaque)

    public readonly bool HasClip => Clip.Width >= 0;

    public readonly bool Hit(Vector2 p) => Rect.Contains(p) && (!HasClip || Clip.Contains(p));

    public readonly bool Selectable => Widget != UiWidget.None && !Disabled;
}

/// <summary>The frame's laid-out nodes, shared by the layout, interaction and render systems. Reused across frames.</summary>
internal sealed class UiFrame
{
    private UiNode[] _nodes = new UiNode[128];
    private int[] _canvasOrders = new int[8];

    public int Count { get; private set; }

    /// <summary>The <see cref="UiCanvas.SortOrder"/> of root canvas <paramref name="canvas"/> (a <see cref="UiNode.Canvas"/> index).</summary>
    public int CanvasOrder(int canvas) => (uint)canvas < (uint)_canvasOrders.Length ? _canvasOrders[canvas] : 0;

    public void SetCanvasOrder(int canvas, int order)
    {
        if (canvas >= _canvasOrders.Length) Array.Resize(ref _canvasOrders, Math.Max(canvas + 1, _canvasOrders.Length * 2));
        _canvasOrders[canvas] = order;
    }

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

    /// <summary>The part of the window canvases fill, in pixels: in an editor, what no panel covers. Null, or a null answer: all of it.</summary>
    public Func<Rect?>? Area { get; set; }

    /// <summary>Which hidden elements show anyway: in an editor, the ones being worked on.</summary>
    public Func<Entity, bool>? ShowsHidden { get; set; }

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
internal sealed class UiLayoutSystem(UiFrame frame, Window window, IUiTextMeasure? measure = null, Cameras? cameras = null,
    UiWorldSpace? worldSpace = null, Yeti.Localization.Localizer? localizer = null) : GameSystem
{
    /// <summary>An anchored child waiting to be placed, with its projection.</summary>
    private struct Anchored
    {
        public Entity Entity;
        public UiWorldAnchor Anchor;
        public UiWorldAnchorState State;
    }

    private Query<UiCanvas> _canvases = null!;
    private Query<UiText> _texts = null!;
    private Entity[] _roots = new Entity[8];
    private int[] _rootOrder = new int[8];
    private int _canvas; // root canvas being laid out
    private float _alpha = 1f; // fade of the anchored subtree being laid out
    private int _clamped = -1; // -1 outside anchors, else whether the nearest anchor is clamped
    private float _canvasScale = 1f;
    private Anchored[] _anchored = new Anchored[64];
    private int _anchoredCount;
    private bool _haveMain;
    private CameraView _main;
    private Entity _lastCamera;
    private CameraView _lastView;
    private bool _lastValid;
    private long _frame;

    private static readonly Comparison<Anchored> FarFirst = static (a, b) =>
    {
        var c = b.State.Distance.CompareTo(a.State.Distance);
        return c != 0 ? c : a.Entity.Id.CompareTo(b.Entity.Id);
    };

    protected override void OnAttach()
    {
        _canvases = World.Query<UiCanvas>();
        _texts = World.Query<UiText>();
    }

    protected override void OnUpdate()
    {
        frame.Clear();
        _haveMain = false;
        _lastCamera = default;
        _frame++;
        if (localizer != null) Localize();

        // Collect root canvases, sorted by SortOrder then id (insertion sort: there are few).
        var count = 0;
        foreach (var chunk in _canvases.Chunks)
        {
            var canvases = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < canvases.Length; i++)
            {
                var e = entities[i];
                if (Hidden(e)) continue;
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

        var area = frame.Area?.Invoke() ?? new Rect(0, 0, window.Size.X, window.Size.Y);
        var screen = area.Size;
        for (var r = 0; r < count; r++)
        {
            var root = _roots[r];
            _canvas = r;
            frame.SetCanvasOrder(r, _rootOrder[r]);
            var scale = CanvasScale(root.Get<UiCanvas>(), screen);
            var units = new Rect(area.X / scale, area.Y / scale, screen.X / scale, screen.Y / scale);
            var disabled = root.HasTag<UiDisabled>();
            _alpha = 1f;
            _clamped = -1;
            _canvasScale = scale;
            Emit(root, units, scale, UiFrame.NoClip, disabled);
            LayoutChildren(root, units, scale, root.Has<UiMask>() ? area : UiFrame.NoClip, disabled);
        }
        Array.Clear(_roots, 0, count);
    }

    /// <summary>Window pixels per layout unit for <paramref name="canvas"/> on a window of <paramref name="screen"/> pixels.</summary>
    internal static float CanvasScale(in UiCanvas canvas, Vector2 screen)
    {
        if (canvas.Mode == UiScaleMode.ConstantPixel || canvas.ReferenceResolution.X <= 0 || canvas.ReferenceResolution.Y <= 0
            || screen.X <= 0 || screen.Y <= 0)
            return 1f;
        if (canvas.Mode == UiScaleMode.Fit) return MathF.Min(screen.X / canvas.ReferenceResolution.X, screen.Y / canvas.ReferenceResolution.Y);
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

    private bool Hidden(Entity e) => e.HasTag<UiHidden>() && frame.ShowsHidden?.Invoke(e) != true;

    /// <summary>
    /// A laid-out child: it has a <see cref="UiRect"/>, or is a nested <see cref="UiCanvas"/> (stretch-full without one),
    /// and its <see cref="UiAnchorPart"/> (if any) matches the nearest anchor's state.
    /// </summary>
    private bool Visible(Entity e)
    {
        if (!(e.Has<UiRect>() || e.Has<UiCanvas>()) || Hidden(e)) return false;
        if (!e.TryGet<UiAnchorPart>(out var part)) return true;
        return part.Show == UiAnchorShow.OffScreen ? _clamped == 1 : _clamped != 1;
    }

    /// <summary>Replaces each keyed <see cref="UiText.Text"/> with the localizer's string (no allocation: the strings are cached).</summary>
    private void Localize()
    {
        foreach (var chunk in _texts.Chunks)
        {
            var texts = chunk.Span1;
            for (var i = 0; i < texts.Length; i++)
            {
                ref var t = ref texts[i];
                if (t.Key == null) continue;
                var value = localizer!.Get(t.Key);
                if (!ReferenceEquals(value, t.Text)) t.Text = value;
            }
        }
    }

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
        var first = _anchoredCount;
        var anchors = worldSpace is not { Enabled: false };
        foreach (var child in parent.Children)
        {
            if (!Visible(child)) continue;
            if (anchors && child.TryGet<UiWorldAnchor>(out var anchor))
            {
                Collect(child, in anchor);
                continue;
            }
            Place(child, SizeToText(child, Resolve(RectOf(child), parentUnits), scale), scale, clip, disabled);
        }
        var end = _anchoredCount;
        if (end == first) return;
        _anchored.AsSpan(first, end - first).Sort(FarFirst); // far to near: nearer elements draw on top
        for (var i = first; i < end; i++)
        {
            var item = _anchored[i];
            _anchored[i] = default;
            PlaceAnchored(in item, clip, disabled);
        }
        _anchoredCount = first;
    }

    /// <summary>Projects an anchored child; visible ones wait in <see cref="_anchored"/> to be sorted and placed.</summary>
    private void Collect(Entity e, in UiWorldAnchor anchor)
    {
        var state = default(UiWorldAnchorState);
        var view = default(CameraView);
        var world = default(Vector3);
        var shown = UiWorldProjection.WorldPosition(in anchor, out world) && TryView(anchor.Camera, out view)
            && UiWorldProjection.Project(in view, world, in anchor, worldSpace?.CullMargin ?? 128f, out state);
        if (shown && anchor.TestOcclusion && worldSpace?.Occlusion is { } test && view.Is3D)
        {
            var interval = Math.Max(1, worldSpace.OcclusionInterval);
            var previous = e.TryGet<UiWorldAnchorState>(out var old) && old.Occluded;
            state.Occluded = (_frame + (uint)e.Id) % interval == 0 ? test(view.Position, world, anchor.Target) : previous;
            if (state.Occluded)
            {
                state.Alpha *= worldSpace.OccludedAlpha;
                if (!(state.Alpha > 0)) shown = false;
            }
        }
        state.Visible = shown;
        if (e.Has<UiWorldAnchorState>()) e.Get<UiWorldAnchorState>() = state;
        else e.Add(state);
        if (!shown) return;
        if (_anchoredCount == _anchored.Length) Array.Resize(ref _anchored, _anchored.Length * 2);
        _anchored[_anchoredCount++] = new Anchored { Entity = e, Anchor = anchor, State = state };
    }

    /// <summary>The view for an anchor's camera (the main one for the null entity), cached for the frame.</summary>
    private bool TryView(Entity camera, out CameraView view)
    {
        if (cameras == null)
        {
            view = default;
            return false;
        }
        if (camera == default)
        {
            if (!_haveMain)
            {
                _main = cameras.MainViewForUi();
                _haveMain = true;
            }
            view = _main;
            return true;
        }
        if (camera != _lastCamera)
        {
            _lastCamera = camera;
            _lastValid = cameras.TryViewOf(camera, out _lastView);
        }
        view = _lastView;
        return _lastValid;
    }

    private void PlaceAnchored(in Anchored item, Rect clip, bool disabled)
    {
        var e = item.Entity;
        if (!e.IsAlive) return;
        var scale = _canvasScale * (item.State.Scale > 0 ? item.State.Scale : 1f);
        var point = item.State.ScreenPosition + item.Anchor.ScreenOffset * _canvasScale;
        var parentUnits = new Rect(point.X / scale, point.Y / scale, 0, 0);
        var alpha = _alpha;
        var clamped = _clamped;
        _alpha *= item.State.Alpha;
        _clamped = item.State.Clamped ? 1 : 0;
        Place(e, SizeToText(e, Resolve(RectOf(e), parentUnits), scale), scale, clip, disabled);
        _alpha = alpha;
        _clamped = clamped;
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
        var size = text.Text is not { Length: > 0 } s ? Vector2.Zero
            : (text.Markup ? measure.MeasureMarkup(text.Font, s, text.Size * scale, scale) : measure.Measure(text.Font, s, text.Size * scale)) / scale;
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
            : e.Has<UiSlotGrid>() ? UiWidget.Grid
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
            Alpha = _alpha,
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

    /// <summary>The size of <paramref name="text"/> with inline markup (<paramref name="unitScale"/>: pixels per layout unit, for <c>&lt;size=N&gt;</c>).</summary>
    Vector2 MeasureMarkup(Font font, string text, float size, float unitScale) => Measure(font, text, size);
}

/// <summary>Measures with the loaded fonts, exactly as <see cref="UiRenderSystem"/> lays text out (no wrapping). Allocation-free.</summary>
internal sealed class FontTextMeasure(Fonts fonts, RichText? rich = null) : IUiTextMeasure
{
    public Vector2 MeasureMarkup(Font font, string text, float size, float unitScale) =>
        rich == null ? Measure(font, text, size) : RichLayout.Measure(rich, rich.Metrics(), text, font, size, unitScale, float.PositiveInfinity);

    public Vector2 Measure(Font font, string text, float size)
    {
        if (size <= 0 || text.Length == 0) return Vector2.Zero;
        var native = fonts.Glyphs(font);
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
