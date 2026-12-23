using System.Numerics;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Localization;
using Yeti.Scenes;
using Yeti.UI;

namespace Yeti.Dialogue;

/// <summary>How the default <see cref="DialogueBox"/> looks and behaves. Every value has a documented default; change them before the box first shows.</summary>
public sealed class DialogueBoxStyle
{
    /// <summary>The box's canvas <see cref="UiCanvas.SortOrder"/>. Defaults to 100 (over most game UI).</summary>
    public int CanvasOrder { get; set; } = 100;

    /// <summary>The box's size in layout units (the canvas is 1280×720). Defaults to 900×200.</summary>
    [Header("Box"), Range(0), Step(1)]
    public Vector2 Size { get; set; } = new(900, 200);

    /// <summary>The gap between the box and the bottom of the screen. Defaults to 24.</summary>
    public float BottomMargin { get; set; } = 24;

    /// <summary>Inner padding. Defaults to 20.</summary>
    public float Padding { get; set; } = 20;

    /// <summary>The box's color. Defaults to a dark translucent blue-grey.</summary>
    public Color Background { get; set; } = new(14, 16, 22, 235);

    /// <summary>The font; default is the built-in font.</summary>
    public Font Font { get; set; }

    /// <summary>The speaker name's color. Defaults to a warm gold.</summary>
    public Color SpeakerColor { get; set; } = new(255, 205, 110);

    /// <summary>The speaker name's size. Defaults to 24.</summary>
    [Range(1), Step(1)]
    public float SpeakerSize { get; set; } = 24;

    /// <summary>The line's color. Defaults to off-white.</summary>
    public Color TextColor { get; set; } = Color.OffWhite;

    /// <summary>The line's size. Defaults to 26.</summary>
    [Range(1), Step(1)]
    public float TextSize { get; set; } = 26;

    /// <summary>Typewriter speed in characters per second; 0 shows lines at once. Defaults to 45.</summary>
    [Range(0, SoftMax = 200), Step(1)]
    public float CharactersPerSecond { get; set; } = 45;

    /// <summary>Whether the typewriter runs on unscaled time (keeps going while the game is paused). Defaults to true.</summary>
    public bool UseUnscaledTime { get; set; } = true;

    /// <summary>A choice button's size. Defaults to 560×44.</summary>
    [Header("Choices"), Range(0), Step(1)]
    public Vector2 ChoiceSize { get; set; } = new(560, 44);

    /// <summary>The gap between choice buttons, and between them and the box. Defaults to 8.</summary>
    [Range(0), Step(1)]
    public float ChoiceSpacing { get; set; } = 8;

    /// <summary>The choice text size. Defaults to 22.</summary>
    [Range(1), Step(1)]
    public float ChoiceTextSize { get; set; } = 22;

    /// <summary>The text color of an unavailable choice (<see cref="DialogueChoice.IsAvailable"/> false). Defaults to grey.</summary>
    public Color UnavailableColor { get; set; } = new(120, 124, 132);

    /// <summary>The choice buttons' colors. Defaults to <c>new UiButton()</c>'s dark theme.</summary>
    public UiButton ChoiceButton { get; set; } = new();

    /// <summary>
    /// An action of the game that also goes on to the next line, besides the UI's: "interact", so the button that started the
    /// conversation leads through it. Defaults to that; an action the game doesn't have, or none, does nothing.
    /// </summary>
    [Header("Input")]
    public string? AdvanceAction { get; set; } = "interact";

    /// <summary>
    /// The name shown for a line's speaker; null hides the name. Defaults to the <c>Localizer</c> string
    /// <c>speaker.&lt;speaker&gt;</c> when it exists, else the speaker as written.
    /// </summary>
    public Func<DialogueLine, Localizer?, string?> SpeakerName { get; set; } = DefaultSpeakerName;

    /// <summary>The default <see cref="SpeakerName"/>.</summary>
    public static string? DefaultSpeakerName(DialogueLine line, Localizer? localizer)
    {
        if (string.IsNullOrEmpty(line.Speaker)) return null;
        return localizer != null && localizer.TryGet("speaker." + line.Speaker, out var name) ? name : line.Speaker;
    }

