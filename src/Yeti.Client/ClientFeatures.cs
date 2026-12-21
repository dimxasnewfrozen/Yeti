namespace Yeti.Client;

/// <summary>
/// The optional parts of the client that <see cref="ClientPlugin"/> adds, chosen with <see cref="WindowConfig.Features"/>.
/// All of them by default; leave out what the game doesn't use, or replace it with its own plugin. Mirrors Core's
/// <see cref="DefaultPlugins"/>.
/// </summary>
/// <remarks>
/// <para>The window, cameras, 2D and 3D rendering, textures, fonts, meshes, models, shaders, render targets,
/// post-processing, <see cref="Graphics.Draw"/> and <see cref="Graphics.RenderPipeline"/> are always added.</para>
/// <list type="table">
/// <listheader><term>Flag</term><description>What it adds; what leaving it out means</description></listheader>
/// <item><term><see cref="Input"/></term><description>The keyboard, mouse, gamepad and touch backend
/// (<see cref="Input.InputBackendPlugin"/>), which reads the client's backend. Without it nothing writes <see cref="Yeti.Input.InputDevices"/>: add your own
/// backend, or the game runs without input. Needs Core's input plugin (<see cref="DefaultPlugins.Input"/>).</description></item>
/// <item><term><see cref="Audio"/></term><description>The <c>AudioPlayer</c>, <c>Sounds</c> and <c>Musics</c>
/// resources and their systems. Without it the audio device isn't opened and those resources don't exist.</description></item>
/// <item><term><see cref="UI"/></term><description>Game UI (<see cref="UI.UiPlugin"/>): <c>UiCanvas</c> entities and
/// their widgets, <c>UiEvents</c>, <c>UiFocus</c>, <c>UiTheme</c>, and <c>ScreenFade</c> (which draws scene
/// transitions). Without it UI components are ignored and transitions don't fade visibly. Needs Core's input plugin
/// (<see cref="DefaultPlugins.Input"/>) for its navigate, submit and cancel actions: with that plugin left out, clear this
/// flag too, or building the app throws.</description></item>
/// <item><term><see cref="Particles"/></term><description>The <see cref="Graphics.Particles"/> resource, its simulation
/// and the 2D and 3D particle renderers. Without it <see cref="Graphics.ParticleEmitter"/> components are ignored.</description></item>
/// <item><term><see cref="Animation"/></term><description>The <see cref="Graphics.Animators"/> resource, its system and
/// the skinned-model renderer. Without it <see cref="Graphics.Animator"/> components are ignored and models draw in
/// their bind pose.</description></item>
/// </list>
/// </remarks>
[Flags]
public enum ClientFeatures
{
    /// <summary>Only the window and rendering core.</summary>
    None = 0,
    /// <summary>The raylib input backend.</summary>
    Input = 1 << 0,
    /// <summary>Audio playback.</summary>
    Audio = 1 << 1,
    /// <summary>Game UI. Needs <see cref="DefaultPlugins.Input"/>.</summary>
    UI = 1 << 2,
    /// <summary>Particles.</summary>
    Particles = 1 << 3,
    /// <summary>Skeletal animation.</summary>
    Animation = 1 << 4,
    /// <summary>Every feature (the default).</summary>
    All = Input | Audio | UI | Particles | Animation,
}
