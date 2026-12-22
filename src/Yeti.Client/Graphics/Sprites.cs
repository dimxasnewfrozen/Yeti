using System.Numerics;
using Yeti.Animation;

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

/// <summary>
/// A handle to an animation clip registered with <see cref="SpriteAnimations"/>. <c>default</c> is no clip.
/// </summary>
/// <remarks>
/// <para>Ids are process-wide. A named clip's id comes from its name (<see cref="Named"/>), so scenes save the name
/// (<see cref="SpriteClipConverter"/>) and a scene loaded before the clip is registered resolves once it is. An unnamed
/// clip saves as no clip.</para>
/// <para>The name table is process-wide and only grows: every distinct name passed to <see cref="Named"/> (in code or
/// read from a scene) keeps an entry for the life of the process, whether or not a clip with that name is ever
/// registered. It is capped at <see cref="MaxNames"/> so scenes with endless distinct names can't grow it without
/// bound.</para>
/// </remarks>
[Yeti.Scenes.SceneValueConverter(typeof(SpriteClipConverter))]
public readonly record struct SpriteClip
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Ids = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> Names = new();
    private static int _lastId;

    internal SpriteClip(int id) => Id = id;

    /// <summary>The clip's id: positive, 0 means none. Valid for this process only; save <see cref="Name"/> instead.</summary>
    public int Id { get; }

    /// <summary>True if the handle names a clip (registered yet or not).</summary>
    public bool IsValid => Id > 0;

    /// <summary>The clip's name, or null for an unnamed clip (and for <c>default</c>).</summary>
    public string? Name => Names.GetValueOrDefault(Id);

    /// <summary>
    /// The handle of the clip named <paramref name="name"/>: the same handle every time in this process, whether or not
    /// a clip with that name is registered yet (<see cref="SpriteAnimations.Add(string, ReadOnlySpan{Rect}, float, bool)"/>).
    /// </summary>
    /// <exception cref="ArgumentException">The name is null or empty.</exception>
    /// <exception cref="InvalidOperationException">The name is new and <see cref="MaxNames"/> names exist already.</exception>
    public static SpriteClip Named(string name) => NamedWithin(name, MaxNames);

    /// <summary>
    /// The most distinct clip names a process keeps (see the remarks); a new name past it throws. Process-wide.
    /// Defaults to 65,536.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Set below 1.</exception>
    public static int MaxNames
    {
        get => Volatile.Read(ref _maxNames);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Volatile.Write(ref _maxNames, value);
        }
    }

    private static int _maxNames = 65536;

    /// <summary>The number of distinct names in the table.</summary>
    public static int NameCount => Ids.Count;

    internal static SpriteClip NamedWithin(string name, int maxNames)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (Ids.TryGetValue(name, out var known)) return new SpriteClip(known);
        lock (Ids)
        {
            if (Ids.TryGetValue(name, out known)) return new SpriteClip(known);
            if (Ids.Count >= maxNames)
                throw new InvalidOperationException($"Sprite clip name '{name}' would be name {Ids.Count + 1}, past SpriteClip.MaxNames ({maxNames}); the process-wide name table doesn't shrink.");
            var id = NextId();
            Names[id] = name;
            Ids[name] = id;
            return new SpriteClip(id);
        }
    }

    /// <summary>A fresh id for an unnamed clip.</summary>
    internal static SpriteClip Unnamed() => new(NextId());

    private static int NextId() => Interlocked.Increment(ref _lastId);
}

/// <summary>Saves a <see cref="SpriteClip"/> in scenes as its name (null for no clip or an unnamed one).</summary>
public sealed class SpriteClipConverter : Yeti.Scenes.SceneValueConverter<SpriteClip>
{
    /// <inheritdoc />
    public override void Write(System.Text.Json.Utf8JsonWriter writer, SpriteClip value)
    {
        if (value.Name is { } name) writer.WriteStringValue(name);
        else writer.WriteNullValue();
    }

    /// <inheritdoc />
    public override SpriteClip Read(System.Text.Json.JsonElement json) =>
        json.ValueKind == System.Text.Json.JsonValueKind.String && json.GetString() is { Length: > 0 } name ? SpriteClip.Named(name) : default;
}

