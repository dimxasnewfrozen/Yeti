using System.Diagnostics;
using System.Globalization;
using Yeti.EditorApp;

// YetiEditor [path]                 the hub; with a project path (folder or yeti.project.json), build and open it
// YetiEditor --open <path>          same
//
// The process the user starts is a small supervisor. It runs the editor itself as a child process and starts a fresh
// one whenever the editor asks: opening a project, and every Rebuild & Reload. Friflo (the ECS) registers component
// types once per process, so a rebuilt game DLL needs a new process (D-045; see README.md). The world, the open scene,
// the camera and the window size are carried across.
//
// Hidden test flags (scripted checks; see README.md):
//   --smoke <seconds>                 screenshot the hub (yeti-editor-hub.png) and the opened project
//                                     (yeti-editor-project.png) in the working folder; exit after the project's
//   --smoke-reload                    after the project screenshot: edit a .cs file, Rebuild & Reload, check the change
//   --smoke-authoring                 after the project screenshot: the M12 authoring flows (add component and script,
//                                     linked prefab + refresh + Make Local, data asset, rename, keep changes, unsaved prompt)
//   --smoke-multiplayer <clients>     after the project screenshot: Run Server + N Clients, wait for them to connect, stop
//   --smoke-new <template>            in the hub: create SmokeNew<n> from yeti-2d/3d/net in the working folder, then open it
try
{
    var options = EditorOptions.Parse(args);
    if (!options.IsChild) return Supervisor.Run(args);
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
        /// <summary>Project mode: the project file and the built gameplay assembly.</summary>
        public string? Project, GameDll;
        /// <summary>Project mode: restore the reload session (world, scene path, camera, window).</summary>
        public bool Restore;
        /// <summary>Hub: an error to show (e.g. a project that failed to load).</summary>
        public string? Error;
        public double? Smoke;
        public bool SmokeReload, SmokeReloadCheck, SmokeAuthoring;
        public int SmokeMultiplayer;
        /// <summary>Hub smoke: create a project from this template (in the working folder) instead of opening one.</summary>
        public string? SmokeNew;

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
                    case "--restore": o.Restore = true; break;
                    case "--error": o.Error = Next(); break;
                    case "--smoke": o.Smoke = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--smoke-reload": o.SmokeReload = true; break;
                    case "--smoke-reload-check": o.SmokeReloadCheck = true; break;
                    case "--smoke-authoring": o.SmokeAuthoring = true; break;
                    case "--smoke-multiplayer": o.SmokeMultiplayer = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--smoke-new": o.SmokeNew = Next(); break;
                    default:
                        if (a.StartsWith('-')) throw new ArgumentException($"unknown option {a}. Usage: YetiEditor [project folder or yeti.project.json]");
                        o.Open = a;
                        break;
                }
            }
            return o;
        }

        /// <summary>The smoke flags, passed on to the next editor process.</summary>
        public List<string> SmokeArgs()
        {
            var list = new List<string>();
            if (Smoke is { } s) list.AddRange(["--smoke", s.ToString(CultureInfo.InvariantCulture)]);
            if (SmokeReload) list.Add("--smoke-reload");
            if (SmokeAuthoring) list.Add("--smoke-authoring");
            if (SmokeMultiplayer > 0) list.AddRange(["--smoke-multiplayer", SmokeMultiplayer.ToString(CultureInfo.InvariantCulture)]);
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
        private const string NextFileVariable = "YETI_EDITOR_NEXT";

        public static int Run(string[] args)
        {
            var next = Path.Combine(Path.GetTempPath(), "yeti-editor", $"next-{Environment.ProcessId}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(next)!);
            Process? child = null;
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true; // the child shares the console and gets Ctrl+C too; wait for it to close cleanly
                try { if (child is { HasExited: false }) child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            };
            var childArgs = args;
            try
            {
                while (true)
                {
                    File.Delete(next);
                    var psi = SelfStartInfo();
                    psi.ArgumentList.Add("--child");
                    foreach (var a in childArgs) psi.ArgumentList.Add(a);
                    psi.Environment[NextFileVariable] = next;
                    var started = Stopwatch.StartNew();
                    child = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the editor process.");
                    child.WaitForExit();
                    var code = child.ExitCode;
                    child.Dispose();
                    child = null;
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
                    childArgs = File.ReadAllLines(next);
                    Console.WriteLine($"YetiEditor: restarting ({string.Join(' ', childArgs)})");
                }
            }
            finally
            {
                File.Delete(next);
            }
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
                File.WriteAllLines(file, list);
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
