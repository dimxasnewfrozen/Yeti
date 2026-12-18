using System.Numerics;
using ImGuiNET;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>
/// Game &gt; Publish...: the one-command publish (M13, D-048) from the editor. It runs the same YetiPublish MSBuild
/// target as the project's <c>publish.ps1</c>/<c>publish.sh</c> (Yeti.Build), with the output in the Output panel.
/// </summary>
/// <remarks>
/// One thing at a time: Publish is off while a build, a run or a reload is under way, and Build &amp; Run, Server +
/// Clients and Rebuild &amp; Reload are off while a publish runs. A reload, a project switch or Exit during a publish
/// asks first ("Cancel the publish and ...?"). Cancelling kills the whole publish process tree without blocking the UI,
/// and a publish that failed or was cancelled is not offered by Open Publish Folder.
/// </remarks>
internal sealed partial class ProjectHost
{
    private const string PublishDialog = "Publish";
    private static readonly string[] PublishRids = ["win-x64", "linux-x64", "osx-arm64"];

    private bool _openPublishDialog;
    private readonly bool[] _publishRid = [true, true, false];
    private string _publishVersion = "";
    private bool _publishPack = true, _publishServer = true, _publishDocker, _publishZip;
    private string? _publishOutput;
    private Task<int>? _publish;
    private CancellationTokenSource? _publishCancel;
    private string? _publishedTo; // the last publish that succeeded
    private string? _publishing;  // the output folder of the publish under way
    private string? _publishError; // the dialog's last refusal (output folder not writable, ...)
    private string? _publishCancelAction; // "reload the game code": the prompt asking to cancel the publish first
    private Action? _afterPublishCancel;
    private bool _openPublishCancelPrompt;
    private const string PublishCancelPrompt = "Publish running";
    private bool _smokePressPublish; // --smoke-publish: press the dialog's Publish button on the next frame

    private string DefaultPublishOutput => Path.Combine(_project.Directory, "dist");

    private bool Publishing => _publish is { IsCompleted: false };

    /// <summary>A build, run or reload is under way (Publish waits for it).</summary>
    private bool BuildBusy => _reloadBuild != null || _runBusy;

