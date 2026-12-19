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
    private readonly Textures _textures;
    private readonly RichText _rich;
    private readonly Batch2D _batch;
    private DrawCommand[] _commands = new DrawCommand[64];
    private int _count;

    private protected DrawList(Fonts fonts, Textures textures, RichText rich, Batch2D batch)
    {
        _fonts = fonts;
        _textures = textures;
        _rich = rich;
        _batch = batch;
    }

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

    /// <summary>
    /// Draws text with inline markup (colors, bold, italic, sizes, icons; see <see cref="Graphics.RichText"/>) with its
    /// top-left corner at <paramref name="position"/>, wrapped at spaces to <paramref name="maxWidth"/> (infinite: only at
    /// newlines). <paramref name="size"/> is the base line height, and <c>&lt;size=N&gt;</c> is in the same units.
    /// Links draw but aren't clickable here (use <c>UiText</c>). Allocation-free; pass strings you keep.
    /// </summary>
    public void RichText(Font font, string text, Vector2 position, float size, Color color, float maxWidth = float.PositiveInfinity)
    {
        ArgumentNullException.ThrowIfNull(text);
        Add(new DrawCommand { Op = DrawOp.RichText, A = position, F = size, G = maxWidth, Text = text, Color = color, Font = font });
    }

    /// <summary>Draws text with inline markup in the default font (see <see cref="RichText(Font, string, Vector2, float, Color, float)"/>).</summary>
    public void RichText(string text, Vector2 position, float size, Color color, float maxWidth = float.PositiveInfinity) =>
        RichText(default, text, position, size, color, maxWidth);

    /// <summary>
    /// Draws a whole texture stretched over <paramref name="destination"/>, tinted. Accepts a
    /// <see cref="RenderTarget"/> (through its implicit conversion), for showing what a camera drew into it.
    /// </summary>
    public void Texture(Texture texture, Rect destination, Color tint) =>
        Add(new DrawCommand { Op = DrawOp.Texture, A = destination.Position, B = destination.Size, Color = tint, TextureId = texture.Id });

    /// <summary>Draws a whole texture stretched over <paramref name="destination"/>.</summary>
    public void Texture(Texture texture, Rect destination) => Texture(texture, destination, Color.White);

    private void Add(in DrawCommand command)
    {
        if (_count == _commands.Length) Array.Resize(ref _commands, _commands.Length * 2);
        _commands[_count++] = command;
    }

    /// <summary>Replays the recorded commands into the open 2D section (<see cref="Batch2D"/>), in its current transform.</summary>
    internal void Execute()
    {
        var b = _batch;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var c = ref _commands[i];
            var color = c.Color;
            switch (c.Op)
            {
                case DrawOp.Line:
                    Shapes2D.LineEx(b, c.A, c.B, c.F, color);
                    break;
                case DrawOp.Circle:
                    Shapes2D.CircleV(b, c.A, c.F, color);
                    break;
                case DrawOp.CircleOutline:
                    if (c.G <= 1f) Shapes2D.CircleLinesV(b, c.A, c.F, color);
                    else Shapes2D.Ring(b, c.A, MathF.Max(0f, c.F - c.G), c.F, 0f, 360f, 48, color);
                    break;
                case DrawOp.Rect:
                    Shapes2D.RectangleV(b, c.A, c.B, color);
                    break;
                case DrawOp.RectOutline:
                    Shapes2D.RectangleLinesEx(b, new Rect(c.A.X, c.A.Y, c.B.X, c.B.Y), c.F, color);
                    break;
                case DrawOp.Text:
                    TextRenderer.Draw(b, _fonts.Glyphs(c.Font), c.Text, c.A, c.F, Fonts.Spacing(c.Font, c.F), color);
                    break;
                case DrawOp.RichText:
                    if (c.F > 0) _rich.Draw(c.Text!, c.Font, c.F, 1f, c.Color, c.A, c.G, 0, 0f, 1f, null);
                    break;
                case DrawOp.Texture:
                    var texture = _textures.View(c.TextureId);
                    if (!texture.IsValid) break;
                    Shapes2D.TexturePro(b, texture, new Rect(0, 0, texture.Width, texture.Height),
                        new Rect(c.A.X, c.A.Y, c.B.X, c.B.Y), Vector2.Zero, 0f, color);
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
/// World-space immediate drawing: shapes and text drawn through every 2D camera, on top of that camera's renderables.
/// A resource added by <see cref="Client.ClientPlugin"/>. Use <see cref="Screen"/> for UI in screen pixels.
/// </summary>
/// <remarks>
/// The 3D commands (<see cref="Line3D"/>, <see cref="Box"/>, <see cref="Sphere"/>, <see cref="Grid"/>, ...) are in
/// meters and drawn through each <see cref="Camera3D"/> whose <see cref="Camera3D.LayerMask"/> includes their
/// <c>layer</c> (0..31, default 0, like renderables without a <see cref="DrawOrder"/>; another value throws), after its meshes and
/// depth-tested against them. The 2D commands are drawn only by 2D cameras (or the default screen camera).
/// </remarks>
public sealed class Draw : DrawList
{
    private readonly Fonts _fonts;
    private DrawCommand3D[] _commands3D = new DrawCommand3D[64];
    private int _count3D;

    /// <summary>The number of 3D commands recorded this frame.</summary>
    public int Count3D => _count3D;

    /// <summary>Draws a 3D line segment on <paramref name="layer"/> (tested against <see cref="Camera3D.LayerMask"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> is outside 0..31.</exception>
    public void Line3D(Vector3 from, Vector3 to, Color color, int layer = 0) =>
        Add3D(new DrawCommand3D { Op = DrawOp3D.Line, A = from, B = to, Color = color }, layer);

    /// <summary>Draws a solid box, optionally rotated around its center, on <paramref name="layer"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> is outside 0..31.</exception>
    public void Box(Vector3 center, Vector3 size, Color color, Quaternion? rotation = null, int layer = 0) =>
        Add3D(new DrawCommand3D { Op = DrawOp3D.Box, A = center, B = size, Rotation = rotation ?? Quaternion.Identity, Color = color }, layer);

    /// <summary>Draws a box's edges, optionally rotated around its center, on <paramref name="layer"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> is outside 0..31.</exception>
    public void BoxWire(Vector3 center, Vector3 size, Color color, Quaternion? rotation = null, int layer = 0) =>
        Add3D(new DrawCommand3D { Op = DrawOp3D.BoxWire, A = center, B = size, Rotation = rotation ?? Quaternion.Identity, Color = color }, layer);

    /// <summary>Draws a solid sphere on <paramref name="layer"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> is outside 0..31.</exception>
    public void Sphere(Vector3 center, float radius, Color color, int layer = 0) =>
        Add3D(new DrawCommand3D { Op = DrawOp3D.Sphere, A = center, F = radius, Color = color }, layer);

    /// <summary>Draws a wireframe sphere on <paramref name="layer"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> is outside 0..31.</exception>
    public void SphereWire(Vector3 center, float radius, Color color, int layer = 0) =>
        Add3D(new DrawCommand3D { Op = DrawOp3D.SphereWire, A = center, F = radius, Color = color }, layer);

    /// <summary>
    /// Draws a reference grid on the XZ plane centered on the origin: <paramref name="slices"/> cells per side, each
    /// <paramref name="spacing"/> meters wide, on <paramref name="layer"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> is outside 0..31.</exception>
    public void Grid(int slices = 10, float spacing = 1f, int layer = 0) =>
        Add3D(new DrawCommand3D { Op = DrawOp3D.Grid, I = slices, F = spacing }, layer);

    /// <summary>Draws a ray from <paramref name="origin"/> along <paramref name="direction"/> for <paramref name="length"/> meters, on <paramref name="layer"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="layer"/> is outside 0..31.</exception>
    public void Ray(Vector3 origin, Vector3 direction, Color color, float length = 100f, int layer = 0)
    {
        var d = direction.LengthSquared() > 0 ? Vector3.Normalize(direction) : Vector3.Zero;
        Line3D(origin, origin + d * length, color, layer);
    }

    private void Add3D(DrawCommand3D command, int layer)
    {
        if ((uint)layer > 31) throw new ArgumentOutOfRangeException(nameof(layer), layer, "A 3D draw layer is 0..31 (a bit of Camera3D.LayerMask).");
        command.LayerBit = 1u << layer;
        if (_count3D == _commands3D.Length) Array.Resize(ref _commands3D, _commands3D.Length * 2);
        _commands3D[_count3D++] = command;
    }

    /// <summary>Whether recorded 3D command <paramref name="index"/> draws through a camera with <paramref name="layerMask"/>.</summary>
    internal bool Visible3D(int index, uint layerMask) => (_commands3D[index].LayerBit & layerMask) != 0;

    /// <summary>
    /// Replays the 3D commands on the camera's layers into <paramref name="batch"/> (M19 S7d: raylib's shapes, ported,
    /// in the camera's pass on the device, depth-tested and written, with the camera's culling).
    /// </summary>
    internal void Execute3D(uint layerMask, Batch3D batch, MeshDraw camera)
    {
        var started = false;
        for (var i = 0; i < _count3D; i++)
        {
            ref readonly var c = ref _commands3D[i];
            if ((c.LayerBit & layerMask) == 0) continue;
            if (!started)
            {
                batch.Begin(Batch3DTarget.ForCamera(camera), Backend.DepthState.Default);
                started = true;
            }
            switch (c.Op)
            {
                case DrawOp3D.Line:
                    batch.Line(c.A, c.B, c.Color);
                    break;
                case DrawOp3D.Box:
                case DrawOp3D.BoxWire:
                    var rotated = !c.Rotation.IsIdentity;
                    var center = c.A;
                    if (rotated)
                    {
                        var m = Matrix4x4.CreateFromQuaternion(c.Rotation);
                        m.Translation = c.A;
                        batch.PushMatrix();
                        batch.MultMatrix(m); // System.Numerics row-vector memory = rlgl's float layout
                        center = Vector3.Zero;
                    }
                    if (c.Op == DrawOp3D.Box) batch.Cube(center, c.B, c.Color);
                    else batch.CubeWires(center, c.B, c.Color);
                    if (rotated) batch.PopMatrix();
                    break;
                case DrawOp3D.Sphere:
                    batch.Sphere(c.A, c.F, 16, 16, c.Color);
                    break;
                case DrawOp3D.SphereWire:
                    batch.SphereWires(c.A, c.F, 12, 16, c.Color);
                    break;
                case DrawOp3D.Grid:
                    batch.Grid(c.I, c.F);
                    break;
            }
        }
        if (started) batch.End();
    }

    /// <summary>Replays the 3D commands on the camera's layers through raylib (a camera that isn't on the device; transitional).</summary>
    internal unsafe void Execute3D(uint layerMask)
    {
        for (var i = 0; i < _count3D; i++)
        {
            ref readonly var c = ref _commands3D[i];
            if ((c.LayerBit & layerMask) == 0) continue;
            var color = c.Color.ToRaylib();
            switch (c.Op)
            {
                case DrawOp3D.Line:
                    Raylib.DrawLine3D(c.A, c.B, color);
                    break;
                case DrawOp3D.Box:
                case DrawOp3D.BoxWire:
                    var rotated = !c.Rotation.IsIdentity;
                    var center = c.A;
                    if (rotated)
                    {
                        var m = Matrix4x4.CreateFromQuaternion(c.Rotation);
                        m.Translation = c.A;
                        Rlgl.PushMatrix();
                        Rlgl.MultMatrixf((float*)&m); // System.Numerics row-vector memory = rlgl's float layout
                        center = Vector3.Zero;
                    }
                    if (c.Op == DrawOp3D.Box) Raylib.DrawCubeV(center, c.B, color);
                    else Raylib.DrawCubeWiresV(center, c.B, color);
                    if (rotated) Rlgl.PopMatrix();
                    break;
                case DrawOp3D.Sphere:
                    Raylib.DrawSphereEx(c.A, c.F, 16, 16, color);
                    break;
                case DrawOp3D.SphereWire:
                    Raylib.DrawSphereWires(c.A, c.F, 12, 16, color);
                    break;
                case DrawOp3D.Grid:
                    Raylib.DrawGrid(c.I, c.F);
                    break;
            }
        }
    }

    internal Draw(Fonts fonts, Textures textures, Batch2D batch) : this(fonts, textures, new RichText(fonts, textures, batch), batch) { }

    private Draw(Fonts fonts, Textures textures, RichText rich, Batch2D batch) : base(fonts, textures, rich, batch)
    {
        _fonts = fonts;
        Markup = rich;
        Screen = new ScreenDraw(fonts, textures, rich, batch);
    }

    /// <summary>The markup registry (icons, colors, font variants) these lists draw rich text with; the <see cref="Graphics.RichText"/> resource.</summary>
    internal RichText Markup { get; }

    /// <summary>Screen-space drawing (pixels, top-left origin), drawn in <see cref="Phase.RenderUI"/> after all cameras.</summary>
    public ScreenDraw Screen { get; }

    /// <summary>
    /// When set, <see cref="Screen"/> is still recorded and cleared each frame but not replayed (drawn). Internal hook
    /// for the editor, which hides the game's immediate screen drawing in its edit view; retained UI is unaffected.
    /// </summary>
    internal bool SuppressScreen { get; set; }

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
        _count3D = 0;
    }
}

/// <summary>Screen-space immediate drawing, in pixels from the window's top-left corner. Get it from <see cref="Draw.Screen"/>.</summary>
public sealed class ScreenDraw : DrawList
{
    internal ScreenDraw(Fonts fonts, Textures textures, RichText rich, Batch2D batch) : base(fonts, textures, rich, batch) { }
}

internal enum DrawOp : byte { Line, Circle, CircleOutline, Rect, RectOutline, Text, Texture, RichText }

internal struct DrawCommand
{
    public DrawOp Op;
    public Vector2 A, B;
    public float F, G;
    public Color Color;
    public string? Text;
    public Font Font;
    public int TextureId;
}

internal enum DrawOp3D : byte { Line, Box, BoxWire, Sphere, SphereWire, Grid }

internal struct DrawCommand3D
{
    public DrawOp3D Op;
    public Vector3 A, B;
    public Quaternion Rotation;
    public float F;
    public int I;
    public Color Color;

    /// <summary><c>1u &lt;&lt; layer</c>, tested against the camera's layer mask.</summary>
    public uint LayerBit;
}

internal static class GraphicsConversions
{
    public static RlColor ToRaylib(this Color c) => new(c.R, c.G, c.B, c.A);
}