    /// <summary>Whether the box closes itself when its conversation ends. Defaults to true.</summary>
    public bool CloseWhenEnded { get; set; } = true;
}

/// <summary>
/// A default dialogue box, built from ordinary UI entities: the speaker's name, the line in rich text with a
/// typewriter effect, and the choices as buttons above it. A resource added by <see cref="DialogueUiPlugin"/>; call
/// <see cref="Show"/> with a <see cref="DialogueSession"/>. A building block: games restyle it through
/// <see cref="DialogueBoxStyle"/> and its entities, or leave it out and read <see cref="DialogueRunner.Events"/>.
/// </summary>
/// <remarks>
/// <para><b>Input</b> goes through the game UI, so mouse, keys and gamepads all work: while a line shows, the box
/// itself is focused, and <c>ui.submit</c> (Enter, Space, gamepad A) or a click finishes the typewriter, then advances.
/// When choices show, the first available one takes focus; <c>ui.navigate</c> moves between them and <c>ui.submit</c>
/// or a click picks one. A session waiting on an event isn't advanced by the box: the game does that.</para>
/// <para>The entities are made the first time the box shows, on their own canvas (tagged <c>Persistent</c>). Text
/// changes allocate one string per typewriter step and per line; showing a line costs no layout allocation.</para>
/// </remarks>
public sealed class DialogueBox
{
    private readonly World _world;
    private readonly Resources _resources;
    private readonly List<Entity> _buttons = [];
    private int _version = -1;
    private string _full = "";
    private string? _lineNode;
    private float _visible;
    private int _shown = -1, _total;
    private bool _choicesVisible;
    private bool _advanceReady; // the press that started the conversation is over

    internal DialogueBox(World world, Resources resources, DialogueBoxStyle? style)
    {
        _world = world;
        _resources = resources;
        Style = style ?? new DialogueBoxStyle();
    }

    /// <summary>The look and behaviour.</summary>
    public DialogueBoxStyle Style { get; }

    /// <summary>The conversation shown, or null while closed.</summary>
    public DialogueSession? Session { get; private set; }

    /// <summary>Whether the box is showing a conversation.</summary>
    public bool IsOpen => Session != null;

    /// <summary>The box's canvas (the null entity before it first shows).</summary>
    public Entity Canvas { get; private set; }

    /// <summary>The box panel: a <see cref="UiPanel"/> and a <see cref="UiButton"/> (click to advance).</summary>
    public Entity Panel { get; private set; }

    /// <summary>The speaker name's <see cref="UiText"/>.</summary>
    public Entity SpeakerLabel { get; private set; }

    /// <summary>The line's <see cref="UiText"/>.</summary>
    public Entity TextLabel { get; private set; }

    /// <summary>The column of choice buttons (a <see cref="UiStack"/>).</summary>
    public Entity ChoiceList { get; private set; }

