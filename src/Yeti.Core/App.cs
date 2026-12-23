using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;

namespace Yeti;

/// <summary>
/// The root of a Yeti program: one ECS world, its systems grouped by <see cref="Phase"/>,
/// shared <see cref="Resources"/>, and a runner that drives the loop.
/// </summary>
/// <remarks>
/// Lifecycle: configure (add plugins and systems) → <see cref="Run"/> → the runner calls
/// <see cref="Startup"/>, then <see cref="Update"/>/<see cref="Render"/> each frame, then
/// <see cref="Shutdown"/>.
/// </remarks>
public sealed class App
{
    /// <summary>Where the app is in its life.</summary>
    private enum State { Building, Running, Stopped }

    private static readonly int PhaseCount = Enum.GetValues<Phase>().Length;

    // Indexed by (int)Phase. A plain list per phase: running a phase is one loop with no indirection.
    private readonly List<GameSystem>[] _phases;
    private readonly ReadOnlyCollection<GameSystem>[] _phaseViews;
    private int _runningPhase = -1; // the phase RunPhase is iterating, or -1
    private int _runningIndex;      // its current system index
    private readonly HashSet<Type> _pluginTypes = new();
    private readonly List<Action<App>> _startup = new();
    private readonly List<Action<App>> _shutdown = new();
    private readonly List<Action<App>> _run = new();
    private readonly ILoggerFactory _loggerFactory;
    private State _state = State.Building;
    private double _accumulator;
    private long _firstFixedFrame; // the frame that ran the first fixed steps; 0 until then
    private readonly Diagnostics.FrameProfiler _profiler = new();

