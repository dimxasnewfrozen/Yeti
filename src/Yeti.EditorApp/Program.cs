using System.Diagnostics;
using System.Globalization;
using Yeti.EditorApp;

// YetiEditor [path]                 the hub; with a project path (folder or yeti.project.json), build and open it
// YetiEditor --open <path>          same
// YetiEditor --backend raylib|sdl3|vulkan  the editor's own window on that client backend (default: the engine's, native Vulkan > SDL3 > raylib as the machine allows)
//
// The process the user starts is a small supervisor. It runs the editor itself as a child process and starts a fresh
// one whenever the editor asks: opening a project, and every Rebuild & Reload. Friflo (the ECS) registers component
// types once per process, so a rebuilt game DLL needs a new process (D-045; see README.md). The world, the open scene,
// the camera and the window size are carried across.
//
// Hidden test flags (scripted checks; see README.md):
//   --smoke <seconds>                 screenshot the hub (yeti-editor-hub.png) and the opened project
//                                     (yeti-editor-project.png) in the working folder; exit after the project's
//   --smoke-reload                    after the project screenshot: select and move an entity, edit a .cs file,
//                                     Rebuild & Reload, check the change, the selection and that the move undoes
//   --smoke-close                     after the project screenshot: with unsaved changes, the window's close request
//                                     asks first (Cancel keeps the editor open), then exits through Don't Save
//   --smoke-reload-fail               after the project screenshot: add a .cs file that doesn't compile, Rebuild & Reload,
//                                     check that nothing restarted and the world is intact
//   --smoke-authoring                 after the project screenshot: the authoring flows (add component and script,
//                                     linked prefab + refresh + Make Local, data asset, rename, keep changes, unsaved prompt)
//   --smoke-multiplayer <clients>     after the project screenshot: Run Server + N Clients, wait for them to connect, stop
//   --smoke-publish <rid>             after the project screenshot: Game > Publish for one RID (asset pack, server), check dist/
//   --smoke-gameplay                  after the project screenshot: make the project use Physics3D and Yeti.Navigation,
//                                     Rebuild & Reload, bake the navmesh, show it and the Animation Graph panel
//                                     (yeti-editor-navmesh.png, yeti-editor-animgraph.png), restore the project files
//   --smoke-packages                  after the project screenshot: add 3D physics as the Packages panel does, reload, change
//                                     its gravity in the settings form, reload, check it (yeti-editor-package-needed.png,
//                                     yeti-editor-packages.png, yeti-editor-package-settings.png); the project keeps it
//   --smoke-scripts                   (yeti-3d) import and place a model, create a script for it, with a mistake in the game
//                                     that fails the first build, and check that it is attached after the reload
//                                     (yeti-editor-create-script.png, yeti-editor-script.png); the project keeps it
//   --smoke-starters                  (yeti-3d) make a small game with the Create menu, adding the packages it needs, and
//                                     play it with a scripted gamepad (yeti-editor-create-missing.png,
//                                     yeti-editor-starters*.png); the project keeps it
//   --smoke-new <template>            in the hub: create SmokeNew<n> from yeti-2d/3d/net in the working folder, then open it
try
{
    var options = EditorOptions.Parse(args);
    if (!options.IsChild) return Supervisor.Run(args);
    ChildProcesses.DieWithSupervisor();
    return options.Project != null ? ProjectSession.Run(options) : Hub.Run(options);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine("YetiEditor: " + e.Message);
    return 2;
}

namespace Yeti.EditorApp
{
    /// <summary>The command line of one editor process.</summary>
    internal sealed class EditorOptions
    {
        public bool IsChild;
        /// <summary>Hub: build and open this project right away.</summary>
        public string? Open;
        /// <summary>Project mode: the project file, the built gameplay assembly and the built editor plugins assembly.</summary>
        public string? Project, GameDll, EditorDll;
        /// <summary>Project mode: restore the reload session (world, scene path, camera, window).</summary>
        public bool Restore;
        /// <summary>Hub: an error to show (e.g. a project that failed to load).</summary>
        public string? Error;
        public double? Smoke;
        public bool SmokeReload, SmokeReloadCheck, SmokeReloadFail, SmokeAuthoring, SmokeAuthoringReload, SmokeClose, SmokeGameplay, SmokeGameplayCheck;
        public int SmokeMultiplayer;
        /// <summary>--smoke-packages: which of its editor processes this is, from 1; 0 for none.</summary>
        public int SmokePackages;
        /// <summary>--smoke-scripts: which of its editor processes this is, from 1; 0 for none.</summary>
        public int SmokeScripts;
        /// <summary>--smoke-starters: which of its editor processes this is, from 1; 0 for none.</summary>
        public int SmokeStarters;
        public string? SmokePublish;
        /// <summary>Hub smoke: create a project from this template (in the working folder) instead of opening one.</summary>
        public string? SmokeNew;
        /// <summary>
        /// The editor window's client backend, <c>raylib</c>, <c>sdl3</c> or <c>vulkan</c> (<c>--backend</c>); null is
        /// the engine's default (native Vulkan on Windows and Linux, SDL3 on macOS). The supervisor passes it to every
        /// editor process it starts through <see cref="Supervisor.BackendVariable"/>, so it survives relaunches.
        /// </summary>
        public string? Backend;

