using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Input;
using Yeti.Persistence;
using Yeti.Scenes;

namespace Yeti.Testing;

/// <summary>Settings for <see cref="TestApp.Create(TestAppOptions, Action{App}?)"/>. Every value has a default.</summary>
public sealed record TestAppOptions
{
    /// <summary>The fixed simulation rate (default 60 Hz, as <see cref="AppConfig.FixedHz"/>).</summary>
    public double FixedHz { get; init; } = 60;

    /// <summary>The seed of <see cref="TestApp.Random"/> (default 0).</summary>
    public int Seed { get; init; }

    /// <summary>Which built-in plugins the app gets (default <see cref="Yeti.DefaultPlugins.All"/>).</summary>
    public DefaultPlugins DefaultPlugins { get; init; } = DefaultPlugins.All;

    /// <summary>The app name (default <c>"Yeti Test"</c>).</summary>
    public string Name { get; init; } = "Yeti Test";

    /// <summary>
    /// A real asset folder to read from, under the in-memory files (which override it), e.g. the game's
    /// <c>assets</c> directory, so tests load the game's own scenes. <c>null</c> (the default) means memory only, with
    /// a made-up root that never touches the disk. The disk layer is not watched, so hot reload stays deterministic.
    /// </summary>
    public string? AssetDirectory { get; init; }

    /// <summary>The in-memory asset files; <c>null</c> (the default) creates an empty one. Pass one to add files before plugins build.</summary>
    public MemoryFileProvider? Files { get; init; }

    /// <summary>The save storage; <c>null</c> (the default) creates an empty <see cref="MemorySaveStorage"/>.</summary>
    public ISaveStorage? Saves { get; init; }

    /// <summary>
    /// Hot reload of the in-memory files (default on, with no debounce): a change written to <see cref="TestApp.Files"/>
    /// reloads its assets in the next frame's asset update.
    /// </summary>
    public bool HotReload { get; init; } = true;

    /// <summary>Also print log messages to the console (default false; they are always collected in <see cref="TestApp.Log"/>).</summary>
    public bool EchoLog { get; init; }

    /// <summary>Plugins added before the built-ins (see <see cref="AppConfig.EarlyPlugins"/>).</summary>
    public IReadOnlyList<IPlugin> EarlyPlugins { get; init; } = [];

    /// <summary>A last change to the <see cref="AppConfig"/> the test app builds, for settings not listed here.</summary>
    public Func<AppConfig, AppConfig>? Config { get; init; }
}

/// <summary>
/// A headless <see cref="App"/> for tests (D-043: gameplay tests without the editor): deterministic fixed steps and no
/// wall clock, a seeded <see cref="Random"/>, in-memory asset files and saves, simulated input, and helpers to load
/// scenes, find entities and assert. Works with any test framework; failed assertions throw
/// <see cref="TestAssertionException"/>.
/// </summary>
/// <remarks>
/// <para>
/// <code>
/// using var test = TestApp.Create(app => app.AddPlugin&lt;MyGamePlugin&gt;());
/// test.Input.Press("Jump");
/// test.Step(10);
/// test.AssertExists&lt;Airborne&gt;();
/// </code>
/// </para>
/// <para>
/// <b>Time.</b> The app is started (<see cref="App.Startup"/>) by <see cref="Create(Action{App}?)"/> and only moves when
/// you step it: <see cref="Step"/> runs frames of exactly one fixed step, <see cref="StepFixed"/> runs a number of fixed
/// steps, <see cref="StepSeconds"/> covers a span of game time. Nothing reads the real clock, so a test gives the same
/// result on every run. <see cref="WaitForAssets"/> is the exception that waits on the thread pool for background loads,
/// running zero-length frames meanwhile (game time doesn't move).
/// </para>
/// <para>
/// <b>Assets and saves</b> live in memory (<see cref="Files"/>, <see cref="Saves"/>), unless
/// <see cref="TestAppOptions.AssetDirectory"/> adds a real folder under them. Use <see cref="SaveScene"/>: the engine's
/// own <see cref="Scenes.Scenes.Save(World, string)"/> and <see cref="DataAssets.Save{T}"/> write to the disk.
/// </para>
/// <para>Dispose it to shut the app down (<see cref="App.Shutdown"/>).</para>
/// </remarks>
public sealed class TestApp : IDisposable
{
    private const string FakeRootName = "yeti-testapp-assets";
    private readonly TestInput? _input;
    private bool _disposed;

    private TestApp(App app, MemoryFileProvider files, ISaveStorage saves, Random random, TestLog log, TestInput? input)
    {
        App = app;
        Files = files;
        Saves = saves;
        Random = random;
        Log = log;
        _input = input;
    }

