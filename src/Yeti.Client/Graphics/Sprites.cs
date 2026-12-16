using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// Draws a texture (or part of one) at the entity's <c>Transform2D</c>, rotated and scaled with it. Sprites with the
/// same texture are batched together.
/// </summary>
/// <remarks>
/// <para>Create it with a constructor: <c>default(Sprite)</c> has a transparent tint and draws nothing.</para>
/// <para>To mirror, use <see cref="FlipX"/>/<see cref="FlipY"/>, not a negative <c>Transform2D.Scale</c>: renderers use
/// the scale's magnitude, so a negative X scale draws as a 180 degree rotation (upside down) and a negative Y scale is
/// ignored. The same applies to <see cref="RectShape"/>, <see cref="CircleShape"/> and <see cref="Text2D"/>.</para>
/// </remarks>
public struct Sprite : IComponent
{
    /// <summary>The texture to draw from.</summary>
    public Texture Texture;

    /// <summary>The source rectangle in texture pixels. Empty (the default) means the whole texture.</summary>
    public Rect Source;

    /// <summary>
    /// The point of the sprite placed at the entity's position, normalized: (0, 0) top-left, (0.5, 0.5) center (the
    /// constructor's default), (1, 1) bottom-right. Rotation is around this point.
    /// </summary>
    public Vector2 Pivot;

    /// <summary>Multiplied with the texture's colors; <see cref="Color.White"/> draws it unchanged.</summary>
    public Color Tint;

    /// <summary>Mirror horizontally.</summary>
    public bool FlipX;

    /// <summary>Mirror vertically.</summary>
    public bool FlipY;

    /// <summary>Size in world units before the transform's scale. Zero (the default) means the source size in pixels.</summary>
    public Vector2 Size;

    /// <summary>Creates a sprite showing all of <paramref name="texture"/>, centered and untinted.</summary>
    public Sprite(Texture texture)
    {
        Texture = texture;
        Pivot = new Vector2(0.5f, 0.5f);
        Tint = Color.White;
    }

    /// <summary>Creates a sprite showing <paramref name="source"/> of <paramref name="texture"/>, centered and untinted.</summary>
    public Sprite(Texture texture, Rect source) : this(texture) => Source = source;
}

/// <summary>Slices a texture laid out as a grid of equal frames (a sprite sheet or atlas).</summary>
/// <remarks>Frames are numbered row by row from the top-left, starting at 0. The grid is sized from the handle's
/// <see cref="Texture.Width"/> and <see cref="Texture.Height"/>, so make sheets from <see cref="Textures.Load"/> handles,
/// not from <see cref="Textures.LoadAsync"/> ones (whose size is 0).</remarks>
public readonly struct SpriteSheet
{
    /// <summary>Creates a sheet over <paramref name="texture"/> with frames of <paramref name="frameWidth"/> x <paramref name="frameHeight"/> pixels.</summary>
    /// <param name="texture">The sheet's texture.</param>
    /// <param name="frameWidth">Frame width in pixels.</param>
    /// <param name="frameHeight">Frame height in pixels.</param>
    /// <param name="spacing">Pixels between neighbouring frames.</param>
    /// <param name="margin">Pixels around the frames at the texture border.</param>
    /// <exception cref="ArgumentOutOfRangeException">The frame size is not positive, or spacing/margin is negative.</exception>
    public SpriteSheet(Texture texture, int frameWidth, int frameHeight, int spacing = 0, int margin = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameHeight);
        ArgumentOutOfRangeException.ThrowIfNegative(spacing);
        ArgumentOutOfRangeException.ThrowIfNegative(margin);
        Texture = texture;
        FrameWidth = frameWidth;
        FrameHeight = frameHeight;
        Spacing = spacing;
        Margin = margin;
        Columns = Math.Max(0, (texture.Width - 2 * margin + spacing) / (frameWidth + spacing));
        Rows = Math.Max(0, (texture.Height - 2 * margin + spacing) / (frameHeight + spacing));
    }

    /// <summary>The sheet's texture.</summary>
    public Texture Texture { get; }

    /// <summary>Frame width in pixels.</summary>
    public int FrameWidth { get; }

    /// <summary>Frame height in pixels.</summary>
    public int FrameHeight { get; }

    /// <summary>Pixels between neighbouring frames.</summary>
    public int Spacing { get; }

    /// <summary>Pixels around the frames at the texture border.</summary>
    public int Margin { get; }

    /// <summary>Frames per row.</summary>
    public int Columns { get; }

    /// <summary>Rows of frames.</summary>
    public int Rows { get; }

    /// <summary>The number of frames.</summary>
    public int FrameCount => Columns * Rows;

    /// <summary>The source rectangle of frame <paramref name="index"/> (row by row from the top-left).</summary>
    /// <exception cref="ArgumentOutOfRangeException">No frame has that index.</exception>
    public Rect Frame(int index)
    {
        if ((uint)index >= (uint)FrameCount)
            throw new ArgumentOutOfRangeException(nameof(index), index, $"The sheet has {FrameCount} frames.");
        return Frame(index % Columns, index / Columns);
    }

    /// <summary>The source rectangle of the frame at (<paramref name="column"/>, <paramref name="row"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The cell is outside the sheet.</exception>
    public Rect Frame(int column, int row)
    {
        if ((uint)column >= (uint)Columns) throw new ArgumentOutOfRangeException(nameof(column), column, $"The sheet has {Columns} columns.");
        if ((uint)row >= (uint)Rows) throw new ArgumentOutOfRangeException(nameof(row), row, $"The sheet has {Rows} rows.");
        return new Rect(Margin + column * (FrameWidth + Spacing), Margin + row * (FrameHeight + Spacing), FrameWidth, FrameHeight);
    }

    /// <summary>A sprite showing frame <paramref name="index"/>, centered and untinted.</summary>
    public Sprite Sprite(int index) => new(Texture, Frame(index));
}

