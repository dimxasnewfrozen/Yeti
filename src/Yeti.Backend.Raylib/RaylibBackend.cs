namespace Yeti.Backend.Raylib;

/// <summary>
/// The raylib backend: a GLFW window with OpenGL 3.3, raylib's input and audio. It is the default, so a game only needs
/// this to name it explicitly: <c>WindowConfig.Backend = RaylibBackend.Create()</c> is the same as leaving it null.
/// </summary>
public static class RaylibBackend
{
    /// <summary>Creates a raylib backend for one app's <c>WindowConfig</c>.</summary>
    public static ClientBackend Create() => new RaylibClientBackend();
}

/// <summary>The raylib <see cref="ClientBackend"/>.</summary>
internal sealed class RaylibClientBackend : ClientBackend
{
    /// <inheritdoc />
    public override string Name => "raylib";

    internal override bool IsRaylib => true;

    internal override IPlatform CreatePlatform() => new RaylibPlatform();

    internal override IAssetImporters? CreateImporters() => RaylibImporters.Instance;
}
