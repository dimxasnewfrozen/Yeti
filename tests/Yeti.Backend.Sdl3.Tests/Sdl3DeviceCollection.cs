namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// Every test class that initializes SDL's video subsystem, opens a window or creates a real SDL_gpu device runs in this
/// collection, one test at a time and never beside another collection (M22 S9). SDL's subsystems are reference-counted
/// process state: one class's <c>QuitSubSystem</c> or <c>Sdl3Platform.Dispose</c> tore video down under another's live
/// device, and two debug Vulkan devices created at once could hang the driver. The fake-device tests in these classes
/// are quick, so serializing them costs little.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Sdl3DeviceCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "Sdl3Device";
}
