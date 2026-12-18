using System.Numerics;
using Raylib_cs;
using Yeti.Graphics;
using Yeti.Input;
using RlColor = Raylib_cs.Color;
using RlFont = Raylib_cs.Font;
using RlTexture = Raylib_cs.Texture2D;

namespace Yeti.UI;

/// <summary>
/// Draws every canvas in <see cref="Phase.RenderUI"/>, then the <see cref="ScreenFade"/> overlay. It is appended at
/// startup after the client's <c>Draw.Screen</c> replay, so retained UI covers immediate screen drawing, and before
/// overlays appended by plugins added later (the editor), which stay on top. Allocation-free.
/// </summary>
internal sealed class UiRenderSystem(
    UiFrame frame, UiFocus focus, UiTheme theme, ScreenFade fade, UiCapture capture, InputDevices devices,
    Textures textures, Fonts fonts, Window window, UiOnScreenKeyboard keyboard) : GameSystem
{
    private Rect _scissor = UiFrame.NoClip;
    private readonly char[] _oneChar = new char[1]; // a character key's label, without a string per frame

    protected override void OnUpdate()
    {
        // Hand the capture flags back before the editor overlay assigns its own (see UiCapture).
        capture.Restore(devices);

        foreach (ref readonly var n in frame.Nodes)
        {
            if (!n.Entity.IsAlive) continue;
            SetScissor(n.Clip);
            DrawNode(in n);
        }
        SetScissor(UiFrame.NoClip);

        // Focus outline on top of everything else in the UI.
        if (focus.ShowOutline && !focus.IsEditing && focus.Focused.IsAlive)
        {
            var i = frame.IndexOf(focus.Focused);
            if (i >= 0)
            {
                var n = frame.Nodes[i];
                var t = MathF.Max(2f, 2f * n.Scale);
                var r = n.Rect;
                Raylib.DrawRectangleLinesEx(new Rectangle(r.X - t, r.Y - t, r.Width + 2 * t, r.Height + 2 * t), t, theme.FocusOutline.ToRaylib());
            }
        }

        keyboard.Layout(window.Size, window.ContentScale); // also when closed: the pointer hit test reads the area
        if (keyboard.IsOpen && focus.IsEditing) DrawKeyboard();

        if (fade.Alpha > 0f)
        {
            var c = fade.Color;
            c.A = (byte)MathF.Round(c.A * fade.Alpha);
            Raylib.DrawRectangle(0, 0, window.Width, window.Height, c.ToRaylib());
        }
    }

    private void SetScissor(Rect clip)
    {
        if (clip.Equals(_scissor)) return;
        if (_scissor.Width >= 0) Raylib.EndScissorMode();
        _scissor = clip;
        if (clip.Width >= 0)
            Raylib.BeginScissorMode((int)clip.X, (int)clip.Y, (int)MathF.Ceiling(clip.Width), (int)MathF.Ceiling(clip.Height));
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
            Raylib.DrawRectangleRec(Rl(r), stateColor.ToRaylib());

        if (e.TryGet<UiImage>(out var image)) DrawImage(in image, r);

        var hasText = e.TryGet<UiText>(out var text);
        var textRect = r;
        if (e.TryGet<UiToggle>(out var toggle))
            textRect = DrawToggle(toggle.Value, r, n.Scale, n.Disabled);
        if (e.TryGet<UiSlider>(out var slider))
            DrawSlider(in slider, r, n.Scale, n.Disabled);
        if (e.TryGet<UiTextField>(out var field))
        {
            DrawTextField(in field, hasText ? text : default, hasText, e, r, n.Scale);
            return; // the field draws its own text
        }

        if (hasText && !string.IsNullOrEmpty(text.Text))
            DrawText(text.Font, text.Text, text.Size * n.Scale, text.Color, text.Align, text.Wrap, textRect);
    }

    // ---- widgets ----

    private void DrawPanel(in UiPanel panel, Rect r, float scale, Color color)
    {
        var tint = color.ToRaylib();
        if (!panel.Texture.IsValid)
        {
            Raylib.DrawRectangleRec(Rl(r), tint);
            return;
        }
        var tex = textures.Resolve(panel.Texture.Id);
        if (tex.Id == 0) return;
        var b = panel.NineSlice;
        if (b == Vector4.Zero)
        {
            Raylib.DrawTexturePro(tex, new Rectangle(0, 0, tex.Width, tex.Height), Rl(r), Vector2.Zero, 0, tint);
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
            var src = new Rectangle(sx[col], sy[row], sx[col + 1] - sx[col], sy[row + 1] - sy[row]);
            var dst = new Rectangle(dx[col], dy[row], dx[col + 1] - dx[col], dy[row + 1] - dy[row]);
            if (src.Width <= 0 || src.Height <= 0 || dst.Width <= 0 || dst.Height <= 0) continue;
            Raylib.DrawTexturePro(tex, src, dst, Vector2.Zero, 0, tint);
        }
    }

    private void DrawImage(in UiImage image, Rect r)
    {
        var tex = textures.Resolve(image.Texture.Id);
        if (tex.Id == 0) return;
        var src = image.Source.IsEmpty ? new Rect(0, 0, tex.Width, tex.Height) : image.Source;
        var dst = r;
        if (image.PreserveAspect && src.Width > 0 && src.Height > 0)
        {
            var k = MathF.Min(r.Width / src.Width, r.Height / src.Height);
            var size = src.Size * k;
            dst = new Rect(r.X + (r.Width - size.X) * 0.5f, r.Y + (r.Height - size.Y) * 0.5f, size.X, size.Y);
        }
        Raylib.DrawTexturePro(tex, Rl(src), Rl(dst), Vector2.Zero, 0, image.Tint.ToRaylib());
    }

    /// <summary>Draws the check box at the left of <paramref name="r"/>; returns the label area right of it.</summary>
    private Rect DrawToggle(bool on, Rect r, float scale, bool disabled)
    {
        var side = MathF.Min(r.Height, r.Width);
        var box = new Rect(r.X, r.Y + (r.Height - side) * 0.5f, side, side);
        var border = MathF.Max(1f, 2f * scale);
        Raylib.DrawRectangleRec(Rl(box), theme.WidgetBackground.ToRaylib());
        Raylib.DrawRectangleLinesEx(Rl(box), border, Dim(theme.WidgetBorder, disabled));
        if (on)
        {
            var inset = side * 0.22f;
            Raylib.DrawRectangleRec(new Rectangle(box.X + inset, box.Y + inset, side - 2 * inset, side - 2 * inset), Dim(theme.Accent, disabled));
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
            Raylib.DrawRectangleRec(new Rectangle(r.X, y, r.Width, thick), theme.WidgetBackground.ToRaylib());
            Raylib.DrawRectangleRec(new Rectangle(r.X, y, r.Width * t, thick), accent);
            var hx = r.X + r.Width * t - handle * 0.5f;
            Raylib.DrawRectangleRec(new Rectangle(hx, r.Y, handle, r.Height), Dim(theme.Text, disabled));
        }
        else
        {
            var x = r.X + (r.Width - thick) * 0.5f;
            Raylib.DrawRectangleRec(new Rectangle(x, r.Y, thick, r.Height), theme.WidgetBackground.ToRaylib());
            Raylib.DrawRectangleRec(new Rectangle(x, r.Y, thick, r.Height * t), accent);
            var hy = r.Y + r.Height * t - handle * 0.5f;
            Raylib.DrawRectangleRec(new Rectangle(r.X, hy, r.Width, handle), Dim(theme.Text, disabled));
        }
    }

    private void DrawTextField(in UiTextField field, in UiText style, bool hasStyle, Entity e, Rect r, float scale)
    {
        var editing = focus.IsEditing && focus.Focused == e;
        Raylib.DrawRectangleRec(Rl(r), theme.WidgetBackground.ToRaylib());
        Raylib.DrawRectangleLinesEx(Rl(r), MathF.Max(1f, 2f * scale), (editing ? theme.Accent : theme.WidgetBorder).ToRaylib());

        var font = hasStyle ? style.Font : default;
        var size = (hasStyle && style.Size > 0 ? style.Size : theme.TextSize) * scale;
        var color = hasStyle && style.Color.A > 0 ? style.Color : theme.Text;
        var pad = 8f * scale;
        var inner = new Rect(r.X + pad, r.Y, MathF.Max(0, r.Width - 2 * pad), r.Height);
        var native = fonts.Native(font);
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
            UiTextDraw.DrawLine(native, field.Placeholder, new Vector2(inner.X, y), size, spacing, theme.Placeholder.ToRaylib(), '\0');
        else
            UiTextDraw.DrawLine(native, text, new Vector2(inner.X - shift, y), size, spacing, color.ToRaylib(), mask);
        if (editing && (App.Time.RealElapsed % 1.0) < 0.6)
        {
            var cx = inner.X + caretX - shift;
            Raylib.DrawRectangleRec(new Rectangle(cx, y, MathF.Max(1f, 2f * scale), size), theme.Text.ToRaylib());
        }
        SetScissor(outer);
    }

    private void DrawText(Graphics.Font font, string text, float size, Color color, TextAlign align, bool wrap, Rect r)
    {
        if (size <= 0) return;
        var native = fonts.Native(font);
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
        var c = color.ToRaylib();
        while (UiTextDraw.NextLine(native, text, ref pos, size, spacing, maxWidth, out var start, out var length))
        {
            var line = text.AsSpan(start, length);
            var w = UiTextDraw.Width(native, line, size, spacing, '\0');
            var x = col switch { 0 => r.X, 1 => r.X + (r.Width - w) * 0.5f, _ => r.Right - w };
            UiTextDraw.DrawLine(native, line, new Vector2(MathF.Round(x), MathF.Round(y)), size, spacing, c, '\0');
            y += size;
        }
    }

    /// <summary>The on-screen keyboard: a panel at the bottom of the window, the selected key in the accent color.</summary>
    private void DrawKeyboard()
    {
        var area = keyboard.Area;
        var bg = theme.WidgetBackground;
        Raylib.DrawRectangleRec(Rl(area), bg.WithAlpha(235).ToRaylib());
        Raylib.DrawRectangleLinesEx(Rl(area), 1f, theme.WidgetBorder.ToRaylib());
        var native = fonts.Native(default);
        var one = _oneChar;
        for (var row = 0; row < keyboard.RowCount; row++)
            for (var column = 0; column < keyboard.KeysInRow(row); column++)
            {
                var r = keyboard.KeyRect(row, column);
                var selected = row == keyboard.Row && column == keyboard.Column;
                var label = keyboard.Label(row, column, out var c);
                var shiftOn = label != null && ReferenceEquals(label, keyboard.ShiftLabel) && keyboard.Shifted;
                Raylib.DrawRectangleRec(Rl(r), (selected ? theme.Accent : shiftOn ? theme.WidgetBorder : bg).ToRaylib());
                Raylib.DrawRectangleLinesEx(Rl(r), 1f, theme.WidgetBorder.ToRaylib());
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
                UiTextDraw.DrawLine(native, text, at, size, spacing, (selected ? theme.WidgetBackground : theme.Text).ToRaylib(), '\0');
            }
    }

    // ---- helpers ----

    private static Rectangle Rl(Rect r) => new(r.X, r.Y, r.Width, r.Height);

    private static RlColor Dim(Color c, bool disabled) => (disabled ? c.WithAlpha((byte)(c.A / 2)) : c).ToRaylib();

    private static Color Multiply(Color a, Color b) =>
        new((byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));
}

