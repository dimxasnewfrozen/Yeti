using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using ImGuiNET;
using Yeti.Editor;
using Yeti.Graphics;
using Widgets = Yeti.Editor.Ui;

namespace Yeti.EditorApp;

/// <summary>
/// The editor app around <see cref="EditorPlugin"/> in project mode: the File and Game menus (an ImGui layer drawn
/// before the editor's toolbar, which appends to the same menu bar), the Output panel, Rebuild &amp; Reload, Build &amp;
/// Run, Run Server + Clients, Publish (ProjectHost.Publish.cs), the packages (ProjectHost.Packages.cs), and the window title.
/// </summary>
internal sealed partial class ProjectHost : IImGuiLayer, IDisposable
{
    private const string RunDialog = "Run Server + Clients";

    private readonly App _app;
    private readonly YetiProject _project;
    private readonly EditorOptions _options;
    private readonly OutputLog _log;
    private readonly SessionState? _session;
    private readonly Assembly _game;
    private readonly string _gameDll;
    private readonly EditorState _state;
    private readonly Window _window;
    private readonly ProcessTracker _processes;
    private readonly RecentProjects _recent = RecentProjects.Load();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly string? _editorDll;
    private EditorContext? _context;

    private Task<int>? _reloadBuild;
    private long _reloadStarted;
    private volatile bool _codeChanged;
    private volatile string? _pendingStatus; // set by background tasks, shown by the main thread
    private volatile bool _runBusy;
    private string _shownScenePath = "";
    private bool _shownDirty;

    // Run Server + Clients dialog
    private bool _openRunDialog;
    private int _clientCount = 2, _port = 7777;
    private string _clientArgs = "";

    // Smoke checks
    private int _smokeStage;
    private double _smokeDeadline;

    public ProjectHost(App app, YetiProject project, EditorOptions options, OutputLog log, SessionState? session, Assembly game, string gameDll, string? editorDll)
    {
        _editorDll = editorDll;
        _app = app;
        _project = project;
        _options = options;
        _log = log;
        _session = session;
        _game = game;
        _gameDll = gameDll;
        _state = app.Resources.Get<EditorState>();
        _window = app.Resources.Get<Window>();
        _processes = new ProcessTracker(log, ChildProcesses.RecordPath(project.StateDirectory));

        var extensions = app.Resources.Get<EditorExtensions>();
        extensions.AddPanel(new OutputPanel(log), EditorDock.Bottom);
        AddPackagesPanel(extensions);
        extensions.ScriptFiles = this;
        extensions.CreateHost = this;
        StartingPoints.Register(extensions);
        var talkers = app.Resources.GetOrInsert(static () => new Dialogue.Editor.DialogueOwners());
        talkers.Find ??= static entity => entity.TryGet<Gameplay.Talk>(out var talk)
            ? (!string.IsNullOrWhiteSpace(talk.Name) ? talk.Name : entity.TryGet<Name>(out var name) && !string.IsNullOrWhiteSpace(name.Value) ? name.Value : "npc", talk.Dialogue) : null;
        talkers.Assign ??= static (context, entity, dialogue) => context.SetComponent(entity, entity.Get<Gameplay.Talk>() with { Dialogue = dialogue });
        SolidShapes.Register(app, extensions);
        extensions.AddGizmo(new GameplayGizmo());
        extensions.AddUpdate(ctx => _context = ctx);
        // A game's own Quit ends Play, once the frame is through.
        app.ExitRequested = () => !_leaving && _state.IsPlaying && (_gameQuit = true);
        extensions.AddUpdate(ctx =>
        {
            if (!_gameQuit) return;
            _gameQuit = false;
            _state.Stop();
            ctx.SetStatus("The game quit.");
        });
        extensions.AddToolbarIcon(Icons.Refresh, "Rebuild & Reload", _ => StartReload(),
            "Rebuild the game code and reload it (Ctrl+R). The world, scene and camera are kept.", _ => _codeChanged || _reloadBuild != null);
        if (project.ClientProjectPath != null)
            extensions.AddToolbarIcon(Icons.Gamepad, "Build & Run", _ => BuildAndRun(), "Build & Run: build the game's client and start it in its own window.");
        if (project.ClientProjectPath != null && project.ServerProjectPath != null)
            extensions.AddToolbarIcon(Icons.Server, "Run Server + Clients...", _ =>
            {
                if (Publishing) _context?.SetStatus("A publish is running: wait for it, or Cancel Publish.");
                else _openRunDialog = true;
            }, "Run Server + Clients: start the headless server and N clients connected to it on this machine.");

        // The window's close button asks about a running publish and unsaved changes, like File > Exit.
        _state.HostHandlesClose = true;
        _window.CloseRequested += request =>
        {
            request.Cancel = true; // exits through RequestExit once nothing needs asking (at once when nothing does)
            ConfirmPublishCancel("close the editor", () => _state.ConfirmUnsaved("close the editor", Exit));
        };

        var layers = app.Resources.Get<ImGuiLayers>();
        // Registered after EditorPlugin's startup callback, so the editor UI exists by now.
        app.OnStartup(_ =>
        {
            layers.List.Insert(0, this); // before the editor's toolbar: File and Game come first in the menu bar
            OpenInitialScene();
            AttachPendingScripts();
        });
        app.OnShutdown(_ =>
        {
            CancelPublish();
            _processes.StopAll();
            // A clean exit (not a reload, which just wrote a new session): the reload session's unsaved changes were
            // dealt with (saved, discarded, or restored and carried on), so don't offer them on the next open.
            if (!_relaunchingForReload) ConsumeSession();
        });

        foreach (var watched in project.EditorPluginsProjectPath is { } editorProject ? [project.GameplayProjectPath, editorProject] : new[] { project.GameplayProjectPath })
        {
            try
            {
                var watcher = new FileSystemWatcher(Path.GetDirectoryName(watched)!, "*.cs") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
                watcher.Changed += OnSourceChanged;
                watcher.Created += OnSourceChanged;
                watcher.Renamed += OnSourceChanged;
                watcher.Deleted += OnSourceChanged;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception e)
            {
                log.Add($"Not watching {Path.GetFileName(watched)} for changes: {e.Message}", OutputKind.Warning);
            }
        }
    }

