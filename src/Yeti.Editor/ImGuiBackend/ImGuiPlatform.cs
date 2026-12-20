using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ImGuiNET;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.Editor;

/// <summary>Where <see cref="ImGuiPlatform"/> sends its input events: ImGui's IO, or a test's recorder.</summary>
internal interface IImGuiInputEvents
{
    /// <summary>A key (or a <c>Mod*</c> modifier) went down or up.</summary>
    void Key(ImGuiKey key, bool down);

    /// <summary>A mouse button (0 left, 1 right, 2 middle, 3 forward, 4 back) went down or up.</summary>
    void MouseButton(int button, bool down);

    /// <summary>The mouse is at (<paramref name="x"/>, <paramref name="y"/>) in display coordinates.</summary>
    void MousePosition(float x, float y);

    /// <summary>The wheel turned (vertical: positive away from the user).</summary>
    void Wheel(float x, float y);

    /// <summary>The window gained or lost the keyboard focus.</summary>
    void Focus(bool focused);

    /// <summary>A typed UTF-16 code unit (surrogate pairs arrive as two).</summary>
    void Character(char c);
}

/// <summary>
/// Dear ImGui's platform side on Yeti's platform layer (docs/design/backend-abstraction.md 4.4, D-073; replaces
/// rlImGui-cs's input code): keys, modifiers, mouse buttons, position and wheel from <see cref="InputDevices"/>; typed
/// text (IME results included, as the platform delivers them) from <see cref="InputDevices.Text"/>; the display size,
/// framebuffer scale and focus from <see cref="Window"/>; the clipboard, the cursor shape and visibility, and the IME
/// candidate window's position (<see cref="IPlatform.SetTextInputArea"/>, M20) through <see cref="IPlatform"/>.
/// Allocation-free per frame.
/// </summary>
/// <remarks>
/// Events are sent when a state changes from the previous frame, as rlImGui did with raylib's edges, so ImGui sees the
/// same presses and releases. Not wired (as with rlImGui): setting the mouse position for keyboard navigation, gamepad
/// navigation, and a horizontal wheel (the platform reports one wheel axis).
/// </remarks>
internal sealed class ImGuiPlatform(InputDevices devices, IPlatform? platform)
{
    /// <summary>Yeti's keys and ImGui's, as rlImGui-cs 3.2.0 mapped raylib's (Yeti's key values are raylib's).</summary>
    private static readonly (Key Key, ImGuiKey ImGui)[] Keys = BuildKeyMap();

    private static IPlatform? _callbackPlatform;
    private static IntPtr _clipboardText;

    private readonly bool[] _keyDown = new bool[Keys.Length];
    private readonly bool[] _mouseDown = new bool[MouseButtons.Length];
    private bool _ctrl, _shift, _alt, _super;
    private bool _focused = true; // the window opens focused; a change is sent as an event
    private ImGuiMouseCursor _cursor = ImGuiMouseCursor.COUNT;

    /// <summary>Yeti's mouse buttons in ImGui's order (left, right, middle, then rlImGui's forward and back).</summary>
    private static readonly Yeti.Input.MouseButton[] MouseButtons =
        [Yeti.Input.MouseButton.Left, Yeti.Input.MouseButton.Right, Yeti.Input.MouseButton.Middle, Yeti.Input.MouseButton.Forward, Yeti.Input.MouseButton.Back];

    /// <summary>The ImGui key for a Yeti key; <see cref="ImGuiKey.None"/> for keys ImGui doesn't know.</summary>
    public static ImGuiKey ToImGuiKey(Key key)
    {
        foreach (var (k, i) in Keys)
            if (k == key) return i;
        return ImGuiKey.None;
    }

    /// <summary>The platform cursor for an ImGui cursor (rlImGui's table; anything else is the default arrow).</summary>
    public static CursorShape ToCursorShape(ImGuiMouseCursor cursor) => cursor switch
    {
        ImGuiMouseCursor.Arrow => CursorShape.Arrow,
        ImGuiMouseCursor.TextInput => CursorShape.IBeam,
        ImGuiMouseCursor.Hand => CursorShape.PointingHand,
        ImGuiMouseCursor.ResizeAll => CursorShape.ResizeAll,
        ImGuiMouseCursor.ResizeEW => CursorShape.ResizeEW,
        ImGuiMouseCursor.ResizeNESW => CursorShape.ResizeNESW,
        ImGuiMouseCursor.ResizeNS => CursorShape.ResizeNS,
        ImGuiMouseCursor.ResizeNWSE => CursorShape.ResizeNWSE,
        ImGuiMouseCursor.NotAllowed => CursorShape.NotAllowed,
        _ => CursorShape.Default,
    };