        /// <summary>The window backend for <see cref="Backend"/>: null (the engine's default), the native Vulkan, SDL3 or raylib backend.</summary>
        public Yeti.Backend.ClientBackend? CreateBackend() => Backend switch
        {
            "sdl3" => Yeti.Backend.Sdl3.Sdl3Backend.Create(),
            "vulkan" => Yeti.Backend.Vulkan.VulkanBackend.Create(),
            "raylib" => Yeti.Backend.Raylib.RaylibBackend.Create(),
            _ => null,
        };

        public static EditorOptions Parse(string[] args)
        {
            var o = new EditorOptions();
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value.");
                switch (a)
                {
                    case "--child": o.IsChild = true; break;
                    case "--open": o.Open = Next(); break;
                    case "--project": o.Project = Next(); break;
                    case "--game-dll": o.GameDll = Next(); break;
                    case "--editor-dll": o.EditorDll = Next(); break;
                    case "--restore": o.Restore = true; break;
                    case "--error": o.Error = Next(); break;
                    case "--smoke": o.Smoke = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--smoke-reload": o.SmokeReload = true; break;
                    case "--smoke-reload-check": o.SmokeReloadCheck = true; break;
                    case "--smoke-reload-fail": o.SmokeReloadFail = true; break;
                    case "--smoke-close": o.SmokeClose = true; break;
                    case "--smoke-authoring": o.SmokeAuthoring = true; break;
                    case "--smoke-authoring-reload": o.SmokeAuthoringReload = true; break;
                    case "--smoke-multiplayer": o.SmokeMultiplayer = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--smoke-publish": o.SmokePublish = Next(); break;
                    case "--smoke-packages": o.SmokePackages = 1; break;
                    case "--smoke-packages-stage": o.SmokePackages = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--smoke-scripts": o.SmokeScripts = 1; break;
                    case "--smoke-scripts-stage": o.SmokeScripts = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--smoke-starters": o.SmokeStarters = 1; break;
                    case "--smoke-starters-stage": o.SmokeStarters = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--smoke-new": o.SmokeNew = Next(); break;
                    case "--smoke-gameplay": o.SmokeGameplay = true; break;
                    case "--smoke-gameplay-check": o.SmokeGameplayCheck = true; break;
                    case "--backend": o.Backend = BackendName(Next()); break;
                    default:
                        if (a.StartsWith('-')) throw new ArgumentException($"unknown option {a}. Usage: YetiEditor [project folder or yeti.project.json]");
                        o.Open = a;
                        break;
                }
            }
            if (o.IsChild && o.Backend == null && Environment.GetEnvironmentVariable(Supervisor.BackendVariable) is "raylib" or "sdl3" or "vulkan")
                o.Backend = Environment.GetEnvironmentVariable(Supervisor.BackendVariable);
            return o;
        }

        /// <summary><c>--backend</c>'s value in lower case: <c>raylib</c>, <c>sdl3</c> or <c>vulkan</c>.</summary>
        private static string BackendName(string value) => value.ToLowerInvariant() is "raylib" or "sdl3" or "vulkan"
            ? value.ToLowerInvariant()
            : throw new ArgumentException("--backend takes raylib, sdl3 or vulkan.");

