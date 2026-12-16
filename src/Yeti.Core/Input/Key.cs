namespace Yeti.Input;

/// <summary>
/// A keyboard key, identified by its physical position on a US layout (GLFW key codes).
/// The numeric values equal raylib's <c>KeyboardKey</c>, so a backend can cast directly:
/// <c>(Key)(int)KeyboardKey.Space == Key.Space</c>.
/// </summary>
public enum Key
{
    /// <summary>No key.</summary>
    None = 0,
    /// <summary><c>'</c></summary>
    Apostrophe = 39,
    /// <summary><c>,</c></summary>
    Comma = 44,
    /// <summary><c>-</c></summary>
    Minus = 45,
    /// <summary><c>.</c></summary>
    Period = 46,
    /// <summary><c>/</c></summary>
    Slash = 47,
    /// <summary>Digit 0 on the main row.</summary>
    Zero = 48,
    /// <summary>Digit 1 on the main row.</summary>
    One = 49,
    /// <summary>Digit 2 on the main row.</summary>
    Two = 50,
    /// <summary>Digit 3 on the main row.</summary>
    Three = 51,
    /// <summary>Digit 4 on the main row.</summary>
    Four = 52,
    /// <summary>Digit 5 on the main row.</summary>
    Five = 53,
    /// <summary>Digit 6 on the main row.</summary>
    Six = 54,
    /// <summary>Digit 7 on the main row.</summary>
    Seven = 55,
    /// <summary>Digit 8 on the main row.</summary>
    Eight = 56,
    /// <summary>Digit 9 on the main row.</summary>
    Nine = 57,
    /// <summary><c>;</c></summary>
    Semicolon = 59,
    /// <summary><c>=</c></summary>
    Equal = 61,
    /// <summary>Letter A.</summary>
    A = 65,
    /// <summary>Letter B.</summary>
    B = 66,
    /// <summary>Letter C.</summary>
    C = 67,
    /// <summary>Letter D.</summary>
    D = 68,
    /// <summary>Letter E.</summary>
    E = 69,
    /// <summary>Letter F.</summary>
    F = 70,
    /// <summary>Letter G.</summary>
    G = 71,
    /// <summary>Letter H.</summary>
    H = 72,
    /// <summary>Letter I.</summary>
    I = 73,
    /// <summary>Letter J.</summary>
    J = 74,
    /// <summary>Letter K.</summary>
    K = 75,
    /// <summary>Letter L.</summary>
    L = 76,
    /// <summary>Letter M.</summary>
    M = 77,
    /// <summary>Letter N.</summary>
    N = 78,
    /// <summary>Letter O.</summary>
    O = 79,
    /// <summary>Letter P.</summary>
    P = 80,
    /// <summary>Letter Q.</summary>
    Q = 81,
    /// <summary>Letter R.</summary>
    R = 82,
    /// <summary>Letter S.</summary>
    S = 83,
    /// <summary>Letter T.</summary>
    T = 84,
    /// <summary>Letter U.</summary>
    U = 85,
    /// <summary>Letter V.</summary>
    V = 86,
    /// <summary>Letter W.</summary>
    W = 87,
    /// <summary>Letter X.</summary>
    X = 88,
    /// <summary>Letter Y.</summary>
    Y = 89,
    /// <summary>Letter Z.</summary>
    Z = 90,
    /// <summary><c>[</c></summary>
    LeftBracket = 91,
    /// <summary><c>\</c></summary>
    Backslash = 92,
    /// <summary><c>]</c></summary>
    RightBracket = 93,
    /// <summary><c>`</c></summary>
    Grave = 96,
    /// <summary>Space bar.</summary>
    Space = 32,
    /// <summary>Escape.</summary>
    Escape = 256,
    /// <summary>Enter (main).</summary>
    Enter = 257,
    /// <summary>Tab.</summary>
    Tab = 258,
    /// <summary>Backspace.</summary>
    Backspace = 259,
    /// <summary>Insert.</summary>
    Insert = 260,
    /// <summary>Delete.</summary>
    Delete = 261,
    /// <summary>Right arrow.</summary>
    Right = 262,
    /// <summary>Left arrow.</summary>
    Left = 263,
    /// <summary>Down arrow.</summary>
    Down = 264,
    /// <summary>Up arrow.</summary>
    Up = 265,
    /// <summary>Page Up.</summary>
    PageUp = 266,
    /// <summary>Page Down.</summary>
    PageDown = 267,
    /// <summary>Home.</summary>
    Home = 268,
    /// <summary>End.</summary>
    End = 269,
    /// <summary>Caps Lock.</summary>
    CapsLock = 280,
    /// <summary>Scroll Lock.</summary>
    ScrollLock = 281,
    /// <summary>Num Lock.</summary>
    NumLock = 282,
    /// <summary>Print Screen.</summary>
    PrintScreen = 283,
    /// <summary>Pause.</summary>
    Pause = 284,
    /// <summary>Function key F1.</summary>
    F1 = 290,
    /// <summary>Function key F2.</summary>
    F2 = 291,
    /// <summary>Function key F3.</summary>
    F3 = 292,
    /// <summary>Function key F4.</summary>
    F4 = 293,
    /// <summary>Function key F5.</summary>
    F5 = 294,
    /// <summary>Function key F6.</summary>
    F6 = 295,
    /// <summary>Function key F7.</summary>
    F7 = 296,
    /// <summary>Function key F8.</summary>
    F8 = 297,
    /// <summary>Function key F9.</summary>
    F9 = 298,
    /// <summary>Function key F10.</summary>
    F10 = 299,
    /// <summary>Function key F11.</summary>
    F11 = 300,
    /// <summary>Function key F12.</summary>
    F12 = 301,
    /// <summary>Keypad 0.</summary>
    Keypad0 = 320,
    /// <summary>Keypad 1.</summary>
    Keypad1 = 321,
    /// <summary>Keypad 2.</summary>
    Keypad2 = 322,
    /// <summary>Keypad 3.</summary>
    Keypad3 = 323,
    /// <summary>Keypad 4.</summary>
    Keypad4 = 324,
    /// <summary>Keypad 5.</summary>
    Keypad5 = 325,
    /// <summary>Keypad 6.</summary>
    Keypad6 = 326,
    /// <summary>Keypad 7.</summary>
    Keypad7 = 327,
    /// <summary>Keypad 8.</summary>
    Keypad8 = 328,
    /// <summary>Keypad 9.</summary>
    Keypad9 = 329,
    /// <summary>Keypad <c>.</c></summary>
    KeypadDecimal = 330,
    /// <summary>Keypad <c>/</c></summary>
    KeypadDivide = 331,
    /// <summary>Keypad <c>*</c></summary>
    KeypadMultiply = 332,
    /// <summary>Keypad <c>-</c></summary>
    KeypadSubtract = 333,
    /// <summary>Keypad <c>+</c></summary>
    KeypadAdd = 334,
    /// <summary>Keypad Enter.</summary>
    KeypadEnter = 335,
    /// <summary>Keypad <c>=</c></summary>
    KeypadEqual = 336,
    /// <summary>Left Shift.</summary>
    LeftShift = 340,
    /// <summary>Left Control.</summary>
    LeftControl = 341,
    /// <summary>Left Alt.</summary>
    LeftAlt = 342,
    /// <summary>Left Super (Windows/Command).</summary>
    LeftSuper = 343,
    /// <summary>Right Shift.</summary>
    RightShift = 344,
    /// <summary>Right Control.</summary>
    RightControl = 345,
    /// <summary>Right Alt.</summary>
    RightAlt = 346,
    /// <summary>Right Super (Windows/Command).</summary>
    RightSuper = 347,
    /// <summary>Context menu key.</summary>
    Menu = 348,
}