    private void OnSourceChanged(object sender, FileSystemEventArgs e)
    {
        var path = e.FullPath.Replace('\\', '/');
        if (path.Contains("/obj/", StringComparison.OrdinalIgnoreCase) || path.Contains("/bin/", StringComparison.OrdinalIgnoreCase)) return;
        if (!_codeChanged) _pendingStatus = "Game code changed: Reload (Ctrl+R) to use it";
        _codeChanged = true;
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        _processes.Dispose();
    }

    private bool _relaunchingForReload;

    /// <summary>Where Rebuild &amp; Reload keeps the selection and undo history (<see cref="UndoHistoryFile"/>).</summary>
    private string HistoryPath => Path.Combine(_project.StateDirectory, "session.history.json");
    private SessionState? _offeredSession; // unsaved changes left by a session that ended without a clean exit
    private bool _openRestorePrompt;
    private const string RestorePrompt = "Restore unsaved changes?";

    /// <summary>
    /// The reload session left in <c>.yeti/</c> when it still holds unsaved changes nobody dealt with: marked dirty, its
    /// world file newer than the scene file. That happens when the editor started after a reload crashed (the new game
    /// code threw on start), so the changes were never restored.
    /// </summary>
    private static SessionState? UnclaimedSession(YetiProject project)
    {
        var session = SessionState.Load(project);
        if (session is not { Dirty: true, WorldScene: { } world } || !File.Exists(world)) return null;
        var scene = session.ScenePath is { Length: > 0 } path ? Path.Combine(project.AssetsPath, path) : null;
        if (scene != null && File.Exists(scene) && File.GetLastWriteTimeUtc(scene) >= File.GetLastWriteTimeUtc(world)) return null;
        return session;
    }

    /// <summary>Marks the reload session as dealt with: its world no longer counts as unsaved changes to offer.</summary>
    private void ConsumeSession()
    {
        try
        {
            var session = SessionState.Load(_project);
            if (session is not { Dirty: true }) return;
            session.Dirty = false;
            session.Save(_project);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Add("Could not update the reload session: " + e.Message, OutputKind.Warning);
        }
    }