        /// <summary>The smoke flags, passed on to the next editor process.</summary>
        public List<string> SmokeArgs()
        {
            var list = new List<string>();
            if (Smoke is { } s) list.AddRange(["--smoke", s.ToString(CultureInfo.InvariantCulture)]);
            if (SmokeReload) list.Add("--smoke-reload");
            if (SmokeReloadFail) list.Add("--smoke-reload-fail");
            if (SmokeClose) list.Add("--smoke-close");
            if (SmokeGameplay) list.Add("--smoke-gameplay");
            if (SmokeAuthoring) list.Add("--smoke-authoring");
            if (SmokePackages > 0) list.Add("--smoke-packages");
            if (SmokeScripts > 0) list.Add("--smoke-scripts");
            if (SmokeStarters > 0) list.Add("--smoke-starters");
            if (SmokeMultiplayer > 0) list.AddRange(["--smoke-multiplayer", SmokeMultiplayer.ToString(CultureInfo.InvariantCulture)]);
            if (SmokePublish != null) list.AddRange(["--smoke-publish", SmokePublish]);
            return list;
        }
    }

    /// <summary>
    /// The process the user starts: runs editor processes one after another. An editor process that wants to be replaced
    /// (open a project, reload the game) writes the next command line to a file and exits with <see cref="RelaunchCode"/>.
    /// </summary>
    internal static class Supervisor
    {
        public const int RelaunchCode = 75;
        internal const string NextFileVariable = "YETI_EDITOR_NEXT";

        /// <summary>The environment variable that carries <c>--backend</c> to every editor process the supervisor starts.</summary>
        internal const string BackendVariable = "YETI_EDITOR_BACKEND";

        public static int Run(string[] args)
        {
            var next = Path.Combine(RunDirectory(), $"next-{Environment.ProcessId}.txt");
            Process? child = null;
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true; // the child shares the console and gets Ctrl+C too; wait for it to close cleanly
                try { if (child is { HasExited: false }) child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            };
            var childArgs = args;
            var backend = EditorOptions.Parse(args).Backend;
            try
            {
                while (true)
                {
                    File.Delete(next);
                    var psi = SelfStartInfo();
                    psi.ArgumentList.Add("--child");
                    foreach (var a in childArgs) psi.ArgumentList.Add(a);
                    psi.Environment[NextFileVariable] = next;
                    if (backend != null) psi.Environment[BackendVariable] = backend;
                    psi.Environment[ChildProcesses.SupervisorPidVariable] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
                    var started = Stopwatch.StartNew();
                    // Windows: the editor process goes in a kill-on-close job (closed if this supervisor dies); the
                    // processes it starts don't join it silently (its games are in its own job, see ProcessTracker).
                    using var job = ChildProcesses.Job.Create(silentBreakaway: true);
                    child = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the editor process.");
                    job?.Assign(child);
                    child.WaitForExit();
                    var code = child.ExitCode;
                    child.Dispose();
                    child = null;
                    // Games the editor started and didn't stop (it crashed, or was killed): stop them now.
                    if (ProjectFile(childArgs) is { } project)
                    {
                        var state = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(project))!, ".yeti");
                        if (SmokeCrashCheck(state, code) is { } smokeCode) return smokeCode;
                        ChildProcesses.KillRecorded(ChildProcesses.RecordPath(state));
                    }
                    if (code != RelaunchCode || !File.Exists(next))
                    {
                        // A project editor that crashed (game code threw, say): back to the hub with the reason, not to the shell.
                        if (code is not 0 and not 2 && childArgs.Contains("--project") && !childArgs.Any(a => a.StartsWith("--smoke", StringComparison.Ordinal)))
                        {
                            childArgs = ["--error", $"The editor stopped unexpectedly (exit code {code}) after running for {started.Elapsed.TotalSeconds:0} s; the console has the details."];
                            continue;
                        }
                        return code;
                    }
                    childArgs = ReadRelaunch(next);
                    Console.WriteLine($"YetiEditor: restarting ({string.Join(' ', childArgs)})");
                }
            }
            finally
            {
                File.Delete(next);
            }
        }

        /// <summary>
        /// Reads (and deletes) the next command line an editor process left in <paramref name="file"/> with
        /// <see cref="RequestRelaunch"/>: one argument per line.
        /// </summary>
        internal static string[] ReadRelaunch(string file)
        {
            var lines = File.ReadAllLines(file);
            File.Delete(file);
            return Array.ConvertAll(lines, UnescapeLine);
        }

        /// <summary>
        /// One argument as one line of the relaunch file: a backslash is written as two, and line breaks as <c>\n</c> and
        /// <c>\r</c>, so an argument with a line break (an error message from game code, say) stays one argument.
        /// </summary>
        internal static string EscapeLine(string arg) => arg.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r");

        /// <summary>The inverse of <see cref="EscapeLine"/>.</summary>
        internal static string UnescapeLine(string line)
        {
            if (!line.Contains('\\')) return line;
            var sb = new System.Text.StringBuilder(line.Length);
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (c == '\\' && i + 1 < line.Length)
                {
                    var n = line[++i];
                    sb.Append(n switch { 'n' => '\n', 'r' => '\r', _ => n });
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// <c>--smoke-authoring</c>'s last step: the editor started a server and a client, wrote their process names to
        /// <c>.yeti/smoke-crash.txt</c> and killed itself. Checks that no game outlives it: on Windows the editor's job
        /// must have stopped them (before this supervisor's cleanup runs), elsewhere the cleanup of the recorded
        /// processes must. Returns the exit code, or null when this wasn't that check.
        /// </summary>
        private static int? SmokeCrashCheck(string stateDirectory, int code)
        {
            var marker = Path.Combine(stateDirectory, "smoke-crash.txt");
            if (!File.Exists(marker)) return null;
            var names = File.ReadAllLines(marker).Where(n => n.Length > 0).ToArray();
            File.Delete(marker);
            int Alive() => names.Sum(n => { var ps = Process.GetProcessesByName(n); foreach (var x in ps) x.Dispose(); return ps.Length; });
            Console.WriteLine($"YetiEditor: smoke: the editor process ended with code {code}; checking for {string.Join(", ", names)}");
            var before = Alive();
            for (var i = 0; i < 50 && before > 0 && OperatingSystem.IsWindows(); i++)
            {
                Thread.Sleep(100); // the job kills asynchronously
                before = Alive();
            }
            var killed = ChildProcesses.KillRecorded(ChildProcesses.RecordPath(stateDirectory));
            var after = Alive();
            for (var i = 0; i < 30 && after > 0; i++)
            {
                Thread.Sleep(100);
                after = Alive();
            }
            var pass = after == 0 && (!OperatingSystem.IsWindows() || before == 0);
            var how = OperatingSystem.IsWindows()
                ? $"{before} game process(es) left after the crash (job object), {killed} recorded process(es) killed by the supervisor, {after} left"
                : $"{killed} recorded process(es) killed by the supervisor, {after} game process(es) left";
            Console.WriteLine($"SMOKE {(pass ? "PASS" : "FAIL")}: editor crash with Server + Clients running: {how}");
            foreach (var n in names)
                foreach (var orphan in Process.GetProcessesByName(n))
                    using (orphan)
                        try { orphan.Kill(entireProcessTree: true); } catch (Exception) { } // never leave them running
            return pass ? 0 : 1;
        }

        /// <summary>The <c>--project</c> file in an editor process's arguments, or null (the hub).</summary>
        private static string? ProjectFile(string[] args)
        {
            for (var i = 0; i + 1 < args.Length; i++)
                if (args[i] == "--project") return args[i + 1];
            return null;
        }

        /// <summary>
        /// A per-user private folder for the relaunch file: <c>$XDG_RUNTIME_DIR/yeti-editor</c> on Linux when set, else
        /// <c>LocalApplicationData/Yeti/editor/run</c> (also on Windows). On Linux and macOS it is made owner-only (0700),
        /// and a symbolic link in its place is refused, so another user can't plant or read the next command line.
        /// </summary>
        /// <exception cref="IOException">The folder is a symbolic link.</exception>
        internal static string RunDirectory()
        {
            string dir;
            if (!OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } xdg
                && Path.IsPathFullyQualified(xdg) && Directory.Exists(xdg))
                dir = Path.Combine(xdg, "yeti-editor");
            else
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Yeti", "editor", "run");
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(dir);
            else
            {
                const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(dir, ownerOnly);
                if (new DirectoryInfo(dir).LinkTarget != null) throw new IOException($"{dir} is a symbolic link; refusing to use it for the editor's relaunch file.");
                File.SetUnixFileMode(dir, ownerOnly);
            }
            if (new DirectoryInfo(dir).LinkTarget != null) throw new IOException($"{dir} is a symbolic link; refusing to use it for the editor's relaunch file.");
            return dir;
        }

        /// <summary>
        /// Asks the supervisor to start a new editor process with <paramref name="args"/> once this one exits. Without a
        /// supervisor (an editor process started by hand with <c>--child</c>), starts a new supervised editor itself.
        /// The caller then exits its app.
        /// </summary>
        public static void RequestRelaunch(IEnumerable<string> args)
        {
            var list = args.ToList();
            if (Environment.GetEnvironmentVariable(NextFileVariable) is { Length: > 0 } file)
            {
                // A new file (never through a link left in its place), in the supervisor's private folder.
                File.Delete(file);
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream))
                    foreach (var a in list) writer.WriteLine(EscapeLine(a));
                Environment.ExitCode = RelaunchCode;
                return;
            }
            var psi = SelfStartInfo();
            foreach (var a in list) psi.ArgumentList.Add(a);
            Process.Start(psi)?.Dispose();
        }

        /// <summary>Starts this app again: the apphost (<c>YetiEditor.exe</c>), or <c>dotnet YetiEditor.dll</c>.</summary>
        private static ProcessStartInfo SelfStartInfo()
        {
            var host = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the editor's own executable.");
            var psi = new ProcessStartInfo(host) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                psi.ArgumentList.Add(typeof(Supervisor).Assembly.Location);
            return psi;
        }
    }
}