    /// <summary>Creates and starts a test app with the default <see cref="TestAppOptions"/>.</summary>
    /// <param name="configure">Adds the game's plugins and systems before the app starts (it receives the app).</param>
    public static TestApp Create(Action<App>? configure = null) => Create(new TestAppOptions(), configure);

    /// <summary>Creates and starts a test app.</summary>
    /// <param name="options">Rate, seed, plugins, files and saves.</param>
    /// <param name="configure">Adds the game's plugins and systems before the app starts (it receives the app).</param>
    public static TestApp Create(TestAppOptions options, Action<App>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = options.AssetDirectory != null
            ? Path.GetFullPath(options.AssetDirectory)
            : Path.Combine(Path.GetTempPath(), FakeRootName, "assets");
        var files = options.Files ?? new MemoryFileProvider(root);
        if (options.Files != null) root = files.Root;
        IFileProvider provider = options.AssetDirectory != null
            ? new LayeredFileProvider(files, new UnwatchedDisk())
            : files;
        var saves = options.Saves ?? new MemorySaveStorage();
        var log = new TestLog();

        var config = new AppConfig
        {
            Name = options.Name,
            FixedHz = options.FixedHz,
            DefaultPlugins = options.DefaultPlugins,
            EarlyPlugins = options.EarlyPlugins,
            SaveStorage = saves,
            // Never the player's folder: FileSaveStorage isn't used, but games may read DataDirectory.
            DataDirectory = Path.Combine(Path.GetTempPath(), FakeRootName, "data"),
            Assets = new AssetConfig
            {
                Root = root,
                Files = provider,
                HotReload = options.HotReload,
                HotReloadDelayMs = 0,
                MainThreadBudgetMs = 60_000, // finish everything that is ready each frame, independent of machine speed
                PackFile = "",
            },
            ConfigureLogging = builder =>
            {
                builder.ClearProviders();
                builder.SetMinimumLevel(LogLevel.Trace);
                builder.AddProvider(new TestLog.Provider(log, options.EchoLog));
            },
        };
        if (options.Config != null) config = options.Config(config);

        var app = new App(config);
        var random = new Random(options.Seed);
        app.Resources.Insert(random);
        TestInput? input = null;
        if (app.Resources.TryGet<InputDevices>(out var devices))
        {
            input = new TestInput(devices, app.Resources.TryGet<InputActions>(out var actions) ? actions : null);
            // Engine order, added after InputPlugin: runs right after BeginFrame, like a platform backend.
            app.AddSystem(Phase.First, new Systems.ActionSystem(input.Apply), SystemOrder.Engine);
        }
        configure?.Invoke(app);
        app.Startup();
        return new TestApp(app, files, saves, random, log, input);
    }

    /// <summary>The app under test.</summary>
    public App App { get; }

    /// <summary>The app's world.</summary>
    public World World => App.World;

    /// <summary>The app's resources.</summary>
    public Resources Resources => App.Resources;

    /// <summary>The app's time.</summary>
    public Time Time => App.Time;

    /// <summary>The in-memory asset files (the asset root is <see cref="MemoryFileProvider.Root"/>).</summary>
    public MemoryFileProvider Files { get; }

    /// <summary>Where save games and settings go (<see cref="MemorySaveStorage"/> unless the options gave another).</summary>
    public ISaveStorage Saves { get; }

    /// <summary>A seeded random generator (<see cref="TestAppOptions.Seed"/>), also inserted as the app's <see cref="System.Random"/> resource.</summary>
    public Random Random { get; }

    /// <summary>Everything the app logged.</summary>
    public TestLog Log { get; }

    /// <summary>Simulated input.</summary>
    /// <exception cref="InvalidOperationException">The app has no input (<see cref="DefaultPlugins.Input"/> left out).</exception>
    public TestInput Input => _input ?? throw new InvalidOperationException("The test app has no InputDevices (DefaultPlugins.Input was left out).");

    /// <summary>The asset server.</summary>
    /// <exception cref="InvalidOperationException">There is none (<see cref="DefaultPlugins.Assets"/> left out).</exception>
    public AssetServer Assets => Require<AssetServer>("DefaultPlugins.Assets");

    /// <summary>The scenes resource.</summary>
    /// <exception cref="InvalidOperationException">There is none (<see cref="DefaultPlugins.Scenes"/> left out).</exception>
    public Scenes.Scenes Scenes => Require<Scenes.Scenes>("DefaultPlugins.Scenes");

    /// <summary>Gets a resource.</summary>
    /// <exception cref="KeyNotFoundException">It isn't registered.</exception>
    public T Get<T>() where T : class => App.Resources.Get<T>();

    // ---------------------------------------------------------------- stepping

