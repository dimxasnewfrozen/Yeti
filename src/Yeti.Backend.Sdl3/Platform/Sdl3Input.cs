using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using SDL3;
using Yeti.Input;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// SDL3 input: keyboard (by scancode), typed text, mouse, gamepads and touch into <see cref="InputDevices"/>, with the
/// raylib backend's semantics (<see cref="Sdl3InputMapping"/>). <see cref="Sdl3Platform.PumpEvents"/> feeds it SDL's
/// events at the start of a frame; <see cref="Poll"/> (in <c>Phase.First</c>) writes the frame's state. Allocation-free per frame.
/// </summary>
/// <remarks>
/// Touch: with <c>ReadTouch</c> on, touchscreen fingers become touch points, and the mouse acts as one while a button is
/// held (<c>SDL_HINT_MOUSE_TOUCH_EVENTS</c>), which stands in for raylib reporting the mouse as touch point 0 on
/// desktops. Ids are small integers, the lowest free one for each new finger. Losing focus cancels every touch.
/// </remarks>
internal sealed unsafe class Sdl3Input : IPlatformInput
{
    private const int MaxFingers = 16;

    private static readonly MouseButton[] MouseButtons = Enum.GetValues<MouseButton>();
    private static readonly GamepadAxis[] Axes = Enum.GetValues<GamepadAxis>();

    private readonly Func<Vector2> _windowSize;
    private readonly Func<bool> _focused;
    private readonly nint[] _pads = new nint[InputDevices.MaxGamepads];
    private readonly uint[] _padIds = new uint[InputDevices.MaxGamepads];
    private readonly GamepadLayout[] _padLayouts = new GamepadLayout[InputDevices.MaxGamepads];
    private readonly int[] _text = new int[256];
    private readonly Finger[] _fingers = new Finger[MaxFingers];
    private int _textCount;
    private int _fingerCount;
    private Vector2 _delta;
    private Vector2 _wheel;
    private bool _touchFocused = true;

    /// <summary>Creates the input source; <paramref name="windowSize"/> scales touch coordinates, <paramref name="focused"/> gates touch.</summary>
    public Sdl3Input(Func<Vector2> windowSize, Func<bool> focused)
    {
        _windowSize = windowSize;
        _focused = focused;
    }

    /// <summary>What a finger did last.</summary>
    private enum FingerState : byte { Down, Up, Canceled }

    /// <summary>A finger on a touch screen: SDL's ids for it, and the small id games see.</summary>
    private struct Finger
    {
        public ulong Touch;
        public ulong Sdl;
        public int Id;
        public Vector2 Position;
        public FingerState State;
    }

    /// <summary>Starts a frame's events: clears the per-frame sums and drops fingers the last poll ended.</summary>
    internal void BeginEvents()
    {
        _delta = default;
        _wheel = default;
        _textCount = 0;
        var kept = 0;
        for (var i = 0; i < _fingerCount; i++)
            if (_fingers[i].State == FingerState.Down) _fingers[kept++] = _fingers[i];
        _fingerCount = kept;
    }

    /// <summary>Takes one SDL event; ignores those that aren't input.</summary>
    internal void Handle(in SDL.Event e)
    {
        switch ((SDL.EventType)e.Type)
        {
            case SDL.EventType.MouseMotion:
                _delta += new Vector2(e.Motion.XRel, e.Motion.YRel);
                break;
            case SDL.EventType.MouseWheel:
                _wheel += new Vector2(e.Wheel.X, e.Wheel.Y);
                break;
            case SDL.EventType.TextInput:
                AddText(e.Text.Text);
                break;
            case SDL.EventType.GamepadAdded:
                OpenGamepad(e.GDevice.Which);
                break;
            case SDL.EventType.GamepadRemoved:
                CloseGamepad(e.GDevice.Which);
                break;
            case SDL.EventType.FingerDown:
                FingerDown(e.TFinger);
                break;
            case SDL.EventType.FingerMotion:
                FingerMoved(e.TFinger, FingerState.Down);
                break;
            case SDL.EventType.FingerUp:
                FingerMoved(e.TFinger, FingerState.Up);
                break;
            case SDL.EventType.FingerCanceled:
                FingerMoved(e.TFinger, FingerState.Canceled);
                break;
        }
    }

    /// <inheritdoc />
    public void Poll(InputDevices devices, bool readTouch)
    {
        var keys = SDL.GetKeyboardState(out var count);
        var scancodes = Sdl3InputMapping.Scancodes;
        for (var i = 0; i < scancodes.Length; i++)
        {
            var code = scancodes[i];
            devices.SetKey(Sdl3InputMapping.Keys[i], code < count && keys[code]);
        }
        for (var i = 0; i < _textCount; i++) devices.AddText(_text[i]);
        _textCount = 0;

        var buttons = (uint)SDL.GetMouseState(out var x, out var y);
        devices.SetMousePosition(new Vector2(x, y));
        devices.SetMouseDelta(_delta);
        devices.SetMouseWheel(Sdl3InputMapping.WheelMove(_wheel.X, _wheel.Y));
        foreach (var button in MouseButtons)
        {
            var mask = Sdl3InputMapping.ToButtonMask(button);
            devices.SetMouseButton(button, mask != 0 && (buttons & mask) != 0);
        }

        for (var pad = 0; pad < devices.GamepadCount; pad++)
        {
            var handle = pad < _pads.Length ? _pads[pad] : 0;
            devices.SetGamepadConnected(pad, handle != 0);
            if (handle == 0) continue;
            devices.SetGamepadLayout(pad, _padLayouts[pad]);
            PollGamepad(devices, pad, handle);
        }

        if (readTouch) PollTouch(devices);
    }

