using System.Globalization;
using System.Numerics;
using Yeti.Graphics;

namespace Yeti.UI;

/// <summary>How a <see cref="FloatingText"/> entry looks and moves. Use the constructor for the defaults.</summary>
/// <remarks>Styles are plain values: keep a few as fields ("damage", "critical", "heal") and pass the one you want to <see cref="FloatingText.Spawn(Vector3, int, in FloatingTextStyle)"/>.</remarks>
public struct FloatingTextStyle
{
    /// <summary>The font the text is drawn with.</summary>
    public Font Font;

    /// <summary>Line height in pixels (at the window's content scale 1).</summary>
    public float Size;

    /// <summary>Text color; its alpha fades out at the end.</summary>
    public Color Color;

    /// <summary>A drop shadow drawn behind the text; transparent (alpha 0) draws none.</summary>
    public Color Shadow;

    /// <summary>The shadow's offset in pixels.</summary>
    public Vector2 ShadowOffset;

    /// <summary>Seconds the text lives.</summary>
    public float Duration;

    /// <summary>Screen velocity in pixels per second (y down: negative rises).</summary>
    public Vector2 Velocity;

    /// <summary>Screen acceleration in pixels per second squared (positive y arcs back down).</summary>
    public Vector2 Gravity;

    /// <summary>A random extra horizontal velocity of up to ± this many pixels per second, so numbers don't stack.</summary>
    public float Spread;

    /// <summary>Seconds at the end over which the text fades out.</summary>
    public float FadeOut;

    /// <summary>The scale the text starts at, settling to 1 over <see cref="PopTime"/> (a punch for critical hits).</summary>
    public float PopScale;

    /// <summary>Seconds to settle from <see cref="PopScale"/> to 1.</summary>
    public float PopTime;

    /// <summary>A fixed screen offset in pixels from the projected point.</summary>
    public Vector2 Offset;

    /// <summary>Parse inline markup in spawned strings (see <see cref="RichText"/>); numbers never have markup.</summary>
    public bool Markup;

    /// <summary>Text placed before spawned numbers (for example <c>"+"</c> for healing); at most 8 characters are used.</summary>
    public string? Prefix;

    /// <summary>The camera to project through; the null entity uses the main camera.</summary>
    public Entity Camera;

    /// <summary>Creates the default style: white 28 px text with a shadow, rising 70 px/s for 0.9 s, fading for the last 0.35 s.</summary>
    public FloatingTextStyle()
    {
        Size = 28f;
        Color = Color.White;
        Shadow = new Color(0, 0, 0, 180);
        ShadowOffset = new Vector2(2, 2);
        Duration = 0.9f;
        Velocity = new Vector2(0, -70);
        Spread = 25f;
        FadeOut = 0.35f;
        PopScale = 1.3f;
        PopTime = 0.12f;
    }
}

/// <summary>
/// Pooled floating text: damage numbers, pick-up notes and the like, rising and fading over a world position. A
/// resource added by <see cref="UiPlugin"/>. It is a mechanism: the game decides when to spawn and in which style.
/// </summary>
/// <remarks>
/// <para>Entries live in a fixed pool of <see cref="Capacity"/> (default 256); when it is full the oldest entry is
/// reused. Spawning a number formats it into the entry's own buffer, so spawning, updating and drawing allocate nothing
/// once the pool exists (pass strings you keep for text).</para>
/// <para>Entries age in <see cref="Phase.PostUpdate"/> on scaled time (<see cref="UseUnscaledTime"/> to change), and are
/// projected and drawn in <see cref="Phase.RenderUI"/> among the UI canvases (<see cref="CanvasOrder"/>), through the main camera (or the style's
/// camera). Text behind the camera isn't drawn.</para>
/// </remarks>
public sealed class FloatingText
{
    private const int DigitCapacity = 24;

    /// <summary>One floating text; a number is kept as digits so spawning it allocates nothing.</summary>
    internal struct Entry
    {
        public bool Active;
        public Vector3 World;
        public string? Text;
        public int DigitCount;
        public float Age;
        public float Spread;
        public long Serial;
        public FloatingTextStyle Style;
        public Vector2 Screen; // projected this frame
        public bool Visible;
    }

    private Entry[] _entries;
    private char[] _digits;
    private int _next;
    private long _serial;
    private readonly Random _random;

    /// <summary>Creates a pool of <paramref name="capacity"/> entries.</summary>
    public FloatingText(int capacity = 256, int seed = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _entries = new Entry[capacity];
        _digits = new char[capacity * DigitCapacity];
        _random = new Random(seed);
    }

