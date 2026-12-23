using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text.RegularExpressions;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Client;
using Yeti.Editor;
using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.EditorApp;

/// <summary>The project hub: New Project, Open, Recent. A small app of its own (no game loaded).</summary>
internal static class Hub
{
    public static int Run(EditorOptions options)
    {
        var log = new OutputLog();
        GameLoader.LoadEngine(); // as in project mode, so the editor's own scenes and panels see every engine type
        var app = new App(new AppConfig
        {
            Name = "Yeti Editor",
            ConfigureLogging = b => b.AddProvider(new OutputLoggerProvider(log)),
        })
            .AddPlugin(new ClientPlugin(new WindowConfig { Title = "Yeti Editor", Width = 1100, Height = 720, Features = ClientFeatures.Input, Backend = options.CreateBackend() }))
            .AddPlugin(new DebugOverlayPlugin(new DebugOverlayConfig { ToggleKey = Key.None, StartVisible = false, LayoutFile = null }));
        var hub = new HubLayer(app, options, log);
        var layers = app.Resources.Get<ImGuiLayers>();
        app.OnStartup(_ => layers.List.Add(hub));
        UiDriver.Install(app);
        app.Run();
        return Environment.ExitCode;
    }
}

/// <summary>The hub screen, drawn as one full-window ImGui window.</summary>
internal sealed partial class HubLayer : IImGuiLayer
{
    /// <summary>A project template the hub offers.</summary>
    private sealed record Template(string Id, string Label, string Description);

    private static readonly Template[] Templates =
    [
        new("yeti-2d", "2D", "A 2D camera, a ball with a 2D physics body and a ground collider. Space makes the ball jump."),
        new("yeti-3d", "3D", "A 3D camera, a sun light, a ground plane and a spinning cube."),
        new("yeti-net", "Networked", "A dedicated server and clients (server-authoritative, no prediction): each client steers its own ball in a shared arena."),
    ];

    private readonly App _app;
    private readonly EditorOptions _options;
    private readonly OutputLog _log;
    private readonly OutputView _output;
    private readonly Window _window;
    private Texture _mascot;
    private readonly RecentProjects _recent = RecentProjects.Load();
    private readonly TrustedProjects _trusted = TrustedProjects.Load();
    private const string TrustPrompt = "Trust this project?";

    // New project
    private string _name = "MyGame";
    private string _location = EditorPaths.DefaultProjectsFolder;
    private int _template;
    private bool _useSource;
    private string _engineSource = EditorPaths.EngineSource ?? "";
    private string _engineVersion = EditorPaths.EngineVersion;
    private string? _newProblem;
    private bool _newDirty = true;

    // Open
    private string _openPath = "";

    // Background work (results are picked up on the main thread)
    private volatile string? _sdkVersion;
    private volatile bool _sdkChecked;
    private volatile Task? _busy;
    private volatile string _status = "";
    private volatile string? _error;
    private volatile string[]? _relaunch;
    private volatile YetiProject? _opened;
    private volatile YetiProject? _askTrust; // waiting for the trust prompt's answer
    private bool _trustPromptOpen;

    private int _smokeStage;

    public HubLayer(App app, EditorOptions options, OutputLog log)
    {
        _app = app;
        _options = options;
        _log = log;
        _output = new OutputView(log);
        _window = app.Resources.Get<Window>();
        _useSource = _engineSource.Length > 0;
        _error = options.Error;
        _ = Task.Run(async () =>
        {
            _sdkVersion = await Dotnet.SdkVersionAsync();
            _sdkChecked = true;
            _newDirty = true;
        });
    }

    private bool Busy => _busy is { IsCompleted: false };

