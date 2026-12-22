using System.Numerics;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// World-space text at the entity's <c>Transform2D</c>, rotated with it; the transform's Y scale scales the size.
/// </summary>
/// <remarks>Create it with a constructor: <c>default(Text2D)</c> has no text and a transparent color.</remarks>
public struct Text2D : IComponent
{
    /// <summary>The text; may contain newlines. Keep the same string instance while it doesn't change.</summary>
    public string? Text;

    /// <summary>The font; <c>default</c> is the built-in font.</summary>
    public Font Font;

    /// <summary>Line height in world units.</summary>
    public float Size;

    /// <summary>Text color.</summary>
    public Color Color;

    /// <summary>
    /// The point of the text's bounding box placed at the entity's position, normalized: (0, 0) top-left (the
    /// default), (0.5, 0.5) centered.
    /// </summary>
    public Vector2 Pivot;

    /// <summary>
    /// Parse inline markup in <see cref="Text"/> (colors, bold, italic, sizes, icons; see <see cref="RichText"/>).
    /// Off by default: the text draws as written. <c>&lt;size=N&gt;</c> is in world units, like <see cref="Size"/>.
    /// </summary>
    public bool Markup;

    /// <summary>Creates white, top-left anchored text in the default font.</summary>
    public Text2D(string text, float size = 20f)
    {
        Text = text;
        Size = size;
        Color = Color.White;
    }

    /// <summary>Creates text in <paramref name="font"/>.</summary>
    public Text2D(string text, Font font, float size, Color color)
    {
        Text = text;
        Font = font;
        Size = size;
        Color = color;
    }
}

/// <summary>Shared transform math for oriented-box renderables.</summary>
internal static class RenderMath
{
    /// <summary>World AABB of a box of local <paramref name="size"/> pivoted at <paramref name="pivot"/>, through <paramref name="m"/>.</summary>
    public static void Bounds(in Matrix4x4 m, Vector2 size, Vector2 pivot, out Vector2 min, out Vector2 max)
    {
        var axisX = new Vector2(m.M11, m.M12);
        var axisY = new Vector2(m.M21, m.M22);
        var position = new Vector2(m.M41, m.M42);
        var lo = -pivot * size;
        var hi = lo + size;
        var c0 = position + axisX * lo.X + axisY * lo.Y;
        var c1 = position + axisX * hi.X + axisY * lo.Y;
        var c2 = position + axisX * lo.X + axisY * hi.Y;
        var c3 = position + axisX * hi.X + axisY * hi.Y;
        min = Vector2.Min(Vector2.Min(c0, c1), Vector2.Min(c2, c3));
        max = Vector2.Max(Vector2.Max(c0, c1), Vector2.Max(c2, c3));
    }

    public static Vector2 Scale(in Matrix4x4 m) => new(new Vector2(m.M11, m.M12).Length(), new Vector2(m.M21, m.M22).Length());

    /// <summary>
    /// The matrix's rotation, taken from its X axis. Renderers draw rotation plus the axis lengths of <see cref="Scale"/>,
    /// so scale signs are lost and a negative scale never mirrors: a negative X scale reads as an extra 180 degree
    /// rotation (the image turns upside down instead of mirroring), and a negative Y scale alone is ignored. Mirror with
    /// <see cref="Sprite.FlipX"/>/<see cref="Sprite.FlipY"/> instead.
    /// </summary>
    public static float RotationDegrees(in Matrix4x4 m) => MathF.Atan2(m.M12, m.M11) * (180f / MathF.PI);
}

/// <summary>Gathers and draws <see cref="Sprite"/>s, batched by texture.</summary>
internal sealed class SpriteKind : RenderableKind<SpriteKind.Item>
{
    /// <summary>A sprite to draw.</summary>
    internal struct Item
    {
        public TextureView Texture;
        public Rect Source;
        public Rect Dest;
        public Vector2 Origin;
        public float RotationDegrees;
        public Color Tint;
    }

    private Textures _textures = null!;
    private Batch2D _batch = null!;
    private Query<RenderMatrix, Sprite> _plain = null!;
    private Query<RenderMatrix, Sprite, DrawOrder> _ordered = null!;

    public override void Attach(App app)
    {
        _textures = app.Resources.Get<Textures>();
        _batch = app.Resources.Get<Batch2D>();
        _plain = app.World.Query<RenderMatrix, Sprite>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, Sprite, DrawOrder>();
    }