/// <summary>
/// The registry of sprite animation clips: a list of source rectangles played at a fixed rate. A resource added by
/// <see cref="Client.ClientPlugin"/>. Register clips once (e.g. at startup) and keep the handles; give them names
/// (<see cref="Add(string, ReadOnlySpan{Rect}, float, bool)"/>) so animators in scenes can refer to them.
/// </summary>
/// <remarks>
/// <b>Frame events.</b> <see cref="AddEvent"/> names a frame of a clip (a footstep on a run cycle's contact frames);
/// each time a <see cref="SpriteAnimator"/> reaches that frame the event fires into <see cref="Events"/> and to the
/// entity's scripts (<c>IScriptHandler&lt;SpriteFrameEvent&gt;</c>).
/// </remarks>
public sealed class SpriteAnimations
{
    /// <summary>A sprite sheet's named animation.</summary>
    internal sealed class Clip(Rect[] frames, float fps, bool loop)
    {
        public readonly Rect[] Frames = frames;
        public readonly float Fps = fps;
        public readonly bool Loop = loop;
        public float Duration => Frames.Length / Fps;

        // Resolved frame events (frame indices as floats, sorted, and their start times in seconds), rebuilt when the
        // event list changes. Events are collected in seconds, the unit the animator's stored time is kept in.
        public int EventVersion = -1;
        public float[] EventFrames = [];
        public float[] EventTimes = [];
        public string[] EventNames = [];
    }

    private readonly Dictionary<int, Clip> _clips = new();
    private readonly Dictionary<int, List<(int Frame, string Name)>> _eventDefs = new();
    private readonly List<int> _hits = [];
    private SpriteFrameEvent[] _events = new SpriteFrameEvent[16];
    private int _eventCount, _eventsVersion, _maxEvents = 64;

    /// <summary>
    /// The frame events fired by the last sprite animation update, at the end of <see cref="Phase.Update"/>: read them
    /// in PostUpdate or later. The buffer is reused each frame. Scripts on the entity receive each one too
    /// (<c>IScriptHandler&lt;SpriteFrameEvent&gt;</c>).
    /// </summary>
    /// <remarks>
    /// An event fires when playback reaches the start of its frame, by the same rules as skeletal events
    /// (<see cref="Animators.Events"/>): once per crossing; a clip played from its start fires frame 0's events on its
    /// first update; each wrap of a looping clip fires frame 0 again; fast playback fires every frame it passes (up to
    /// <see cref="MaxEventsPerAnimator"/>); setting <see cref="SpriteAnimator.Time"/> or switching clips fires nothing
    /// for the jump. Backwards playback fires a frame's events as it passes the frame's start going back.
    /// </remarks>
    public ReadOnlySpan<SpriteFrameEvent> Events => _events.AsSpan(0, _eventCount);