    public void Draw()
    {
        if (_relaunch is { } next)
        {
            _relaunch = null;
            if (_opened is { } project) _recent.Touch(project);
            Supervisor.RequestRelaunch(next);
            _app.RequestExit();
            return;
        }
        Smoke();

        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.WorkPos);
        ImGui.SetNextWindowSize(viewport.WorkSize);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize
                                       | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoDocking;
        var theme = EditorTheme.Current;
        var gap = UiScaling.Px(theme.Gap * 2f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, theme.Back);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(gap));
        var open = ImGui.Begin("##YetiHub", flags);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        if (open)
        {
            DrawHeader();
            ImGui.Spacing();
            ImGui.BeginDisabled(Busy);
            var outputHeight = UiScaling.Px(200);
            var size = new Vector2(MathF.Floor((ImGui.GetContentRegionAvail().X - gap) * 0.5f),
                MathF.Max(UiScaling.Px(200), ImGui.GetContentRegionAvail().Y - outputHeight - UiScaling.Px(66)));
            if (BeginCard("##new", size)) DrawNewProject();
            EndCard();
            ImGui.SameLine(0, gap);
            if (BeginCard("##open", size)) DrawOpenProject();
            EndCard();
            ImGui.EndDisabled();
            ImGui.Spacing();
            if (_error is { } error) Ui.Error(error, wrap: 0f);
            else if (_status.Length > 0) ImGui.TextUnformatted(_status);
            else ImGui.NewLine(); // the output stays where it is
            _output.Draw(ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing());
            DrawTrustPrompt();
        }
        ImGui.End();
    }

    /// <summary>A panel on the hub's darker background. Always pair with <see cref="EndCard"/>.</summary>
    private static bool BeginCard(string id, Vector2 size)
    {
        ImGui.PushStyleColor(ImGuiCol.ChildBg, EditorTheme.Current.Panel);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(UiScaling.Px(EditorTheme.Current.Gap * 2f)));
        var open = ImGui.BeginChild(id, size, ImGuiChildFlags.Borders);
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        return open;
    }

    private static void EndCard() => ImGui.EndChild();

    /// <summary>The first open of a project path: building it runs its code, so ask first.</summary>
    private void DrawTrustPrompt()
    {
        if (_askTrust is not { } project) return;
        if (!_trustPromptOpen)
        {
            _trustPromptOpen = true;
            ImGui.OpenPopup(TrustPrompt);
        }
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        if (!ImGui.BeginPopupModal(TrustPrompt, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted("Opening this project builds and runs its code. Only open projects you trust.");
        ImGui.Spacing();
        Ui.Dim($"{project.Name}  ({project.Directory})");
        ImGui.Spacing();
        if (Ui.FilledButton("Trust and Open", EditorTheme.Current.AccentFill, 150f))
        {
            _trusted.Trust(project);
            Answer();
            Start(BuildAndOpenAsync(project));
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(UiScaling.Px(150), 0)))
        {
            Answer();
            _status = "";
        }
        ImGui.EndPopup();

        void Answer()
        {
            _askTrust = null;
            _trustPromptOpen = false;
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary>The mascot, unpacked from the app's resources.</summary>
    private static Texture LoadMascot(Textures textures)
    {
        const int side = 96;
        using var packed = typeof(HubLayer).Assembly.GetManifestResourceStream("Yeti.EditorApp.yeti-96.rgba.gz")!;
        using var unpacked = new GZipStream(packed, CompressionMode.Decompress);
        var bytes = new byte[side * side * 4];
        unpacked.ReadExactly(bytes);
        var pixels = new Color[side * side];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = new Color(bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]);
        var texture = textures.Create(side, side, pixels);
        textures.SetFilter(texture, TextureFilter.Bilinear);
        return texture;
    }

    private void DrawHeader()
    {
        if (_app.Resources.TryGet<Textures>(out var textures))
        {
            if (!_mascot.IsValid) _mascot = LoadMascot(textures);
            Ui.Image(textures, _mascot, new Vector2(UiScaling.Px(52)));
            ImGui.SameLine(0, UiScaling.Px(12));
        }
        ImGui.BeginGroup();
        ImGui.PushFont(UiScaling.Title);
        ImGui.TextUnformatted("Yeti Editor");
        ImGui.PopFont();
        if (!_sdkChecked) Ui.Dim($"Engine {EditorPaths.EngineVersion}   Checking for the .NET SDK...");
        else if (SdkProblem() is { } problem) Ui.Error(problem);
        else Ui.Dim($"Engine {EditorPaths.EngineVersion}   .NET SDK {_sdkVersion}");
        ImGui.EndGroup();
    }

    private string? SdkProblem()
    {
        if (!_sdkChecked) return null;
        if (_sdkVersion == null) return "The .NET SDK wasn't found. Install .NET 10 (https://dotnet.microsoft.com/download) and restart the editor.";
        var major = int.TryParse(_sdkVersion.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;
        return major < 10 ? $"The .NET SDK is {_sdkVersion}; Yeti needs .NET 10 or newer." : null;
    }

    // ------------------------------------------------------------------ new project

    private void DrawNewProject()
    {
        Ui.Bold("New project");
        ImGui.Spacing();
        Ui.BeginField("Name");
        if (ImGui.InputText("##v", ref _name, 64)) _newDirty = true;
        Ui.EndField();
        Ui.BeginField("Location");
        if (ImGui.InputText("##v", ref _location, 1024)) _newDirty = true;
        Ui.EndField();
        Ui.Tooltip("The project is created in Location/Name.");
        Ui.Label("Template");
        for (var i = 0; i < Templates.Length; i++)
        {
            if (Ui.RadioButton(Templates[i].Label, _template == i)) _template = i;
            if (i < Templates.Length - 1) ImGui.SameLine();
        }
        ImGui.PushTextWrapPos(0f);
        Ui.Dim(Templates[_template].Description);
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        Ui.Label("Engine");
        if (Ui.RadioButton("NuGet packages", !_useSource)) { _useSource = false; _newDirty = true; }
        ImGui.SameLine();
        if (Ui.RadioButton("Local engine source", _useSource)) { _useSource = true; _newDirty = true; }
        Ui.BeginField(_useSource ? "Engine src folder" : "Package version");
        if (_useSource ? ImGui.InputText("##v", ref _engineSource, 1024) : ImGui.InputText("##v", ref _engineVersion, 64)) _newDirty = true;
        Ui.EndField();
        if (_useSource) Ui.Dim("Project references to a Yeti checkout (engine development).");

        if (_newDirty)
        {
            _newDirty = false;
            _newProblem = ValidateNew();
        }
        ImGui.Spacing();
        ImGui.BeginDisabled(_newProblem != null);
        if (Ui.FilledButton("Create", EditorTheme.Current.AccentFill, 120f, 30f)) Start(CreateAsync());
        ImGui.EndDisabled();
        if (_newProblem != null)
        {
            Ui.Warning(_newProblem, wrap: 0f);
        }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierName();

    private string? ValidateNew()
    {
        if (SdkProblem() is { } sdk) return sdk;
        if (!_sdkChecked) return "Checking for the .NET SDK...";
        if (!IdentifierName().IsMatch(_name)) return "The name must be a C# identifier: letters, digits and _, not starting with a digit.";
        if (_name is "Yeti" or "System") return $"'{_name}' would clash with a namespace the game uses; pick another name.";
        if (string.IsNullOrWhiteSpace(_location) || !Path.IsPathFullyQualified(_location)) return "The location must be a full path.";
        var target = Path.Combine(_location, _name);
        if (File.Exists(target)) return $"{target} is a file.";
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) return $"{target} already exists and isn't empty.";
        if (_useSource && !File.Exists(Path.Combine(_engineSource, "Yeti.Core", "Yeti.Core.csproj")))
            return "The engine src folder must contain Yeti.Core/Yeti.Core.csproj.";
        if (!_useSource && string.IsNullOrWhiteSpace(_engineVersion)) return "Enter the Yeti package version.";
        if (!Directory.Exists(EditorPaths.Templates)) return $"The project templates are missing ({EditorPaths.Templates}).";
        return null;
    }

    /// <summary>
    /// Installs the shipped templates into the editor's own template hive (<see cref="EditorPaths.TemplateHive"/>, via
    /// <c>--debug:custom-hive</c>), so the user's global <c>dotnet new</c> template list is never changed, then creates
    /// the project from there and opens it (trusted: the hub made it). Stale and duplicate template registrations from
    /// other editor builds are pruned first (<see cref="TemplateHive.Prune"/>).
    /// </summary>
    private async Task CreateAsync()
    {
        var template = Templates[_template];
        var target = Path.Combine(_location, _name);
        var hive = EditorPaths.TemplateHive;
        _status = "Installing the project templates...";
        var pruned = TemplateHive.Prune(hive, EditorPaths.Templates);
        if (pruned > 0) _log.Add($"Removed {pruned} stale or duplicate template registration(s) from {hive}.");
        if (await Dotnet.RunAsync(EditorPaths.Templates, _log, "new", "install", EditorPaths.Templates, "--force", "--debug:custom-hive", hive) != 0)
        {
            _error = "Could not install the project templates; see the output.";
            return;
        }
        _status = $"Creating {_name} from {template.Id}...";
        Directory.CreateDirectory(_location);
        string[] engine = _useSource ? ["--YetiSource", Path.GetFullPath(_engineSource)] : ["--YetiVersion", _engineVersion.Trim()];
        if (await Dotnet.RunAsync(_location, _log, ["new", template.Id, "-n", _name, "-o", target, .. engine, "--debug:custom-hive", hive]) != 0)
        {
            _error = "dotnet new failed; see the output.";
            return;
        }
        _trusted.Trust(target);
        await OpenAsync(target);
    }

    // ------------------------------------------------------------------ open

    private void DrawOpenProject()
    {
        Ui.Bold("Open project");
        ImGui.Spacing();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - UiScaling.Px(80));
        var enter = ImGui.InputTextWithHint("##open", "Project folder or yeti.project.json", ref _openPath, 1024, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_openPath) || SdkProblem() != null);
        if (ImGui.Button("Open", new Vector2(Ui.Fill, 0)) || (enter && !string.IsNullOrWhiteSpace(_openPath))) Start(OpenAsync(_openPath));
        ImGui.EndDisabled();

        ImGui.Spacing();
        ImGui.Spacing();
        Ui.Bold("Recent");
        ImGui.Spacing();
        if (_recent.Entries.Count == 0) Ui.Dim("No recent projects.");
        RecentProjects.Entry? remove = null;
        for (var i = 0; i < _recent.Entries.Count; i++)
        {
            var e = _recent.Entries[i];
            ImGui.PushID(i);
            if (DrawRecent(e, File.Exists(e.Path))) remove = e;
            ImGui.PopID();
        }
        if (remove != null) _recent.Remove(remove);
    }

    /// <summary>A recent project's row: its name over its path; a click opens it. True when its remove button is clicked.</summary>
    private bool DrawRecent(RecentProjects.Entry e, bool exists)
    {
        var theme = EditorTheme.Current;
        var line = ImGui.GetTextLineHeight();
        var button = UiScaling.Px(theme.IconButton);
        var size = new Vector2(ImGui.GetContentRegionAvail().X, line * 2f + UiScaling.Px(10f));
        ImGui.BeginDisabled(!exists);
        if (ImGui.Selectable("##open", false, ImGuiSelectableFlags.AllowOverlap, size)) Start(OpenAsync(e.Path));
        var at = ImGui.GetItemRectMin() + new Vector2(UiScaling.Px(8f), UiScaling.Px(6f));
        var end = ImGui.GetItemRectMax() - new Vector2(button + UiScaling.Px(4f), 0f);
        var dl = ImGui.GetWindowDrawList();
        dl.PushClipRect(ImGui.GetItemRectMin(), end, true);
        ImGui.PushFont(UiScaling.Bold);
        dl.AddText(at, ImGui.GetColorU32(theme.Text), e.Name);
        ImGui.PopFont();
        at.Y += line;
        dl.AddText(at, ImGui.GetColorU32(theme.Muted), exists ? e.Path : e.Path + "  (missing)");
        dl.PopClipRect();
        ImGui.EndDisabled();
        Ui.Tooltip(e.Path);
        ImGui.SameLine(ImGui.GetWindowWidth() - ImGui.GetStyle().WindowPadding.X - button - UiScaling.Px(12f));
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + UiScaling.Px(9f));
        return Ui.IconButton(Icons.Remove + "##remove", "Remove from the list");
    }

    /// <summary>
    /// Opens a project: asks first (the trust prompt) when its folder isn't trusted yet, then
    /// <see cref="BuildAndOpenAsync"/>.
    /// </summary>
    private async Task OpenAsync(string path)
    {
        YetiProject project;
        try { project = YetiProject.Load(path); }
        catch (Exception e)
        {
            _error = e.Message;
            return;
        }
        if (!_trusted.IsTrusted(project))
        {
            _status = $"Waiting: trust {project.Name}?";
            _askTrust = project;
            return;
        }
        await BuildAndOpenAsync(project);
    }

    /// <summary>Builds the project's gameplay library; on success the editor restarts in project mode with it.</summary>
    private async Task BuildAndOpenAsync(YetiProject project)
    {
        _status = $"Building {project.Name}...";
        _log.ResetErrorCount();
        ProjectHost.SyncPackages(project.FilePath, _log);
        if (await Dotnet.BuildAsync(project.BuildProjectPath, _log) != 0)
        {
            _status = "";
            _error = $"{Path.GetFileName(project.BuildProjectPath)} doesn't build ({_log.ErrorCount} error(s)); fix it and open again. Double-click an error to open its file.";
            return;
        }
        var dll = await Dotnet.TargetPathAsync(project.GameplayProjectPath);
        if (dll == null || !File.Exists(dll))
        {
            _error = "Could not find the gameplay project's built assembly.";
            return;
        }
        string? editorDll = null;
        if (project.EditorPluginsProjectPath is { } editorProject)
        {
            editorDll = await Dotnet.TargetPathAsync(editorProject);
            if (editorDll == null || !File.Exists(editorDll))
            {
                _error = "Could not find the editor plugins project's built assembly.";
                return;
            }
        }
        _status = $"Opening {project.Name}...";
        _opened = project;
        _relaunch = ["--project", project.FilePath, "--game-dll", dll, .. editorDll != null ? (string[])["--editor-dll", editorDll] : [], .. _options.SmokeArgs()];
    }

    private void Start(Task work)
    {
        _error = null;
        _busy = work.ContinueWith(t =>
        {
            if (t.Exception is { } e) _error = e.GetBaseException().Message;
            if (_relaunch == null) _status = "";
            _newDirty = true;
        }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ smoke (hidden flags, see Program.cs)

    private void Smoke()
    {
        if (_smokeStage == 0 && _options.Smoke == null && _options.Open is { } open)
        {
            _smokeStage = 2;
            Start(OpenAsync(open));
            return;
        }
        if (_options.Smoke is not { } after) return;
        if (_smokeStage == 0 && _app.Time.RealElapsed >= after)
        {
            _smokeStage = 1;
            _window.Screenshot("yeti-editor-hub.png");
        }
        else if (_smokeStage == 1)
        {
            _smokeStage = 2;
            if (_options.SmokeNew is { } id)
            {
                _template = Math.Max(0, Array.FindIndex(Templates, t => t.Id == id));
                _location = Environment.CurrentDirectory;
                _name = "SmokeNew" + DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
                _newProblem = ValidateNew();
                if (_newProblem == null) Start(CreateAsync());
                else _error = _newProblem;
            }
            else if (_options.Open is { } path) Start(OpenAsync(path));
            else _app.RequestExit();
        }
        else if (_smokeStage == 2 && _askTrust != null && _trustPromptOpen)
        {
            // An untrusted path: screenshot the prompt (after it has drawn once), then answer it as the user would.
            _smokeStage = 4;
            _window.Screenshot("yeti-editor-trust.png");
        }
        else if (_smokeStage == 4)
        {
            _smokeStage = 2;
            if (_askTrust is { } project)
            {
                _askTrust = null;
                _trustPromptOpen = false;
                _trusted.Trust(project);
                _log.Add($"Smoke: trusted {project.Directory} at the prompt");
                Start(BuildAndOpenAsync(project));
            }
        }
        else if (_smokeStage == 2 && (_options.Open != null || _options.SmokeNew != null) && !Busy && _relaunch == null && _error != null)
        {
            _smokeStage = 3;
            _log.Add("SMOKE FAIL: " + _error, OutputKind.Error);
            Environment.ExitCode = 1;
            _app.RequestExit();
        }
    }
}