    public override void Gather(RenderQueue queue)
    {
        ClearPayload();
        var none = default(DrawOrder);
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var ss = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ss[i], none);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var ss = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ss[i], os[i]);
        }
    }

    private void Add(RenderQueue queue, in Matrix4x4 m, in Sprite sprite, in DrawOrder order)
    {
        if (sprite.Tint.A == 0) return;
        var texture = _textures.Resolve(sprite.Texture.Id);
        if (!texture.IsValid) return;

        var src = sprite.Source.IsEmpty ? new Rect(0, 0, texture.Width, texture.Height) : sprite.Source;
        var local = sprite.Size.X > 0 && sprite.Size.Y > 0 ? sprite.Size : src.Size;
        var size = local * RenderMath.Scale(m);
        if (!(size.X > 0) || !(size.Y > 0)) return;
        RenderMath.Bounds(m, local, sprite.Pivot, out var min, out var max);

        var payload = AddPayload(new Item
        {
            Texture = texture,
            // A negative source size mirrors the image (DrawTexturePro).
            Source = new Rect(src.X, src.Y, sprite.FlipX ? -src.Width : src.Width, sprite.FlipY ? -src.Height : src.Height),
            Dest = new Rect(m.M41, m.M42, size.X, size.Y),
            Origin = sprite.Pivot * size,
            RotationDegrees = RenderMath.RotationDegrees(m),
            Tint = sprite.Tint,
        });
        // Batch by GPU texture (the missing texture batches too): its slot, in creation order like GL's texture names.
        queue.Add(Id, payload, order, (uint)Backend.GpuHandle.Index(texture.Handle.Value), min, max);
    }

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var s = ref Payload(item.Payload);
            Shapes2D.TexturePro(_batch, s.Texture, s.Source, s.Dest, s.Origin, s.RotationDegrees, s.Tint);
        }
    }
}

/// <summary>Gathers and draws <see cref="Text2D"/>.</summary>
internal sealed class TextKind : RenderableKind<TextKind.Item>
{
    /// <summary>A text to draw.</summary>
    internal struct Item
    {
        public FontGlyphs Font;
        public string Text;
        public Vector2 Position;
        public Vector2 Origin;
        public float RotationDegrees;
        public float Size;
        public float Spacing;
        public Color Color;
        public bool Markup;
        public Font Handle;
        public Color BaseColor;
        public float UnitScale;
    }

    private Fonts _fonts = null!;
    private RichText _rich = null!;
    private Batch2D _batch = null!;
    private Query<RenderMatrix, Text2D> _plain = null!;
    private Query<RenderMatrix, Text2D, DrawOrder> _ordered = null!;

    public override void Attach(App app)
    {
        _fonts = app.Resources.Get<Fonts>();
        _batch = app.Resources.Get<Batch2D>();
        _rich = app.Resources.TryGet<RichText>(out var rich) ? rich : new RichText(_fonts, app.Resources.Get<Textures>(), _batch);
        _plain = app.World.Query<RenderMatrix, Text2D>().Without<DrawOrder>();
        _ordered = app.World.Query<RenderMatrix, Text2D, DrawOrder>();
    }

    public override void Gather(RenderQueue queue)
    {
        ClearPayload();
        var none = default(DrawOrder);
        foreach (var chunk in _plain.Chunks)
        {
            var ms = chunk.Span1; var ts = chunk.Span2;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ts[i], none);
        }
        foreach (var chunk in _ordered.Chunks)
        {
            var ms = chunk.Span1; var ts = chunk.Span2; var os = chunk.Span3;
            for (var i = 0; i < ms.Length; i++)
                Add(queue, ms[i].Value, ts[i], os[i]);
        }
    }

    private void Add(RenderQueue queue, in Matrix4x4 m, in Text2D text, in DrawOrder order)
    {
        if (text.Color.A == 0 || string.IsNullOrEmpty(text.Text) || !(text.Size > 0)) return;
        var size = text.Size * RenderMath.Scale(m).Y;
        if (!(size > 0)) return;
        var font = _fonts.Glyphs(text.Font);
        var spacing = Fonts.Spacing(text.Font, size);
        var scale = size / text.Size;
        var extent = text.Markup
            ? RichLayout.Measure(_rich, _rich.Metrics(), text.Text, text.Font, size, scale, float.PositiveInfinity)
            : TextRenderer.Measure(font, text.Text, size, spacing);
        RenderMath.Bounds(m, extent / scale, text.Pivot, out var min, out var max);

        var payload = AddPayload(new Item
        {
            Font = font,
            Text = text.Text,
            Position = new Vector2(m.M41, m.M42),
            Origin = text.Pivot * extent,
            RotationDegrees = RenderMath.RotationDegrees(m),
            Size = size,
            Spacing = spacing,
            Color = text.Color,
            Markup = text.Markup,
            Handle = text.Font,
            BaseColor = text.Color,
            UnitScale = scale,
        });
        queue.Add(Id, payload, order, (uint)text.Font.Id, min, max);
    }

    public override void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context)
    {
        foreach (ref readonly var item in run)
        {
            ref readonly var t = ref Payload(item.Payload);
            if (!t.Markup)
            {
                TextRenderer.DrawPro(_batch, t.Font, t.Text, t.Position, t.Origin, t.RotationDegrees, t.Size, t.Spacing, t.Color);
                continue;
            }
            _batch.PushMatrix(); // as DrawTextPro does: translate, rotate, then draw at -origin
            _batch.Translate(t.Position.X, t.Position.Y, 0);
            _batch.Rotate(t.RotationDegrees, 0, 0, 1);
            _rich.Draw(t.Text, t.Handle, t.Size, t.UnitScale, t.BaseColor, -t.Origin, float.PositiveInfinity, 0, 0f, 1f, null);
            _batch.PopMatrix();
        }
    }
}
