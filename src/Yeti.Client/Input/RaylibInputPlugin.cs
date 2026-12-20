using Yeti.Backend;
using Yeti.Input;

namespace Yeti.Client.Input;

/// <summary>
/// The input backend: each frame, writes keyboard, mouse, gamepad and touch state from the client's backend (see
/// <see cref="WindowConfig.Backend"/>) into Core's <see cref="InputDevices"/> resource, so <see cref="InputActions"/>
/// can evaluate it. <see cref="ClientPlugin"/> adds it (unless <see cref="WindowConfig.Features"/> leaves out
/// <see cref="ClientFeatures.Input"/>), as <see cref="RaylibInputPlugin"/> on the default raylib backend, so games don't
/// need to.
/// </summary>
/// <remarks>
/// The system runs in <see cref="Phase.First"/>, after <see cref="InputPlugin"/> has called
/// <see cref="InputDevices.BeginFrame"/>. It reads the backend that <see cref="ClientPlugin"/> set up; without a
/// <see cref="ClientPlugin"/> it does nothing.
/// </remarks>
public class InputBackendPlugin : IPlugin
{
    /// <summary>
    /// Whether the backend's touch points are written to <see cref="InputDevices.Touches"/>. Defaults to true in browsers
    /// and on Android and iOS, false on desktops (where raylib reports the mouse as a touch point).
    /// </summary>
    public bool ReadTouch { get; init; } = OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();

    /// <inheritdoc />
    public void Build(App app)
    {
        var devices = app.Resources.GetOrInsert(() => new InputDevices());
        app.AddSystem(Phase.First, new PollInputSystem(devices, app.Resources, ReadTouch), SystemOrder.Engine); // after Core's BeginFrame
    }

    /// <summary>Polls the backend's <see cref="IPlatformInput"/> into <see cref="InputDevices"/>. Allocation-free per frame.</summary>
    internal sealed class PollInputSystem(InputDevices devices, Resources resources, bool readTouch) : GameSystem
    {
        private IPlatformInput? _source;

        protected override void OnUpdate()
        {
            // The platform is a resource from ClientPlugin; looked up once, so the plugins may be added in either order.
            if (_source == null && resources.TryGet<IPlatform>(out var platform)) _source = platform.Input;
            _source?.Poll(devices, readTouch);
        }
    }
}

/// <summary>
/// Raylib input backend: each frame, writes keyboard, mouse, gamepad and touch state into Core's
/// <see cref="InputDevices"/> resource so <see cref="InputActions"/> can evaluate it.
/// <see cref="ClientPlugin"/> adds it on the raylib backend (the default; unless <see cref="WindowConfig.Features"/>
/// leaves out <see cref="ClientFeatures.Input"/>), so games don't need to.
/// </summary>
/// <remarks>
/// <para>
/// The system runs in <see cref="Phase.First"/>, after <see cref="InputPlugin"/> has called
/// <see cref="InputDevices.BeginFrame"/>. Gamepad triggers are remapped from raylib's -1..1
/// (-1 at rest) to Core's 0..1; sticks pass through unchanged. Typed characters from raylib's
/// <c>GetCharPressed</c> queue go to <see cref="InputDevices.Text"/>. Gamepad slots 0..<see cref="InputDevices.GamepadCount"/>-1
/// are polled (4 by default; GLFW supports up to 16).
/// </para>
/// <para>
/// Touch: with <see cref="InputBackendPlugin.ReadTouch"/> on, raylib's touch points (<c>GetTouchPointCount</c>,
/// <c>GetTouchPointId</c>, <c>GetTouchPosition</c>) become <see cref="InputDevices.Touches"/>: new ids begin, missing ones
/// end, and losing window focus cancels them all. It is off by default on desktops, where raylib's GLFW backend reports
/// the mouse as touch point 0, and on in browsers and on mobile.
/// </para>
/// <para>
/// Axis values are raw: the raylib 6.0 bundled with Raylib-cs 8.1.0 applies no deadzone in
/// <c>GetGamepadAxisMovement</c> (raylib 5.0 had a per-axis 0.1 cutoff, since removed), so the only
/// stick deadzone is the radial one in <see cref="InputActions.StickDeadzone"/>. Raylib does derive
/// the digital <see cref="Yeti.Input.GamepadButton.LeftTrigger2"/>/<see cref="Yeti.Input.GamepadButton.RightTrigger2"/>
/// buttons from the trigger axes with a raw threshold of 0.1, which is about 0.55 on Core's 0..1 scale.
/// </para>
/// <para>Since M19 the polling lives in the raylib backend and this plugin is an <see cref="InputBackendPlugin"/>; it
/// reads the input of whichever backend the client runs on.</para>
/// <para>Obsolete since M20 (D-073 4.3): use <see cref="InputBackendPlugin"/>, which works on every backend. On raylib
/// <see cref="ClientPlugin"/> still adds this type, so <c>HasPlugin&lt;RaylibInputPlugin&gt;</c> keeps its answer until
/// the type is removed.</para>
/// </remarks>
[Obsolete("Use InputBackendPlugin: it reads the input of whichever backend the client runs on (raylib or SDL3). ClientPlugin adds the input plugin itself.")]
public sealed class RaylibInputPlugin : InputBackendPlugin
{
}
