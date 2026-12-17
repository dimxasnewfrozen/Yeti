using System.Numerics;

namespace Yeti.Input;

/// <summary>
/// A game-supplied input for an <see cref="InputAction"/>: an on-screen joystick or button, a touch gesture, a network
/// or replay feed, a device the engine doesn't know. Bind it with <see cref="InputAction.Bind(IInputSource)"/>, or bind
/// a delegate with <see cref="InputAction.Bind(Func{float})"/> / <see cref="InputAction.Bind(Func{Vector2})"/>.
/// </summary>
/// <remarks>
/// Read once per frame in <see cref="Phase.PreUpdate"/>, while actions are evaluated; it must not allocate. Its value
/// combines with the action's other bindings by the usual rules. No deadzone is applied, and UI capture
/// (<see cref="InputDevices.MouseCapturedByUI"/> etc.) doesn't apply either: a source decides that itself.
/// </remarks>
public interface IInputSource
{
    /// <summary>
    /// The current value. Button actions are down while <c>X</c> is above 0.5; Axis actions use <c>X</c>, clamped to
    /// -1..1; Vector2 actions use the whole vector (y-down), added to the other bindings and clamped to length 1.
    /// </summary>
    /// <param name="devices">The raw device state, e.g. to read <see cref="InputDevices.Touches"/>.</param>
    Vector2 Read(InputDevices devices);
}