    /// <summary>The most events one animator fires in one update (very fast playback). Defaults to 64.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 1.</exception>
    public int MaxEventsPerAnimator
    {
        get => _maxEvents;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxEvents = value;
        }
    }

    /// <summary>
    /// Fires an event named <paramref name="name"/> whenever an animator playing <paramref name="clip"/> reaches frame
    /// <paramref name="frame"/> (0-based). The clip need not be registered yet, and its events survive registering it
    /// again; events past its last frame never fire.
    /// </summary>
    /// <exception cref="ArgumentException">The clip is invalid or the name is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frame"/> is negative.</exception>
    public void AddEvent(SpriteClip clip, int frame, string name)
    {
        if (!clip.IsValid) throw new ArgumentException("Invalid sprite clip.", nameof(clip));
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_eventDefs.TryGetValue(clip.Id, out var list)) _eventDefs[clip.Id] = list = [];
        list.Add((frame, name));
        _eventsVersion++;
    }

    /// <summary>Removes <paramref name="clip"/>'s events, or only those named <paramref name="name"/>. Returns how many.</summary>
    public int RemoveEvents(SpriteClip clip, string? name = null)
    {
        if (!_eventDefs.TryGetValue(clip.Id, out var list)) return 0;
        var removed = list.RemoveAll(e => name == null || string.Equals(e.Name, name, StringComparison.Ordinal));
        if (removed > 0) _eventsVersion++;
        return removed;
    }

    /// <summary>Starts a frame's events (called by the system before advancing animators).</summary>
    internal void BeginEvents() => _eventCount = 0;

    /// <summary>
    /// Collects the events <paramref name="entity"/>'s animator crossed moving from the stored time
    /// <paramref name="start"/> to the stored time <paramref name="end"/> (seconds), having tried to move by
    /// <paramref name="delta"/>.
    /// </summary>
    internal void CollectEvents(Entity entity, SpriteClip id, Clip clip, float start, float end, float delta)
    {
        if (clip.EventVersion != _eventsVersion)
        {
            clip.EventVersion = _eventsVersion;
            var count = 0;
            var defs = _eventDefs.GetValueOrDefault(id.Id);
            if (defs != null)
                foreach (var (f, _) in defs)
                    if (f < clip.Frames.Length) count++;
            clip.EventFrames = new float[count];
            clip.EventNames = new string[count];
            var n = 0;
            if (defs != null)
                foreach (var (f, name) in defs)
                    if (f < clip.Frames.Length)
                    {
                        clip.EventFrames[n] = f;
                        clip.EventNames[n++] = name;
                    }
            EventTiming.Sort(clip.EventFrames, clip.EventNames);
            clip.EventTimes = new float[count];
            for (var i = 0; i < count; i++) clip.EventTimes[i] = clip.EventFrames[i] / clip.Fps; // a frame's start
        }
        if (clip.EventFrames.Length == 0) return;
        _hits.Clear();
        // In seconds, between the stored times, so this step's end is exactly the next step's start.
        EventTiming.Collect(clip.EventTimes, start, end, delta, clip.Duration, clip.Loop, _maxEvents, _hits);
        if (_hits.Count == 0) return;
        if (_eventCount + _hits.Count > _events.Length) Array.Resize(ref _events, Math.Max(_events.Length * 2, _eventCount + _hits.Count));
        foreach (var hit in _hits)
            _events[_eventCount++] = new SpriteFrameEvent(entity, id, (int)clip.EventFrames[hit], clip.EventNames[hit]);
    }

    /// <summary>Hands this frame's events to the entities' scripts.</summary>
    internal void RaiseEvents(Scripting.ScriptRunner? runner)
    {
        if (_eventCount == 0 || runner is not { Running: true } || runner.EntityCount == 0) return;
        for (var i = 0; i < _eventCount; i++)
            if (_events[i].Entity.IsAlive) runner.Raise(_events[i].Entity, in _events[i]);
    }

    /// <summary>The number of registered clips.</summary>
    public int Count => _clips.Count;

    /// <summary>Registers an unnamed clip that shows <paramref name="frames"/> in order at <paramref name="fps"/> frames per second. Scenes save it as no clip.</summary>
    /// <exception cref="ArgumentException">There are no frames.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fps"/> is not positive.</exception>
    public SpriteClip Add(ReadOnlySpan<Rect> frames, float fps, bool loop = true) => Register(SpriteClip.Unnamed(), frames, fps, loop);

    /// <summary>
    /// Registers the clip named <paramref name="name"/> (<see cref="SpriteClip.Named"/>): <paramref name="frames"/> in
    /// order at <paramref name="fps"/> frames per second. Registering a name again replaces its clip, and animators
    /// playing it switch to the new frames.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty, or there are no frames.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fps"/> is not positive.</exception>
    public SpriteClip Add(string name, ReadOnlySpan<Rect> frames, float fps, bool loop = true) => Register(SpriteClip.Named(name), frames, fps, loop);

    /// <summary>Registers an unnamed clip of <paramref name="count"/> consecutive frames of <paramref name="sheet"/>, starting at <paramref name="first"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The range is outside the sheet, or <paramref name="fps"/> is not positive.</exception>
    public SpriteClip Add(SpriteSheet sheet, int first, int count, float fps, bool loop = true) => Add(SheetFrames(sheet, first, count), fps, loop);

    /// <summary>Registers the clip named <paramref name="name"/>: <paramref name="count"/> consecutive frames of <paramref name="sheet"/> from <paramref name="first"/>.</summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The range is outside the sheet, or <paramref name="fps"/> is not positive.</exception>
    public SpriteClip Add(string name, SpriteSheet sheet, int first, int count, float fps, bool loop = true) =>
        Add(name, SheetFrames(sheet, first, count), fps, loop);

    /// <summary>Whether <paramref name="clip"/> is registered here (a named handle may be made before its clip is).</summary>
    public bool Contains(SpriteClip clip) => _clips.ContainsKey(clip.Id);

    private static Rect[] SheetFrames(SpriteSheet sheet, int first, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var frames = new Rect[count];
        for (var i = 0; i < count; i++) frames[i] = sheet.Frame(first + i);
        return frames;
    }

    private SpriteClip Register(SpriteClip clip, ReadOnlySpan<Rect> frames, float fps, bool loop)
    {
        if (frames.IsEmpty) throw new ArgumentException("A clip needs at least one frame.", nameof(frames));
        if (!(fps > 0) || float.IsInfinity(fps)) throw new ArgumentOutOfRangeException(nameof(fps), fps, "Frames per second must be positive.");
        _clips[clip.Id] = new Clip(frames.ToArray(), fps, loop);
        return clip;
    }

    /// <summary>The number of frames in <paramref name="clip"/>.</summary>
    public int FrameCount(SpriteClip clip) => Get(clip).Frames.Length;

    /// <summary>The length of one pass through <paramref name="clip"/>, in seconds.</summary>
    public float Duration(SpriteClip clip) => Get(clip).Duration;

    /// <summary>The source rectangle of frame <paramref name="index"/> of <paramref name="clip"/>.</summary>
    public Rect Frame(SpriteClip clip, int index) => Get(clip).Frames[index];

    internal bool TryGet(SpriteClip clip, out Clip data) => _clips.TryGetValue(clip.Id, out data!);

    private Clip Get(SpriteClip clip) =>
        TryGet(clip, out var data) ? data : throw new ArgumentException($"Invalid sprite clip {clip.Id}.", nameof(clip));
}

