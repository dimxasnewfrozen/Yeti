using System.Numerics;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.UI;

namespace Yeti.Dialogue;

/// <summary>How <see cref="SpeechBubbles"/> look and how long they stay. Every value has a documented default.</summary>
public sealed class SpeechBubbleStyle
{
    /// <summary>The bubbles' canvas <see cref="UiCanvas.SortOrder"/>. Defaults to 10 (over nameplates, under the dialogue box).</summary>
    public int CanvasOrder { get; set; } = 10;

    /// <summary>Where a bubble sits relative to its speaker entity, in world units. Defaults to 2.2 m up.</summary>
    public Vector3 Offset { get; set; } = new(0, 2.2f, 0);

    /// <summary>The widest a bubble gets before its text wraps, in layout units. Defaults to 280.</summary>
    [Range(1), Step(1)]
    public float MaxWidth { get; set; } = 280;

    /// <summary>Inner padding. Defaults to 10.</summary>
    public float Padding { get; set; } = 10;

    /// <summary>The bubble's color. Defaults to off-white.</summary>
    public Color Background { get; set; } = new(245, 245, 240, 235);

    /// <summary>The text color. Defaults to near-black.</summary>
    public Color TextColor { get; set; } = new(25, 25, 30);

    /// <summary>The text size. Defaults to 18.</summary>
    [Range(1), Step(1)]
    public float TextSize { get; set; } = 18;

    /// <summary>The font; default is the built-in font.</summary>
    public Font Font { get; set; }

    /// <summary>How long a bubble stays: at least this many seconds. Defaults to 1.5.</summary>
    [Header("Time"), Range(0), Unit(FieldUnit.Seconds)]
    public float MinSeconds { get; set; } = 1.5f;

    /// <summary>How long a bubble stays: this many seconds per visible character. Defaults to 0.06.</summary>
    [Range(0), Unit(FieldUnit.Seconds), Step(0.01)]
    public float SecondsPerCharacter { get; set; } = 0.06f;

    /// <summary>Full size at this camera distance, as <see cref="UiWorldAnchor.ReferenceDistance"/>. Defaults to 12.</summary>
    [Header("Distance"), Range(0.01), Unit(FieldUnit.Meters)]
    public float ReferenceDistance { get; set; } = 12;

    /// <summary>The smallest scale with distance. Defaults to 0.5.</summary>
    public float MinScale { get; set; } = 0.5f;

    /// <summary>The largest scale up close. Defaults to 1.1.</summary>
    public float MaxScale { get; set; } = 1.1f;

    /// <summary>Bubbles fade out from this distance... Defaults to 25.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float FadeStart { get; set; } = 25;

    /// <summary>...and are hidden past this one. Defaults to 35.</summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float FadeEnd { get; set; } = 35;

    /// <summary>Whether bubble time runs on unscaled time. Defaults to false (barks pause with the game).</summary>
    public bool UseUnscaledTime { get; set; }

    /// <summary>The seconds a text stays up: <c>max(MinSeconds, characters × SecondsPerCharacter)</c>.</summary>
    public float Duration(string text) => MathF.Max(MinSeconds, DialogueText.VisibleLength(text) * SecondsPerCharacter);
}

/// <summary>
/// World-space speech bubbles over entities, for barks and ambient chatter: rich text in a panel pinned above the
/// speaker with a <see cref="UiWorldAnchor"/>, scaled and faded with distance. A resource added by
/// <see cref="DialogueUiPlugin"/>. <see cref="Show"/> puts text over one entity; <see cref="Play"/> follows a whole
/// conversation, each line over its speaker, advancing on its own.
/// </summary>
/// <remarks>
/// One bubble per speaker: a new text replaces the old one. Bubble entities are reused, so steady chatter makes no new
/// entities. Occlusion, priorities and which NPC barks when are the game's (<see cref="UiWorldSpace.Occlusion"/> hides
/// bubbles behind walls).
/// </remarks>
public sealed class SpeechBubbles
{
    /// <summary>A bubble over a speaker, reused when it closes.</summary>
    private sealed class Bubble
    {
        public Entity Root, Label;
        public Entity Speaker;
        public float TimeLeft;
        public bool Active;
    }

    /// <summary>A session whose lines show in bubbles and advance on their own.</summary>
    private sealed class Playback
    {
        public DialogueSession Session = null!;
        public int Version = -1;
        public float TimeLeft;
    }