/// <summary>A handle to an animation clip registered with <see cref="SpriteAnimations"/>. <c>default</c> is no clip.</summary>
public readonly record struct SpriteClip
{
    internal SpriteClip(int id) => Id = id;

    /// <summary>The clip's id: 1-based, 0 means none.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="SpriteAnimations.Add(ReadOnlySpan{Rect}, float, bool)"/>.</summary>
    public bool IsValid => Id > 0;
}

/// <summary>
/// The registry of sprite animation clips: a list of source rectangles played at a fixed rate. A resource added by
/// <see cref="Client.ClientPlugin"/>. Register clips once (e.g. at startup) and keep the handles.
/// </summary>
public sealed class SpriteAnimations
{
    internal sealed class Clip(Rect[] frames, float fps, bool loop)
    {
        public readonly Rect[] Frames = frames;
        public readonly float Fps = fps;
        public readonly bool Loop = loop;
        public float Duration => Frames.Length / Fps;
    }

    private readonly List<Clip> _clips = [];

    /// <summary>The number of registered clips.</summary>
    public int Count => _clips.Count;

    /// <summary>Registers a clip that shows <paramref name="frames"/> in order at <paramref name="fps"/> frames per second.</summary>
    /// <exception cref="ArgumentException">There are no frames.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fps"/> is not positive.</exception>
    public SpriteClip Add(ReadOnlySpan<Rect> frames, float fps, bool loop = true)
    {
        if (frames.IsEmpty) throw new ArgumentException("A clip needs at least one frame.", nameof(frames));
        if (!(fps > 0) || float.IsInfinity(fps)) throw new ArgumentOutOfRangeException(nameof(fps), fps, "Frames per second must be positive.");
        _clips.Add(new Clip(frames.ToArray(), fps, loop));
        return new SpriteClip(_clips.Count);
    }

    /// <summary>Registers a clip of <paramref name="count"/> consecutive frames of <paramref name="sheet"/>, starting at <paramref name="first"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The range is outside the sheet, or <paramref name="fps"/> is not positive.</exception>
    public SpriteClip Add(SpriteSheet sheet, int first, int count, float fps, bool loop = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var frames = new Rect[count];
        for (var i = 0; i < count; i++) frames[i] = sheet.Frame(first + i);
        return Add(frames, fps, loop);
    }

    /// <summary>The number of frames in <paramref name="clip"/>.</summary>
    public int FrameCount(SpriteClip clip) => Get(clip).Frames.Length;