    /// <summary>The choice buttons in use, in order (each a <see cref="UiButton"/> with a <see cref="UiText"/>).</summary>
    public ReadOnlySpan<Entity> ChoiceButtons => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buttons)[..Math.Min(_buttons.Count, Session?.Choices.Length ?? 0)];

    /// <summary>The visible characters of the current line shown so far (the typewriter).</summary>
    public int VisibleCharacters => Math.Min((int)_visible, _total);

    /// <summary>Whether the typewriter is still revealing the line.</summary>
    public bool IsRevealing => Session != null && _visible < _total;

    /// <summary>Shows <paramref name="session"/> (replacing any shown conversation).</summary>
    public void Show(DialogueSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        EnsureEntities();
        Session = session;
        _advanceReady = false;
        _version = -1;
        _lineNode = null;
        Panel.RemoveTag<UiHidden>();
        Rebuild();
    }

    /// <summary>Hides the box (the conversation goes on; stop it with <see cref="DialogueSession.Stop"/>).</summary>
    public void Close()
    {
        Session = null;
        if (!Panel.IsAlive) return;
        Panel.AddTag<UiHidden>();
        ChoiceList.AddTag<UiHidden>();
        _choicesVisible = false;
        if (_resources.TryGet<UiFocus>(out var focus) && (focus.Focused == Panel || _buttons.Contains(focus.Focused))) focus.ClearFocus();
    }

    /// <summary>What <c>ui.submit</c> does: finishes the typewriter, else advances a line. False when there's nothing to do.</summary>
    public bool Submit()
    {
        if (Session == null) return false;
        if (IsRevealing)
        {
            _visible = _total;
            ApplyText();
            return true;
        }
        return Session.State == DialogueState.Line && (AdvanceHandler?.Invoke(Session) ?? Session.Advance());
    }

    /// <summary>Picks choice <paramref name="index"/> (once the line is fully shown). False if it can't be chosen.</summary>
    public bool Choose(int index)
    {
        if (Session == null || IsRevealing || Session.State != DialogueState.Choices) return false;
        var choices = Session.Choices;
        if ((uint)index >= (uint)choices.Length || !choices[index].IsAvailable) return false;
        return ChooseHandler?.Invoke(Session, index) ?? Session.Choose(index);
    }

    /// <summary>
    /// When set, a picked choice calls this instead of <see cref="DialogueSession.Choose"/>, with the index into
    /// <see cref="DialogueSession.Choices"/>: a client sends it to the server that runs the conversation. Return true if taken.
    /// </summary>
    public Func<DialogueSession, int, bool>? ChooseHandler { get; set; }

    /// <summary>When set, advancing a line calls this instead of <see cref="DialogueSession.Advance"/> (see <see cref="ChooseHandler"/>).</summary>
    public Func<DialogueSession, bool>? AdvanceHandler { get; set; }

    /// <summary>Advances the typewriter and handles clicks; the plugin's system calls it in <see cref="Phase.Update"/>.</summary>
    public void Update(float delta)
    {
        if (Session == null) return;
        if (!Panel.IsAlive) EnsureEntities(); // a scene load deleted them
        if (Session.Version != _version) Rebuild();
        if (Session == null) return;
        if (IsRevealing && Style.CharactersPerSecond > 0)
        {
            _visible = MathF.Min(_total, _visible + Style.CharactersPerSecond * delta);
            ApplyText();
        }
        var events = _resources.TryGet<UiEvents>(out var e) ? e : null;
        if (events != null)
        {
            if (events.WasClicked(Panel)) Submit();
            else
                for (var i = 0; i < _buttons.Count; i++)
                    if (events.WasClicked(_buttons[i]))
                    {
                        Choose(i);
                        break;
                    }
        }
        if (Session != null && !string.IsNullOrEmpty(Style.AdvanceAction) && _resources.TryGet<InputActions>(out var actions) && actions.TryGet(Style.AdvanceAction, out var action))
        {
            if (_advanceReady && action.WasPressed) Submit();
            else if (!action.IsDown) _advanceReady = true;
        }
        if (Session != null && Session.Version != _version) Rebuild();
        UpdateChoiceVisibility();
    }

    private void Rebuild()
    {
        var session = Session!;
        _version = session.Version;
        if (session.State == DialogueState.Ended)
        {
            if (Style.CloseWhenEnded) Close();
            return;
        }
        _resources.TryGet<Localizer>(out var localizer);
        ref readonly var line = ref session.Line;
        var name = line.NodeId.Length > 0 ? Style.SpeakerName?.Invoke(line, localizer) : null;
        ref var speaker = ref SpeakerLabel.Get<UiText>();
        speaker.Text = name ?? "";
        if (name == null) SpeakerLabel.AddTag<UiHidden>();
        else SpeakerLabel.RemoveTag<UiHidden>();

        _full = line.Text;
        _total = DialogueText.VisibleLength(_full);
        if (line.NodeId != _lineNode)
        {
            _lineNode = line.NodeId;
            _visible = Style.CharactersPerSecond > 0 ? 0 : _total;
        }
        _shown = -1;
        ApplyText();

        var choices = session.Choices;
        while (_buttons.Count < choices.Length) _buttons.Add(MakeButton());
        for (var i = 0; i < _buttons.Count; i++)
        {
            var button = _buttons[i];
            if (i >= choices.Length)
            {
                button.AddTag<UiHidden>();
                continue;
            }
            button.RemoveTag<UiHidden>();
            ref var text = ref button.Get<UiText>();
            text.Text = choices[i].Text;
            text.Color = choices[i].IsAvailable ? Style.TextColor : Style.UnavailableColor;
            button.Get<UiButton>().Interactable = choices[i].IsAvailable;
        }
        var height = choices.Length * (Style.ChoiceSize.Y + Style.ChoiceSpacing) - Style.ChoiceSpacing;
        ChoiceList.Get<UiRect>() = UiRect.BottomCenter(new Vector2(0, -(Style.BottomMargin + Style.Size.Y + Style.ChoiceSpacing)),
            new Vector2(Style.ChoiceSize.X, Math.Max(height, 0)));
        UpdateChoiceVisibility(force: true);
    }

    private void UpdateChoiceVisibility(bool force = false)
    {
        if (Session == null) return;
        var show = Session.State == DialogueState.Choices && !IsRevealing;
        Panel.Get<UiButton>().Interactable = !show;
        if (show == _choicesVisible && !force) return;
        _choicesVisible = show;
        _resources.TryGet<UiFocus>(out var focus);
        if (!show)
        {
            ChoiceList.AddTag<UiHidden>();
            focus?.Focus(Panel, showOutline: false);
            return;
        }
        ChoiceList.RemoveTag<UiHidden>();
        var choices = Session.Choices;
        for (var i = 0; i < choices.Length; i++)
            if (choices[i].IsAvailable)
            {
                // Keyboard and gamepad players land on the first choice; the outline shows if they were navigating.
                focus?.Focus(_buttons[i], showOutline: focus.ShowOutline);
                break;
            }
    }

    private void ApplyText()
    {
        var count = VisibleCharacters;
        if (count == _shown) return;
        _shown = count;
        // The whole line stays in the label, laid out once; the reveal only limits what draws (no string per character).
        ref var text = ref TextLabel.Get<UiText>();
        text.Text = _full;
        text.MaxVisibleCharacters = count >= _total ? null : count;
    }

    private void EnsureEntities()
    {
        if (Panel.IsAlive) return;
        _buttons.Clear();
        var s = Style;
        Canvas = _world.CreateEntity(new UiCanvas { SortOrder = s.CanvasOrder });
        Canvas.AddTag<Persistent>();
        var p = s.Padding;
        Panel = _world.CreateEntity(UiRect.BottomCenter(new Vector2(0, -s.BottomMargin), s.Size), new UiPanel(s.Background),
            new UiButton { Normal = Color.White, Hover = new Color(235, 240, 255), Pressed = new Color(215, 220, 235), Disabled = Color.White, Interactable = true });
        SpeakerLabel = _world.CreateEntity(UiRect.TopLeft(new Vector2(p, p * 0.6f), new Vector2(s.Size.X - 2 * p, s.SpeakerSize + 4)),
            new UiText("", s.SpeakerSize, TextAlign.Left) { Color = s.SpeakerColor, Font = s.Font, Markup = true });
        TextLabel = _world.CreateEntity(UiRect.Stretch(new Vector4(p, p * 0.6f + s.SpeakerSize + 10, p, p)),
            new UiText("", s.TextSize, TextAlign.TopLeft) { Color = s.TextColor, Font = s.Font, Markup = true, Wrap = true });
        ChoiceList = _world.CreateEntity(UiRect.BottomCenter(Vector2.Zero, s.ChoiceSize), new UiStack(UiAxis.Vertical, s.ChoiceSpacing));
        Panel.AddChild(SpeakerLabel);
        Panel.AddChild(TextLabel);
        Canvas.AddChild(Panel);
        Canvas.AddChild(ChoiceList);
        Panel.AddTag<UiHidden>();
        ChoiceList.AddTag<UiHidden>();
    }

    private Entity MakeButton()
    {
        var s = Style;
        var button = _world.CreateEntity(UiRect.Sized(s.ChoiceSize), s.ChoiceButton,
            new UiText("", s.ChoiceTextSize) { Color = s.TextColor, Font = s.Font, Markup = true });
        ChoiceList.AddChild(button);
        return button;
    }
}
