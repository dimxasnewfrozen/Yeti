namespace Yeti.Backend;

/// <summary>
/// The platform and graphics backend a client runs on: window, input, clipboard and, in later versions, the GPU device.
/// Pick one with <c>WindowConfig.Backend</c>; leave it null for the default, raylib with OpenGL 3.3.
/// </summary>
/// <remarks>
/// An opaque handle: games get instances from a backend package (such as <c>RaylibBackend.Create()</c>) and pass them on.
/// The interfaces behind it are internal to Yeti until a second backend has shaped them (D-073), so games and third
/// parties can't derive from this class.
/// </remarks>
public abstract class ClientBackend
{
    internal ClientBackend() { }

    /// <summary>A short name for logs, such as <c>raylib</c>.</summary>
    public abstract string Name { get; }

    /// <summary>
    /// True for the raylib backend. The client then adds the public <c>RaylibInputPlugin</c> for input, as it always
    /// has; other backends get the backend-neutral <c>InputBackendPlugin</c>.
    /// </summary>
    internal virtual bool IsRaylib => false;

    /// <summary>
    /// Creates the platform services for one app. Called while the app is built; the platform must not open a window
    /// or touch the backend's native library until the runner calls <see cref="IWindowSurface.Create"/>.
    /// </summary>
    internal abstract IPlatform CreatePlatform();

    /// <summary>
    /// The backend's CPU asset importers (images, fonts, models, animations, primitive meshes), or null to keep the
    /// client's default ones (the null backend for tests).
    /// </summary>
    internal virtual IAssetImporters? CreateImporters() => null;

    /// <inheritdoc />
    public override string ToString() => Name;
}
