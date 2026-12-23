using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Client;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>
/// What survives a reload: the world (saved as a scene next to this file, SceneSaveOptions.Session, so authored
/// marks and ids survive), the scene path in the toolbar, whether it had unsaved changes, the editor camera and the
/// window size. Kept in <c>.yeti/session.json</c> in the project.
/// </summary>
internal sealed class SessionState
{
    public string? ScenePath { get; set; }
    public string? WorldScene { get; set; }
    /// <summary>The scene had unsaved changes: they come back with the world, still marked unsaved.</summary>
    public bool Dirty { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Is3D { get; set; }
    public bool ManualView { get; set; }
    public bool Init2D { get; set; }
    public float TargetX { get; set; }
    public float TargetY { get; set; }
    public float Zoom { get; set; } = 1;
    public bool Init3D { get; set; }
    public float PivotX { get; set; }
    public float PivotY { get; set; }
    public float PivotZ { get; set; }
    public float Yaw { get; set; }
    public float Pitch { get; set; }
    public float Distance { get; set; } = 10;
    /// <summary>When the reload started (UTC ticks), to report how long it took.</summary>
    public long ReloadStartedUtc { get; set; }
    public long BuildFinishedUtc { get; set; }
    /// <summary>The Create menu's item that waited for its packages: it is created after the reload.</summary>
    public string? Create { get; set; }
    /// <summary>--smoke-reload: the entity count before the reload, the type the edit added, and the file it added.</summary>
    public int SmokeEntities { get; set; }
    public string? SmokeType { get; set; }
    public string? SmokeFile { get; set; }
    /// <summary>--smoke-reload: the selected entity's authored id, and its X position before the undoable move.</summary>
    public int SmokeSelected { get; set; }
    public float SmokeMovedFromX { get; set; }

    public static string PathFor(YetiProject project) => Path.Combine(project.StateDirectory, "session.json");

    public static SessionState? Load(YetiProject project)
    {
        try
        {
            var path = PathFor(project);
            return File.Exists(path) ? JsonSerializer.Deserialize<SessionState>(File.ReadAllText(path), YetiProject.Json) : null;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Yeti editor: ignoring the reload session: {e.Message}");
            return null;
        }
    }

    public void Save(YetiProject project)
    {
        Directory.CreateDirectory(project.StateDirectory);
        File.WriteAllText(PathFor(project), JsonSerializer.Serialize(this, YetiProject.Json));
    }

    public void SetCamera(EditorCameraState c)
    {
        (Is3D, ManualView, Init2D, TargetX, TargetY, Zoom) = (c.Is3D, c.Manual, c.Init2D, c.Target.X, c.Target.Y, c.Zoom);
        (Init3D, PivotX, PivotY, PivotZ, Yaw, Pitch, Distance) = (c.Init3D, c.Pivot.X, c.Pivot.Y, c.Pivot.Z, c.Yaw, c.Pitch, c.Distance);
    }

    public EditorCameraState Camera() =>
        new(Is3D, ManualView, Init2D, new Vector2(TargetX, TargetY), Zoom, Init3D, new Vector3(PivotX, PivotY, PivotZ), Yaw, Pitch, Distance);
}

/// <summary>Project mode: one editor process with one game loaded (see <see cref="GameLoader"/>).</summary>
internal static class ProjectSession
{
    public static int Run(EditorOptions options)
    {
        var log = new OutputLog();
        YetiProject project;
        App app;
        ProjectHost host;
        try
        {
            project = YetiProject.Load(options.Project!);
            var dll = options.GameDll ?? BuildNow(project, log);
            var editorDll = project.EditorPluginsProjectPath is { } editorProject
                ? options.EditorDll ?? Dotnet.TargetPathAsync(editorProject).GetAwaiter().GetResult()
                  ?? throw new InvalidOperationException("Could not find the editor plugins project's output assembly.")
                : null;
            // Before the App: its World creates the ECS store, which fixes the component schema (GameLoader remarks).
            GameLoader.LoadEngine();
            var game = GameLoader.Load(dll, log);
            var plugin = GameLoader.CreatePlugin(game, project.GamePlugin);
            // The game's editor extensions: loaded the same way, before the first world (they may define components).
            var editorPlugins = new List<IPlugin>();
            if (editorDll != null)
            {
                var editorAssembly = GameLoader.Load(editorDll, log);
                foreach (var type in project.EditorPlugins!.Types)
                    editorPlugins.Add(GameLoader.CreatePlugin(editorAssembly, type, "\"editorPlugins.types\""));
                log.Add($"Editor plugins: {string.Join(", ", project.EditorPlugins.Types)} from {Path.GetFileName(editorDll)}");
            }
            var session = options.Restore ? SessionState.Load(project) : null;
            Directory.CreateDirectory(project.StateDirectory);

            app = new App(new AppConfig
            {
                Name = project.Name,
                // The source asset folder: scenes saved in the editor land in the project, not in bin/.
                Assets = new AssetConfig { Root = project.AssetsPath },
                ConfigureLogging = b => b.AddProvider(new OutputLoggerProvider(log)),
            });
            app.AddPlugin(new ClientPlugin(new WindowConfig
            {
                Title = project.Name + " - Yeti Editor",
                Width = session is { Width: > 0 } ? session.Width : 1600,
                Height = session is { Height: > 0 } ? session.Height : 900,
                ScaleWithDpi = session is not { Width: > 0 }, // a restored size is already in physical pixels
                Backend = options.CreateBackend(), // --backend
            }));
            app.AddPlugin(plugin);
            app.AddPlugin(new EditorPlugin(new EditorConfig
            {
                StartInEditMode = true,
                ShowFileMenu = false, // New Scene, Save Scene and Save Scene As are in ProjectHost's File menu
                ScenePath = project.StartupScene ?? "main.scene.json",
                PreferencesFile = Path.Combine(EditorPaths.UserDirectory, "preferences.json"),
                Overlay = new DebugOverlayConfig { StartVisible = false, LayoutFile = Path.Combine(project.StateDirectory, "layout.ini") },
            }));
            // After EditorPlugin, so EditorExtensions exists when they build.
            foreach (var editorPlugin in editorPlugins) app.AddPlugin(editorPlugin);
            RegisterEditorPackages(project);
            host = new ProjectHost(app, project, options, log, session, game, dll, editorDll);
        }
        catch (Exception e)
        {
            var message = e is TargetInvocationException { InnerException: { } inner } ? inner.Message : e.Message;
            log.Add("Could not open the project: " + message, OutputKind.Error);
            Supervisor.RequestRelaunch(["--error", "Could not open the project: " + message]);
            return Environment.ExitCode;
        }
        UiDriver.Install(app);
        using (host)
            app.Run();
        return Environment.ExitCode;
    }