    /// <summary>Declares the backend's abilities and installs the clipboard callbacks. Once, after the context is made.</summary>
    public unsafe void Install()
    {
        var io = ImGui.GetIO();
        io.BackendFlags |= ImGuiBackendFlags.HasMouseCursors | ImGuiBackendFlags.RendererHasVtxOffset;
        io.MousePos = Vector2.Zero;
        _callbackPlatform = platform;
        var platformIo = ImGui.GetPlatformIO();
        if (platform == null) return;
        platformIo.Platform_GetClipboardTextFn = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, byte*>)&GetClipboard;
        platformIo.Platform_SetClipboardTextFn = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, byte*, void>)&SetClipboard;
        platformIo.Platform_ClipboardUserData = IntPtr.Zero;
        platformIo.Platform_SetImeDataFn = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, ImGuiPlatformImeData*, void>)&SetImeData;
    }

    /// <summary>Frees the clipboard text handed to ImGui and forgets the platform. At shutdown, after the context is destroyed.</summary>
    public static void Shutdown()
    {
        _callbackPlatform?.SetTextInputArea(null);
        _callbackPlatform = null;
        if (_clipboardText != IntPtr.Zero) Marshal.FreeCoTaskMem(_clipboardText);
        _clipboardText = IntPtr.Zero;
    }

    /// <summary>
    /// Feeds one frame to ImGui before <c>ImGui.NewFrame</c>: display size, framebuffer scale and delta time into
    /// <paramref name="io"/>, the cursor shape ImGui asked for last frame, then the input events.
    /// </summary>
    public void NewFrame(ImGuiIOPtr io, Window window, float delta, Vector2 framebufferScale, IImGuiInputEvents events)
    {
        io.DisplaySize = new Vector2(window.Width, window.Height);
        io.DisplayFramebufferScale = framebufferScale;
        io.DeltaTime = delta > 0 ? delta : 1f / 60f;
        if ((io.ConfigFlags & ImGuiConfigFlags.NoMouseCursorChange) == 0)
        {
            // ImGui asks for no cursor, or draws its own (MouseDrawCursor): hide the system one (imgui_impl_sdl3's rule).
            var cursor = io.MouseDrawCursor ? ImGuiMouseCursor.None : ImGui.GetMouseCursor();
            if (cursor != _cursor)
            {
                _cursor = cursor;
                if (platform != null)
                {
                    platform.CursorVisible = cursor != ImGuiMouseCursor.None;
                    if (cursor != ImGuiMouseCursor.None) platform.SetCursor(ToCursorShape(cursor));
                }
            }
        }
        Poll(events, window.IsFocused);
    }

    /// <summary>Sends what changed in <see cref="InputDevices"/> since the last call as events (testable without ImGui).</summary>
    internal void Poll(IImGuiInputEvents events, bool focused)
    {
        var mouse = devices.Mouse;
        events.MousePosition((int)mouse.Position.X, (int)mouse.Position.Y); // rlImGui passed GetMouseX/Y: whole pixels
        for (var b = 0; b < MouseButtons.Length; b++)
        {
            var down = devices.IsMouseDown(MouseButtons[b]);
            if (down == _mouseDown[b]) continue;
            _mouseDown[b] = down;
            events.MouseButton(b, down);
        }
        events.Wheel(0f, mouse.Wheel);

        if (focused != _focused) events.Focus(focused);
        _focused = focused;

        Modifier(events, ref _ctrl, ImGuiKey.ModCtrl, Key.LeftControl, Key.RightControl);
        Modifier(events, ref _shift, ImGuiKey.ModShift, Key.LeftShift, Key.RightShift);
        Modifier(events, ref _alt, ImGuiKey.ModAlt, Key.LeftAlt, Key.RightAlt);
        Modifier(events, ref _super, ImGuiKey.ModSuper, Key.LeftSuper, Key.RightSuper);
        for (var i = 0; i < Keys.Length; i++)
        {
            var down = devices.IsKeyDown(Keys[i].Key);
            if (down == _keyDown[i]) continue;
            _keyDown[i] = down;
            events.Key(Keys[i].ImGui, down);
        }

        var text = devices.Text;
        for (var i = 0; i < text.Length; i++) events.Character(text[i]);
    }

    private void Modifier(IImGuiInputEvents events, ref bool last, ImGuiKey mod, Key left, Key right)
    {
        var down = devices.IsKeyDown(left) || devices.IsKeyDown(right);
        if (down != last) events.Key(mod, down);
        last = down;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe byte* GetClipboard(IntPtr context)
    {
        try
        {
            var text = _callbackPlatform?.GetClipboard();
            if (text == null) return null;
            if (_clipboardText != IntPtr.Zero) Marshal.FreeCoTaskMem(_clipboardText); // ImGui copies it before asking again
            _clipboardText = Marshal.StringToCoTaskMemUTF8(text);
            return (byte*)_clipboardText;
        }
        catch (Exception)
        {
            return null; // an exception must not cross into native code; ImGui pastes nothing
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void SetClipboard(IntPtr context, byte* text)
    {
        try
        {
            if (text == null || _callbackPlatform == null) return;
            _callbackPlatform.SetClipboard(Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(text)));
        }
        catch (Exception)
        {
            // an exception must not cross into native code; the copy is lost
        }
    }

    /// <summary>
    /// The text input area for ImGui's IME data: a one-pixel-wide caret of the input's line height at its position
    /// (display coordinates are window coordinates), or null when no text field wants the input method.
    /// </summary>
    internal static RectI? TextInputArea(bool wantVisible, Vector2 position, float lineHeight) =>
        wantVisible ? new RectI((int)position.X, (int)position.Y, 1, Math.Max(1, (int)MathF.Ceiling(lineHeight))) : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void SetImeData(IntPtr context, IntPtr viewport, ImGuiPlatformImeData* data)
    {
        try
        {
            if (data == null) return;
            _callbackPlatform?.SetTextInputArea(TextInputArea(data->WantVisible != 0, data->InputPos, data->InputLineHeight));
        }
        catch (Exception)
        {
            // an exception must not cross into native code; the candidate window stays where it was
        }
    }

    private static (Key, ImGuiKey)[] BuildKeyMap() =>
    [
        (Key.Apostrophe, ImGuiKey.Apostrophe), (Key.Comma, ImGuiKey.Comma), (Key.Minus, ImGuiKey.Minus), (Key.Period, ImGuiKey.Period),
        (Key.Slash, ImGuiKey.Slash), (Key.Zero, ImGuiKey._0), (Key.One, ImGuiKey._1), (Key.Two, ImGuiKey._2), (Key.Three, ImGuiKey._3),
        (Key.Four, ImGuiKey._4), (Key.Five, ImGuiKey._5), (Key.Six, ImGuiKey._6), (Key.Seven, ImGuiKey._7), (Key.Eight, ImGuiKey._8),
        (Key.Nine, ImGuiKey._9), (Key.Semicolon, ImGuiKey.Semicolon), (Key.Equal, ImGuiKey.Equal),
        (Key.A, ImGuiKey.A), (Key.B, ImGuiKey.B), (Key.C, ImGuiKey.C), (Key.D, ImGuiKey.D), (Key.E, ImGuiKey.E), (Key.F, ImGuiKey.F),
        (Key.G, ImGuiKey.G), (Key.H, ImGuiKey.H), (Key.I, ImGuiKey.I), (Key.J, ImGuiKey.J), (Key.K, ImGuiKey.K), (Key.L, ImGuiKey.L),
        (Key.M, ImGuiKey.M), (Key.N, ImGuiKey.N), (Key.O, ImGuiKey.O), (Key.P, ImGuiKey.P), (Key.Q, ImGuiKey.Q), (Key.R, ImGuiKey.R),
        (Key.S, ImGuiKey.S), (Key.T, ImGuiKey.T), (Key.U, ImGuiKey.U), (Key.V, ImGuiKey.V), (Key.W, ImGuiKey.W), (Key.X, ImGuiKey.X),
        (Key.Y, ImGuiKey.Y), (Key.Z, ImGuiKey.Z),
        (Key.Space, ImGuiKey.Space), (Key.Escape, ImGuiKey.Escape), (Key.Enter, ImGuiKey.Enter), (Key.Tab, ImGuiKey.Tab),
        (Key.Backspace, ImGuiKey.Backspace), (Key.Insert, ImGuiKey.Insert), (Key.Delete, ImGuiKey.Delete),
        (Key.Right, ImGuiKey.RightArrow), (Key.Left, ImGuiKey.LeftArrow), (Key.Down, ImGuiKey.DownArrow), (Key.Up, ImGuiKey.UpArrow),
        (Key.PageUp, ImGuiKey.PageUp), (Key.PageDown, ImGuiKey.PageDown), (Key.Home, ImGuiKey.Home), (Key.End, ImGuiKey.End),
        (Key.CapsLock, ImGuiKey.CapsLock), (Key.ScrollLock, ImGuiKey.ScrollLock), (Key.NumLock, ImGuiKey.NumLock),
        (Key.PrintScreen, ImGuiKey.PrintScreen), (Key.Pause, ImGuiKey.Pause),
        (Key.F1, ImGuiKey.F1), (Key.F2, ImGuiKey.F2), (Key.F3, ImGuiKey.F3), (Key.F4, ImGuiKey.F4), (Key.F5, ImGuiKey.F5),
        (Key.F6, ImGuiKey.F6), (Key.F7, ImGuiKey.F7), (Key.F8, ImGuiKey.F8), (Key.F9, ImGuiKey.F9), (Key.F10, ImGuiKey.F10),
        (Key.F11, ImGuiKey.F11), (Key.F12, ImGuiKey.F12),
        (Key.LeftShift, ImGuiKey.LeftShift), (Key.LeftControl, ImGuiKey.LeftCtrl), (Key.LeftAlt, ImGuiKey.LeftAlt), (Key.LeftSuper, ImGuiKey.LeftSuper),
        (Key.RightShift, ImGuiKey.RightShift), (Key.RightControl, ImGuiKey.RightCtrl), (Key.RightAlt, ImGuiKey.RightAlt), (Key.RightSuper, ImGuiKey.RightSuper),
        (Key.Menu, ImGuiKey.Menu), (Key.LeftBracket, ImGuiKey.LeftBracket), (Key.Backslash, ImGuiKey.Backslash),
        (Key.RightBracket, ImGuiKey.RightBracket), (Key.Grave, ImGuiKey.GraveAccent),
        (Key.Keypad0, ImGuiKey.Keypad0), (Key.Keypad1, ImGuiKey.Keypad1), (Key.Keypad2, ImGuiKey.Keypad2), (Key.Keypad3, ImGuiKey.Keypad3),
        (Key.Keypad4, ImGuiKey.Keypad4), (Key.Keypad5, ImGuiKey.Keypad5), (Key.Keypad6, ImGuiKey.Keypad6), (Key.Keypad7, ImGuiKey.Keypad7),
        (Key.Keypad8, ImGuiKey.Keypad8), (Key.Keypad9, ImGuiKey.Keypad9), (Key.KeypadDecimal, ImGuiKey.KeypadDecimal),
        (Key.KeypadDivide, ImGuiKey.KeypadDivide), (Key.KeypadMultiply, ImGuiKey.KeypadMultiply), (Key.KeypadSubtract, ImGuiKey.KeypadSubtract),
        (Key.KeypadAdd, ImGuiKey.KeypadAdd), (Key.KeypadEnter, ImGuiKey.KeypadEnter), (Key.KeypadEqual, ImGuiKey.KeypadEqual),
    ];
}

/// <summary><see cref="IImGuiInputEvents"/> into ImGui's IO (the live editor).</summary>
internal sealed class ImGuiIoEvents : IImGuiInputEvents
{
    /// <summary>The IO events go to (the current context's).</summary>
    public ImGuiIOPtr Io;

    /// <inheritdoc />
    public void Key(ImGuiKey key, bool down) => Io.AddKeyEvent(key, down);

    /// <inheritdoc />
    public void MouseButton(int button, bool down) => Io.AddMouseButtonEvent(button, down);

    /// <inheritdoc />
    public void MousePosition(float x, float y) => Io.AddMousePosEvent(x, y);

    /// <inheritdoc />
    public void Wheel(float x, float y) => Io.AddMouseWheelEvent(x, y);

    /// <inheritdoc />
    public void Focus(bool focused) => Io.AddFocusEvent(focused);

    /// <inheritdoc />
    public void Character(char c) => Io.AddInputCharacterUTF16(c);
}
