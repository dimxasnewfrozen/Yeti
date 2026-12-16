using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;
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
    private enum State { Building, Running, Stopped }

    private readonly Dictionary<Phase, SystemRoot> _phases = new();
    private readonly HashSet<Type> _pluginTypes = new();
    private readonly List<Action<App>> _startup = new();
    private readonly List<Action<App>> _shutdown = new();
    private readonly ILoggerFactory _loggerFactory;
    private State _state = State.Building;
    private double _accumulator;

    /// <summary>Creates an app. It runs headless unless a plugin replaces <see cref="Runner"/>.</summary>
    public App(AppConfig? config = null)
    {
        Config = config ?? new AppConfig();
        if (Config.FixedHz <= 0) throw new ArgumentOutOfRangeException(nameof(config), "FixedHz must be positive.");

        World = new EntityStore();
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

        foreach (var phase in Enum.GetValues<Phase>())
            _phases[phase] = new SystemRoot(World, phase.ToString());

        Resources.Insert(Time);
        Resources.Insert(World);
        Resources.Insert(_loggerFactory);
    }

    /// <summary>Settings this app was created with.</summary>
    public AppConfig Config { get; }

    /// <summary>The ECS world.</summary>
    public EntityStore World { get; }

    /// <summary>Shared singletons.</summary>
    public Resources Resources { get; } = new();

    /// <summary>Frame and simulation timing.</summary>
    public Time Time { get; }

    /// <summary>The app-level logger.</summary>
    public ILogger Log { get; }

    /// <summary>Creates a logger for a category, e.g. a plugin or system.</summary>
    public ILogger CreateLogger<T>() => _loggerFactory.CreateLogger<T>();

    /// <summary>Drives the main loop. Defaults to <see cref="HeadlessRunner"/>.</summary>
    public IAppRunner Runner { get; set; } = new HeadlessRunner();

    /// <summary>True from <see cref="Startup"/> until an exit is requested.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Adds a plugin, ignoring repeats of the same type.</summary>
    public App AddPlugin<T>() where T : IPlugin, new() => AddPlugin(new T());

    /// <summary>Adds a plugin instance, ignoring repeats of the same type.</summary>
    public App AddPlugin(IPlugin plugin)
    {
        EnsureBuilding();
        if (_pluginTypes.Add(plugin.GetType()))
            plugin.Build(this);
        return this;
    }

    /// <summary>Whether a plugin of type <typeparamref name="T"/> was added.</summary>
    public bool HasPlugin<T>() where T : IPlugin => _pluginTypes.Contains(typeof(T));

    /// <summary>Adds a system to a phase. Systems in a phase run in the order added.</summary>
    public App AddSystem(Phase phase, BaseSystem system)
    {
        _phases[phase].Add(system);
        return this;
    }

    /// <summary>The system group of a phase, for inspection or advanced ordering.</summary>
    public SystemGroup GetPhase(Phase phase) => _phases[phase];

    /// <summary>Registers a callback that runs once before the first update.</summary>
    public App OnStartup(Action<App> action)
    {
        EnsureBuilding();
        _startup.Add(action);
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
        Log.LogInformation("Starting with {Runner}", Runner.GetType().Name);
        Runner.Run(this);
    }

    /// <summary>Asks the runner to stop after the current frame.</summary>
    public void RequestExit() => IsRunning = false;

    /// <summary>Runs startup callbacks. Called by runners.</summary>
    public void Startup()
    {
        EnsureBuilding();
        _state = State.Running;
        IsRunning = true;
        foreach (var action in _startup)
            action(this);
    }

    /// <summary>
    /// Advances one frame by <paramref name="realDelta"/> seconds: runs the simulation phases,
    /// with <see cref="Phase.FixedUpdate"/> repeated as many times as the accumulated time allows.
    /// Called by runners; also handy in tests.
    /// </summary>
    public void Update(double realDelta)
    {
        if (_state != State.Running) throw new InvalidOperationException("Call Startup() before Update().");

        var delta = Math.Clamp(realDelta, 0, Config.MaxFrameDelta);
        Time.Delta = delta;
        Time.Elapsed += delta;
        Time.Frame++;

        var frameTick = new UpdateTick((float)delta, (float)Time.Elapsed);
        RunPhase(Phase.First, frameTick);
        RunPhase(Phase.PreUpdate, frameTick);

        _accumulator += delta;
        var steps = 0;
        while (_accumulator >= Time.FixedDelta && steps < Config.MaxFixedStepsPerFrame)
        {
            _accumulator -= Time.FixedDelta;
            Time.FixedElapsed += Time.FixedDelta;
            Time.FixedTick++;
            steps++;
            RunPhase(Phase.FixedUpdate, new UpdateTick((float)Time.FixedDelta, (float)Time.FixedElapsed));
        }
        if (steps == Config.MaxFixedStepsPerFrame && _accumulator >= Time.FixedDelta)
        {
            if (Time.Frame > 1) // the first frame includes startup/loading time; not a real hitch
                Log.LogWarning("Simulation fell behind; dropped {Seconds:F3}s", _accumulator);
            _accumulator %= Time.FixedDelta;
        }
        Time.FixedStepsThisFrame = steps;
        Time.FixedAlpha = _accumulator / Time.FixedDelta;

        RunPhase(Phase.Update, frameTick);
        RunPhase(Phase.PostUpdate, frameTick);
    }

    /// <summary>Runs the render phases. Called by rendering runners between begin/end of frame.</summary>
    public void Render()
    {
        var tick = new UpdateTick((float)Time.Delta, (float)Time.Elapsed);
        RunPhase(Phase.Render, tick);
        RunPhase(Phase.RenderUI, tick);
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

    private void RunPhase(Phase phase, UpdateTick tick)
    {
        var root = _phases[phase];
        if (root.ChildSystems.Count > 0)
            root.Update(tick);
    }

    private void EnsureBuilding()
    {
        if (_state != State.Building)
            throw new InvalidOperationException("The app is already running; configure it before Run().");
    }
}