    private static void PollGamepad(InputDevices devices, int pad, nint handle)
    {
        foreach (var axis in Axes)
        {
            var raw = SDL.GetGamepadAxis(handle, (SDL.GamepadAxis)Sdl3InputMapping.ToSdlAxis(axis));
            devices.SetGamepadAxis(pad, axis, Sdl3InputMapping.ConvertAxis(axis, raw));
        }
        for (var b = (int)GamepadButton.LeftFaceUp; b <= (int)GamepadButton.RightThumb; b++)
        {
            var button = (GamepadButton)b;
            bool down;
            if (Sdl3InputMapping.TriggerAxisOf(button) is { } trigger)
                down = devices.GetGamepadAxis(pad, trigger) > Sdl3InputMapping.Trigger2Threshold;
            else
                down = SDL.GetGamepadButton(handle, (SDL.GamepadButton)Sdl3InputMapping.ToSdlButton(button));
            devices.SetGamepadButton(pad, button, down);
        }
    }

    private void PollTouch(InputDevices devices)
    {
        if (!_focused())
        {
            if (_touchFocused) devices.CancelAllTouches();
            _touchFocused = false;
            for (var i = 0; i < _fingerCount; i++) _fingers[i].State = FingerState.Canceled; // dropped at the next frame
            return;
        }
        _touchFocused = true;
        var size = _windowSize();
        for (var i = 0; i < _fingerCount; i++)
        {
            ref var f = ref _fingers[i];
            devices.SetTouch(f.Id, f.Position * size); // also begins a finger that went down and up within the frame
            if (f.State != FingerState.Down) devices.EndTouch(f.Id, canceled: f.State == FingerState.Canceled);
        }
    }

    private void AddText(nint utf8)
    {
        if (utf8 == 0) return;
        var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)utf8);
        while (!bytes.IsEmpty && _textCount < _text.Length)
        {
            Rune.DecodeFromUtf8(bytes, out var rune, out var used);
            if (used == 0) break;
            _text[_textCount++] = rune.Value;
            bytes = bytes[used..];
        }
    }

    private void OpenGamepad(uint id)
    {
        if (Array.IndexOf(_padIds, id) is var existing && existing >= 0 && _pads[existing] != 0) return;
        var slot = Array.IndexOf(_pads, (nint)0);
        if (slot < 0) return; // more pads than Core has slots
        var handle = SDL.OpenGamepad(id);
        if (handle == 0) return;
        _pads[slot] = handle;
        _padIds[slot] = id;
        _padLayouts[slot] = LayoutOf(SDL.GetGamepadType(handle));
    }

    /// <summary>The button layout of an SDL gamepad type: Xbox, PlayStation, Nintendo (Switch, Joy-Con) or generic.</summary>
    internal static GamepadLayout LayoutOf(SDL.GamepadType type)
    {
        var name = type.ToString(); // once per connect; SDL's names: Xbox360, XboxOne, PS3..PS5, NintendoSwitch*, ...
        if (name.StartsWith("Xbox", StringComparison.OrdinalIgnoreCase)) return GamepadLayout.Xbox;
        if (name.StartsWith("PS", StringComparison.OrdinalIgnoreCase)) return GamepadLayout.PlayStation;
        if (name.StartsWith("Nintendo", StringComparison.OrdinalIgnoreCase)) return GamepadLayout.Nintendo;
        return GamepadLayout.Generic;
    }

    private void CloseGamepad(uint id)
    {
        for (var slot = 0; slot < _pads.Length; slot++)
        {
            if (_pads[slot] == 0 || _padIds[slot] != id) continue;
            SDL.CloseGamepad(_pads[slot]);
            _pads[slot] = 0;
            _padIds[slot] = 0;
        }
    }

    /// <summary>Closes every open gamepad. Before <c>SDL_Quit</c>.</summary>
    internal void CloseAll()
    {
        for (var slot = 0; slot < _pads.Length; slot++)
        {
            if (_pads[slot] != 0) SDL.CloseGamepad(_pads[slot]);
            _pads[slot] = 0;
            _padIds[slot] = 0;
        }
        _fingerCount = 0;
    }

    private void FingerDown(in SDL.TouchFingerEvent e)
    {
        if (_fingerCount == MaxFingers) return;
        var id = 0;
        while (IdInUse(id)) id++;
        _fingers[_fingerCount++] = new Finger { Touch = e.TouchID, Sdl = e.FingerID, Id = id, Position = new Vector2(e.X, e.Y) };
    }

    private void FingerMoved(in SDL.TouchFingerEvent e, FingerState state)
    {
        for (var i = 0; i < _fingerCount; i++)
        {
            ref var f = ref _fingers[i];
            if (f.Touch != e.TouchID || f.Sdl != e.FingerID || f.State != FingerState.Down) continue;
            f.Position = new Vector2(e.X, e.Y);
            f.State = state;
            return;
        }
    }

    private bool IdInUse(int id)
    {
        for (var i = 0; i < _fingerCount; i++)
            if (_fingers[i].Id == id) return true;
        return false;
    }
}