    private void OpenInitialScene()
    {
        var restored = _session?.WorldScene is { } world && File.Exists(world);
        if (!restored && _options.Smoke == null && UnclaimedSession(_project) is { } unclaimed)
        {
            _offeredSession = unclaimed;
            _openRestorePrompt = true;
        }
        try
        {
            if (restored)
            {
                // The whole world as it was, runtime entities too; each comes back authored exactly when it was.
                _state.RestoreSession(_session!.WorldScene!, _session.Dirty);
                _state.ScenePath = _session.ScenePath ?? _state.ScenePath;
                _state.Ui?.Camera.Restore(_session.Camera());
                _state.RestoreHistory(HistoryPath); // the selection and undo history, by authored id
                var total = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - _session.ReloadStartedUtc).TotalSeconds;
                var build = TimeSpan.FromTicks(_session.BuildFinishedUtc - _session.ReloadStartedUtc).TotalSeconds;
                _log.Add($"Reloaded in {total:0.0} s (build {build:0.0} s, restart {total - build:0.0} s). The world, scene and camera were kept.");
            }
            else if (_project.StartupScene is { } scene && File.Exists(Path.Combine(_project.AssetsPath, scene)))
                _state.OpenScene(scene);
            else
                _log.Add($"No startup scene ({_project.StartupScene ?? "none set"}); starting with an empty world.", OutputKind.Warning);
        }
        catch (Exception e)
        {
            var inner = e is TargetInvocationException { InnerException: { } i } ? i : e;
            _log.Add("Could not open the scene: " + inner.Message, OutputKind.Error);
            _log.Add(inner.ToString(), OutputKind.Error);
        }
    }

    public void Draw()
    {
        var io = ImGui.GetIO();
        if (_pendingStatus is { } status)
        {
            _pendingStatus = null;
            _context?.SetStatus(status);
        }
        var dirty = _state.IsDirty;
        if (!ReferenceEquals(_shownScenePath, _state.ScenePath) || dirty != _shownDirty)
        {
            _shownScenePath = _state.ScenePath;
            _shownDirty = dirty;
            _window.Title = $"{_project.Name} - {_shownScenePath}{(dirty ? "*" : "")} - Yeti Editor";
        }
        if (_reloadBuild is { IsCompleted: true } build)
        {
            _reloadBuild = null;
            if (build.Result == 0) FinishReload();
            else
            {
                _context?.SetStatus($"Build failed ({_log.ErrorCount} error(s)): see Output");
                ImGui.SetWindowFocus(OutputPanel.WindowTitle);
                if (_pendingSmokeSession?.SmokeFile is { } added) File.Delete(added);
                ScriptBuildFailed();
                if (_smokeBrokenFile != null) SmokeReloadFailCheck();
                else if (_smokeStage > 0 && _options.SmokeScripts == 0) SmokeDone(false, "the rebuild failed");
            }
        }

        PollPackageBuild();
        CheckScenePackages();
        CreateAfterReload();

        if (!io.WantTextInput && _state.Ui is { } ui)
        {
            var keys = _state.Config.Keys; // EditorConfig.Keys: SaveScene (Ctrl+S) and RebuildAndReload (Ctrl+R)
            if (ui.ShortcutPressed(keys.RebuildAndReload)) StartReload();
            if (ui.ShortcutPressed(keys.SaveScene)) SaveScene();
        }

        if (_state.EditMode && EditorUi.BeginBar())
        {
            DrawFileMenu();
            DrawGameMenu();
            EditorUi.EndBar();
        }
        DrawRunDialog();
        DrawScriptDialogs();
        DrawPublishDialog();
        DrawRestorePrompt();
        Smoke();
    }

    /// <summary>Offers the unsaved changes of a session that never came back (see <see cref="UnclaimedSession"/>).</summary>
    private void DrawRestorePrompt()
    {
        if (_openRestorePrompt)
        {
            _openRestorePrompt = false;
            ImGui.OpenPopup(RestorePrompt);
        }
        if (_offeredSession is not { } session || !ImGui.BeginPopupModal(RestorePrompt, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted("Restore unsaved changes from the last session?");
        Widgets.Dim($"{session.ScenePath} had unsaved changes when the editor last reloaded, and they were never restored");
        Widgets.Dim("(the reloaded game code may have failed to start).");
        if (ImGui.Button("Restore", new System.Numerics.Vector2(UiScaling.Px(120), 0)))
        {
            _offeredSession = null;
            ImGui.CloseCurrentPopup();
            try
            {
                _state.RestoreSession(session.WorldScene!, dirty: true);
                _state.ScenePath = session.ScenePath ?? _state.ScenePath;
                _state.Ui?.Camera.Restore(session.Camera());
                _log.Add($"Restored the unsaved changes to {_state.ScenePath} from the last session.");
            }
            catch (Exception e)
            {
                var inner = e is TargetInvocationException { InnerException: { } i } ? i : e;
                _log.Add("Could not restore the last session: " + inner.Message, OutputKind.Error);
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Discard", new System.Numerics.Vector2(UiScaling.Px(120), 0)))
        {
            _offeredSession = null;
            ConsumeSession();
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawFileMenu()
    {
        if (!EditorUi.BeginBarMenu("File")) return;
        if (ImGui.MenuItem("New Project...")) SwitchTo([], "go to the project hub");
        if (ImGui.MenuItem("Open Project...")) SwitchTo([], "go to the project hub");
        if (ImGui.BeginMenu("Recent Projects", _recent.Entries.Count > 0))
        {
            foreach (var e in _recent.Entries)
                if (ImGui.MenuItem(e.Name, e.Path)) SwitchTo(["--open", e.Path], "open " + e.Name);
            ImGui.EndMenu();
        }
        ImGui.Separator();
        var editing = !_state.IsPlaying;
        if (ImGui.MenuItem("New Scene...", "", false, editing)) _state.Ui?.RequestSceneFileDialog(SceneFileDialog.NewScene);
        if (ImGui.MenuItem(_state.IsDirty ? "Save Scene *" : "Save Scene", _state.Config.Keys.SaveScene.ToString(), false, editing)) SaveScene();
        if (ImGui.MenuItem("Save Scene As...", "", false, editing)) _state.Ui?.RequestSceneFileDialog(SceneFileDialog.SaveSceneAs);
        ImGui.Separator();
        if (ImGui.MenuItem("Open Project Folder")) ShellOpen(_project.Directory);
        ImGui.Separator();
        if (ImGui.MenuItem("Exit")) ConfirmPublishCancel("exit", () => _state.ConfirmUnsaved("exit", Exit));
        ImGui.EndMenu();
    }

    private void DrawGameMenu()
    {
        if (!EditorUi.BeginBarMenu("Game")) return;
        var publishing = Publishing;
        if (ImGui.MenuItem("Rebuild & Reload", _state.Config.Keys.RebuildAndReload.ToString(), false, _reloadBuild == null && !publishing)) StartReload();
        ImGui.Separator();
        if (ImGui.MenuItem("Build & Run", "", false, _project.ClientProjectPath != null && !_runBusy && !publishing)) BuildAndRun();
        if (ImGui.MenuItem("Run Server + Clients...", "", false, _project.ServerProjectPath != null && _project.ClientProjectPath != null && !_runBusy && !publishing))
            _openRunDialog = true;
        if (publishing && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("A publish is running: wait for it, or Cancel Publish.");
        var running = _processes.RunningCount;
        if (ImGui.MenuItem(running > 0 ? $"Stop Running Games ({running})" : "Stop Running Games", "", false, running > 0)) _processes.StopAll();
        ImGui.Separator();
        if (ImGui.MenuItem("Packages...")) _state.ShowPanel(PackagesPanel.WindowTitle);
        DrawTestMenuItems();
        DrawPublishMenuItems();
        ImGui.EndMenu();
    }

    private void DrawRunDialog()
    {
        if (_openRunDialog)
        {
            _openRunDialog = false;
            ImGui.OpenPopup(RunDialog);
        }
        if (!ImGui.BeginPopupModal(RunDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted("Starts the headless server, then N clients connected to it on this machine.");
        ImGui.SetNextItemWidth(UiScaling.Px(120));
        if (ImGui.InputInt("Clients", ref _clientCount)) _clientCount = Math.Clamp(_clientCount, 1, 16);
        ImGui.SetNextItemWidth(UiScaling.Px(120));
        if (ImGui.InputInt("Port", ref _port)) _port = Math.Clamp(_port, 1, 65535);
        ImGui.SetNextItemWidth(UiScaling.Px(300));
        ImGui.InputText("Extra client arguments", ref _clientArgs, 512);
        Widgets.Dim("Server: --port P   Clients: --connect localhost:P");
        if (ImGui.Button("Run", new System.Numerics.Vector2(UiScaling.Px(100), 0)))
        {
            RunServerAndClients(_clientCount, _port, SplitArgs(_clientArgs));
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new System.Numerics.Vector2(UiScaling.Px(100), 0))) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void SaveScene()
    {
        try
        {
            _state.SaveScene(_state.ScenePath);
            _context?.SetStatus($"Saved {_state.ScenePath}");
            _log.Add($"Saved {Path.Combine(_project.AssetsPath, _state.ScenePath)}");
        }
        catch (Exception e)
        {
            _context?.SetStatus(e.Message);
            _log.Add("Could not save the scene: " + e.Message, OutputKind.Error);
        }
    }

    private bool _gameQuit, _leaving;

    /// <summary>Closes the editor itself, playing or not.</summary>
    private void Exit()
    {
        _leaving = true;
        _app.RequestExit();
    }

    /// <summary>Leaves this project for the hub (no args) or another project (<c>--open path</c>), asking about unsaved changes first.</summary>
    private void SwitchTo(string[] args, string what) => ConfirmPublishCancel(what, () => _state.ConfirmUnsaved(what, () =>
    {
        _processes.StopAll();
        Supervisor.RequestRelaunch(args);
        Exit();
    }));

    // ------------------------------------------------------------------ reload

    /// <summary>
    /// Rebuild &amp; Reload: asks about unsaved changes (they survive the reload either way, still unsaved, but a save
    /// first is safer if the new code throws), then builds the gameplay project; on success <see cref="FinishReload"/>
    /// restarts the editor process.
    /// </summary>
    private void StartReload()
    {
        if (_reloadBuild != null) return;
        if (Publishing)
        {
            // Rebuild & Reload is off in the menu while publishing; the shortcut and the toolbar button ask instead.
            ConfirmPublishCancel("reload the game code", StartReload);
            return;
        }
        _state.ConfirmUnsaved("reload the game code (Don't Save carries the changes over, still unsaved)", BeginReloadBuild);
    }

    private void BeginReloadBuild()
    {
        if (_reloadBuild != null || _packageBuild != null) return;
        SyncPackages(_project.FilePath, _log);
        _reloadStarted = DateTime.UtcNow.Ticks;
        _log.ResetErrorCount();
        _context?.SetStatus("Building...");
        _log.Add($"Rebuilding {Path.GetFileName(_project.BuildProjectPath)}...");
        _reloadBuild = Dotnet.BuildAsync(_project.BuildProjectPath, _log); // the editor plugins' project builds the gameplay one too
    }

    /// <summary>
    /// The build succeeded: stop play mode, save the world and the editor's view to <c>.yeti/</c>, stop the games started
    /// from here, and ask the supervisor for a new editor process that restores them.
    /// </summary>
    private void FinishReload()
    {
        var buildDone = DateTime.UtcNow.Ticks;
        if (_state.IsPlaying) _state.Stop(); // reload the edited world, not a played one
        var worldScene = Path.Combine(_project.StateDirectory, "session.scene.json");
        try
        {
            Directory.CreateDirectory(_project.StateDirectory);
            if (File.Exists(HistoryPath)) File.Delete(HistoryPath);
            // The whole world with its authored marks and ids (SceneSaveOptions.Session), then the selection and the
            // undo history, which name entities by those ids.
            if (_state.SaveSession(worldScene, HistoryPath) is { } history && history.DroppedUndo + history.DroppedRedo > 0)
                _log.Add($"Reload: {history.Undo} undo and {history.Redo} redo step(s) carried over; {history.DroppedUndo + history.DroppedRedo} older one(s) "
                         + "(creating, deleting or pasting entities, script edits, asset changes) can't be, and are dropped.", OutputKind.Warning);
        }
        catch (Exception e)
        {
            _log.Add("Reload stopped: the world could not be saved: " + e.Message, OutputKind.Error);
            _context?.SetStatus("Reload stopped: see Output");
            return;
        }
        var session = _pendingSmokeSession ?? new SessionState();
        session.ScenePath = _state.ScenePath;
        session.WorldScene = worldScene;
        session.Dirty = _state.IsDirty;
        session.Width = _window.Width;
        session.Height = _window.Height;
        if (_state.Ui is { } ui) session.SetCamera(ui.Camera.Capture());
        session.ReloadStartedUtc = _reloadStarted;
        session.BuildFinishedUtc = buildDone;
        session.Create = _createAfterReload;
        session.Save(_project);
        _relaunchingForReload = true;
        _processes.StopAll();
        var args = new List<string> { "--project", _project.FilePath, "--game-dll", _gameDll, "--restore" };
        if (_editorDll != null) args.AddRange(["--editor-dll", _editorDll]);
        if (_options.Smoke is { } s) args.AddRange(["--smoke", s.ToString(CultureInfo.InvariantCulture)]);
        if (_pendingSmokeSession != null) args.Add("--smoke-reload-check");
        if (_smokeAuthoringReload) args.Add("--smoke-authoring-reload");
        if (_gameplaySmokeReload) args.Add("--smoke-gameplay-check");
        if (_options.SmokePackages > 0) args.AddRange(["--smoke-packages-stage", (_options.SmokePackages + 1).ToString(CultureInfo.InvariantCulture)]);
        if (_options.SmokeStarters > 0) args.AddRange(["--smoke-starters-stage", (_options.SmokeStarters + 1).ToString(CultureInfo.InvariantCulture)]);
        if (_options.SmokeScripts > 0) args.AddRange(["--smoke-scripts-stage", (_options.SmokeScripts + 1).ToString(CultureInfo.InvariantCulture)]);
        Supervisor.RequestRelaunch(args);
        Exit();
    }

    private SessionState? _pendingSmokeSession;

    // ------------------------------------------------------------------ run

    private void BuildAndRun()
    {
        if (Publishing) { _context?.SetStatus("A publish is running: wait for it, or Cancel Publish."); return; }
        if (_runBusy || _project.ClientProjectPath is not { } client) return;
        _runBusy = true;
        var generation = _processes.Generation; // Stop Running Games (or a reload) while building cancels the start
        _ = Task.Run(async () =>
        {
            try
            {
                _pendingStatus = "Building the client...";
                if (await Dotnet.BuildAsync(client, _log) != 0) { _pendingStatus = "Client build failed: see Output"; return; }
                _pendingStatus = _processes.Start(generation, "client", Path.GetDirectoryName(client)!, "run", "--no-build", "--project", client) != null
                    ? "Client started" : "Client start cancelled";
            }
            finally { _runBusy = false; }
        });
    }

    private void RunServerAndClients(int clients, int port, string[] clientArgs)
    {
        if (Publishing) { _context?.SetStatus("A publish is running: wait for it, or Cancel Publish."); return; }
        if (_runBusy || _project.ClientProjectPath is not { } client || _project.ServerProjectPath is not { } server) return;
        _runBusy = true;
        var p = port.ToString(CultureInfo.InvariantCulture);
        // Stop Running Games, a reload or a project switch from here on cancels what hasn't started yet (the server
        // after the builds, the clients after the 1.5 s wait).
        var generation = _processes.Generation;
        _ = Task.Run(async () =>
        {
            try
            {
                _pendingStatus = "Building the server...";
                if (await Dotnet.BuildAsync(server, _log) != 0) { _pendingStatus = "Server build failed: see Output"; return; }
                _pendingStatus = "Building the client...";
                if (await Dotnet.BuildAsync(client, _log) != 0) { _pendingStatus = "Client build failed: see Output"; return; }
                if (_processes.Start(generation, "server", Path.GetDirectoryName(server)!, "run", "--no-build", "--project", server, "--", "--port", p) == null)
                {
                    _pendingStatus = "Server + Clients cancelled";
                    return;
                }
                await Task.Delay(1500); // let the server bind its port before the clients knock
                var started = 0;
                for (var i = 1; i <= clients; i++)
                    if (_processes.Start(generation, $"client {i}", Path.GetDirectoryName(client)!,
                            ["run", "--no-build", "--project", client, "--", "--connect", $"localhost:{p}", .. clientArgs]) != null)
                        started++;
                _pendingStatus = started == clients ? $"Server on port {p} with {clients} client(s)" : "Server + Clients cancelled";
            }
            finally { _runBusy = false; }
        });
    }

    /// <summary>
    /// Splits extra arguments like a shell: spaces separate them, except inside double quotes (<c>--name "Big Bob"</c>);
    /// <c>\"</c> is a literal quote and <c>""</c> an empty argument.
    /// </summary>
    internal static string[] SplitArgs(string text)
    {
        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '"') { current.Append('"'); any = true; i++; }
            else if (c == '"') { quoted = !quoted; any = true; }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) args.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else { current.Append(c); any = true; }
        }
        if (any) args.Add(current.ToString());
        return args.ToArray();
    }

    private static void ShellOpen(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { Console.Error.WriteLine($"Could not open {path}: {e.Message}"); }
    }

    // ------------------------------------------------------------------ smoke checks (hidden flags, see Program.cs)

    private void Smoke()
    {
        if (_options.Smoke is not { } after) return;
        var t = _app.Time.RealElapsed;
        switch (_smokeStage)
        {
            case 0 when t >= after:
                _smokeStage = 1;
                _window.Screenshot(_options.SmokeReloadCheck ? "yeti-editor-reload.png" : _options.SmokeGameplayCheck ? "yeti-editor-gameplay.png" : "yeti-editor-project.png");
                break;
            case 1:
                _smokeStage = 2;
                if (_options.SmokeReloadCheck) SmokeReloadCheck();
                else if (_options.SmokeGameplayCheck) _smokeStage = 20;
                else if (_options.SmokePackages > 0) _smokeStage = 30;
                else if (_options.SmokeScripts > 0) _smokeStage = 40;
                else if (_options.SmokeStarters > 0) _smokeStage = 50;
                else if (_options.SmokeGameplay) SmokeGameplayEdit();
                else if (_options.SmokeAuthoringReload)
                {
                    _authoringStep = AfterReloadStep;
                    _smokeStage = 10;
                }
                else if (_options.SmokeReloadFail) SmokeReloadFailEdit();
                else if (_options.SmokeReload) SmokeReloadEdit();
                else if (_options.SmokeClose) SmokeCloseStart();
                else if (_options.SmokeAuthoring) _smokeStage = 10;
                else if (_options.SmokePublish is { } publishRid) SmokePublishStart(publishRid);
                else if (_options.SmokeMultiplayer > 0)
                {
                    RunServerAndClients(_options.SmokeMultiplayer, 7777, ["--smoke", "8"]);
                    _smokeDeadline = t + 120;
                    _smokeStage = 3;
                }
                else SmokeDone(true, "project opened");
                break;
            case 3:
                // Each client that joins makes the server log "<client> connected".
                var connected = _log.CountContaining("[server]", " connected");
                if (connected >= _options.SmokeMultiplayer)
                {
                    _smokeStage = 4;
                    _smokeDeadline = t + 10; // let the clients take their screenshots
                    _window.Screenshot("yeti-editor-multiplayer.png");
                }
                else if (t > _smokeDeadline) SmokeDone(false, $"{connected} of {_options.SmokeMultiplayer} clients connected");
                break;
            case 4 when t > _smokeDeadline || _processes.RunningCount == 1: // only the server left: the clients finished
                SmokeDone(true, $"server + {_options.SmokeMultiplayer} clients connected");
                break;
            case 6:
                SmokePublishDialog();
                break;
            case 7:
                SmokeCloseCheck();
                break;
            case 10:
                SmokeAuthoringStep();
                break;
            case 20:
                SmokeGameplayStep();
                break;
            case 30:
                SmokePackagesStep();
                break;
            case 40:
                SmokeScriptsStep();
                break;
            case 50:
                SmokeStartersStep();
                break;
        }
    }

    /// <summary>--smoke-reload: adds a source file with a new component type to the game, then Rebuild &amp; Reload.</summary>
    private void SmokeReloadEdit()
    {
        var stamp = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
        var file = Path.Combine(Path.GetDirectoryName(_project.GameplayProjectPath)!, "YetiEditorSmokeReload.cs");
        File.WriteAllText(file, "// Added by YetiEditor --smoke-reload; removed after the check.\n"
            + $"namespace YetiEditorSmoke {{ public struct ReloadMarker{stamp} : Yeti.IComponent {{ public int Value; }} }}\n");
        _pendingSmokeSession = new SessionState
        {
            SmokeEntities = _app.World.Count,
            SmokeType = $"YetiEditorSmoke.ReloadMarker{stamp}",
            SmokeFile = file,
        };
        // An undoable edit and a selection, which the reload should carry over (UndoHistoryFile).
        foreach (var (id, e) in Authoring.ById(_app.World))
        {
            if (!e.TryGet<Yeti.Transforms.Transform2D>(out var t)) continue;
            _state.Selected = e;
            var moved = t;
            moved.Position += new System.Numerics.Vector2(16, 0);
            _state.Undo.Execute(new SetComponentCommand(e, ComponentInfo.For(typeof(Yeti.Transforms.Transform2D))!, t, moved, null));
            _state.MarkSaved(); // not saved to the file, but the reload mustn't stop at the unsaved-changes prompt
            (_pendingSmokeSession.SmokeSelected, _pendingSmokeSession.SmokeMovedFromX) = (id, t.Position.X);
            break;
        }
        _log.Add($"Smoke: added {_pendingSmokeSession.SmokeType} in {file}; rebuilding.");
        StartReload();
    }

    private string? _smokeBrokenFile;
    private int _smokeEntitiesBefore;

    /// <summary>--smoke-reload-fail: adds a source file that doesn't compile, then Rebuild &amp; Reload.</summary>
    private void SmokeReloadFailEdit()
    {
        _smokeBrokenFile = Path.Combine(Path.GetDirectoryName(_project.GameplayProjectPath)!, "YetiEditorSmokeBroken.cs");
        File.WriteAllText(_smokeBrokenFile, "// Added by YetiEditor --smoke-reload-fail; removed after the check.\n"
            + "namespace YetiEditorSmoke { public struct Broken : Yeti.IComponent { public int Value = ; } }\n");
        _smokeEntitiesBefore = _app.World.Count;
        _log.Add($"Smoke: added a file that doesn't compile ({_smokeBrokenFile}); rebuilding.");
        StartReload();
    }

    /// <summary>
    /// --smoke-reload-fail, after the build failed: nothing restarts (no relaunch was asked of the supervisor, the
    /// session wasn't rewritten for a reload) and the world is untouched; then removes the file.
    /// </summary>
    private void SmokeReloadFailCheck()
    {
        var file = _smokeBrokenFile!;
        _smokeBrokenFile = null;
        try { File.Delete(file); }
        catch (IOException e) { _log.Add("Could not remove " + file + ": " + e.Message, OutputKind.Warning); }
        var next = Environment.GetEnvironmentVariable(Supervisor.NextFileVariable);
        var problems = new List<string>();
        if (_relaunchingForReload) problems.Add("the editor started a reload anyway");
        if (Environment.ExitCode == Supervisor.RelaunchCode) problems.Add("the exit code asks the supervisor for a relaunch");
        if (next is { Length: > 0 } && File.Exists(next)) problems.Add("a relaunch command line was written");
        if (_log.ErrorCount == 0) problems.Add("no build error reached the Output panel");
        if (_app.World.Count != _smokeEntitiesBefore) problems.Add($"the world had {_smokeEntitiesBefore} entities and now has {_app.World.Count}");
        if (problems.Count > 0) SmokeDone(false, "after a failed rebuild: " + string.Join("; ", problems));
        else SmokeDone(true, $"a failed rebuild ({_log.ErrorCount} error(s)) restarted nothing; the editor and its world ({_app.World.Count} entities) carry on");
    }

    /// <summary>--smoke-reload-check (after the reload): the new type is in the game and the ECS, and the world came back.</summary>
    private void SmokeReloadCheck()
    {
        var s = _session;
        if (s?.SmokeType == null) { SmokeDone(false, "no reload session"); return; }
        try
        {
            if (s.SmokeFile != null) File.Delete(s.SmokeFile); // undo the edit (the loaded game keeps the type)
            var type = _game.GetType(s.SmokeType);
            if (type == null) { SmokeDone(false, $"{s.SmokeType} isn't in the reloaded game assembly"); return; }
            var count = _app.World.Count;
            var probe = _app.World.CreateEntity();
            typeof(Entity).GetMethod(nameof(Entity.Add))!.MakeGenericMethod(type).Invoke(probe, [Activator.CreateInstance(type)]);
            probe.Delete();
            if (count != s.SmokeEntities) { SmokeDone(false, $"the world had {s.SmokeEntities} entities before the reload and {count} after"); return; }
            var history = "";
            if (s.SmokeSelected > 0)
            {
                var selected = _state.Selected;
                if (!selected.IsAlive || !selected.TryGet<Yeti.Scenes.Authored>(out var a) || a.Id != s.SmokeSelected)
                { SmokeDone(false, $"the selection (authored id {s.SmokeSelected}) didn't come back"); return; }
                if (!_state.Undo.Undo() || selected.Get<Yeti.Transforms.Transform2D>().Position.X != s.SmokeMovedFromX)
                { SmokeDone(false, "the move made before the reload didn't undo after it"); return; }
                history = ", and the selection and undo history came back (the move undid)";
            }
            SmokeDone(true, $"{s.SmokeType} is registered and the world ({count} entities), scene '{_state.ScenePath}' and camera came back{history}");
        }
        catch (Exception e)
        {
            SmokeDone(false, (e is TargetInvocationException { InnerException: { } inner } ? inner : e).Message);
        }
    }

    /// <summary>--smoke-close: with unsaved changes, asks to close the window as its close button does.</summary>
    private void SmokeCloseStart()
    {
        _state.MarkDirty();
        _window.RequestClose();
        _smokeStage = 7;
        _smokeCloseFrames = 0;
    }

    private int _smokeCloseFrames;

    /// <summary>
    /// --smoke-close, the frames after the request: the editor still runs and asks about the unsaved changes; Cancel keeps
    /// it open; a second close request and Don't Save exit it.
    /// </summary>
    private void SmokeCloseCheck()
    {
        switch (_smokeCloseFrames++)
        {
            case 0:
                if (!_app.IsRunning || _state.PendingUnsavedAction == null) { SmokeDone(false, "the close request didn't ask about the unsaved changes"); return; }
                _state.ResolveUnsaved(UnsavedChoice.Cancel);
                break;
            case 2:
                if (!_app.IsRunning || !_state.IsDirty) { SmokeDone(false, "Cancel didn't keep the editor open with its changes"); return; }
                _window.RequestClose();
                break;
            case 3:
                if (_state.PendingUnsavedAction == null) { SmokeDone(false, "the second close request didn't ask"); return; }
                _log.Add("SMOKE PASS: the close button asks about unsaved changes; Cancel keeps the editor open, Don't Save closes it");
                Environment.ExitCode = 0;
                _smokeStage = 99;
                _state.ResolveUnsaved(UnsavedChoice.DontSave); // exits through the prompt, as the button would
                break;
        }
    }

    private void SmokeDone(bool pass, string what)
    {
        _log.Add($"SMOKE {(pass ? "PASS" : "FAIL")}: {what}", pass ? OutputKind.Info : OutputKind.Error);
        _processes.StopAll();
        Environment.ExitCode = pass ? 0 : 1;
        _smokeStage = 99;
        Exit();
    }
}
