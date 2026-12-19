using System.Numerics;
using Yeti.Input;

namespace Yeti.UI;

/// <summary>
/// Input-capture bookkeeping shared by the pointer and render systems: the UI ORs its own capture into
/// <see cref="InputDevices"/> early in the frame and restores the previous values before the editor overlay (which
/// assigns them) runs, so both can own capture without fighting.
/// </summary>
internal sealed class UiCapture
{
    public bool BaseMouse, BaseKeyboard, BaseGamepad;
    public bool WroteMouse, WroteKeyboard, WroteGamepad;
    public bool Active;
    public bool PointerHeld; // a widget is held down by the pointer (e.g. a slider drag)

    /// <summary>Restores what the UI changed, if nobody changed it since. Called in RenderUI before the editor.</summary>
    public void Restore(InputDevices devices)
    {
        if (!Active) return;
        if (devices.MouseCapturedByUI == WroteMouse) devices.MouseCapturedByUI = BaseMouse;
        if (devices.KeyboardCapturedByUI == WroteKeyboard) devices.KeyboardCapturedByUI = BaseKeyboard;
        if (devices.GamepadCapturedByUI == WroteGamepad) devices.GamepadCapturedByUI = BaseGamepad;
        Active = false;
    }
}

/// <summary>The UI's input actions (see <see cref="UiPlugin"/>).</summary>
internal sealed record UiActions(
    InputAction Navigate, InputAction Submit, InputAction Cancel, InputAction KeyboardDelete, InputAction KeyboardShift, InputAction KeyboardDone)
{
    /// <summary>
    /// The UI's actions read gamepads through the UI's own capture (the on-screen keyboard), but not through anyone
    /// else's (<paramref name="othersCaptured"/>: the editor's).
    /// </summary>
    public void ReadCapturedGamepads(bool othersCaptured)
    {
        var on = !othersCaptured;
        Navigate.IgnoresGamepadCapture = Submit.IgnoresGamepadCapture = Cancel.IgnoresGamepadCapture = on;
        KeyboardDelete.IgnoresGamepadCapture = KeyboardShift.IgnoresGamepadCapture = KeyboardDone.IgnoresGamepadCapture = on;
    }
}

/// <summary>
/// Pointer hit test in <see cref="Phase.First"/>, right after the device backend polled, so the capture it sets
/// applies to this frame's action evaluation in <see cref="Phase.PreUpdate"/>. Uses last frame's layout.
/// </summary>
internal sealed class UiPointerSystem(UiFrame frame, UiFocus focus, UiCapture capture, InputDevices devices, UiOnScreenKeyboard keyboard, UiActions ui,
    UiLinkHits? links = null) : GameSystem
{
    protected override void OnUpdate()
    {
        // Normally the render system restored last frame's capture; a frame without RenderUI (headless, a test) does it here.
        capture.Restore(devices);
        capture.BaseMouse = devices.MouseCapturedByUI;
        capture.BaseKeyboard = devices.KeyboardCapturedByUI;
        capture.BaseGamepad = devices.GamepadCapturedByUI;
        ui.ReadCapturedGamepads(capture.BaseGamepad); // before this frame's actions are evaluated

        var hovered = default(Entity);
        var over = false;
        if (links != null) links.Hovered = -1;
        if (!capture.BaseMouse)
        {
            var p = devices.Mouse.Position;
            var nodes = frame.Nodes;
            var top = -1;
            if (keyboard.IsOpen && keyboard.Area.Contains(p)) over = true; // the on-screen keyboard is on top of everything
            else for (var i = nodes.Length - 1; i >= 0; i--)
            {
                ref readonly var n = ref nodes[i];
                if (!n.Entity.IsAlive || !(n.Blocks || n.Widget != UiWidget.None) || !n.Hit(p)) continue;
                over = n.Blocks;
                hovered = SelectableSelfOrAncestor(i);
                top = i;
                break;
            }
            // Links in text drawn above the topmost hit element (text is drawn after its parent panel or button).
            if (links != null && !(keyboard.IsOpen && keyboard.Area.Contains(p)))
            {
                var k = links.HitTest(p, top);
                if (k >= 0)
                {
                    links.Hovered = k;
                    over = true;
                }
            }
        }
        focus.Hovered = hovered;
        focus.IsPointerOverUi = over;

        capture.WroteMouse = capture.BaseMouse || over || capture.PointerHeld;
        capture.WroteKeyboard = capture.BaseKeyboard || focus.IsEditing;
        capture.WroteGamepad = capture.BaseGamepad || keyboard.IsOpen && focus.IsEditing;
        devices.MouseCapturedByUI = capture.WroteMouse;
        devices.KeyboardCapturedByUI = capture.WroteKeyboard;
        devices.GamepadCapturedByUI = capture.WroteGamepad;
        capture.Active = true;
    }

    /// <summary>The enabled widget at node <paramref name="index"/> or its nearest widget ancestor (a label inside a button hits the button).</summary>
    private Entity SelectableSelfOrAncestor(int index)
    {
        var nodes = frame.Nodes;
        if (nodes[index].Selectable) return nodes[index].Entity;
        for (var e = nodes[index].Entity.Parent; e.IsAlive; e = e.Parent)
        {
            var i = frame.IndexOf(e);
            if (i < 0) break;
            if (nodes[i].Widget != UiWidget.None) return nodes[i].Selectable ? e : default;
        }
        return default;
    }
}