    private readonly World _world;
    private readonly Resources _resources;
    private readonly List<Bubble> _bubbles = [];
    private readonly List<Playback> _playing = [];
    private Entity _canvas;

    internal SpeechBubbles(World world, Resources resources, SpeechBubbleStyle? style)
    {
        _world = world;
        _resources = resources;
        Style = style ?? new SpeechBubbleStyle();
    }

    /// <summary>The look and timing.</summary>
    public SpeechBubbleStyle Style { get; }

    /// <summary>How many bubbles are showing.</summary>
    public int ActiveCount
    {
        get
        {
            var n = 0;
            foreach (var b in _bubbles) if (b.Active) n++;
            return n;
        }
    }

    /// <summary>How many conversations <see cref="Play"/> is following.</summary>
    public int PlayingCount => _playing.Count;

    /// <summary>
    /// Shows <paramref name="text"/> (rich text) over <paramref name="speaker"/> for <paramref name="seconds"/> (0: the
    /// style's <see cref="SpeechBubbleStyle.Duration"/>), replacing its current bubble. Returns the bubble's root entity.
    /// </summary>
    public Entity Show(Entity speaker, string text, float seconds = 0)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bubble = Find(speaker) ?? Free() ?? Make();
        bubble.Speaker = speaker;
        bubble.Active = true;
        bubble.TimeLeft = seconds > 0 ? seconds : Style.Duration(text);
        ref var anchor = ref bubble.Root.Get<UiWorldAnchor>();
        anchor.Target = speaker;
        bubble.Label.Get<UiText>().Text = text;
        bubble.Root.Get<UiRect>() = UiRect.BottomCenter(Vector2.Zero, Measure(text));
        bubble.Root.RemoveTag<UiHidden>();
        return bubble.Root;
    }

    /// <summary>Hides <paramref name="speaker"/>'s bubble. False if it had none.</summary>
    public bool Hide(Entity speaker)
    {
        var bubble = Find(speaker);
        if (bubble == null) return false;
        Deactivate(bubble);
        return true;
    }

    /// <summary>Hides every bubble and stops following conversations (they keep running).</summary>
    public void HideAll()
    {
        foreach (var b in _bubbles) Deactivate(b);
        _playing.Clear();
    }

    /// <summary>
    /// Plays <paramref name="session"/> as barks: each line shows over its speaker's entity (<see cref="DialogueLine.Entity"/>;
    /// lines without one are skipped) for its duration, then the session advances. Choices pick the first available
    /// option; a waiting event waits for the game. Stops following when the session ends.
    /// </summary>
    public void Play(DialogueSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        foreach (var p in _playing)
            if (p.Session == session) return;
        _playing.Add(new Playback { Session = session });
    }

    /// <summary>Ages the bubbles and drives played conversations; the plugin's system calls it in <see cref="Phase.Update"/>.</summary>
    public void Update(float delta)
    {
        foreach (var b in _bubbles)
        {
            if (!b.Active) continue;
            b.TimeLeft -= delta;
            if (b.TimeLeft <= 0 || !b.Speaker.IsAlive || !b.Root.IsAlive) Deactivate(b);
        }
        for (var i = _playing.Count - 1; i >= 0; i--)
        {
            var p = _playing[i];
            var s = p.Session;
            if (!s.IsActive)
            {
                _playing.RemoveAt(i);
                continue;
            }
            if (s.Version != p.Version)
            {
                p.Version = s.Version;
                p.TimeLeft = 0;
                if (s.State == DialogueState.Line)
                {
                    ref readonly var line = ref s.Line;
                    if (line.Entity.IsAlive)
                    {
                        Show(line.Entity, line.Text);
                        p.TimeLeft = Style.Duration(line.Text);
                    }
                }
            }
            if (s.State == DialogueState.Choices)
            {
                var choices = s.Choices;
                for (var c = 0; c < choices.Length; c++)
                    if (choices[c].IsAvailable)
                    {
                        s.Choose(c);
                        break;
                    }
                continue;
            }
            if (s.State != DialogueState.Line) continue;
            p.TimeLeft -= delta;
            if (p.TimeLeft <= 0) s.Advance();
        }
    }

    private Vector2 Measure(string text)
    {
        var size = new Vector2(Style.MaxWidth * 0.5f, Style.TextSize * 1.25f);
        if (_resources.TryGet<RichText>(out var rich))
        {
            try { size = rich.Measure(Style.Font, text, Style.TextSize, Style.MaxWidth - 2 * Style.Padding); }
            catch (InvalidOperationException) { } // no fonts (headless tests): keep the estimate
        }
        return size + new Vector2(2 * Style.Padding);
    }

    private Bubble? Find(Entity speaker)
    {
        foreach (var b in _bubbles)
            if (b.Active && b.Speaker == speaker) return b;
        return null;
    }

    private Bubble? Free()
    {
        foreach (var b in _bubbles)
            if (!b.Active && b.Root.IsAlive) return b;
        return null;
    }

    private Bubble Make()
    {
        if (!_canvas.IsAlive)
        {
            _bubbles.Clear();
            _canvas = _world.CreateEntity(new UiCanvas { SortOrder = Style.CanvasOrder });
            _canvas.AddTag<Persistent>();
        }
        var s = Style;
        var root = _world.CreateEntity(UiRect.BottomCenter(Vector2.Zero, new Vector2(s.MaxWidth, 40)), new UiPanel(s.Background),
            new UiWorldAnchor(default(Entity), s.Offset)
            {
                ReferenceDistance = s.ReferenceDistance, MinScale = s.MinScale, MaxScale = s.MaxScale, FadeStart = s.FadeStart, FadeEnd = s.FadeEnd,
            },
            new UiBlocker(false));
        var label = _world.CreateEntity(UiRect.Stretch(new Vector4(s.Padding)),
            new UiText("", s.TextSize, TextAlign.Center) { Color = s.TextColor, Font = s.Font, Markup = true, Wrap = true });
        root.AddChild(label);
        _canvas.AddChild(root);
        var bubble = new Bubble { Root = root, Label = label };
        _bubbles.Add(bubble);
        return bubble;
    }

    private static void Deactivate(Bubble b)
    {
        b.Active = false;
        b.Speaker = default;
        if (b.Root.IsAlive) b.Root.AddTag<UiHidden>();
    }
}