/// <summary>
/// Allocation-free text measuring, wrapping and drawing over spans (raylib's helpers need whole strings). Works in
/// codepoints: surrogate pairs are one glyph. Left to right only; no shaping.
/// </summary>
internal static unsafe class UiTextDraw
{
    /// <summary>Advance of one code point at <paramref name="size"/>, without spacing.</summary>
    private static float Advance(RlFont font, int codePoint, float size)
    {
        var i = Raylib.GetGlyphIndex(font, codePoint);
        var adv = font.Glyphs[i].AdvanceX;
        return (adv != 0 ? adv : font.Recs[i].Width) * (size / font.BaseSize);
    }

    private static int CodePointAt(ReadOnlySpan<char> s, ref int i)
    {
        var c = s[i++];
        if (char.IsHighSurrogate(c) && i < s.Length && char.IsLowSurrogate(s[i])) return char.ConvertToUtf32(c, s[i++]);
        return c;
    }

    /// <summary>Width of a single line, as raylib's MeasureTextEx computes it. <paramref name="mask"/> replaces every character when non-zero.</summary>
    public static float Width(RlFont font, ReadOnlySpan<char> s, float size, float spacing, char mask)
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
    public static void DrawLine(RlFont font, ReadOnlySpan<char> s, Vector2 position, float size, float spacing, RlColor color, char mask)
    {
        var x = position.X;
        for (var i = 0; i < s.Length;)
        {
            var cp = CodePointAt(s, ref i);
            if (mask != '\0') cp = mask;
            if (cp != ' ' && cp != '\t') Raylib.DrawTextCodepoint(font, cp, new Vector2(x, position.Y), size, color);
            x += Advance(font, cp, size) + spacing;
        }
    }

    /// <summary>
    /// Finds the next line of <paramref name="text"/> from <paramref name="pos"/>: up to a newline, or the last space
    /// that keeps it within <paramref name="maxWidth"/> (or a hard break if one word is too long).
    /// </summary>
    public static bool NextLine(RlFont font, string text, ref int pos, float size, float spacing, float maxWidth,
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
