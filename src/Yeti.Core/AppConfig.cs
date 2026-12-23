using Microsoft.Extensions.Logging;

namespace Yeti;

/// <summary>Settings shared by all runners.</summary>
public sealed record AppConfig
{
    /// <summary>Application name, used for the window title and log category.</summary>
    public string Name { get; init; } = "Yeti App";

    /// <summary>Fixed simulation rate in Hz for <see cref="Phase.FixedUpdate"/>.</summary>
    public double FixedHz { get; init; } = 60;

    /// <summary>
    /// Maximum fixed steps per frame. Prevents the "spiral of death" when a frame is slow;
    /// leftover time is dropped.
    /// </summary>
    public int MaxFixedStepsPerFrame { get; init; } = 8;

    /// <summary>
    /// How many frames after the first frame that runs fixed steps still count as startup, so dropping their
    /// backlog isn't logged as "simulation fell behind". Default 1. Frames up to and including the first one with
    /// fixed steps are always exempt: their deltas cover startup, scene loading and the first render. The frames
    /// after it cover the first fixed steps, where physics worlds and streamed content are usually built. The backlog
    /// is still capped by <see cref="MaxFixedStepsPerFrame"/> and dropped as usual; only the warning is skipped. Set 0
    /// to warn from the frame after the first fixed steps, or raise it for a game that builds more over its opening frames.
    /// </summary>
    public int StartupGraceFrames { get; init; } = 1;

    /// <summary>Largest frame delta accepted, in seconds (e.g. after a breakpoint or a hitch).</summary>
    public double MaxFrameDelta { get; init; } = 0.25;

    /// <summary>Loop rate of the headless runner in Hz.</summary>
    public double HeadlessTickHz { get; init; } = 60;

    /// <summary>Extra logging setup (filters, providers). A single-line console logger is always added.</summary>
    public Action<ILoggingBuilder>? ConfigureLogging { get; init; }

    /// <summary>
    /// The per-user folder for save games (in its <c>saves</c> subfolder) and settings (<c>settings.json</c>), see
    /// <see cref="Persistence.SaveGames"/>. <c>null</c> (the default) means
    /// <c>ApplicationData/&lt;sanitised Name&gt;</c>: <c>%APPDATA%</c> on Windows, <c>~/.config</c> on Linux. Set it for
    /// tests, dedicated servers and portable installs.
    /// </summary>
    public string? DataDirectory { get; init; }

    /// <summary>Asset loading: root directory, file provider, hot reload and loader concurrency (see <see cref="Assets.AssetServer"/>).</summary>
    public Assets.AssetConfig Assets { get; init; } = new();

    /// <summary>
    /// Where save games and settings are kept. <c>null</c> (the default) means files in <see cref="DataDirectory"/>
    /// (<see cref="Persistence.FileSaveStorage"/>). Set it for cloud saves, encrypted saves, a console's save API, or
    /// memory in tests.
    /// </summary>
    public Persistence.ISaveStorage? SaveStorage { get; init; }

    /// <summary>
    /// Crash reporting (<see cref="Diagnostics.CrashReportPlugin"/>, on by default through
    /// <see cref="Yeti.DefaultPlugins.CrashReports"/>): the folder, how many reports are kept, the log ring, dumps, stderr
    /// and the upload hook. Every value has a documented default.
    /// </summary>
    public Diagnostics.CrashReportConfig CrashReports { get; init; } = new();

    /// <summary>
    /// Which built-in plugins the <see cref="App"/> constructor adds; <see cref="Yeti.DefaultPlugins.All"/> by default.
    /// Clear a flag to leave that plugin out, e.g. <c>DefaultPlugins.All &amp; ~DefaultPlugins.Input</c>. The
    /// <see cref="Yeti.DefaultPlugins"/> remarks list what each adds and needs.
    /// </summary>
    public DefaultPlugins DefaultPlugins { get; init; } = DefaultPlugins.All;

    /// <summary>
    /// Plugins the <see cref="App"/> constructor adds <b>before</b> the built-in ones, for replacing them. Two ways:
    /// <list type="bullet">
    /// <item>Add an instance of a built-in plugin's own type, configured differently: <see cref="App.AddPlugin(IPlugin)"/>
    /// skips a type already added, so the default one is then left out.</item>
    /// <item>Clear the built-in's flag in <see cref="DefaultPlugins"/> and add your own plugin here. Put it here rather
    /// than adding it after the constructor when a later built-in needs what it provides, e.g. a plugin that inserts its
    /// own <see cref="Assets.AssetServer"/> resource before <see cref="Scenes.ScenesPlugin"/> builds.</item>
    /// </list>
    /// Built-in plugins create their resources only if missing, so a replacement may also just insert a resource of the
    /// same type (an <see cref="Input.InputDevices"/>, an <see cref="Assets.AssetServer"/>) and keep the built-in systems.
    /// </summary>
    public IReadOnlyList<IPlugin> EarlyPlugins { get; init; } = [];

    /// <summary>
    /// Whether the app adds the plugins of the packages the project added in the editor (<see cref="ProjectPackages"/>)
    /// when it starts. True by default; false for a tool or a test that wants only what its own code adds.
    /// </summary>
    public bool UseProjectPackages { get; init; } = true;

    /// <summary>
    /// The input file applied at startup when it exists (<see cref="Input.InputMap"/>, made in the editor's Input panel), relative to
    /// the asset root. <c>controls.input.json</c> by default; empty for none.
    /// </summary>
    public string InputMap { get; init; } = Input.InputMap.DefaultPath;
}
