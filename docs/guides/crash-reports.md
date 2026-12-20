# Crash reports

When a Yeti game crashes, it leaves a **crash report** on the player's machine: what threw, which system it was in, the last log lines, the machine, and a dump where the platform allows. At the next launch the game can show the report to the player or upload it. Crash reporting is **on by default**, writes **local files only**, and never sends anything unless your game does.

It lives in Core (`Yeti.Diagnostics`), uses only the .NET base library plus OS calls, and runs the same on clients and headless servers (D-075).

## What a crash leaves

Each report is a folder under `<DataDirectory>/crashes`, named by the UTC time and the process id:

```text
%APPDATA%/My Game/crashes/
  20261219-143005-8812/
    report.json   what happened, which system, the machine, your context
    log.txt       the last 1000 log lines, oldest first (times in UTC)
    dump.dmp      Windows minidump (core.<pid> on Linux)
```

`report.json` holds:

- `kind`: `unhandled-exception`, `reported` (you called `WriteReport`) or `abnormal-exit` (see [Native crashes](#native-crashes-kills-and-power-loss)).
- `exception`: the type, the message and the full text with the stack and inner exceptions.
- `system` and `phase`: the system that threw and its phase (`FixedUpdate`, `Render`, ...), when a system did.
- `thread`: its name, and whether it is the app's main thread. Exceptions on worker threads (`Thread`, the thread pool, tasks you wait on) are caught too.
- `app`: your game's name and version (the entry assembly's informational version, which `-p:YetiAppVersion` sets when you publish), the Yeti and .NET versions.
- `os`, `machine` (CPU name, core count, memory), `process` (uptime, working set), `frame` (frame, fixed tick, loaded scenes).
- `dump`: the dump file, or why there is none.
- `context`: your breadcrumbs (below) and, on clients, the backend, the GPU device (`client.device`: the GL version,
  renderer and vendor, or SDL3's GPU name, read once at startup), the window, and `client.backendTrial` while a
  backend the settings chose hasn't presented its first frame yet.

Reports never contain the user name, the machine name, the command line or environment variables. Paths under the user's home folder are shortened to `~`.

## Settings and defaults

Set them through `AppConfig.CrashReports`. Every value has a default:

| Setting | Default | What it does |
|---|---|---|
| `Folder` | `null`: `YETI_CRASH_DIR` if set, else `<DataDirectory>/crashes` | Where report folders go. Written with plain files, never through `SaveStorage` (a dying process must not go through a cloud backend). |
| `KeepReports` | 10 | The oldest folders beyond this are deleted. 0 keeps all. |
| `LogLines` | 1000 | Lines in the in-memory log ring and in `log.txt`. 0 turns the ring off. |
| `PersistLogRing` | `true` | Mirrors the ring into a memory-mapped file, so the lines survive native crashes. |
| `PersistedLineBytes` | 512 | Bytes per line in that file (about 500 KB for 1000 lines). |
| `Dump` | `Small` | `None`, `Small` (a few MB) or `WithHeap` (hundreds of MB, inspectable with SOS). None on macOS. |
| `DumpTimeout` | 30 s | How long Linux waits for `createdump`. |
| `WriteToStdErr` | `null`: on with `HeadlessRunner` | Also prints a summary to stderr. |
| `ArmOnRun` | `true` | Arm when `App.Run` starts; `false` leaves it to you (`CrashReports.Arm()`). |
| `Upload` | `null` | The upload hook (below). |

```csharp
using Yeti;
using Yeti.Diagnostics;

var app = new App(new AppConfig
{
    Name = "My Game",
    CrashReports = new CrashReportConfig
    {
        KeepReports = 5,
        Dump = CrashDumpKind.WithHeap,   // a debug build that wants the heap
    },
});
```

To turn crash reporting off, leave its flag out:

```csharp
var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.All & ~DefaultPlugins.CrashReports });
```

**When it is active.** The plugin always keeps the in-memory log ring. It installs its handlers, writes its session marker and looks for old reports only when `App.Run` starts the runner. Tests that drive an app with `Startup` and `Update` (including `TestApp`) never arm it, so they leave no files behind. At `App.Shutdown` it disarms.

## Reading reports and uploading them

At the next launch, `CrashReports.Pending` lists the reports your game hasn't handled yet, oldest first. Nothing is uploaded by default: Yeti has no network code here. Upload with whatever you use (Sentry, Backtrace, your own endpoint), and ask the player first if you want to.

The `Upload` hook is called with the `CrashReports` resource and each pending report, once, when crash reporting arms, before `Startup`. Start the upload in the background and mark the report when it is done:

```csharp
var app = new App(new AppConfig
{
    Name = "My Game",
    CrashReports = new CrashReportConfig { Upload = (crashes, report) => _ = UploadAsync(crashes, report) },
});

static async Task UploadAsync(CrashReports crashes, CrashReport report)
{
    await MyBackend.SendFolderAsync(report.Folder);   // report.json, log.txt and the dump
    crashes.MarkHandled(report);                      // keeps the folder, out of Pending from now on
}
```

Or read the list yourself, for example to show a "send the crash report?" dialog in your first scene:

```csharp
app.OnStartup(a =>
{
    var crashes = a.Resources.Get<CrashReports>();
    foreach (var report in crashes.Pending)
        a.Log.LogWarning("The last session crashed: {Report}", report);
});
```

- `MarkHandled(report)` writes a `handled` file in the folder. The folder stays until retention removes it.
- `Delete(report)` removes the folder. It only deletes folders inside the crash folder.
- Both are thread-safe, so a background upload can call them.

## Breadcrumbs and handled errors

`AddContext` adds a value to every report. The function runs while a report is written, possibly on a crashing worker thread, so return a cached string. Don't compute anything or take a lock in it:

```csharp
var crashes = app.Resources.Get<CrashReports>();
var level = "1-1";
crashes.AddContext("level", () => level);
crashes.AddContext("build", () => "nightly-412");
```

You decide what goes there, so keep personal data out of it.

For an error you caught but can't recover from, write a report yourself. The process carries on:

```csharp
try
{
    LoadWorld();
}
catch (InvalidDataException e)
{
    app.Resources.Get<CrashReports>().WriteReport(e, "world file corrupt");
    // show an error screen ...
}
```

`Crashing` is raised in-process right after a report is written, before the process ends. Use it for something short, like flushing a save. Don't wait on other threads or touch the GPU there.

`RecentLog()` returns the log lines the next report would hold, which is handy for an in-game "report a bug" button.

## Native crashes, kills and power loss

A crash in native code (a driver, a native library), being killed by the OS for running out of memory, Task Manager, or power loss never reaches managed code, so nothing can write a report at that moment. Yeti covers these at the **next launch**:

- While the game runs, crash reporting holds a **session marker** (`crashes/session-<pid>-<n>.lock`) and mirrors the log ring into a memory-mapped file next to it (`.ring`). The OS keeps a mapped file's pages when the process dies.
- A clean exit deletes both, including Ctrl+C and SIGTERM on `HeadlessRunner` and any normal process exit. A managed crash that wrote its report deletes them too.
- At the next launch, a marker that no running process holds becomes a report of kind `abnormal-exit`, with the lines that survived in `log.txt` and no stack. Several copies of the game running at once each hold their own marker, so a live one is never mistaken for a dead one.

## Dumps

| OS | File | How |
|---|---|---|
| Windows | `dump.dmp` | `MiniDumpWriteDump` from `dbghelp.dll` (part of Windows), in-process. Open it in Visual Studio or WinDbg. |
| Linux | `core.<pid>` | The .NET runtime's own `createdump`, which ships with the runtime and in self-contained publishes. Open it with `dotnet-dump analyze`. |
| macOS | none | The report and the log are still written; `dump.error` says why. |

On Linux, `createdump` attaches to the game with ptrace. Yeti allows that for the child under Yama's default scope 1, as the runtime does. Under scopes 2 and 3, or a strict seccomp profile (some containers), the dump is refused, and `dump.error` in the report says so.

## Dedicated servers

Servers use the same plugin. With `HeadlessRunner`:

- Every report is also summarised on **stderr**, which container logs keep: one JSON line you can match in your log pipeline, then the exception text.

  ```text
  {"event":"yeti-crash","kind":"unhandled-exception","app":"MyGame.Server","version":"1.2.0","type":"System.InvalidOperationException","message":"...","system":"MyGame.Combat.DamageSystem","phase":"FixedUpdate","thread":"Main","report":"/data/crashes/20261219-143005-1"}
  ```

- The process exits non-zero, so Docker, Kubernetes or systemd restarts it.
- The Dockerfile that [Yeti.Build](../PUBLISHING.md) generates for a Linux server makes `/data/crashes` and sets `YETI_CRASH_DIR=/data/crashes`. It also turns on the runtime's own native-crash dumps there: `DOTNET_DbgEnableMiniDump=1`, `DOTNET_DbgMiniDumpType=1`, `DOTNET_DbgMiniDumpName=/data/crashes/core.%e.%p.%t` and `DOTNET_EnableCrashReport=1`. Mount a volume to keep them: `docker run -v /srv/crashes:/data/crashes ...`. Turn this off with `-p:YetiServerCrashDumps=false`.

With those variables set, a managed crash may leave two dumps: Yeti's, in the report folder, and the runtime's. Set `Dump = CrashDumpKind.None` if the runtime's is enough for you.

## Exceptions that don't crash

Some failures are contained, and they write no report: an asset load that fails (its `Failed` event), and a script that throws (`DisableOnException`). A task whose exception nobody observes is logged as a warning, so it shows up in the next report's log, and doesn't end the process.

## See also

- API: [CrashReports](xref:Yeti.Diagnostics.CrashReports), [CrashReportConfig](xref:Yeti.Diagnostics.CrashReportConfig), [CrashReport](xref:Yeti.Diagnostics.CrashReport), [CrashKind](xref:Yeti.Diagnostics.CrashKind), [CrashDumpKind](xref:Yeti.Diagnostics.CrashDumpKind), [CrashReportPlugin](xref:Yeti.Diagnostics.CrashReportPlugin).
- [Publishing a game](../PUBLISHING.md) for the server Dockerfile.
