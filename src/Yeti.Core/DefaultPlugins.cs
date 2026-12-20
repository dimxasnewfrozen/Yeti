namespace Yeti;

/// <summary>
/// The engine's built-in plugins that <see cref="App"/> adds in its constructor, chosen with
/// <see cref="AppConfig.DefaultPlugins"/>. All of them by default; leave out any you don't want, or replace one with
/// your own (see <see cref="AppConfig.EarlyPlugins"/>).
/// </summary>
/// <remarks>
/// <para>They are added in this order, before any plugin the game adds, so their engine systems lead each phase:</para>
/// <list type="table">
/// <listheader><term>Flag</term><description>What it adds, and what it needs</description></listheader>
/// <item><term><see cref="CrashReports"/></term><description><see cref="Yeti.Diagnostics.CrashReportPlugin"/>: the
/// <see cref="Yeti.Diagnostics.CrashReports"/> resource and a ring of recent log lines. Needs nothing. It touches the
/// disk and installs handlers only when <see cref="App.Run"/> starts (see <see cref="AppConfig.CrashReports"/>).</description></item>
/// <item><term><see cref="Transforms"/></term><description><see cref="Yeti.Transforms.TransformPlugin"/>: hierarchy
/// propagation (<see cref="Yeti.Transforms.WorldMatrix"/>, <see cref="Yeti.Transforms.RenderMatrix"/>) and the
/// interpolation snapshot. Needs nothing. Renderers and physics read the matrices it writes, so leave it out only if
/// another plugin writes them.</description></item>
/// <item><term><see cref="Input"/></term><description><see cref="Yeti.Input.InputPlugin"/>: the
/// <see cref="Yeti.Input.InputDevices"/> and <see cref="Yeti.Input.InputActions"/> resources. Needs nothing. The client's
/// input backend and editor write <see cref="Yeti.Input.InputDevices"/>, so they need it (or a replacement that
/// inserts that resource).</description></item>
/// <item><term><see cref="Assets"/></term><description><see cref="Yeti.Assets.AssetsPlugin"/>: the
/// <see cref="Yeti.Assets.AssetServer"/> resource. Needs nothing. Scenes and every asset package (textures, audio,
/// tile maps) need an <see cref="Yeti.Assets.AssetServer"/>.</description></item>
/// <item><term><see cref="Scenes"/></term><description><see cref="Yeti.Scenes.ScenesPlugin"/>: the
/// <see cref="Yeti.Scenes.Scenes"/>, <see cref="Yeti.Scenes.SceneManager"/> and
/// <see cref="Yeti.Scenes.ActiveSceneSettings"/> resources. <b>Needs an <see cref="Yeti.Assets.AssetServer"/>
/// resource</b>: <see cref="Assets"/>, or a replacement in <see cref="AppConfig.EarlyPlugins"/>. The editor needs it.</description></item>
/// <item><term><see cref="Timing"/></term><description><see cref="Yeti.Timing.TimingPlugin"/>: the
/// <see cref="Yeti.Timing.Timers"/>, <see cref="Yeti.Timing.Tweens"/> and <see cref="Yeti.Timing.Coroutines"/>
/// resources. Needs nothing.</description></item>
/// <item><term><see cref="Persistence"/></term><description><see cref="Yeti.Persistence.PersistencePlugin"/>: the
/// <see cref="Yeti.Persistence.SaveGames"/> resource. Needs nothing.
/// <see cref="Yeti.Persistence.PersistenceAppExtensions.AddSettings{T}(App)"/> needs it.</description></item>
/// <item><term><see cref="Scripts"/></term><description><see cref="Yeti.Scripting.ScriptsPlugin"/>: the
/// <see cref="Yeti.Scripting.ScriptRunner"/> resource that runs <see cref="Yeti.Scripting.Script"/>s. Needs nothing;
/// uses the asset server for script asset fields and <see cref="Yeti.Timing.Coroutines"/> for script coroutines when they
/// are there. Costs nothing while no entity has scripts.</description></item>
/// </list>
/// <para>
/// A plugin whose requirement is missing throws <see cref="InvalidOperationException"/> naming it when it builds.
/// Nothing in Core needs <see cref="Transforms"/>, <see cref="Input"/>, <see cref="Timing"/>, <see cref="Scripts"/>,
/// <see cref="Persistence"/> or <see cref="CrashReports"/>, so a headless tool can turn them all off.
/// </para>
/// </remarks>
[Flags]
public enum DefaultPlugins
{
    /// <summary>No built-in plugins: the app has only its world, time and resources.</summary>
    None = 0,
    /// <summary><see cref="Yeti.Transforms.TransformPlugin"/>.</summary>
    Transforms = 1 << 0,
    /// <summary><see cref="Yeti.Input.InputPlugin"/>.</summary>
    Input = 1 << 1,
    /// <summary><see cref="Yeti.Assets.AssetsPlugin"/>.</summary>
    Assets = 1 << 2,
    /// <summary><see cref="Yeti.Scenes.ScenesPlugin"/>; needs an asset server (<see cref="Assets"/>).</summary>
    Scenes = 1 << 3,
    /// <summary><see cref="Yeti.Timing.TimingPlugin"/>.</summary>
    Timing = 1 << 4,
    /// <summary><see cref="Yeti.Persistence.PersistencePlugin"/>.</summary>
    Persistence = 1 << 5,
    /// <summary><see cref="Yeti.Scripting.ScriptsPlugin"/> (entity scripts, D-037).</summary>
    Scripts = 1 << 6,
    /// <summary><see cref="Yeti.Diagnostics.CrashReportPlugin"/> (crash reports, D-075).</summary>
    CrashReports = 1 << 7,
    /// <summary>Every built-in plugin (the default).</summary>
    All = Transforms | Input | Assets | Scenes | Timing | Persistence | Scripts | CrashReports,
}