    /// <summary>The length of one pass through <paramref name="clip"/>, in seconds.</summary>
    public float Duration(SpriteClip clip) => Get(clip).Duration;

    /// <summary>The source rectangle of frame <paramref name="index"/> of <paramref name="clip"/>.</summary>
    public Rect Frame(SpriteClip clip, int index) => Get(clip).Frames[index];

    internal bool TryGet(SpriteClip clip, out Clip data)
    {
        if (clip.Id > 0 && clip.Id <= _clips.Count)
        {
            data = _clips[clip.Id - 1];
            return true;
        }
        data = null!;
        return false;
    }

    private Clip Get(SpriteClip clip) =>
        TryGet(clip, out var data) ? data : throw new ArgumentException($"Invalid sprite clip {clip.Id}.", nameof(clip));
}

/// <summary>
/// Plays a <see cref="SpriteClip"/> on the entity's <see cref="Sprite"/>: each frame the engine advances
/// <see cref="Time"/> and sets <see cref="Sprite.Source"/>. Presentation only; it runs at the end of
/// <see cref="Phase.Update"/> on scaled time, so it pauses with the game.
/// </summary>
/// <remarks>
/// Not saved in scenes: <see cref="SpriteClip"/>s are registered in code at runtime, so their ids mean nothing in
/// another run. Add the animator after spawning a prefab.
/// </remarks>
[Yeti.Scenes.Transient]
public struct SpriteAnimator : IComponent
{
    /// <summary>The clip playing.</summary>
    public SpriteClip Clip;

    /// <summary>Seconds into the clip.</summary>
    public float Time;

    /// <summary>Playback rate: 1 is normal, 2 twice as fast, negative plays backwards.</summary>
    public float Speed;

    /// <summary>Whether <see cref="Time"/> advances. A non-looping clip stops itself at its end.</summary>
    public bool Playing;

    /// <summary>The frame index shown, written by the engine.</summary>
    public int Frame;

    /// <summary>Set by the engine when a non-looping clip reaches its end and stops. Cleared by <see cref="Play"/>.</summary>
    public bool Finished;

    /// <summary>Creates an animator playing <paramref name="clip"/> from the start at normal speed.</summary>
    public SpriteAnimator(SpriteClip clip)
    {
        Clip = clip;
        Speed = 1f;
        Playing = true;
    }

    /// <summary>
    /// Switches to <paramref name="clip"/> and plays it from the start. If it is already the current clip, it keeps
    /// going (so calling this every frame is fine) unless <paramref name="restart"/> is set.
    /// </summary>
    public void Play(SpriteClip clip, bool restart = false)
    {
        if (clip != Clip || restart)
        {
            Clip = clip;
            Time = 0f;
            Frame = 0;
        }
        Playing = true;
        Finished = false;
    }
}

/// <summary>Advances <see cref="SpriteAnimator"/>s and writes the frame into <see cref="Sprite.Source"/>.</summary>
internal sealed class SpriteAnimationSystem(SpriteAnimations animations) : QuerySystem<SpriteAnimator, Sprite>
{
    protected override void OnUpdate()
    {
        var dt = Delta;
        foreach (var chunk in Query.Chunks)
        {
            var animators = chunk.Span1;
            var sprites = chunk.Span2;
            for (var i = 0; i < animators.Length; i++)
            {
                ref var a = ref animators[i];
                if (!animations.TryGet(a.Clip, out var clip)) continue;
                var duration = clip.Duration;
                if (a.Playing)
                {
                    a.Time += dt * a.Speed;
                    if (clip.Loop)
                    {
                        a.Time %= duration;
                        if (a.Time < 0) a.Time += duration;
                    }
                    else if (a.Time >= duration || a.Time <= 0 && a.Speed < 0)
                    {
                        a.Time = Math.Clamp(a.Time, 0f, duration);
                        a.Playing = false;
                        a.Finished = true;
                    }
                }
                a.Frame = Math.Clamp((int)(a.Time * clip.Fps), 0, clip.Frames.Length - 1);
                sprites[i].Source = clip.Frames[a.Frame];
            }
        }
    }
}