    /// <summary>
    /// Runs <paramref name="frames"/> frames, each one fixed step long (<see cref="Time.FixedDelta"/> of real time), so
    /// at normal speed each frame runs exactly one fixed step.
    /// </summary>
    /// <returns>This test app, for chaining.</returns>
    public TestApp Step(int frames = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        for (var i = 0; i < frames; i++) App.Update(Time.FixedDelta);
        return this;
    }

    /// <summary>Runs one frame of <paramref name="realDelta"/> seconds (0 runs the variable phases without advancing time).</summary>
    /// <returns>This test app, for chaining.</returns>
    public TestApp Frame(double realDelta)
    {
        App.Update(realDelta);
        return this;
    }

    /// <summary>
    /// Runs exactly <paramref name="steps"/> fixed steps, one per frame, whatever <see cref="Time.Scale"/> is. While
    /// <see cref="Time.Paused"/>, each step is a <see cref="Time.StepOnce"/> frame.
    /// </summary>
    /// <returns>This test app, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The time scale is 0, so no fixed step can run.</exception>
    public TestApp StepFixed(int steps)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(steps);
        for (var i = 0; i < steps; i++)
        {
            var before = Time.FixedTick;
            if (Time.Paused)
            {
                Time.StepOnce();
                App.Update(0);
            }
            else
            {
                if (Time.Scale <= 0) throw new InvalidOperationException("Time.Scale is 0: no fixed step can run. Pause instead, or set a scale.");
                // Real time for one scaled step, a hair over so rounding never leaves it short; split by the frame clamp.
                var real = Time.FixedDelta / Time.Scale * (1 + 1e-9);
                for (var guard = 0; Time.FixedTick == before && !Time.Paused && guard < 10_000; guard++)
                    App.Update(Math.Min(real, App.Config.MaxFrameDelta));
            }
            if (Time.FixedTick == before)
                throw new InvalidOperationException("No fixed step ran: a system paused time or set its scale to 0 during the step.");
        }
        return this;
    }

    /// <summary>
    /// Advances <paramref name="seconds"/> of real time in frames of at most one fixed step (the last one shorter), as a
    /// steady game loop would.
    /// </summary>
    /// <returns>This test app, for chaining.</returns>
    public TestApp StepSeconds(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "Seconds must be finite and non-negative.");
        var whole = (long)Math.Floor(seconds / Time.FixedDelta + 1e-9);
        for (var i = 0L; i < whole; i++) App.Update(Time.FixedDelta);
        var rest = seconds - whole * Time.FixedDelta;
        if (rest > 1e-12) App.Update(rest);
        return this;
    }

    /// <summary>
    /// Runs zero-length frames until the asset server has nothing loading (background loads, hot reloads), so their
    /// events reach the app's systems. Waits on the thread pool, not on game time, which doesn't move.
    /// </summary>
    /// <param name="timeoutSeconds">Real seconds to wait before failing (a guard against a stuck loader).</param>
    /// <returns>This test app, for chaining.</returns>
    /// <exception cref="TimeoutException">Loads were still running after <paramref name="timeoutSeconds"/>.</exception>
    public TestApp WaitForAssets(double timeoutSeconds = 10)
    {
        var assets = Assets;
        var clock = Stopwatch.StartNew();
        App.Update(0); // apply pending file changes and publish what finished
        while (assets.PendingCount > 0)
        {
            if (clock.Elapsed.TotalSeconds > timeoutSeconds)
                throw new TimeoutException($"{assets.PendingCount} asset loads were still running after {timeoutSeconds} s.");
            Thread.Yield();
            App.Update(0);
        }
        return this;
    }

    // ---------------------------------------------------------------- scenes

    /// <summary>
    /// Writes scene JSON to the in-memory file <paramref name="path"/> and loads it now (fresh, if it was cached, so
    /// linked instances of it refresh at once).
    /// </summary>
    /// <param name="path">The scene's path, relative to the asset root.</param>
    /// <param name="json">The scene JSON.</param>
    /// <returns>The loaded scene (one reference).</returns>
    public SceneHandle LoadScene(string path, string json)
    {
        // Not through the watcher: the fresh load below reads it now, and a pending change would reload it again later.
        Files.Write(path, Encoding.UTF8.GetBytes(json), notify: false);
        return Scenes.Load(path, fresh: true);
    }

    /// <summary>
    /// Copies a scene file from the disk into memory (under its file name) and loads it. Asset paths in it resolve
    /// against the in-memory root, plus <see cref="TestAppOptions.AssetDirectory"/> when set.
    /// </summary>
    /// <param name="diskFile">The scene file.</param>
    /// <returns>The loaded scene (one reference).</returns>
    public SceneHandle LoadSceneFile(string diskFile) => Scenes.Load(Files.CopyFromDisk(diskFile), fresh: true);

    /// <summary>Spawns a loaded scene into the world and returns its root.</summary>
    public Entity Spawn(SceneHandle scene, SpawnOptions options = SpawnOptions.None) => Scenes.Spawn(scene, World, default, options);

    /// <summary>
    /// Spawns a loaded scene's top-level entities without a wrapping root (<see cref="Scenes.Scenes.SpawnAll(SceneHandle, World, Span{Entity}, Entity, SpawnOptions)"/>),
    /// as a level is opened, and returns them in file order.
    /// </summary>
    public Entity[] SpawnAll(SceneHandle scene, SpawnOptions options = SpawnOptions.None) => SpawnAll(Scenes.Get(scene), options);

    /// <summary>
    /// <see cref="SpawnAll(SceneHandle, SpawnOptions)"/> for a scene that isn't an asset, e.g. a session snapshot read
    /// with <see cref="Scenes.Scenes.Load(Stream, string?)"/>.
    /// </summary>
    public Entity[] SpawnAll(Scene scene, SpawnOptions options = SpawnOptions.None)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var roots = new Entity[scene.RootCount];
        Scenes.SpawnAll(scene, World, roots, default, options);
        return roots;
    }

    /// <summary>Loads scene JSON (as <paramref name="path"/>) and spawns it; returns the root.</summary>
    public Entity SpawnScene(string json, string path = "test.scene.json", SpawnOptions options = SpawnOptions.None) =>
        Spawn(LoadScene(path, json), options);

    /// <summary>
    /// Saves the whole world (or <paramref name="roots"/>) as scene JSON into the in-memory file
    /// <paramref name="path"/>, which hot-reloads anything loaded from it. Returns the JSON.
    /// </summary>
    public string SaveScene(string path, SceneSaveOptions? options = null, params Entity[] roots)
    {
        var json = SceneJson(options, roots);
        Files.Write(path, json);
        return json;
    }

    /// <summary>The world (or <paramref name="roots"/>) as scene JSON, without writing anything.</summary>
    public string SceneJson(SceneSaveOptions? options = null, params Entity[] roots)
    {
        using var stream = new MemoryStream();
        if (roots.Length == 0) Scenes.Save(World, stream, options ?? SceneSaveOptions.Default);
        else Scenes.Save(World, stream, roots, options ?? SceneSaveOptions.Default);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // ---------------------------------------------------------------- queries and assertions

    /// <summary>The only live entity named <paramref name="name"/>.</summary>
    /// <exception cref="TestAssertionException">There is none, or more than one.</exception>
    public Entity Find(string name) => WorldAssert.AssertNamed(World, name);

    /// <summary>Every live entity named <paramref name="name"/>, by id.</summary>
    public IReadOnlyList<Entity> FindAll(string name) => WorldAssert.Named(World, name);

    /// <summary>Every live entity with <typeparamref name="T"/>, by id.</summary>
    public IReadOnlyList<Entity> All<T>() where T : struct, IComponent => WorldAssert.All<T>(World);

    /// <summary>The number of live entities with <typeparamref name="T"/>.</summary>
    public int Count<T>() where T : struct, IComponent => WorldAssert.Count<T>(World);

    /// <summary>Asserts an entity with <typeparamref name="T"/> exists; returns the first (lowest id).</summary>
    /// <exception cref="TestAssertionException">None does.</exception>
    public Entity AssertExists<T>() where T : struct, IComponent => WorldAssert.AssertExists<T>(World);

    /// <summary>Asserts no entity has <typeparamref name="T"/>.</summary>
    /// <exception cref="TestAssertionException">Some have.</exception>
    public void AssertNone<T>() where T : struct, IComponent => WorldAssert.AssertNone<T>(World);

    /// <summary>Asserts exactly <paramref name="expected"/> entities have <typeparamref name="T"/>.</summary>
    /// <exception cref="TestAssertionException">The count differs.</exception>
    public void AssertCount<T>(int expected) where T : struct, IComponent => WorldAssert.AssertCount<T>(World, expected);

    /// <summary>Shuts the app down (shutdown callbacks run, the asset server is disposed). Safe to call twice.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        App.Shutdown();
    }

    private T Require<T>(string flag) where T : class =>
        App.Resources.TryGet<T>(out var value)
            ? value
            : throw new InvalidOperationException($"The test app has no {typeof(T).Name} ({flag} was left out).");

    /// <summary>The disk, without watching: real asset folders don't make hot reload nondeterministic.</summary>
    private sealed class UnwatchedDisk : IFileProvider
    {
        public bool Exists(string path) => DiskFileProvider.Instance.Exists(path);
        public Stream OpenRead(string path) => DiskFileProvider.Instance.OpenRead(path);
        public byte[] ReadAllBytes(string path) => DiskFileProvider.Instance.ReadAllBytes(path);
        public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true) => DiskFileProvider.Instance.EnumerateFiles(directory, recursive);
    }
}