    /// <summary>
    /// The packages' editor panels, and the client parts Play should show: the game's own code registers its shared ones
    /// when its assembly loads, but its client isn't loaded here. The app adds them when it starts.
    /// </summary>
    private static void RegisterEditorPackages(YetiProject project)
    {
        var packages = new PackageProject(project, PackageCatalog.Yeti);
        foreach (var part in packages.PartsForEditor())
        {
            foreach (var name in part.Settings)
                if (part.Find(name) is { } type && project.Packages!.Select(p => p.Settings?.GetValueOrDefault(name)).FirstOrDefault(static s => s != null) is { } json)
                    PackageHost.RegisterSettings(type, json.ToJsonString());
            if (part.Plugin != null && part.Find(part.Plugin) is { } plugin)
                PackageHost.Register(plugin, [.. part.Needs.Select(static n => Type.GetType(n, throwOnError: true)!)]);
        }
    }

    /// <summary>Started on the command line without a built DLL: build it first (output to the console).</summary>
    private static string BuildNow(YetiProject project, OutputLog log)
    {
        ProjectHost.SyncPackages(project.FilePath, log);
        if (Dotnet.BuildAsync(project.BuildProjectPath, log).GetAwaiter().GetResult() != 0)
            throw new InvalidOperationException($"{Path.GetFileName(project.BuildProjectPath)} doesn't build; see the output.");
        return Dotnet.TargetPathAsync(project.GameplayProjectPath).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Could not find the gameplay project's output assembly.");
    }
}