    /// <summary>The pool size: how many entries can show at once. Setting it clears every entry.</summary>
    public int Capacity
    {
        get => _entries.Length;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _entries = new Entry[value];
            _digits = new char[value * DigitCapacity];
            _next = 0;
            ActiveCount = 0;
        }
    }

    /// <summary>The number of entries showing.</summary>
    public int ActiveCount { get; private set; }

    /// <summary>Age entries on real (unscaled) time instead of scaled time. Defaults to false (they pause with the game).</summary>
    public bool UseUnscaledTime { get; set; }

    /// <summary>
    /// Where the text draws among UI canvases: after every canvas whose <see cref="UiCanvas.SortOrder"/> is below this,
    /// before the rest. The default, <see cref="int.MinValue"/>, draws it before every canvas; set it above your
    /// nameplate canvas's order and below your menus' to draw numbers over nameplates but under menus.
    /// </summary>
    public int CanvasOrder { get; set; } = int.MinValue;

    /// <summary>The style <see cref="Spawn(Vector3, string)"/> and <see cref="Spawn(Vector3, int)"/> use.</summary>
    public FloatingTextStyle DefaultStyle { get; set; } = new();

    /// <summary>Shows <paramref name="text"/> over <paramref name="world"/> in the default style.</summary>
    public void Spawn(Vector3 world, string text) => Spawn(world, text, DefaultStyle);

    /// <summary>Shows a number over <paramref name="world"/> in the default style.</summary>
    public void Spawn(Vector3 world, int number) => Spawn(world, number, DefaultStyle);

    /// <summary>Shows <paramref name="text"/> over <paramref name="world"/> in <paramref name="style"/>.</summary>
    public void Spawn(Vector3 world, string text, in FloatingTextStyle style)
    {
        ArgumentNullException.ThrowIfNull(text);
        ref var e = ref Take();
        e.Text = text;
        e.DigitCount = 0;
        Start(ref e, world, in style);
    }

    /// <summary>Shows <paramref name="number"/> (after the style's <see cref="FloatingTextStyle.Prefix"/>) over <paramref name="world"/>. Allocation-free.</summary>
    public void Spawn(Vector3 world, int number, in FloatingTextStyle style)
    {
        var index = TakeIndex();
        ref var e = ref _entries[index];
        var buffer = _digits.AsSpan(index * DigitCapacity, DigitCapacity);
        var n = 0;
        if (style.Prefix is { Length: > 0 } prefix)
        {
            n = Math.Min(prefix.Length, 8);
            prefix.AsSpan(0, n).CopyTo(buffer);
        }
        number.TryFormat(buffer[n..], out var written, default, CultureInfo.InvariantCulture);
        e.Text = null;
        e.DigitCount = n + written;
        Start(ref e, world, in style);
    }

    /// <summary>Removes every entry.</summary>
    public void Clear()
    {
        Array.Clear(_entries);
        ActiveCount = 0;
    }

    private void Start(ref Entry e, Vector3 world, in FloatingTextStyle style)
    {
        if (!e.Active) ActiveCount++;
        e.Active = true;
        e.World = world;
        e.Age = 0;
        e.Style = style;
        e.Spread = style.Spread > 0 ? ((float)_random.NextDouble() * 2f - 1f) * style.Spread : 0f;
        e.Serial = ++_serial;
        e.Visible = false;
    }

    private ref Entry Take() => ref _entries[TakeIndex()];

    /// <summary>A free slot from the ring position on, else the oldest entry.</summary>
    private int TakeIndex()
    {
        var n = _entries.Length;
        for (var k = 0; k < n; k++)
        {
            var i = (_next + k) % n;
            if (_entries[i].Active) continue;
            _next = (i + 1) % n;
            return i;
        }
        var oldest = 0;
        for (var i = 1; i < n; i++)
            if (_entries[i].Serial < _entries[oldest].Serial) oldest = i;
        _next = (oldest + 1) % n;
        return oldest;
    }

    /// <summary>Ages entries and frees finished ones.</summary>
    internal void Update(float dt)
    {
        if (ActiveCount == 0) return;
        for (var i = 0; i < _entries.Length; i++)
        {
            ref var e = ref _entries[i];
            if (!e.Active) continue;
            e.Age += dt;
            if (e.Age < e.Style.Duration) continue;
            e.Active = false;
            e.Text = null;
            ActiveCount--;
        }
    }

    /// <summary>Projects every entry through <paramref name="main"/> (or its style's camera); returns how many are visible.</summary>
    internal int Project(in CameraView main, Cameras? cameras)
    {
        var visible = 0;
        var anchor = new UiWorldAnchor { Edge = UiEdgeMode.Hide };
        for (var i = 0; i < _entries.Length; i++)
        {
            ref var e = ref _entries[i];
            e.Visible = false;
            if (!e.Active) continue;
            var view = main;
            if (e.Style.Camera != default && (cameras == null || !cameras.TryViewOf(e.Style.Camera, out view))) continue;
            if (!UiWorldProjection.Project(in view, e.World, in anchor, float.PositiveInfinity, out var s)) continue;
            var t = e.Age;
            var velocity = e.Style.Velocity + new Vector2(e.Spread, 0);
            e.Screen = s.ScreenPosition + e.Style.Offset + velocity * t + 0.5f * e.Style.Gravity * t * t;
            e.Visible = true;
            visible++;
        }
        return visible;
    }

    internal Span<Entry> Entries => _entries;

    internal ReadOnlySpan<char> Digits(int index) => _digits.AsSpan(index * DigitCapacity, _entries[index].DigitCount);

    /// <summary>The entry's current alpha (fade out) and scale (pop).</summary>
    internal static (float Alpha, float Scale) Animate(in Entry e)
    {
        var st = e.Style;
        var alpha = 1f;
        if (st.FadeOut > 0) alpha = Math.Clamp((st.Duration - e.Age) / st.FadeOut, 0f, 1f);
        var scale = 1f;
        if (st.PopTime > 0 && st.PopScale > 0 && e.Age < st.PopTime) scale = st.PopScale + (1f - st.PopScale) * (e.Age / st.PopTime);
        return (alpha, scale);
    }
}