    /// <summary>Creates an app. It runs headless unless a plugin replaces <see cref="Runner"/>.</summary>
    public App(AppConfig? config = null)
    {
        Config = config ?? new AppConfig();
        if (Config.FixedHz <= 0) throw new ArgumentOutOfRangeException(nameof(config), "FixedHz must be positive.");

        World = new World();
        Time = new Time(1.0 / Config.FixedHz);

        _loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.AddSimpleConsole(o =>
            {
                o.SingleLine = true;
                o.TimestampFormat = "HH:mm:ss ";
            });
            Config.ConfigureLogging?.Invoke(builder);
        });
        Log = _loggerFactory.CreateLogger(Config.Name);

        _phases = new List<GameSystem>[PhaseCount];
        _phaseViews = new ReadOnlyCollection<GameSystem>[PhaseCount];
        for (var i = 0; i < PhaseCount; i++)
        {
            _phases[i] = new List<GameSystem>();
            _phaseViews[i] = _phases[i].AsReadOnly();
        }

        Resources.Insert(Time);
        Resources.Insert(World);
        Resources.Insert(_loggerFactory);
        Resources.Insert(_profiler); // off until a tool or the game enables it

        // Replacements first: AddPlugin skips a type that is already present, and built-ins that need a resource
        // (Scenes needs an AssetServer) find the replacement's.
        foreach (var plugin in Config.EarlyPlugins)
            AddPlugin(plugin);

        // Built-in plugins, added before the game's so their systems run before any game system in each phase.
        var defaults = Config.DefaultPlugins;
        // Crash reports first, so its log ring holds what the other plugins log while they build.
        if ((defaults & DefaultPlugins.CrashReports) != 0) AddPlugin<Diagnostics.CrashReportPlugin>();
        // Transforms: the FixedUpdate snapshot must precede gameplay; propagation leads PostUpdate.
        if ((defaults & DefaultPlugins.Transforms) != 0) AddPlugin<Transforms.TransformPlugin>();
        // Input on client and server alike. On a server nothing writes the devices, so all actions stay neutral.
        if ((defaults & DefaultPlugins.Input) != 0) AddPlugin<Input.InputPlugin>();
        // The asset server; client packages register GPU loaders on it, servers only data loaders.
        if ((defaults & DefaultPlugins.Assets) != 0) AddPlugin<Assets.AssetsPlugin>();
        if ((defaults & DefaultPlugins.Scenes) != 0) AddPlugin<Scenes.ScenesPlugin>();
        if ((defaults & DefaultPlugins.Timing) != 0) AddPlugin<Timing.TimingPlugin>();
        if ((defaults & DefaultPlugins.Persistence) != 0) AddPlugin<Persistence.PersistencePlugin>();
        if ((defaults & DefaultPlugins.Scripts) != 0) AddPlugin<Scripting.ScriptsPlugin>();
    }

    /// <summary>Settings this app was created with.</summary>
    public AppConfig Config { get; }

    /// <summary>The ECS world.</summary>
    public World World { get; }

    /// <summary>Shared singletons.</summary>
    public Resources Resources { get; } = new();

    /// <summary>Frame and simulation timing.</summary>
    public Time Time { get; }

    /// <summary>The app-level logger.</summary>
    public ILogger Log { get; }

    /// <summary>Creates a logger for a category, e.g. a plugin or system.</summary>
    public ILogger CreateLogger<T>() => _loggerFactory.CreateLogger<T>();

    /// <summary>
    /// The frame profiler (also in <see cref="Resources"/>): per-phase and per-system timings, off by default. See
    /// <see cref="Diagnostics.FrameProfiler"/>.
    /// </summary>
    public Diagnostics.FrameProfiler Profiler => _profiler;

    /// <summary>Drives the main loop. Defaults to <see cref="HeadlessRunner"/>.</summary>
    public IAppRunner Runner { get; set; } = new HeadlessRunner();

    /// <summary>True from <see cref="Startup"/> until an exit is requested.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>
    /// Raised by <see cref="NotifyWorldRestored"/>: entities were deleted and recreated outside the normal frame (an
    /// editor's Stop or undo, a save loaded mid-frame), so engine state mirrored from components is stale.
    /// </summary>
    /// <remarks>
    /// Plugins that mirror entities into a backend subscribe to it and bring that mirror up to date at once, without
    /// advancing anything: the physics plugins create, update and remove bodies to match the components (no simulation
    /// step, no collision events), so queries such as raycasts made later in the same frame see the restored world.
    /// </remarks>
    public event Action<App>? WorldRestored;

    /// <summary>
    /// Tells plugins that the world's entities were restored or replaced in bulk (see <see cref="WorldRestored"/>). Call
    /// it after recreating entities outside the normal update, e.g. after restoring a snapshot. Cheap when nothing
    /// subscribes; safe to call more than once.
    /// </summary>
    public void NotifyWorldRestored() => WorldRestored?.Invoke(this);

    /// <summary>
    /// Adds a plugin, ignoring repeats of the same type: if a plugin of type <typeparamref name="T"/> was already
    /// added (e.g. a configured replacement from <see cref="AppConfig.EarlyPlugins"/>), nothing happens.
    /// </summary>
    public App AddPlugin<T>() where T : IPlugin, new() => HasPlugin<T>() ? this : AddPlugin(new T());

    /// <summary>
    /// Adds a plugin instance, ignoring repeats of the same type: the first instance of a type wins, so a game can
    /// add its own configured instance before the code that would add the default one.
    /// </summary>
    public App AddPlugin(IPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        EnsureBuilding();
        if (_pluginTypes.Add(plugin.GetType()))
            plugin.Build(this);
        return this;
    }

    /// <summary>Whether a plugin of type <typeparamref name="T"/> was added.</summary>
    public bool HasPlugin<T>() where T : IPlugin => _pluginTypes.Contains(typeof(T));

    internal bool HasPlugin(Type type) => _pluginTypes.Contains(type);

    /// <summary>The plugins <see cref="ProjectPackages"/> added, not the game's code.</summary>
    internal HashSet<Type> PackagePlugins { get; } = [];

    /// <summary>The settings types the game's code passed to a plugin itself.</summary>
    internal HashSet<Type> SettingsFromCode { get; } = [];

    private bool _packagesAdded;

    /// <summary>Adds the project's packages, once, after everything the game's code added.</summary>
    private void AddProjectPackages()
    {
        if (_packagesAdded || !Config.UseProjectPackages) return;
        _packagesAdded = true;
        ProjectPackages.Build(this);
    }

    /// <summary>
    /// Adds a system to a phase. Systems in a phase run sorted by <paramref name="order"/> (see
    /// <see cref="SystemOrder"/>); systems with the same order run in the order they were added.
    /// </summary>
    /// <param name="phase">The phase to run in.</param>
    /// <param name="system">The system. An instance can be added only once.</param>
    /// <param name="order">Where in the phase it runs. Built-in systems use <see cref="SystemOrder.Engine"/>, the
    /// physics step <see cref="SystemOrder.Physics"/>, and the client's render passes <see cref="SystemOrder.Final"/>.</param>
    /// <remarks>Systems may also be added while the app runs. One added to the phase that is currently running
    /// runs later in that same update if its position is after the running system, otherwise from the next update.</remarks>
    /// <exception cref="InvalidOperationException">The system was already added to an app.</exception>
    public App AddSystem(Phase phase, GameSystem system, int order = SystemOrder.Default)
    {
        ArgumentNullException.ThrowIfNull(system);
        system.Attach(this, order);
        var systems = _phases[(int)phase];
        // Stable: insert after every system whose order is <= this one.
        var index = systems.Count;
        while (index > 0 && systems[index - 1].Order > order)
            index--;
        systems.Insert(index, system);
        if ((int)phase == _runningPhase && index <= _runningIndex)
            _runningIndex++; // keep the running loop on the same system
        return this;
    }

    /// <summary>The systems of a phase, in run order. Read-only; for inspection and tools.</summary>
    public IReadOnlyList<GameSystem> GetPhase(Phase phase) => _phaseViews[(int)phase];

    /// <summary>Registers a callback that runs once before the first update.</summary>
    public App OnStartup(Action<App> action)
    {
        EnsureBuilding();
        _startup.Add(action);
        return this;
    }

    /// <summary>
    /// Registers a callback that runs when <see cref="Run"/> hands control to the runner, before <see cref="Startup"/>.
    /// Unlike <see cref="OnStartup"/>, it doesn't run when a test drives the app itself (<see cref="Startup"/> and
    /// <see cref="Update"/> called directly), so it suits process-wide setup such as crash handlers and files on disk
    /// (<see cref="Diagnostics.CrashReports"/> arms here).
    /// </summary>
    public App OnRun(Action<App> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnsureBuilding();
        _run.Add(action);
        return this;
    }

    /// <summary>Registers a callback that runs once after the loop ends, in reverse order.</summary>
    public App OnShutdown(Action<App> action)
    {
        _shutdown.Add(action);
        return this;
    }

    /// <summary>Hands control to <see cref="Runner"/> and returns when the app exits.</summary>
    public void Run()
    {
        EnsureBuilding();
        AddProjectPackages(); // before the callbacks below, which a package may add to
        Log.LogInformation("Starting with {Runner}", Runner.GetType().Name);
        foreach (var action in _run)
            action(this);
        try
        {
            Runner.Run(this);
        }
        catch (Exception exception) when (NoteRunException(exception))
        {
            throw; // never reached: the filter only records the exception, and returns false
        }
    }

    /// <summary>Asks the runner to stop after the current frame, unless <see cref="ExitRequested"/> says no.</summary>
    public void RequestExit()
    {
        if (ExitRequested?.Invoke() != true) IsRunning = false;
    }

    /// <summary>
    /// Asked at every <see cref="RequestExit"/>: return true to stay, and do something else instead (ask about unsaved work, go
    /// back to a launcher). YetiEditor uses it so that a game's Quit button ends Play and not the editor. Null by default.
    /// </summary>
    public Func<bool>? ExitRequested { get; set; }

    /// <summary>Runs startup callbacks. Called by runners.</summary>
    public void Startup()
    {
        EnsureBuilding();
        AddProjectPackages(); // when a test drives the app without Run
        _state = State.Running;
        IsRunning = true;
        foreach (var action in _startup)
            action(this);
    }

    /// <summary>
    /// Advances one frame by <paramref name="realDelta"/> wall-clock seconds and runs the simulation
    /// phases, with <see cref="Phase.FixedUpdate"/> repeated as many times as the accumulated scaled
    /// time allows. Called by runners; also handy in tests.
    /// </summary>
    /// <remarks>
    /// The real delta is clamped to <see cref="AppConfig.MaxFrameDelta"/>, then scaled by
    /// <see cref="Yeti.Time.Scale"/> (or zeroed while <see cref="Yeti.Time.Paused"/>) to give
    /// <see cref="Yeti.Time.Delta"/>. Variable phases always run and get the scaled delta as
    /// <see cref="GameSystem.Delta"/>; fixed steps get <see cref="Yeti.Time.FixedDelta"/>. While paused no fixed
    /// steps run unless <see cref="Yeti.Time.StepOnce"/> was called, which runs exactly one.
    /// <see cref="Yeti.Time.Paused"/> is also honoured mid-frame: pausing in First/PreUpdate skips this
    /// frame's fixed steps, and pausing from a fixed system stops the remaining steps of the frame.
    /// </remarks>
    public void Update(double realDelta)
    {
        if (_state != State.Running) throw new InvalidOperationException("Call Startup() before Update().");
        if (_profiler.Enabled) _profiler.FrameBoundary();

        var real = double.IsNaN(realDelta) ? 0 : Math.Clamp(realDelta, 0, Config.MaxFrameDelta);
        var paused = Time.Paused;
        var stepRequested = Time.ConsumeStep();
        var delta = paused ? 0 : real * Time.Scale;

        Time.RealDelta = real;
        Time.RealElapsed += real;
        Time.Delta = delta;
        Time.Elapsed += delta;
        Time.Frame++;

        var frameDelta = (float)delta;
        RunPhase(Phase.First, frameDelta);
        RunPhase(Phase.PreUpdate, frameDelta);

        // A PreUpdate system (e.g. a pause menu) may have paused this frame; treat it as paused from here.
        paused |= Time.Paused;

        var steps = 0;
        if (paused)
        {
            // The accumulator and FixedAlpha stay frozen; a requested step runs on top of them.
            if (stepRequested && Time.Paused)
            {
                RunFixedStep();
                steps = 1;
            }
        }
        else
        {
            _accumulator += delta;
            // Re-check Paused so a fixed system that pauses stops the remaining steps of this frame.
            while (_accumulator >= Time.FixedDelta && steps < Config.MaxFixedStepsPerFrame && !Time.Paused)
            {
                _accumulator -= Time.FixedDelta;
                RunFixedStep();
                steps++;
            }
            if (steps > 0 && _firstFixedFrame == 0) _firstFixedFrame = Time.Frame;
            if (steps == Config.MaxFixedStepsPerFrame && _accumulator >= Time.FixedDelta)
            {
                if (!InStartupGrace())
                    Log.LogWarning("Simulation fell behind on frame {Frame}; dropped {Seconds:F3}s", Time.Frame, _accumulator);
                _accumulator %= Time.FixedDelta;
            }
            // Paused mid-frame, the leftover can exceed one step; it is kept for after unpausing.
            Time.FixedAlpha = Math.Min(_accumulator / Time.FixedDelta, 1.0);
            paused |= Time.Paused;
        }
        Time.FixedStepsThisFrame = steps;
        Time.PausedThisFrame = paused;

        RunPhase(Phase.Update, frameDelta);
        RunPhase(Phase.PostUpdate, frameDelta);
    }

    /// <summary>
    /// Whether this frame's catch-up is startup work rather than a hitch: every frame up to the one that ran the
    /// first fixed steps (their deltas cover startup, scene loading and the first render), plus
    /// <see cref="AppConfig.StartupGraceFrames"/> frames after it (whose deltas cover the first fixed steps, where
    /// physics worlds and streamed content are typically built).
    /// </summary>
    private bool InStartupGrace() =>
        _firstFixedFrame == 0 || Time.Frame <= _firstFixedFrame + Config.StartupGraceFrames;

    private void RunFixedStep()
    {
        Time.FixedElapsed += Time.FixedDelta;
        Time.FixedTick++;
        RunPhase(Phase.FixedUpdate, (float)Time.FixedDelta);
    }

    /// <summary>
    /// Runs the render phases with the frame's scaled <see cref="Yeti.Time.Delta"/>. They run while
    /// paused too. Called by rendering runners between begin/end of frame.
    /// </summary>
    public void Render()
    {
        var delta = (float)Time.Delta;
        RunPhase(Phase.Render, delta);
        RunPhase(Phase.RenderUI, delta);
    }

    /// <summary>Runs shutdown callbacks in reverse order. Called by runners.</summary>
    public void Shutdown()
    {
        if (_state == State.Stopped) return;
        _state = State.Stopped;
        IsRunning = false;
        for (var i = _shutdown.Count - 1; i >= 0; i--)
            _shutdown[i](this);
        Log.LogInformation("Stopped after {Frames} frames", Time.Frame);
        _loggerFactory.Dispose();
    }

    /// <summary>
    /// Runs every enabled system of <paramref name="phase"/> once with <paramref name="delta"/> as
    /// <see cref="GameSystem.Delta"/>. Engine-internal: the loop calls it, and benchmarks and tests use it to run
    /// a single phase.
    /// </summary>
    internal void RunPhase(Phase phase, float delta)
    {
        var systems = _phases[(int)phase];
        var outerPhase = _runningPhase;
        var outerIndex = _runningIndex;
        _runningPhase = (int)phase;
        // Profiling off: one flag test per phase, nothing per system.
        var profiler = _profiler.Enabled ? _profiler : null;
        var phaseMarker = profiler?.BeginPhase(phase) ?? -1;
        try
        {
            // Indexed through a field (not foreach) so a system may add systems to its own phase while it runs.
            for (_runningIndex = 0; _runningIndex < systems.Count; _runningIndex++)
            {
                var system = systems[_runningIndex];
                if (!system.Enabled) continue;
                if (profiler == null)
                {
                    system.Run(delta);
                    continue;
                }
                profiler.BeginSystem(system, phase);
                try
                {
                    system.Run(delta);
                }
                finally
                {
                    profiler.EndSystem(system);
                }
            }
        }
        catch (Exception exception) when (NoteSystemFault(exception, phase, systems))
        {
            throw; // never reached: the filter only records which system threw, and returns false
        }
        finally
        {
            if (phaseMarker >= 0) profiler!.End(phaseMarker);
            _runningPhase = outerPhase;
            _runningIndex = outerIndex;
        }
    }

    /// <summary>
    /// The last exception that escaped a system, with its phase and system, for crash reports. Written by an
    /// exception filter in <see cref="RunPhase"/>, which runs before any <c>finally</c> unwinds the loop, so it names the
    /// system that threw; nothing is written while no system throws.
    /// </summary>
    internal SystemFault? LastSystemFault { get; private set; }

    /// <summary>
    /// An exception escaping <see cref="Run"/>, recorded by an exception filter in the first pass, so it is already set
    /// while the runner's <c>finally</c> shuts the app down (crash reports write their report then). On .NET 10
    /// those <c>finally</c> blocks run before <see cref="AppDomain.UnhandledException"/> is raised.
    /// </summary>
    internal Exception? RunException { get; private set; }

    private bool NoteRunException(Exception exception)
    {
        RunException ??= exception;
        return false;
    }

    // An exception filter: it runs in the first pass, before inner finally blocks, so _runningIndex is the system that
    // threw. Nested phases see the same exception again on the way out; the innermost (first) record wins.
    private bool NoteSystemFault(Exception exception, Phase phase, List<GameSystem> systems)
    {
        if (!ReferenceEquals(LastSystemFault?.Exception, exception) && (uint)_runningIndex < (uint)systems.Count)
        {
            var type = systems[_runningIndex].GetType();
            LastSystemFault = new SystemFault(exception, phase, type.FullName ?? type.Name);
        }
        return false;
    }

    private void EnsureBuilding()
    {
        if (_state != State.Building)
            throw new InvalidOperationException("The app is already running; configure it before Run().");
    }
}

/// <summary>Where an exception escaped the loop: the phase and the system's type name.</summary>
internal sealed record SystemFault(Exception Exception, Phase Phase, string System);
