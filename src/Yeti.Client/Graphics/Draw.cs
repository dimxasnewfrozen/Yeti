using System.Numerics;
using Raylib_cs;
using RlColor = Raylib_cs.Color;

namespace Yeti.Graphics;

/// <summary>
/// Immediate-mode drawing, buffered: calls record commands that the renderer replays later in the frame, so they can
/// be made from any phase. The buffers are emptied after every frame; draw again each frame to keep something visible.
/// Recording allocates nothing once the buffers have grown (strings are stored by reference, not copied).
/// </summary>
public abstract class DrawList
{
    private readonly Fonts _fonts;
    private DrawCommand[] _commands = new DrawCommand[64];
    private int _count;

    private protected DrawList(Fonts fonts) => _fonts = fonts;

    /// <summary>The number of commands recorded this frame.</summary>
    public int Count => _count;

    /// <summary>Draws a line segment.</summary>
    public void Line(Vector2 from, Vector2 to, Color color, float thickness = 1f) =>
        Add(new DrawCommand { Op = DrawOp.Line, A = from, B = to, F = thickness, Color = color });

    /// <summary>Draws a filled circle.</summary>
    public void Circle(Vector2 center, float radius, Color color) =>
        Add(new DrawCommand { Op = DrawOp.Circle, A = center, F = radius, Color = color });

    /// <summary>Draws a circle outline; the outline lies inside <paramref name="radius"/>.</summary>
    public void CircleOutline(Vector2 center, float radius, Color color, float thickness = 1f) =>
        Add(new DrawCommand { Op = DrawOp.CircleOutline, A = center, F = radius, G = thickness, Color = color });

    /// <summary>Draws a filled axis-aligned rectangle from its top-left corner and size.</summary>
    public void Rect(Vector2 position, Vector2 size, Color color) =>
        Add(new DrawCommand { Op = DrawOp.Rect, A = position, B = size, Color = color });

    /// <summary>Draws a filled axis-aligned rectangle.</summary>
    public void Rect(Rect rect, Color color) => Rect(rect.Position, rect.Size, color);

    /// <summary>Draws an axis-aligned rectangle outline; the outline lies inside the rectangle.</summary>
    public void RectOutline(Vector2 position, Vector2 size, Color color, float thickness = 1f) =>
        Add(new DrawCommand { Op = DrawOp.RectOutline, A = position, B = size, F = thickness, Color = color });

    /// <summary>Draws an axis-aligned rectangle outline.</summary>
    public void RectOutline(Rect rect, Color color, float thickness = 1f) => RectOutline(rect.Position, rect.Size, color, thickness);

    /// <summary>
    /// Draws single- or multi-line text with its top-left corner at <paramref name="position"/>. <paramref name="size"/>
    /// is the line height. Pass strings you keep (literals, cached fields) to avoid per-frame allocations.
    /// </summary>
    public void Text(string text, Vector2 position, float size, Color color) => Text(default, text, position, size, color);

    /// <summary>
    /// Draws text in <paramref name="font"/> with its top-left corner at <paramref name="position"/>.
    /// <paramref name="size"/> is the line height in pixels (world units for world-space drawing).
    /// </summary>
    public void Text(Font font, string text, Vector2 position, float size, Color color)
    {
        ArgumentNullException.ThrowIfNull(text);
        Add(new DrawCommand { Op = DrawOp.Text, A = position, F = size, Text = text, Color = color, Font = font });
    }

    private void Add(in DrawCommand command)
    {
        if (_count == _commands.Length) Array.Resize(ref _commands, _commands.Length * 2);
        _commands[_count++] = command;
    }

    /// <summary>Replays the recorded commands with the current backend transform.</summary>
    internal void Execute()
    {
        for (var i = 0; i < _count; i++)
        {
            ref readonly var c = ref _commands[i];
            var color = c.Color.ToRaylib();
            switch (c.Op)
            {
                case DrawOp.Line:
                    Raylib.DrawLineEx(c.A, c.B, c.F, color);
                    break;
                case DrawOp.Circle:
                    Raylib.DrawCircleV(c.A, c.F, color);
                    break;
                case DrawOp.CircleOutline:
                    if (c.G <= 1f) Raylib.DrawCircleLinesV(c.A, c.F, color);
                    else Raylib.DrawRing(c.A, MathF.Max(0f, c.F - c.G), c.F, 0f, 360f, 48, color);
                    break;
                case DrawOp.Rect:
                    Raylib.DrawRectangleV(c.A, c.B, color);
                    break;
                case DrawOp.RectOutline:
                    Raylib.DrawRectangleLinesEx(new Rectangle(c.A.X, c.A.Y, c.B.X, c.B.Y), c.F, color);
                    break;
                case DrawOp.Text:
                    var font = _fonts.Native(c.Font);
                    Raylib.DrawTextEx(font, c.Text!, c.A, c.F, Fonts.Spacing(c.Font, c.F), color);
                    break;
            }
        }
    }

    /// <summary>Forgets the recorded commands (keeping the buffer), and drops string references.</summary>
    internal void Clear()
    {
        Array.Clear(_commands, 0, _count);
        _count = 0;
    }
}

/// <summary>
/// World-space immediate drawing: shapes and text drawn through every camera, on top of that camera's renderables.
/// A resource added by <see cref="Client.ClientPlugin"/>. Use <see cref="Screen"/> for UI in screen pixels.
/// </summary>
public sealed class Draw : DrawList
{
    private readonly Fonts _fonts;

    internal Draw(Fonts fonts) : base(fonts)
    {
        _fonts = fonts;
        Screen = new ScreenDraw(fonts);
    }

    /// <summary>Screen-space drawing (pixels, top-left origin), drawn in <see cref="Phase.RenderUI"/> after all cameras.</summary>
    public ScreenDraw Screen { get; }

    /// <summary>The size of <paramref name="text"/> drawn in the default font at <paramref name="size"/>.</summary>
    /// <remarks>Needs the window, so call it from startup callbacks or systems, not while building the app.</remarks>
    public Vector2 MeasureText(string text, float size) => _fonts.Measure(default, text, size);

    /// <summary>The size of <paramref name="text"/> drawn in <paramref name="font"/> at <paramref name="size"/>.</summary>
    public Vector2 MeasureText(Font font, string text, float size) => _fonts.Measure(font, text, size);

    /// <summary>Empties both buffers. Called by the runner at the end of every frame.</summary>
    internal void EndFrame()
    {
        Clear();
        Screen.Clear();
    }
}

/// <summary>Screen-space immediate drawing, in pixels from the window's top-left corner. Get it from <see cref="Draw.Screen"/>.</summary>
public sealed class ScreenDraw : DrawList
{
    internal ScreenDraw(Fonts fonts) : base(fonts) { }
}

internal enum DrawOp : byte { Line, Circle, CircleOutline, Rect, RectOutline, Text }

internal struct DrawCommand
{
    public DrawOp Op;
    public Vector2 A, B;
    public float F, G;
    public Color Color;
    public string? Text;
    public Font Font;
}

internal static class GraphicsConversions
{
    public static RlColor ToRaylib(this Color c) => new(c.R, c.G, c.B, c.A);
}
