using System.Globalization;
using System.Numerics;
using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.UI;

/// <summary>
/// Draws every canvas in <see cref="Phase.RenderUI"/>, then the <see cref="ScreenFade"/> overlay. It is appended at
/// startup after the client's <c>Draw.Screen</c> replay, so retained UI covers immediate screen drawing, and before
/// overlays appended by plugins added later (the editor), which stay on top. Allocation-free.
/// </summary>
internal sealed class UiRenderSystem(
    UiFrame frame, UiFocus focus, UiTheme theme, ScreenFade fade, UiCapture capture, InputDevices devices,
    Textures textures, Fonts fonts, Window window, UiOnScreenKeyboard keyboard,
    RichText? rich = null, UiSlotGrids? grids = null, UiLinkHits? links = null, UiTooltipState? tooltip = null,
    FloatingTextRenderer? floating = null, Batch2D? batch = null) : GameSystem
{
    private readonly Batch2D _b = batch ?? new Batch2D();
    private Rect _scissor = UiFrame.NoClip;
    private float _alpha = 1f;
    private readonly char[] _count = new char[12]; // a slot's count, formatted without a string
    private readonly char[] _oneChar = new char[1]; // a character key's label, without a string per frame

    protected override void OnUpdate()
    {
        // Hand the capture flags back before the editor overlay assigns its own (see UiCapture).
        capture.Restore(devices);

        // One 2D section on the window (M19 S6: Batch2D on the device).
        var surface = RenderSurface.Window(window);
        _fboHeight = surface.PixelHeight;
        _flipY = surface.FlipY;
        _b.Begin(Batch2D.ForSurface(surface));
        try
        {
            DrawAll();
        }
        finally
        {
            _b.End();
        }
    }

    private int _fboHeight;
    private bool _flipY;

    private void DrawAll()
    {

        links?.Clear();
        var nodes = frame.Nodes;
        var floatingDrawn = floating == null;
        for (var i = 0; i < nodes.Length; i++)
        {
            ref readonly var n = ref nodes[i];
            if (!floatingDrawn && frame.CanvasOrder(n.Canvas) >= floating!.Text.CanvasOrder)
            {
                SetScissor(UiFrame.NoClip);
                floating.Draw();
                floatingDrawn = true;
            }
            if (!n.Entity.IsAlive) continue;
            SetScissor(n.Clip);
            _alpha = n.Alpha;
            links?.Begin(n.Entity, i, n.Clip);
            DrawNode(in n);
        }
        _alpha = 1f;
        SetScissor(UiFrame.NoClip);
        if (!floatingDrawn) floating!.Draw();
        DrawDragged();

        // Focus outline on top of everything else in the UI.
        if (focus.ShowOutline && !focus.IsEditing && focus.Focused.IsAlive)
        {
            var i = frame.IndexOf(focus.Focused);
            if (i >= 0)
            {
                var n = frame.Nodes[i];
                var t = MathF.Max(2f, 2f * n.Scale);
                var r = n.Rect;
                if (grids != null && n.Entity.TryGet<UiSlotGrid>(out var g) && g.SlotCount > 0)
                {
                    var slot = Math.Clamp(grids.GetSelected(n.Entity), 0, g.SlotCount - 1);
                    var (w, h) = grids.IsDragging && grids.DragFromGamepad ? (1, 1) : grids.ItemSize(n.Entity, in g, slot);
                    r = UiSlotGrids.SlotRect(in g, n.Rect, n.Scale, slot, w, h);
                }
                Shapes2D.RectangleLinesEx(_b, new Rect(r.X - t, r.Y - t, r.Width + 2 * t, r.Height + 2 * t), t, theme.FocusOutline);
            }
        }

        DrawTooltip();

        keyboard.Layout(window.Size, window.ContentScale); // also when closed: the pointer hit test reads the area
        if (keyboard.IsOpen && focus.IsEditing) DrawKeyboard();

        if (fade.Alpha > 0f)
        {
            var c = fade.Color;
            c.A = (byte)MathF.Round(c.A * fade.Alpha);
            Shapes2D.Rectangle(_b, 0, 0, window.Width, window.Height, c);
        }
    }

    private void SetScissor(Rect clip)
    {
        if (clip.Equals(_scissor)) return;
        if (_scissor.Width >= 0) _b.SetScissor(null); // EndScissorMode
        _scissor = clip;
        if (clip.Width >= 0) // BeginScissorMode
            _b.SetScissor(Batch2D.ScissorMode((int)clip.X, (int)clip.Y, (int)MathF.Ceiling(clip.Width), (int)MathF.Ceiling(clip.Height), _fboHeight, _flipY));
    }

    private void DrawNode(in UiNode n)
    {
        var e = n.Entity;
        var r = n.Rect;
        e.TryGet<UiInteractable>(out var state);

        var hasButton = e.TryGet<UiButton>(out var button);
        var stateColor = Color.White;
        if (hasButton)
            stateColor = n.Disabled ? button.Disabled
                : state.Pressed ? button.Pressed
                : state.Hovered || state.Focused && focus.ShowOutline ? button.Hover
                : button.Normal;

        if (e.TryGet<UiPanel>(out var panel))
            DrawPanel(in panel, r, n.Scale, hasButton ? Multiply(panel.Color, stateColor) : panel.Color);
        else if (hasButton)
            Shapes2D.RectangleRec(_b, r, A(stateColor));

        if (e.TryGet<UiImage>(out var image)) DrawImage(in image, r);

        var hasText = e.TryGet<UiText>(out var text);
        var textRect = r;
        if (e.TryGet<UiToggle>(out var toggle))
            textRect = DrawToggle(toggle.Value, r, n.Scale, n.Disabled);
        if (e.TryGet<UiSlider>(out var slider))
            DrawSlider(in slider, r, n.Scale, n.Disabled);
        if (grids != null && e.TryGet<UiSlotGrid>(out var grid)) DrawGrid(e, in grid, in n);
        if (e.TryGet<UiTextField>(out var field))
        {
            DrawTextField(in field, hasText ? text : default, hasText, e, r, n.Scale);
            return; // the field draws its own text
        }

        if (hasText && !string.IsNullOrEmpty(text.Text) && text.MaxVisibleCharacters is not <= 0)
        {
            var visible = text.MaxVisibleCharacters ?? int.MaxValue;
            if (text.Markup && rich != null)
                DrawMarkup(text.Font, text.Text, text.Size * n.Scale, n.Scale, text.Color, text.Align, text.Wrap, textRect, visible);
            else
                DrawText(text.Font, text.Text, text.Size * n.Scale, text.Color, text.Align, text.Wrap, textRect, visible);
        }
    }

    // ---- widgets ----

    private void DrawPanel(in UiPanel panel, Rect r, float scale, Color color)
    {
        var tint = A(color);
        if (!panel.Texture.IsValid)
        {
            Shapes2D.RectangleRec(_b, r, tint);
            return;
        }
        var tex = textures.View(panel.Texture.Id);
        if (!tex.IsValid) return;
        var b = panel.NineSlice;
        if (b == Vector4.Zero)
        {
            Shapes2D.TexturePro(_b, tex, new Rect(0, 0, tex.Width, tex.Height), r, Vector2.Zero, 0, tint);
            return;
        }

        // Source columns/rows (texture px) and destination columns/rows (screen px, borders scaled with the canvas).
        float sw = tex.Width, sh = tex.Height;
        Span<float> sx = [0, b.X, sw - b.Z, sw];
        Span<float> sy = [0, b.Y, sh - b.W, sh];
        var k = MathF.Min(1f, MathF.Min(r.Width / MathF.Max(1, (b.X + b.Z) * scale), r.Height / MathF.Max(1, (b.Y + b.W) * scale)));
        var s = scale * k; // shrink borders if the element is smaller than they are
        Span<float> dx = [r.X, r.X + b.X * s, r.Right - b.Z * s, r.Right];
        Span<float> dy = [r.Y, r.Y + b.Y * s, r.Bottom - b.W * s, r.Bottom];
        for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
            {
                var src = new Rect(sx[col], sy[row], sx[col + 1] - sx[col], sy[row + 1] - sy[row]);
                var dst = new Rect(dx[col], dy[row], dx[col + 1] - dx[col], dy[row + 1] - dy[row]);
                if (src.Width <= 0 || src.Height <= 0 || dst.Width <= 0 || dst.Height <= 0) continue;
                Shapes2D.TexturePro(_b, tex, src, dst, Vector2.Zero, 0, tint);
            }
    }

    private void DrawImage(in UiImage image, Rect r)
    {
        var tex = textures.View(image.Texture.Id);
        if (!tex.IsValid) return;
        var src = image.Source.IsEmpty ? new Rect(0, 0, tex.Width, tex.Height) : image.Source;
        var dst = r;
        if (image.PreserveAspect && src.Width > 0 && src.Height > 0)
        {
            var k = MathF.Min(r.Width / src.Width, r.Height / src.Height);
            var size = src.Size * k;
            dst = new Rect(r.X + (r.Width - size.X) * 0.5f, r.Y + (r.Height - size.Y) * 0.5f, size.X, size.Y);
        }
        Shapes2D.TexturePro(_b, tex, src, dst, Vector2.Zero, 0, A(image.Tint));
    }

    /// <summary>Draws the check box at the left of <paramref name="r"/>; returns the label area right of it.</summary>
    private Rect DrawToggle(bool on, Rect r, float scale, bool disabled)
    {
        var side = MathF.Min(r.Height, r.Width);
        var box = new Rect(r.X, r.Y + (r.Height - side) * 0.5f, side, side);
        var border = MathF.Max(1f, 2f * scale);
        Shapes2D.RectangleRec(_b, box, A(theme.WidgetBackground));
        Shapes2D.RectangleLinesEx(_b, box, border, Dim(theme.WidgetBorder, disabled));
        if (on)
        {
            var inset = side * 0.22f;
            Shapes2D.RectangleRec(_b, new Rect(box.X + inset, box.Y + inset, side - 2 * inset, side - 2 * inset), Dim(theme.Accent, disabled));
        }
        var gap = side * 0.35f;
        return new Rect(r.X + side + gap, r.Y, MathF.Max(0, r.Width - side - gap), r.Height);
    }

    private void DrawSlider(in UiSlider s, Rect r, float scale, bool disabled)
    {
        var range = s.Max - s.Min;
        var t = range != 0 ? Math.Clamp((s.Value - s.Min) / range, 0f, 1f) : 0f;
        var vertical = s.Axis == UiAxis.Vertical;
        var cross = vertical ? r.Width : r.Height;
        var thick = MathF.Max(2f, cross * 0.3f);
        var handle = MathF.Max(4f, cross * 0.45f);
        var accent = Dim(theme.Accent, disabled);
        if (!vertical)
        {
            var y = r.Y + (r.Height - thick) * 0.5f;
            Shapes2D.RectangleRec(_b, new Rect(r.X, y, r.Width, thick), A(theme.WidgetBackground));
            Shapes2D.RectangleRec(_b, new Rect(r.X, y, r.Width * t, thick), accent);
            var hx = r.X + r.Width * t - handle * 0.5f;
            Shapes2D.RectangleRec(_b, new Rect(hx, r.Y, handle, r.Height), Dim(theme.Text, disabled));
        }
        else
        {
            var x = r.X + (r.Width - thick) * 0.5f;
            Shapes2D.RectangleRec(_b, new Rect(x, r.Y, thick, r.Height), A(theme.WidgetBackground));
            Shapes2D.RectangleRec(_b, new Rect(x, r.Y, thick, r.Height * t), accent);
            var hy = r.Y + r.Height * t - handle * 0.5f;
            Shapes2D.RectangleRec(_b, new Rect(r.X, hy, r.Width, handle), Dim(theme.Text, disabled));
        }
    }

    private void DrawTextField(in UiTextField field, in UiText style, bool hasStyle, Entity e, Rect r, float scale)
    {
        var editing = focus.IsEditing && focus.Focused == e;
        Shapes2D.RectangleRec(_b, r, A(theme.WidgetBackground));
        Shapes2D.RectangleLinesEx(_b, r, MathF.Max(1f, 2f * scale), A(editing ? theme.Accent : theme.WidgetBorder));

        var font = hasStyle ? style.Font : default;
        var size = (hasStyle && style.Size > 0 ? style.Size : theme.TextSize) * scale;
        var color = hasStyle && style.Color.A > 0 ? style.Color : theme.Text;
        var pad = 8f * scale;
        var inner = new Rect(r.X + pad, r.Y, MathF.Max(0, r.Width - 2 * pad), r.Height);
        var native = fonts.Glyphs(font);
        var spacing = Fonts.Spacing(font, size);
        var text = field.Text ?? "";
        var mask = field.Password ? '*' : '\0';
        var y = inner.Y + (inner.Height - size) * 0.5f;

        // Scroll so the caret stays visible.
        var caretX = editing ? UiTextDraw.Width(native, text.AsSpan(0, Math.Clamp(focus.Caret, 0, text.Length)), size, spacing, mask) : 0f;
        var shift = MathF.Max(0, caretX - inner.Width);

        var clip = UiLayoutSystem.Intersect(_scissor, inner);
        var outer = _scissor;
        SetScissor(clip);
        if (text.Length == 0 && !editing && !string.IsNullOrEmpty(field.Placeholder))
            UiTextDraw.DrawLine(_b, native, field.Placeholder, new Vector2(inner.X, y), size, spacing, A(theme.Placeholder), '\0');
        else
            UiTextDraw.DrawLine(_b, native, text, new Vector2(inner.X - shift, y), size, spacing, A(color), mask);
        if (editing && (App.Time.RealElapsed % 1.0) < 0.6)
        {
            var cx = inner.X + caretX - shift;
            Shapes2D.RectangleRec(_b, new Rect(cx, y, MathF.Max(1f, 2f * scale), size), A(theme.Text));
        }
        SetScissor(outer);
    }

    private void DrawText(Graphics.Font font, string text, float size, Color color, TextAlign align, bool wrap, Rect r, int visible = int.MaxValue)
    {
        var cut = UiTextDraw.RevealIndex(text, visible); // laid out whole, drawn up to here
        if (size <= 0) return;
        var native = fonts.Glyphs(font);
        var spacing = Fonts.Spacing(font, size);
        var maxWidth = wrap ? r.Width : float.PositiveInfinity;

        var lines = 0;
        var pos = 0;
        while (UiTextDraw.NextLine(native, text, ref pos, size, spacing, maxWidth, out _, out _)) lines++;
        var h = lines * size;
        var col = (int)align % 3;
        var row = (int)align / 3;
        var y = row switch { 0 => r.Y, 1 => r.Y + (r.Height - h) * 0.5f, _ => r.Bottom - h };

        pos = 0;
        var c = A(color);
        while (UiTextDraw.NextLine(native, text, ref pos, size, spacing, maxWidth, out var start, out var length))
        {
            if (start >= cut) break;
            var line = text.AsSpan(start, length);
            var w = UiTextDraw.Width(native, line, size, spacing, '\0');
            var x = col switch { 0 => r.X, 1 => r.X + (r.Width - w) * 0.5f, _ => r.Right - w };
            if (start + length > cut) line = line[..(cut - start)]; // aligned as the whole line, drawn up to the cut
            UiTextDraw.DrawLine(_b, native, line, new Vector2(MathF.Round(x), MathF.Round(y)), size, spacing, c, '\0');
            y += size;
        }
    }

    /// <summary>Rich text inside <paramref name="r"/>, aligned and wrapped like <see cref="DrawText"/>; links are recorded for clicks.</summary>
    private void DrawMarkup(Graphics.Font font, string text, float size, float unitScale, Color color, TextAlign align, bool wrap, Rect r,
        int visible = int.MaxValue)
    {
        if (size <= 0) return;
        var maxWidth = wrap ? r.Width : float.PositiveInfinity;
        var extent = RichLayout.Measure(rich!, rich!.Metrics(), text, font, size, unitScale, maxWidth);
        var col = (int)align % 3;
        var row = (int)align / 3;
        var y = row switch { 0 => r.Y, 1 => r.Y + (r.Height - extent.Y) * 0.5f, _ => r.Bottom - extent.Y };
        links?.SetSource(text);
        rich.Draw(text, font, size, unitScale, color, new Vector2(r.X, MathF.Round(y)), maxWidth, col, r.Width, _alpha, links, visible);
    }

    // ---- slot grids ----

    private void DrawGrid(Entity e, in UiSlotGrid g, in UiNode n)
    {
        var count = g.SlotCount;
        if (count == 0) return;
        var cover = grids!.Refresh(e, in g);
        var scale = n.Scale;
        var focused = focus.Focused == e && focus.ShowOutline;
        var selected = grids.GetSelected(e);
        grids.TryGetDropTarget(focus.Focused, out var targetGrid, out var targetSlot);
        var (tw, th) = targetGrid == e && grids.IsDragging ? grids.ItemSize(grids.DragGrid, grids.DragGrid.TryGet<UiSlotGrid>(out var dg) ? dg : g, grids.DragSlot) : (1, 1);
        var canDrop = targetGrid == e && grids.CanDropOn(e, targetSlot);

        // Backgrounds: every cell, highlighted for hover, selection and the drop target.
        for (var i = 0; i < count; i++)
        {
            var r = UiSlotGrids.SlotRect(in g, n.Rect, scale, i);
            var color = g.SlotColor;
            var item = cover[i];
            if (grids.HoveredGrid == e && (grids.HoveredSlot == i || item >= 0 && item == grids.HoveredSlot) && !grids.IsDragging
                || focused && (i == selected || item >= 0 && item == selected))
                color = g.HoverColor;
            if (targetGrid == e && targetSlot >= 0 && InSpan(g, i, targetSlot, tw, th)) color = canDrop ? g.TargetColor : g.InvalidColor;
            if (g.SlotTexture.IsValid) DrawPanel(new UiPanel(g.SlotTexture, g.NineSlice, color), r, scale, color);
            else Shapes2D.RectangleRec(_b, r, A(color));
        }

        // Items: drawn once each, over the cells they cover.
        for (var i = 0; i < count; i++)
        {
            if (cover[i] != i || !grids.TryGetContent(e, i, out var c)) continue;
            var dragged = grids.IsDragging && grids.DragGrid == e && grids.DragSlot == i;
            var (w, h) = g.MultiCell ? (Math.Max(1, c.Width), Math.Max(1, c.Height)) : (1, 1);
            var r = UiSlotGrids.SlotRect(in g, n.Rect, scale, i, w, h);
            var saved = _alpha;
            if (dragged) _alpha *= 0.35f;
            DrawSlotContent(in g, in c, r, scale);
            _alpha = saved;
        }
    }

    private static bool InSpan(in UiSlotGrid g, int cell, int origin, int w, int h)
    {
        var cols = Math.Max(1, g.Columns);
        int cx = cell % cols, cy = cell / cols, ox = origin % cols, oy = origin / cols;
        return cx >= ox && cx < ox + w && cy >= oy && cy < oy + h;
    }

    private void DrawSlotContent(in UiSlotGrid g, in UiSlotContent c, Rect r, float scale)
    {
        var pad = g.IconPadding * scale;
        var inner = new Rect(r.X + pad, r.Y + pad, MathF.Max(0, r.Width - 2 * pad), MathF.Max(0, r.Height - 2 * pad));
        if (c.Icon.IsValid)
        {
            var image = new UiImage(c.Icon, preserveAspect: true) { Source = c.Source, Tint = c.Tint.A == 0 && c.Tint.R == 0 ? Color.White : c.Tint };
            DrawImage(in image, inner);
        }
        if ((c.Count > 1 || c.ShowCount) && c.Count.TryFormat(_count, out var written, provider: CultureInfo.InvariantCulture))
        {
            var size = g.CountSize * scale;
            if (size <= 0) return;
            var native = fonts.Glyphs(g.Font);
            var spacing = Fonts.Spacing(g.Font, size);
            var digits = _count.AsSpan(0, written);
            var w = UiTextDraw.Width(native, digits, size, spacing, '\0');
            var at = new Vector2(MathF.Round(r.Right - pad - w), MathF.Round(r.Bottom - pad - size));
            UiTextDraw.DrawLine(_b, native, digits, at + new Vector2(1, 1) * MathF.Max(1, scale), size, spacing, A(new Color(0, 0, 0, 200)), '\0');
            UiTextDraw.DrawLine(_b, native, digits, at, size, spacing, A(g.CountColor), '\0');
        }
    }

    /// <summary>The dragged item under the pointer (or over the selected slot for a gamepad carry).</summary>
    private void DrawDragged()
    {
        if (grids is not { IsDragging: true }) return;
        var source = grids.DragGrid;
        if (!source.IsAlive || !source.TryGet<UiSlotGrid>(out var g)) return;
        var si = frame.IndexOf(source);
        var scale = si >= 0 ? frame.Nodes[si].Scale : 1f;
        var c = grids.DragContent;
        var (w, h) = g.MultiCell ? (Math.Max(1, c.Width), Math.Max(1, c.Height)) : (1, 1);
        var size = new Vector2(w * g.SlotSize.X + (w - 1) * g.Spacing, h * g.SlotSize.Y + (h - 1) * g.Spacing) * scale;
        Vector2 at;
        if (grids.DragFromGamepad)
        {
            if (!grids.TryGetDropTarget(focus.Focused, out var tg, out var ts)) return;
            var ti = frame.IndexOf(tg);
            if (ti < 0 || !tg.TryGet<UiSlotGrid>(out var tgrid)) return;
            var slot = UiSlotGrids.SlotRect(in tgrid, frame.Nodes[ti].Rect, frame.Nodes[ti].Scale, ts);
            at = slot.Position - new Vector2(0, slot.Height * 0.35f); // lifted above the target slot
        }
        else at = devices.Mouse.Position - new Vector2(g.SlotSize.X, g.SlotSize.Y) * scale * 0.5f;
        _alpha = grids.DragAlpha;
        DrawSlotContent(in g, in c, new Rect(at.X, at.Y, size.X, size.Y), scale);
        _alpha = 1f;
    }

    private void DrawTooltip()
    {
        if (tooltip is not { Visible: true, Text: { Length: > 0 } text } || rich == null) return;
        var scale = tooltip.Scale > 0 ? tooltip.Scale : 1f;
        var size = theme.TooltipTextSize * scale;
        var pad = 8f * scale;
        var extent = rich.Measure(default, text, size, theme.TooltipMaxWidth * scale);
        var box = new Vector2(extent.X + 2 * pad, extent.Y + 2 * pad);
        var at = tooltip.AtPointer
            ? tooltip.Pointer + new Vector2(16, 20) * scale
            : new Vector2(tooltip.Anchor.Right + 6 * scale, tooltip.Anchor.Y);
        var screen = window.Size;
        if (at.X + box.X > screen.X) at.X = tooltip.AtPointer ? tooltip.Pointer.X - box.X - 4 * scale : tooltip.Anchor.X - box.X - 6 * scale;
        if (at.Y + box.Y > screen.Y) at.Y = screen.Y - box.Y;
        at = Vector2.Max(at, Vector2.Zero);
        var r = new Rect(MathF.Round(at.X), MathF.Round(at.Y), box.X, box.Y);
        Shapes2D.RectangleRec(_b, r, theme.TooltipBackground);
        Shapes2D.RectangleLinesEx(_b, r, MathF.Max(1f, scale), theme.TooltipBorder);
        rich.Draw(text, default, size, scale, theme.TooltipText, new Vector2(r.X + pad, r.Y + pad), theme.TooltipMaxWidth * scale, 0, 0f, 1f, null);
    }

    /// <summary>The on-screen keyboard: a panel at the bottom of the window, the selected key in the accent color.</summary>
    private void DrawKeyboard()
    {
        var area = keyboard.Area;
        var bg = theme.WidgetBackground;
        Shapes2D.RectangleRec(_b, area, bg.WithAlpha(235));
        Shapes2D.RectangleLinesEx(_b, area, 1f, theme.WidgetBorder);
        var native = fonts.Glyphs(default);
        var one = _oneChar;
        for (var row = 0; row < keyboard.RowCount; row++)
            for (var column = 0; column < keyboard.KeysInRow(row); column++)
            {
                var r = keyboard.KeyRect(row, column);
                var selected = row == keyboard.Row && column == keyboard.Column;
                var label = keyboard.Label(row, column, out var c);
                var shiftOn = label != null && ReferenceEquals(label, keyboard.ShiftLabel) && keyboard.Shifted;
                Shapes2D.RectangleRec(_b, r, selected ? theme.Accent : shiftOn ? theme.WidgetBorder : bg);
                Shapes2D.RectangleLinesEx(_b, r, 1f, theme.WidgetBorder);
                ReadOnlySpan<char> text;
                if (label != null) text = label;
                else
                {
                    one[0] = c;
                    text = one;
                }
                var size = MathF.Round(MathF.Min(r.Height * 0.45f, label != null ? r.Width / MathF.Max(3, text.Length) * 1.6f : r.Height));
                var spacing = Fonts.Spacing(default, size);
                var w = UiTextDraw.Width(native, text, size, spacing, '\0');
                var at = new Vector2(MathF.Round(r.X + (r.Width - w) * 0.5f), MathF.Round(r.Y + (r.Height - size) * 0.5f));
                UiTextDraw.DrawLine(_b, native, text, at, size, spacing, (selected ? theme.WidgetBackground : theme.Text), '\0');
            }
    }

    // ---- helpers ----

    private Color Dim(Color c, bool disabled) => A(disabled ? c.WithAlpha((byte)(c.A / 2)) : c);

    /// <summary>The color with the current node's fade (world-space anchors) applied.</summary>
    private Color A(Color c) => _alpha >= 1f ? c : new Color(c.R, c.G, c.B, (byte)(c.A * _alpha));

    private static Color Multiply(Color a, Color b) =>
        new((byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
}

/// <summary>
/// Allocation-free text measuring, wrapping and drawing over spans (raylib's helpers need whole strings). Works in
/// codepoints: surrogate pairs are one glyph. Left to right only; no shaping.
/// </summary>
internal static class UiTextDraw
{
    /// <summary>
    /// The index in <paramref name="text"/> just after its first <paramref name="visible"/> characters (a surrogate pair
    /// is one), for <see cref="UiText.MaxVisibleCharacters"/> on plain text. Allocation-free.
    /// </summary>
    public static int RevealIndex(string text, int visible)
    {
        if (visible >= text.Length) return text.Length;
        var i = 0;
        for (var n = 0; n < visible && i < text.Length; n++)
            i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
        return i;
    }

    /// <summary>Advance of one code point at <paramref name="size"/>, without spacing.</summary>
    private static float Advance(FontGlyphs font, int codePoint, float size) => font.Advance(codePoint, size);

    private static int CodePointAt(ReadOnlySpan<char> s, ref int i)
    {
        var c = s[i++];
        if (char.IsHighSurrogate(c) && i < s.Length && char.IsLowSurrogate(s[i])) return char.ConvertToUtf32(c, s[i++]);
        return c;
    }

    /// <summary>Width of a single line, as raylib's MeasureTextEx computes it. <paramref name="mask"/> replaces every character when non-zero.</summary>
    public static float Width(FontGlyphs font, ReadOnlySpan<char> s, float size, float spacing, char mask)
    {
        float w = 0;
        var n = 0;
        for (var i = 0; i < s.Length;)
        {
            var cp = CodePointAt(s, ref i);
            w += Advance(font, mask != '\0' ? mask : cp, size);
            n++;
        }
        return n > 0 ? w + (n - 1) * spacing : 0;
    }

    /// <summary>Draws a single line with its top-left corner at <paramref name="position"/>.</summary>
    public static void DrawLine(Batch2D b, FontGlyphs font, ReadOnlySpan<char> s, Vector2 position, float size, float spacing, Color color, char mask)
    {
        var x = position.X;
        for (var i = 0; i < s.Length;)
        {
            var cp = CodePointAt(s, ref i);
            if (mask != '\0') cp = mask;
            if (cp != ' ' && cp != '\t') TextRenderer.DrawCodepoint(b, font, cp, new Vector2(x, position.Y), size, color);
            x += Advance(font, cp, size) + spacing;
        }
    }

    /// <summary>
    /// Finds the next line of <paramref name="text"/> from <paramref name="pos"/>: up to a newline, or the last space
    /// that keeps it within <paramref name="maxWidth"/> (or a hard break if one word is too long).
    /// </summary>
    public static bool NextLine(FontGlyphs font, string text, ref int pos, float size, float spacing, float maxWidth,
        out int start, out int length)
    {
        start = pos;
        length = 0;
        if (pos > text.Length || pos == text.Length && (pos == 0 || text[pos - 1] != '\n')) return false;

        float w = 0;
        var lastSpace = -1;
        var i = pos;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
            {
                length = i - start;
                pos = i + 1;
                if (pos == text.Length) pos++; // a trailing newline adds no empty line
                return true;
            }
            var next = i;
            var cp = CodePointAt(text, ref next); // a surrogate pair is one glyph and never split
            var adv = Advance(font, cp, size) + (i > start ? spacing : 0);
            if (w + adv > maxWidth && i > start)
            {
                if (lastSpace > start)
                {
                    length = lastSpace - start;
                    pos = lastSpace + 1;
                }
                else
                {
                    length = i - start;
                    pos = i;
                }
                return true;
            }
            if (c == ' ') lastSpace = i;
            w += adv;
            i = next;
        }
        length = i - start;
        pos = text.Length + 1;
        return true;
    }
}
