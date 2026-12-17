using System.Numerics;
using ImGuiNET;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>
/// Game &gt; Publish...: the one-command publish (M13, D-048) from the editor. It runs the same YetiPublish MSBuild
/// target as the project's <c>publish.ps1</c>/<c>publish.sh</c> (Yeti.Build), with the output in the Output panel.
/// </summary>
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
    private string? _publishedTo;
    private bool _smokePressPublish; // --smoke-publish: press the dialog's Publish button on the next frame

    private string DefaultPublishOutput => Path.Combine(_project.Directory, "dist");

    private bool Publishing => _publish is { IsCompleted: false };

    private void DrawPublishMenuItems()
    {
        var canPublish = _project.ClientProjectPath != null || _project.ServerProjectPath != null;
        if (Publishing)
        {
            if (ImGui.MenuItem("Cancel Publish")) _publishCancel?.Cancel();
        }
        else if (ImGui.MenuItem("Publish...", "", false, canPublish)) _openPublishDialog = true;
        if (ImGui.MenuItem("Open Publish Folder", "", false, _publishedTo != null && Directory.Exists(_publishedTo)))
            ShellOpen(_publishedTo!);
    }

    private void DrawPublishDialog()
    {
        if (_publish is { IsCompleted: true } done)
        {
            _publish = null;
            var ok = done.Result == 0;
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

        var any = _publishRid.Any(on => on);
        ImGui.BeginDisabled(!any);
        if (ImGui.Button("Publish", new Vector2(UiScaling.Px(100), 0)) || _smokePressPublish)
        {
            _smokePressPublish = false;
            ImGui.CloseCurrentPopup();
            StartPublish();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(UiScaling.Px(100), 0))) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>Runs YetiPublish on the client project (or the server, for a server-only project) with the dialog's settings.</summary>
    private void StartPublish()
    {
        if (Publishing) return;
        var entry = _project.ClientProjectPath ?? _project.ServerProjectPath;
        if (entry == null) return;
        var server = _publishServer ? _project.ServerProjectPath : null;
        var rids = PublishRids.Where((_, i) => _publishRid[i]).ToArray();
        var output = Path.GetFullPath(string.IsNullOrWhiteSpace(_publishOutput) ? DefaultPublishOutput : _publishOutput.Trim(), _project.Directory);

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

        _publishedTo = output;
        _publishCancel?.Dispose();
        _publishCancel = new CancellationTokenSource();
        _log.ResetErrorCount();
        _log.Add($"Publishing {_project.Name} ({string.Join(", ", rids)}) to {output}...");
        _context?.SetStatus("Publishing...");
        ImGui.SetWindowFocus(OutputPanel.WindowTitle);
        _publish = Dotnet.RunAsync(_project.Directory, _log, _publishCancel.Token, args.ToArray());
    }

    /// <summary>Stops a publish that is still running (editor exit, reload, project switch).</summary>
    private void CancelPublish()
    {
        if (!Publishing) return;
        _publishCancel?.Cancel();
        try { _publish!.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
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
        var dist = _publishedTo!;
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