/// <summary>
/// Plays a <see cref="SpriteClip"/> on the entity's <see cref="Sprite"/>: each frame the engine advances
/// <see cref="Time"/> and sets <see cref="Sprite.Source"/>. Presentation only; it runs at the end of
/// <see cref="Phase.Update"/> on scaled time, so it pauses with the game.
/// </summary>
/// <remarks>
/// Saved in scenes with its clip's name (<see cref="SpriteClipConverter"/>); the clip itself is registered in code
/// (<see cref="SpriteAnimations.Add(string, ReadOnlySpan{Rect}, float, bool)"/>), before or after the scene loads. An
/// unnamed clip saves as no clip. <see cref="Frame"/> and <see cref="Finished"/> are runtime state and aren't saved.
/// </remarks>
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
    [Yeti.Scenes.Transient]
    public int Frame;

    /// <summary>Set by the engine when a non-looping clip reaches its end and stops. Cleared by <see cref="Play"/>.</summary>
    [Yeti.Scenes.Transient]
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
    private Scripting.ScriptRunner? _scripts;

    protected override void OnAttach() => App.Resources.TryGet(out _scripts);

    protected override void OnUpdate()
    {
        var dt = Delta;
        animations.BeginEvents();
        foreach (var chunk in Query.Chunks)
        {
            var animators = chunk.Span1;
            var sprites = chunk.Span2;
            for (var i = 0; i < animators.Length; i++)
            {
                ref var a = ref animators[i];
                if (!animations.TryGet(a.Clip, out var clip)) continue;
                var start = a.Time;
                var delta = a.Playing ? dt * a.Speed : 0f;
                Advance(ref a, clip.Duration, clip.Loop, dt);
                if (delta != 0) animations.CollectEvents(chunk.Entities[i], a.Clip, clip, start, a.Time, delta);
                a.Frame = Math.Clamp((int)(a.Time * clip.Fps), 0, clip.Frames.Length - 1);
                sprites[i].Source = clip.Frames[a.Frame];
            }
        }
        animations.RaiseEvents(_scripts);
    }

    /// <summary>
    /// Advances <paramref name="a"/>'s time by <paramref name="dt"/> × speed while it plays: a looping clip wraps (both
    /// directions), a one-shot clip clamps to its ends, stops and sets <see cref="SpriteAnimator.Finished"/>.
    /// </summary>
    internal static void Advance(ref SpriteAnimator a, float duration, bool loop, float dt)
    {
        if (!a.Playing) return;
        a.Time += dt * a.Speed;
        if (loop)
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
}

/// <summary>
/// A named sprite frame event fired this frame (see <see cref="SpriteAnimations.AddEvent"/>). Read them from
/// <see cref="SpriteAnimations.Events"/>, or handle them in a script with <c>IScriptHandler&lt;SpriteFrameEvent&gt;</c>.
/// </summary>
public readonly struct SpriteFrameEvent
{
    /// <summary>Creates an event.</summary>
    public SpriteFrameEvent(Entity entity, SpriteClip clip, int frame, string name)
    {
        Entity = entity;
        Clip = clip;
        Frame = frame;
        Name = name;
    }

    /// <summary>The entity whose <see cref="SpriteAnimator"/> reached the frame.</summary>
    public Entity Entity { get; }

    /// <summary>The clip playing.</summary>
    public SpriteClip Clip { get; }

    /// <summary>The frame reached (0-based).</summary>
    public int Frame { get; }

    /// <summary>The event's name.</summary>
    public string Name { get; }

    /// <inheritdoc />
    public override string ToString() => $"SpriteFrameEvent({Name} @ frame {Frame}, {Entity})";
}