/// <summary>
/// Adds the client's dialogue presentation helpers: the <see cref="DialogueBox"/> and <see cref="SpeechBubbles"/>
/// resources and the system that updates them in <see cref="Phase.Update"/>. Optional: needs <see cref="DialoguePlugin"/>
/// and the client's game UI; leave it out to present dialogue your own way.
/// </summary>
/// <param name="box">The dialogue box's look; null for the project's settings (<see cref="ProjectPackages"/>), else the defaults.</param>
/// <param name="bubbles">The speech bubbles' look; null for the project's settings, else the defaults.</param>
public sealed class DialogueUiPlugin(DialogueBoxStyle? box = null, SpeechBubbleStyle? bubbles = null) : IPlugin
{
    /// <summary>Creates the plugin with the project's looks (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public DialogueUiPlugin() : this(null) { }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<DialogueBox>()) throw new InvalidOperationException("DialogueUiPlugin was already added.");
        app.Resources.Require<DialogueRunner>("DialogueUiPlugin", "Add DialoguePlugin before DialogueUiPlugin.");
        var dialogueBox = app.Resources.Insert(new DialogueBox(app.World, app.Resources, ProjectPackages.Settings(app, box, static () => new DialogueBoxStyle())));
        var speech = app.Resources.Insert(new SpeechBubbles(app.World, app.Resources, ProjectPackages.Settings(app, bubbles, static () => new SpeechBubbleStyle())));
        app.Resources.Get<DialogueRunner>().Presenter ??= dialogueBox.Show;
        app.AddSystem(Phase.Update, new DialogueUiSystem(dialogueBox, speech), SystemOrder.Default - 50);
    }

    /// <summary>Updates the dialogue box and the bubbles each frame.</summary>
    private sealed class DialogueUiSystem(DialogueBox box, SpeechBubbles bubbles) : GameSystem
    {
        protected override void OnUpdate()
        {
            box.Update((float)(box.Style.UseUnscaledTime ? App.Time.RealDelta : App.Time.Delta));
            bubbles.Update((float)(bubbles.Style.UseUnscaledTime ? App.Time.RealDelta : App.Time.Delta));
        }
    }
}