/// <summary>Ages <see cref="FloatingText"/> entries in <see cref="Phase.PostUpdate"/>.</summary>
internal sealed class FloatingTextUpdateSystem(FloatingText text) : GameSystem
{
    protected override void OnUpdate() =>
        text.Update((float)(text.UseUnscaledTime ? App.Time.RealDelta : App.Time.Delta));
}

/// <summary>Projects and draws <see cref="FloatingText"/>; called by the UI render system at <see cref="FloatingText.CanvasOrder"/>. Allocation-free.</summary>
internal sealed class FloatingTextRenderer(FloatingText text, Cameras cameras, Fonts fonts, RichText rich, Window window, Batch2D batch)
{
    public FloatingText Text => text;

    public void Draw()
    {
        if (text.ActiveCount == 0) return;
        var main = cameras.MainViewForUi();
        if (text.Project(in main, cameras) == 0) return;
        var k = window.ContentScale;
        var entries = text.Entries;
        for (var i = 0; i < entries.Length; i++)
        {
            ref readonly var e = ref entries[i];
            if (!e.Visible) continue;
            var (alpha, scale) = FloatingText.Animate(in e);
            if (alpha <= 0) continue;
            var st = e.Style;
            var size = MathF.Max(1f, st.Size * scale * k);
            var color = st.Color.WithAlpha((byte)(st.Color.A * alpha));
            var shadow = st.Shadow.WithAlpha((byte)(st.Shadow.A * alpha));
            if (e.Text != null && st.Markup)
            {
                var extent = rich.Measure(st.Font, e.Text, size);
                var at = e.Screen - new Vector2(extent.X * 0.5f, extent.Y);
                if (shadow.A > 0) rich.Draw(e.Text, st.Font, size, k, shadow, at + st.ShadowOffset * k, float.PositiveInfinity, 0, 0, 1f, null);
                rich.Draw(e.Text, st.Font, size, k, color, at, float.PositiveInfinity, 0, 0, 1f, null);
                continue;
            }
            var chars = e.Text != null ? e.Text.AsSpan() : text.Digits(i);
            var glyphs = fonts.Glyphs(st.Font);
            var spacing = Fonts.Spacing(st.Font, size);
            var w = UiTextDraw.Width(glyphs, chars, size, spacing, '\0');
            var p = new Vector2(MathF.Round(e.Screen.X - w * 0.5f), MathF.Round(e.Screen.Y - size));
            if (shadow.A > 0) UiTextDraw.DrawLine(batch, glyphs, chars, p + st.ShadowOffset * k, size, spacing, shadow, '\0');
            UiTextDraw.DrawLine(batch, glyphs, chars, p, size, spacing, color, '\0');
        }
    }
}
