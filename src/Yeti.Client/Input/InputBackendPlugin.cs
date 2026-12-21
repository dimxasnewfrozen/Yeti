using Yeti.Backend;
using Yeti.Input;

namespace Yeti.Client.Input;

/// <summary>
/// The input backend: each frame, writes keyboard, mouse, gamepad and touch state from the client's backend (see
/// <see cref="WindowConfig.Backend"/>) into Core's <see cref="InputDevices"/> resource, so <see cref="InputActions"/>
/// can evaluate it. <see cref="ClientPlugin"/> adds it (unless <see cref="WindowConfig.Features"/> leaves out
/// <see cref="ClientFeatures.Input"/>) on every backend, so games don't need to.
/// </summary>
/// <remarks>
/// The system runs in <see cref="Phase.First"/>, after <see cref="InputPlugin"/> has called
/// <see cref="InputDevices.BeginFrame"/>. It reads the backend that <see cref="ClientPlugin"/> set up; without a
/// <see cref="ClientPlugin"/> it does nothing. Gamepad triggers read 0..1 (0 at rest) and sticks -1..1 on every backend;
/// the only stick deadzone is the radial one in <see cref="InputActions.StickDeadzone"/>.
/// </remarks>
public class InputBackendPlugin : IPlugin
{
    /// <summary>
    /// Whether the backend's touch points are written to <see cref="InputDevices.Touches"/>. Defaults to true in browsers
    /// and on Android and iOS, false on desktops (where the raylib backend reports the mouse as a touch point).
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