    private void DrawPublishMenuItems()
    {
        var canPublish = _project.ClientProjectPath != null || _project.ServerProjectPath != null;
        if (Publishing)
        {
            if (ImGui.MenuItem("Cancel Publish")) _publishCancel?.Cancel();
        }
        else
        {
            if (ImGui.MenuItem("Publish...", "", false, canPublish && !BuildBusy)) _openPublishDialog = true;
            if (BuildBusy && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Wait for the build, run or reload under way.");
        }
        if (ImGui.MenuItem("Open Publish Folder", "", false, !Publishing && _publishedTo != null && Directory.Exists(_publishedTo)))
            ShellOpen(_publishedTo!);
    }

    /// <summary>
    /// Runs <paramref name="proceed"/> now when no publish is running; otherwise asks "Cancel the publish and
    /// <paramref name="action"/>?" first, and on yes cancels it (without waiting) and goes on.
    /// </summary>
    private void ConfirmPublishCancel(string action, Action proceed)
    {
        if (!Publishing)
        {
            proceed();
            return;
        }
        _publishCancelAction = action;
        _afterPublishCancel = proceed;
        _openPublishCancelPrompt = true;
    }

    private void DrawPublishCancelPrompt()
    {
        if (_openPublishCancelPrompt)
        {
            _openPublishCancelPrompt = false;
            ImGui.OpenPopup(PublishCancelPrompt);
        }
        if (_publishCancelAction is not { } action || !ImGui.BeginPopupModal(PublishCancelPrompt, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted($"A publish to {_publishing} is running.");
        ImGui.TextUnformatted($"Cancel it and {action}? The output it wrote so far is left incomplete.");
        if (!Publishing) ImGui.TextDisabled("(It has just finished.)");
        if (ImGui.Button(Publishing ? "Cancel Publish" : "Go On", new Vector2(UiScaling.Px(140), 0)))
        {
            var proceed = _afterPublishCancel;
            _publishCancelAction = null;
            _afterPublishCancel = null;
            ImGui.CloseCurrentPopup();
            _publishCancel?.Cancel();
            proceed?.Invoke();
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep Publishing", new Vector2(UiScaling.Px(140), 0)) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            _publishCancelAction = null;
            _afterPublishCancel = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void DrawPublishDialog()
    {
        DrawPublishCancelPrompt();
        if (_publish is { IsCompleted: true } done)
        {
            _publish = null;
            var ok = done.Result == 0;
            if (ok) _publishedTo = _publishing;
            else _log.Add($"The publish didn't finish: the folders in {_publishing} are incomplete.", OutputKind.Warning);
            _publishing = null;
            _context?.SetStatus(ok ? $"Published to {_publishedTo}" : "Publish failed or was cancelled: see Output");
            if (_smokeStage == 5)
            {
                var what = "the publish failed";
                SmokeDone(ok && SmokePublishCheck(out what), what);
            }
        }
        if (_openPublishDialog)
        {
            _openPublishDialog = false;
            _publishOutput ??= DefaultPublishOutput;
            _publishError = null;
            ImGui.OpenPopup(PublishDialog);
        }
        if (!ImGui.BeginPopupModal(PublishDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;

        ImGui.TextUnformatted("Builds a ready-to-ship client per platform and the headless server (Yeti.Build, the same as publish.ps1/.sh).");
        ImGui.SeparatorText("Platforms");
        for (var i = 0; i < PublishRids.Length; i++)
        {
            if (i > 0) ImGui.SameLine();
            ImGui.Checkbox(PublishRids[i], ref _publishRid[i]);
        }
        ImGui.TextDisabled("osx-arm64 builds aren't signed; see PUBLISHING.md.");
        ImGui.SeparatorText("Options");
        ImGui.SetNextItemWidth(UiScaling.Px(200));
        ImGui.InputTextWithHint("Version", "the project's Version", ref _publishVersion, 64);
        ImGui.Checkbox("Pack assets into assets.yetipak", ref _publishPack);
        if (_project.ServerProjectPath != null)
        {
            ImGui.Checkbox("Server", ref _publishServer);
            ImGui.BeginDisabled(!_publishServer);
            ImGui.SameLine();
            ImGui.Checkbox("Docker image (Linux server, when Docker runs)", ref _publishDocker);
            ImGui.EndDisabled();
        }
        ImGui.Checkbox("Zip each folder", ref _publishZip);
        var output = _publishOutput ?? DefaultPublishOutput;
        ImGui.SetNextItemWidth(UiScaling.Px(420));
        if (ImGui.InputText("Output folder", ref output, 1024)) _publishOutput = output;
        ImGui.TextDisabled($"{_project.Name}-<version>-<platform>/ and {Path.GetFileNameWithoutExtension(_project.ServerProject ?? "Server")}-<version>-<platform>/");
        var (problem, warning) = CheckPublishOutput(output);
        var red = new Vector4(1f, 0.45f, 0.4f, 1f);
        if (problem != null) ImGui.TextColored(red, problem);
        else if (warning != null) ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), warning);
        if (_publishError != null) ImGui.TextColored(red, _publishError);
        if (BuildBusy) ImGui.TextDisabled("Waiting for the build, run or reload under way.");

        var any = _publishRid.Any(on => on);
        ImGui.BeginDisabled(!any || problem != null || BuildBusy || Publishing);
        if (ImGui.Button("Publish", new Vector2(UiScaling.Px(100), 0)) || _smokePressPublish)
        {
            _smokePressPublish = false;
            if (StartPublish() is { } refused) _publishError = refused;
            else ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(UiScaling.Px(100), 0))) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>The output folder as a full path (relative ones are relative to the project folder).</summary>
    private string PublishOutputPath(string? folder) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(folder) ? DefaultPublishOutput : folder.Trim().Trim('"'), _project.Directory);

    /// <summary>
    /// What's wrong with the output folder (it can't be passed to MSBuild, or isn't a path), and what's worth a warning
    /// (inside the asset folder: the next publish would ship the last one).
    /// </summary>
    private (string? Problem, string? Warning) CheckPublishOutput(string? folder)
    {
        if (folder != null && folder.IndexOfAny([';', '"', '%', '$', '@']) >= 0)
            return ("The output folder can't contain ; \" % $ or @ (MSBuild would split or expand it).", null);
        string full;
        try { full = PublishOutputPath(folder); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return ("Not a valid folder: " + e.Message, null); }
        var assets = Path.GetRelativePath(_project.AssetsPath, full);
        var insideAssets = assets == "." || (!Path.IsPathRooted(assets) && assets != ".." && !assets.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        return (null, insideAssets ? "The output folder is inside the asset folder: the next publish would copy this one into the game." : null);
    }

    /// <summary>Whether the folder can be created and written to; the error message when not.</summary>
    private static string? CheckWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".yeti-write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"Can't write to {folder}: {e.Message}";
        }
    }

    /// <summary>
    /// Runs YetiPublish on the client project (or the server, for a server-only project) with the dialog's settings.
    /// Returns why it didn't start, or null when it did.
    /// </summary>
    private string? StartPublish()
    {
        if (Publishing) return "A publish is already running.";
        if (BuildBusy) return "Wait for the build, run or reload under way.";
        var entry = _project.ClientProjectPath ?? _project.ServerProjectPath;
        if (entry == null) return "The project has no client or server project to publish.";
        var server = _publishServer ? _project.ServerProjectPath : null;
        var rids = PublishRids.Where((_, i) => _publishRid[i]).ToArray();
        if (CheckPublishOutput(_publishOutput).Problem is { } problem) return problem;
        var output = PublishOutputPath(_publishOutput);
        if (CheckWritable(output) is { } notWritable) return notWritable;

        var args = new List<string>
        {
            "msbuild", entry, "-restore", "-t:YetiPublish", "-nologo", "-tl:off", "-nodeReuse:false", "-v:minimal",
            "-p:YetiGameName=" + _project.Name,
            "-p:YetiRids=" + string.Join(' ', rids),
            "-p:YetiDistDir=" + output,
            "-p:YetiAssetPack=" + (_publishPack ? "zip" : "none"),
            "-p:YetiZip=" + (_publishZip ? "true" : "false"),
        };
        if (_project.ClientProjectPath is { } client) args.Add("-p:YetiClientProject=" + client);
        else args.Add("-p:YetiPublishClient=false");
        if (server != null)
        {
            args.Add("-p:YetiServerProject=" + server);
            if (_publishDocker) args.Add("-p:YetiDocker=true");
        }
        else args.Add("-p:YetiPublishServer=false");
        if (!string.IsNullOrWhiteSpace(_publishVersion)) args.Add("-p:YetiAppVersion=" + _publishVersion.Trim());

        _publishing = output;
        _publishCancel?.Dispose();
        _publishCancel = new CancellationTokenSource();
        _log.ResetErrorCount();
        _log.Add($"Publishing {_project.Name} ({string.Join(", ", rids)}) to {output}...");
        _context?.SetStatus("Publishing...");
        ImGui.SetWindowFocus(OutputPanel.WindowTitle);
        _publish = Dotnet.RunAsync(_project.Directory, _log, _publishCancel.Token, args.ToArray());
        return null;
    }

    /// <summary>
    /// Stops a publish that is still running (editor shutdown). The cancel kills the process tree at once (Windows job)
    /// or on a worker; this waits a moment for it, never long.
    /// </summary>
    private void CancelPublish()
    {
        if (!Publishing) return;
        _publishCancel?.Cancel();
        try { _publish!.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
    }

    // ------------------------------------------------------------------ smoke (--smoke-publish <rid>)

    private void SmokePublishStart(string rid)
    {
        for (var i = 0; i < PublishRids.Length; i++) _publishRid[i] = PublishRids[i] == rid;
        _publishPack = true;
        _publishServer = true;
        _publishDocker = false;
        _publishZip = false;
        _publishVersion = "0.0.1-smoke";
        _publishOutput = DefaultPublishOutput;
        _openPublishDialog = true;
        _smokeDeadline = _app.Time.RealElapsed + 1;
        _smokeStage = 6; // screenshot the dialog, then press Publish (Smoke in ProjectHost.cs)
    }

    /// <summary>--smoke-publish, stage 6: once the dialog has been shown for a second, screenshot it and press Publish.</summary>
    private void SmokePublishDialog()
    {
        if (_app.Time.RealElapsed < _smokeDeadline) return;
        _window.Screenshot("yeti-editor-publish.png");
        _smokePressPublish = true;
        _smokeStage = 5; // DrawPublishDialog finishes the check when the publish ends
    }

    /// <summary>The client (and server, when the project has one) folders exist, the client's with an asset pack.</summary>
    private bool SmokePublishCheck(out string what)
    {
        var rid = _options.SmokePublish!;
        var dist = _publishedTo ?? "";
        var client = Path.Combine(dist, $"{_project.Name}-0.0.1-smoke-{rid}");
        var missing = new List<string>();
        if (_project.ClientProjectPath != null && !File.Exists(Path.Combine(client, "assets.yetipak"))) missing.Add(client + "/assets.yetipak");
        if (_project.ServerProjectPath is { } server)
        {
            var serverDir = Path.Combine(dist, $"{Path.GetFileNameWithoutExtension(server)}-0.0.1-smoke-{rid}");
            if (!Directory.Exists(serverDir)) missing.Add(serverDir);
        }
        what = missing.Count == 0 ? $"published {_project.Name} for {rid} to {dist}" : "missing " + string.Join(", ", missing);
        return missing.Count == 0;
    }
}