/// <summary>
/// Clicks, drags, focus navigation and text editing in <see cref="Phase.PreUpdate"/>, after the input actions are
/// evaluated; fills <see cref="UiEvents"/> and every widget's <see cref="UiInteractable"/>.
/// </summary>
internal sealed class UiInteractionSystem(
    UiFrame frame, UiFocus focus, UiEvents events, UiCapture capture, InputDevices devices,
    UiActions ui, UiOnScreenKeyboard keyboard, UiSlotGrids? grids = null, UiLinkHits? links = null,
    UiTooltipState? tooltip = null, UiTheme? theme = null) : GameSystem
{
    private readonly UiSlotGrids _grids = grids ?? new UiSlotGrids();
    private Entity _linkEntity;
    private int _linkStart = -1;
    private long _frames;

    private readonly InputAction _navigate = ui.Navigate;
    private readonly InputAction _submit = ui.Submit;
    private readonly InputAction _cancel = ui.Cancel;

    private Entity _pressed;
    private Vector2 _lastNav;
    private float _navTimer;
    private Key _repeatKey;
    private float _repeatTimer;
    private bool _gamepadUsed; // a gamepad button or the left stick was used this frame
    private bool _pendingKey;  // a key of the on-screen keyboard was clicked this frame

    protected override void OnUpdate()
    {
        events.Clear();
        _grids.BeginFrame();
        if (++_frames % 120 == 0) _grids.Prune();
        var dt = (float)App.Time.RealDelta;
        var nodes = frame.Nodes;

        // Drop focus on elements that vanished, got hidden or disabled.
        if (focus.Focused != default)
        {
            var fi = frame.IndexOf(focus.Focused);
            if (fi < 0 || !nodes[fi].Selectable) focus.ClearFocus();
        }
        if (!_pressed.IsAlive || frame.IndexOf(_pressed) < 0) _pressed = default;
        _pendingKey = false;

        Pointer(nodes);

        // While the editor (ImGui) owns the keyboard, a focused game text field keeps its edit state but takes no keys,
        // so typing in an editor field doesn't also type into the game.
        if (focus.IsEditing)
        {
            if (keyboard.IsOpen) OnScreenKeys(dt);
            if (focus.IsEditing && !capture.BaseKeyboard) EditText(dt);
        }
        else Navigate(nodes, dt);
        if (!focus.IsEditing && keyboard.IsOpen) keyboard.Close(); // it types only while a field is being edited

        capture.PointerHeld = _pressed.IsAlive || _grids.IsDragging && !_grids.DragFromGamepad;
        if (tooltip != null) UpdateTooltip(nodes, dt);

        // Publish states.
        foreach (ref readonly var n in nodes)
        {
            if (n.Widget == UiWidget.None || !n.Entity.IsAlive || !n.Entity.Has<UiInteractable>()) continue;
            ref var s = ref n.Entity.Get<UiInteractable>();
            s.Hovered = n.Entity == focus.Hovered;
            s.Pressed = n.Entity == _pressed;
            s.Focused = n.Entity == focus.Focused;
            s.Disabled = n.Disabled;
        }
    }

    private void Pointer(ReadOnlySpan<UiNode> nodes)
    {
        if (capture.BaseMouse)
        {
            _pressed = default;
            _linkStart = -1;
            return;
        }
        var mouse = devices.Mouse;
        if (mouse.Delta != Vector2.Zero) focus.ShowOutline = false;
        Links();
        _grids.Pointer(frame, focus.Hovered, mouse.Position, devices.WasMousePressed(MouseButton.Left), devices.IsMouseDown(MouseButton.Left),
            devices.WasMouseReleased(MouseButton.Left), devices.WasMousePressed(MouseButton.Right), focus);

        if (devices.WasMousePressed(MouseButton.Left) && keyboard.HitTest(mouse.Position, out var row, out var column))
        {
            // A click or tap on the on-screen keyboard presses that key and keeps the field focused.
            keyboard.Select(row, column);
            _pendingKey = true;
        }
        else if (devices.WasMousePressed(MouseButton.Left))
        {
            var hit = focus.Hovered;
            if (hit.IsAlive)
            {
                _pressed = hit;
                var editing = focus.IsEditing && focus.Focused == hit;
                focus.Focused = hit;
                focus.ShowOutline = false;
                if (hit.Has<UiTextField>())
                {
                    if (!editing) focus.Caret = hit.Get<UiTextField>().Text?.Length ?? 0;
                    focus.IsEditing = true;
                    if (keyboard.Mode == OnScreenKeyboardMode.Always) keyboard.Open();
                }
                else focus.IsEditing = false;
            }
            else if (focus.IsPointerOverUi || focus.Focused.IsAlive)
            {
                focus.ClearFocus();
            }
        }

        if (_pressed.IsAlive && _pressed.Has<UiSlider>() && devices.IsMouseDown(MouseButton.Left))
        {
            var i = frame.IndexOf(_pressed);
            if (i >= 0) DragSlider(in nodes[i], mouse.Position);
        }

        if (_pressed.IsAlive && !devices.IsMouseDown(MouseButton.Left))
        {
            if (_pressed == focus.Hovered) Activate(_pressed, fromPointer: true);
            _pressed = default;
        }
    }

    /// <summary>A link is clicked when the pointer is pressed and released on it.</summary>
    private void Links()
    {
        if (links == null) return;
        if (devices.WasMousePressed(MouseButton.Left))
        {
            _linkStart = -1;
            if (links.TryGetHovered(out var hit))
            {
                _linkEntity = hit.Entity;
                _linkStart = hit.Start;
            }
        }
        if (devices.WasMouseReleased(MouseButton.Left) && _linkStart >= 0)
        {
            if (links.TryGetHovered(out var hit) && hit.Entity == _linkEntity && hit.Start == _linkStart && hit.Source != null)
                events.AddLinkClicked(hit.Entity, hit.Source.Substring(hit.Start, hit.Length));
            _linkStart = -1;
        }
    }

    private void DragSlider(in UiNode node, Vector2 pointer)
    {
        ref var s = ref node.Entity.Get<UiSlider>();
        var t = s.Axis == UiAxis.Vertical
            ? (pointer.Y - node.Rect.Y) / MathF.Max(1, node.Rect.Height)
            : (pointer.X - node.Rect.X) / MathF.Max(1, node.Rect.Width);
        SetSlider(node.Entity, ref s, s.Min + Math.Clamp(t, 0f, 1f) * (s.Max - s.Min));
    }

    private void SetSlider(Entity e, ref UiSlider s, float value)
    {
        var lo = MathF.Min(s.Min, s.Max);
        var hi = MathF.Max(s.Min, s.Max);
        if (s.Step > 0) value = s.Min + MathF.Round((value - s.Min) / s.Step) * s.Step;
        value = Math.Clamp(value, lo, hi);
        if (value == s.Value) return;
        s.Value = value;
        events.AddChanged(e, value);
    }

    private void Activate(Entity e, bool fromPointer)
    {
        if (!fromPointer && e.Has<UiSlotGrid>()) _grids.Submit(e);
        if (e.Has<UiButton>()) events.AddClicked(e);
        if (e.Has<UiToggle>())
        {
            ref var t = ref e.Get<UiToggle>();
            t.Value = !t.Value;
            events.AddChanged(e, t.Value ? 1f : 0f);
        }
        if (!fromPointer && e.Has<UiTextField>())
        {
            focus.IsEditing = true;
            focus.Caret = e.Get<UiTextField>().Text?.Length ?? 0;
            if (keyboard.Mode == OnScreenKeyboardMode.Always || keyboard.Mode == OnScreenKeyboardMode.Gamepad && _gamepadUsed)
                keyboard.Open();
        }
    }

    /// <summary>
    /// The navigation direction this frame (a unit axis vector or zero): the action plus the d-pad, read directly (Core
    /// has no four-button Vector2 binding yet). Sets <see cref="_gamepadUsed"/>. While the on-screen keyboard is open the
    /// action still reads gamepads (<see cref="InputAction.IgnoresGamepadCapture"/>) and its keys are captured by the
    /// field being edited.
    /// </summary>
    private Vector2 Direction()
    {
        var v = _navigate.Vector;
        _gamepadUsed = false;
        if (!capture.BaseGamepad)
        {
            for (var pad = 0; pad < devices.GamepadCount; pad++)
            {
                if (!devices.IsGamepadConnected(pad)) continue;
                if (devices.IsGamepadButtonDown(pad, GamepadButton.LeftFaceLeft)) v.X -= 1;
                if (devices.IsGamepadButtonDown(pad, GamepadButton.LeftFaceRight)) v.X += 1;
                if (devices.IsGamepadButtonDown(pad, GamepadButton.LeftFaceUp)) v.Y -= 1;
                if (devices.IsGamepadButtonDown(pad, GamepadButton.LeftFaceDown)) v.Y += 1;
                var stick = new Vector2(devices.GetGamepadAxis(pad, GamepadAxis.LeftX), devices.GetGamepadAxis(pad, GamepadAxis.LeftY));
                for (var b = GamepadButton.LeftFaceUp; b <= GamepadButton.RightThumb; b++)
                    _gamepadUsed |= devices.WasGamepadButtonPressed(pad, b);
                _gamepadUsed |= MathF.Abs(stick.X) > 0.5f || MathF.Abs(stick.Y) > 0.5f;
            }
        }
        if (MathF.Abs(v.X) <= 0.5f && MathF.Abs(v.Y) <= 0.5f) return Vector2.Zero;
        return MathF.Abs(v.X) >= MathF.Abs(v.Y) ? new Vector2(MathF.Sign(v.X), 0) : new Vector2(0, MathF.Sign(v.Y));
    }

    /// <summary>Whether a held direction moves this frame: on the change, then repeating after <see cref="UiFocus.RepeatDelay"/>.</summary>
    private bool Fire(Vector2 dir, float dt)
    {
        var fire = false;
        if (dir != Vector2.Zero)
        {
            if (dir != _lastNav) { fire = true; _navTimer = focus.RepeatDelay; }
            else if ((_navTimer -= dt) <= 0) { fire = true; _navTimer += MathF.Max(focus.NavigationRepeatInterval, 0.001f); }
        }
        _lastNav = dir;
        return fire;
    }

    private void Navigate(ReadOnlySpan<UiNode> nodes, float dt)
    {
        var dir = Direction();
        if (_gamepadUsed && !focus.Focused.IsAlive) FocusFirst(nodes);

        if (Fire(dir, dt))
        {
            if (!focus.Focused.IsAlive) FocusFirst(nodes);
            else Move(nodes, dir);
            focus.ShowOutline = true;
        }

        if (_submit.WasPressed && focus.Focused.IsAlive)
        {
            focus.ShowOutline = true;
            Activate(focus.Focused, fromPointer: false);
        }
        if (_cancel.WasPressed && !_grids.Cancel()) events.SetCancel();
    }

    /// <summary>The topmost canvas (in draw order) that has an enabled widget, or -1. Navigation stays inside it.</summary>
    private static int TopCanvas(ReadOnlySpan<UiNode> nodes)
    {
        for (var i = nodes.Length - 1; i >= 0; i--)
            if (nodes[i].Selectable) return nodes[i].Canvas;
        return -1;
    }

    private void FocusFirst(ReadOnlySpan<UiNode> nodes)
    {
        var top = TopCanvas(nodes);
        foreach (ref readonly var n in nodes)
        {
            if (!n.Selectable || n.Canvas != top) continue;
            focus.Focused = n.Entity;
            focus.IsEditing = false;
            focus.ShowOutline = true;
            return;
        }
    }

    private void Move(ReadOnlySpan<UiNode> nodes, Vector2 dir)
    {
        var current = focus.Focused;
        var fi = frame.IndexOf(current);
        if (fi < 0) return;
        var top = TopCanvas(nodes);
        if (nodes[fi].Canvas != top)
        {
            // A canvas opened above the focused one (a pause menu, a dialog): navigation moves into it.
            FocusFirst(nodes);
            return;
        }

        // A focused grid moves its selected slot until it reaches an edge.
        if (current.Has<UiSlotGrid>() && _grids.Navigate(current, dir)) return;

        // A focused slider consumes navigation along its own axis.
        if (current.Has<UiSlider>())
        {
            ref var s = ref current.Get<UiSlider>();
            var along = s.Axis == UiAxis.Vertical ? dir.Y : dir.X;
            if (along != 0)
            {
                var step = s.Step > 0 ? s.Step : (s.Max - s.Min) * 0.1f;
                SetSlider(current, ref s, s.Value + along * step);
                return;
            }
        }

        if (current.TryGet<UiNavigation>(out var nav))
        {
            var target = dir.X < 0 ? nav.Left : dir.X > 0 ? nav.Right : dir.Y < 0 ? nav.Up : nav.Down;
            var ti = target.IsAlive ? frame.IndexOf(target) : -1;
            if (ti >= 0 && nodes[ti].Selectable)
            {
                focus.Focused = target;
                if (target.Has<UiSlotGrid>()) _grids.Enter(target, in nodes[ti], FocusPoint(current, in nodes[fi]));
                return;
            }
            // A missing, hidden or disabled explicit target falls back to the spatial search.
        }

        var from = FocusPoint(current, in nodes[fi]);
        var best = -1;
        var bestScore = float.MaxValue;
        for (var i = 0; i < nodes.Length; i++)
        {
            if (i == fi || !nodes[i].Selectable || nodes[i].Canvas != top) continue;
            var d = nodes[i].Rect.Center - from;
            var along = Vector2.Dot(d, dir);
            if (along <= 0.5f) continue;
            var across = MathF.Abs(dir.X != 0 ? d.Y : d.X);
            var score = along + across * 2f;
            if (score < bestScore) { bestScore = score; best = i; }
        }
        if (best < 0) return;
        focus.Focused = nodes[best].Entity;
        if (focus.Focused.Has<UiSlotGrid>()) _grids.Enter(focus.Focused, in nodes[best], from);
    }

    /// <summary>Where navigation measures from: a grid's selected slot, else the widget's center.</summary>
    private Vector2 FocusPoint(Entity e, in UiNode node) => e.Has<UiSlotGrid>() ? _grids.FocusPoint(e, in node) : node.Rect.Center;

    /// <summary>Picks the tooltip to show (hovered slot or widget, else the focused one while navigating) and times its delay.</summary>
    private void UpdateTooltip(Span<UiNode> nodes, float dt)
    {
        var t = tooltip!;
        string? text = null;
        Entity owner = default;
        var slot = -1;
        var atPointer = true;
        var anchor = default(Rect);
        var scale = 1f;
        if (!capture.BaseMouse && !_grids.IsDragging && _grids.HoveredSlot >= 0 && _grids.TryGetContent(_grids.HoveredGrid, _grids.HoveredSlot, out var hc))
        {
            text = hc.Tooltip;
            owner = _grids.HoveredGrid;
            slot = _grids.HoveredSlot;
        }
        else if (!capture.BaseMouse && focus.Hovered.IsAlive && !focus.Hovered.Has<UiSlotGrid>() && focus.Hovered.TryGet<UiTooltip>(out var ht))
        {
            text = ht.Text;
            owner = focus.Hovered;
        }
        else if (focus.ShowOutline && focus.Focused.IsAlive && !focus.IsEditing)
        {
            atPointer = false;
            owner = focus.Focused;
            var fi = frame.IndexOf(owner);
            if (fi >= 0)
            {
                ref readonly var n = ref nodes[fi];
                anchor = n.Rect;
                if (owner.TryGet<UiSlotGrid>(out var g))
                {
                    slot = _grids.GetSelected(owner);
                    if (!_grids.IsDragging && _grids.TryGetContent(owner, slot, out var fc)) text = fc.Tooltip;
                    var (w, h) = _grids.ItemSize(owner, in g, slot);
                    anchor = UiSlotGrids.SlotRect(in g, n.Rect, n.Scale, slot, w, h);
                }
                else if (owner.TryGet<UiTooltip>(out var ft)) text = ft.Text;
            }
        }
        if (owner.IsAlive)
        {
            var oi = frame.IndexOf(owner);
            if (oi >= 0) scale = nodes[oi].Scale;
        }
        if (string.IsNullOrEmpty(text))
        {
            t.Clear();
            return;
        }
        if (owner != t.Owner || slot != t.Slot || !ReferenceEquals(text, t.Text))
        {
            t.Owner = owner;
            t.Slot = slot;
            t.Text = text;
            t.Timer = 0;
        }
        else t.Timer += dt;
        t.AtPointer = atPointer;
        t.Anchor = anchor;
        t.Pointer = devices.Mouse.Position;
        t.Scale = scale;
        t.Visible = t.Timer >= (theme?.TooltipDelay ?? 0.4f);
    }

    /// <summary>
    /// Drives the open on-screen keyboard through the UI's actions (<see cref="UiPlugin"/>): <c>ui.navigate</c> (and the
    /// d-pad) moves between keys, <c>ui.submit</c> presses the selected one, <c>ui.keyboard.delete</c>,
    /// <c>ui.keyboard.shift</c> and <c>ui.keyboard.done</c> are shortcuts, and <c>ui.cancel</c> closes it. A clicked
    /// key was selected by <see cref="Pointer"/>.
    /// </summary>
    private void OnScreenKeys(float dt)
    {
        var e = focus.Focused;
        if (!e.IsAlive || !e.Has<UiTextField>())
        {
            focus.IsEditing = false;
            return;
        }
        var press = _pendingKey;
        if (Fire(Direction(), dt)) keyboard.Move(_lastNav);
        press |= _submit.WasPressed;
        if (ui.KeyboardDelete.WasPressed) Type(e, OnScreenKeyKind.Backspace, '\0');
        if (ui.KeyboardShift.WasPressed) keyboard.Shifted = !keyboard.Shifted;
        if (ui.KeyboardDone.WasPressed) Type(e, OnScreenKeyKind.Done, '\0');
        if (_cancel.WasPressed)
        {
            keyboard.Close();
            focus.IsEditing = false;
            return;
        }
        if (press && focus.IsEditing)
        {
            var kind = keyboard.KeyAt(keyboard.Row, keyboard.Column, out var c);
            if (kind == OnScreenKeyKind.Shift) keyboard.Shifted = !keyboard.Shifted;
            else Type(e, kind, c);
        }
    }

    /// <summary>Applies an on-screen key to the field being edited, at the caret.</summary>
    private void Type(Entity e, OnScreenKeyKind kind, char c)
    {
        if (!focus.IsEditing) return;
        ref var field = ref e.Get<UiTextField>();
        var text = field.Text ?? "";
        var caret = Math.Clamp(focus.Caret, 0, text.Length);
        switch (kind)
        {
            case OnScreenKeyKind.Character or OnScreenKeyKind.Space:
                if (field.MaxLength > 0 && text.Length >= field.MaxLength) return;
                text = text.Insert(caret, c.ToString());
                caret++;
                break;
            case OnScreenKeyKind.Backspace:
                if (caret == 0) return;
                var n = caret > 1 && char.IsLowSurrogate(text[caret - 1]) && char.IsHighSurrogate(text[caret - 2]) ? 2 : 1;
                text = text.Remove(caret - n, n);
                caret -= n;
                break;
            case OnScreenKeyKind.Done:
                events.AddSubmitted(e, text);
                focus.IsEditing = false;
                keyboard.Close();
                return;
        }
        field.Text = text;
        focus.Caret = caret;
    }

    private void EditText(float dt)
    {
        var e = focus.Focused;
        if (!e.IsAlive || !e.Has<UiTextField>())
        {
            focus.IsEditing = false;
            return;
        }
        ref var field = ref e.Get<UiTextField>();
        var text = field.Text ?? "";
        var caret = Math.Clamp(focus.Caret, 0, text.Length);

        var typed = devices.Text;
        if (!typed.IsEmpty)
        {
            var room = field.MaxLength > 0 ? Math.Max(0, field.MaxLength - text.Length) : typed.Length;
            var take = Math.Min(room, typed.Length);
            if (take > 0 && char.IsHighSurrogate(typed[take - 1])) take--; // don't split a pair
            if (take > 0)
            {
                text = string.Concat(text.AsSpan(0, caret), typed[..take], text.AsSpan(caret));
                caret += take;
            }
        }

        if (Repeat(Key.Backspace, dt) && caret > 0)
        {
            var n = caret > 1 && char.IsLowSurrogate(text[caret - 1]) && char.IsHighSurrogate(text[caret - 2]) ? 2 : 1;
            text = text.Remove(caret - n, n);
            caret -= n;
        }
        if (Repeat(Key.Delete, dt) && caret < text.Length)
        {
            var n = caret + 1 < text.Length && char.IsHighSurrogate(text[caret]) ? 2 : 1;
            text = text.Remove(caret, n);
        }
        if (Repeat(Key.Left, dt) && caret > 0) caret -= caret > 1 && char.IsLowSurrogate(text[caret - 1]) ? 2 : 1;
        if (Repeat(Key.Right, dt) && caret < text.Length) caret += char.IsHighSurrogate(text[caret]) && caret + 1 < text.Length ? 2 : 1;
        if (devices.WasKeyPressed(Key.Home)) caret = 0;
        if (devices.WasKeyPressed(Key.End)) caret = text.Length;

        if (!ReferenceEquals(text, field.Text ?? "")) field.Text = text;
        focus.Caret = caret;

        if (devices.WasKeyPressed(Key.Enter) || devices.WasKeyPressed(Key.KeypadEnter))
        {
            events.AddSubmitted(e, text);
            focus.IsEditing = false;
        }
        else if (devices.WasKeyPressed(Key.Escape))
        {
            focus.IsEditing = false;
        }
    }

    /// <summary>True on the press of <paramref name="key"/> and then repeatedly while it is held.</summary>
    private bool Repeat(Key key, float dt)
    {
        if (devices.WasKeyPressed(key))
        {
            _repeatKey = key;
            _repeatTimer = focus.RepeatDelay;
            return true;
        }
        if (_repeatKey != key || !devices.IsKeyDown(key)) return false;
        if ((_repeatTimer -= dt) > 0) return false;
        _repeatTimer += MathF.Max(focus.KeyRepeatInterval, 0.001f);
        return true;
    }
}
