using System.Numerics;
using ImGuiNET;
using Yeti.Editor;
using Yeti.Scenes;
using Widgets = Yeti.Editor.Ui;

namespace Yeti.EditorApp;

/// <summary>
/// Script files: Create script... and Import... in the inspector's Add Script list, and Open. A new script is built and the
/// game reloaded, then it is attached to the objects that were selected. When the build fails the file stays, and the script
/// is attached after the next build that succeeds (<see cref="PendingScripts"/>).
/// </summary>
internal sealed partial class ProjectHost : IScriptFiles
{
    private const string CreateDialog = "Create Script", ImportDialog = "Import Script", ReadyDialog = "Script Ready", FailedDialog = "Script Doesn't Build";

    private readonly Dictionary<Type, string?> _scriptFiles = [];
    private Entity[] _scriptTargets = [];
    private string _scriptName = "", _scriptError = "";
    private IReadOnlyList<string> _scriptImports = [];
    private bool _scriptBuild; // the build under way is for a new script
    private string? _openScriptDialog;
    private string? _newScriptFile;
    private string[] _scriptErrors = [];

    // ---------------------------------------------------------------- what the inspector asks for

    public void Create(IReadOnlyList<Entity> entities)
    {
        _scriptTargets = [.. entities];
        _scriptName = "";
        _scriptError = "";
        _openScriptDialog = CreateDialog;
    }

    public void ChooseImport(IReadOnlyList<Entity> entities)
    {
        _scriptTargets = [.. entities];
        _app.Resources.Get<EditorExtensions>().Importer?.Ask([("C# scripts", ["cs"])], many: false, AskToImport);
    }

    void IScriptFiles.Import(IReadOnlyList<string> files)
    {
        _scriptTargets = []; // dropped, or chosen among other files: nothing to attach them to
        AskToImport(files);
    }

    private void AskToImport(IReadOnlyList<string> files)
    {
        _scriptImports = [.. files.Where(static f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))];
        _scriptError = "";
        if (_scriptImports.Count > 0) _openScriptDialog = ImportDialog;
        else _context?.SetStatus("Scripts are C# files (.cs)");
    }

    public bool CanOpen(Type script)
    {
        if (!_scriptFiles.TryGetValue(script, out var file)) _scriptFiles[script] = file = script.Assembly == _game ? ScriptSource.FindFile(_project, script) : null;
        return file != null;
    }

    public void Open(Type script)
    {
        if (CanOpen(script)) ShellOpen(_scriptFiles[script]!);
    }

    // ---------------------------------------------------------------- creating and importing

    /// <summary>Writes the script, remembers what to attach it to, and rebuilds. Null, or why it can't.</summary>
    private string? CreateScript(string name, IReadOnlyList<Entity> targets)
    {
        if (ScriptSource.CheckName(_project, name, full => _game.GetType(full) != null) is { } why) return why;
        if (WhyNoBuild() is { } busy) return busy;
        string file;
        try { file = ScriptSource.Create(_project, name); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "It can't be written: " + e.Message; }
        _log.Add($"Created {file}.");
        BuildScripts([($"{ScriptSource.NamespaceOf(_project)}.{name}", file)], targets);
        return null;
    }

    /// <summary>Copies script files into the game and rebuilds. Null, or why it can't.</summary>
    private string? ImportScripts(IReadOnlyList<string> files, bool replace, IReadOnlyList<Entity> targets)
    {
        if (WhyNoBuild() is { } busy) return busy;
        var added = new List<(string, string)>();
        try
        {
            foreach (var file in files)
            {
                var copy = ScriptSource.Import(_project, file, replace);
                _log.Add($"Imported {copy}.");
                foreach (var script in ScriptSource.ScriptsIn(File.ReadAllText(copy))) added.Add((script, copy));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "It can't be copied: " + e.Message; }
        BuildScripts(added, targets);
        return null;
    }

    private string? WhyNoBuild() => PackagesBusy ? "Wait for the build, run or publish under way." : null;

    private void BuildScripts(IReadOnlyList<(string Script, string File)> scripts, IReadOnlyList<Entity> targets)
    {
        _scriptFiles.Clear();
        Authoring.AssignMissingIds(_app.World);
        var objects = targets.Where(static e => e.IsAlive && e.Has<Authored>() && !Authoring.IsLinkedContent(e)).Select(static e => e.Get<Authored>().Id).ToList();
        if (targets.Count > objects.Count)
            _log.Add($"{targets.Count - objects.Count} of the selected objects can't be found again after the reload (made by code, or part of a prefab): give them the script with Add Script then.", OutputKind.Warning);
        try
        {
            var pending = PendingScripts.Load(_project);
            foreach (var (script, file) in scripts) pending.Add(new PendingScripts.Entry { Script = script, File = file, Scene = _state.ScenePath, Objects = objects });
            PendingScripts.Save(_project, pending);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Add("The script won't be attached by itself: " + e.Message, OutputKind.Warning); }
        _scriptBuild = true;
        BeginReloadBuild(); // no question about unsaved changes: the reload carries them over
    }

    /// <summary>The game didn't build with the new script: says so, with what the compiler said.</summary>
    private void ScriptBuildFailed()
    {
        if (!_scriptBuild) return;
        _scriptBuild = false;
        _scriptErrors = _log.ErrorTexts();
        _newScriptFile = PendingScripts.Load(_project).LastOrDefault()?.File;
        _openScriptDialog = FailedDialog;
    }

    /// <summary>After a reload: attaches the scripts that were waiting for it.</summary>
    private void AttachPendingScripts()
    {
        var pending = PendingScripts.Load(_project);
        if (pending.Count == 0 || _state.Ui is not { } ui) return;
        var left = new List<PendingScripts.Entry>();
        var byId = Authoring.ById(_app.World);
        foreach (var entry in pending)
        {
            if (!File.Exists(entry.File)) continue; // deleted since
            if (_game.GetType(entry.Script) is not { } type || !typeof(Yeti.Scripting.Script).IsAssignableFrom(type))
            {
                left.Add(entry); // not in this build
                continue;
            }
            var attached = new List<Entity>();
            if (entry.Scene == _state.ScenePath)
                foreach (var id in entry.Objects)
                    if (byId.TryGetValue(id, out var entity) && ui.Inspector.AddScript(entity, type)) attached.Add(entity);
            if (attached.Count > 0) _state.SetSelection(attached);
            _log.Add(attached.Count > 0 ? $"{type.Name} is attached to {string.Join(", ", attached.Select(e => ui.Labels.Label(e)))}." : $"{type.Name} is ready: attach it with Add Script.");
            _newScriptFile = entry.File;
            _openScriptDialog = ReadyDialog;
        }
        try { PendingScripts.Save(_project, left); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.Add("Couldn't update the scripts waiting to be attached: " + e.Message, OutputKind.Warning); }
    }

    // ---------------------------------------------------------------- dialogs

    private static Vector2 DialogButton => new(UiScaling.Px(120), 0);

    private void DrawScriptDialogs()
    {
        if (_openScriptDialog is { } dialog && _state.Ui is not { Settled: false })
        {
            _openScriptDialog = null;
            ImGui.OpenPopup(dialog);
        }
        DrawCreateDialog();
        DrawImportDialog();
        DrawReadyDialog();
        DrawFailedDialog();
    }

    private void DrawCreateDialog()
    {
        if (!ImGui.BeginPopupModal(CreateDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted("Name of the new script");
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(UiScaling.Px(380));
        var enter = ImGui.InputTextWithHint("##name", "DoorOpener", ref _scriptName, 80, ImGuiInputTextFlags.EnterReturnsTrue);
        var name = _scriptName.Trim();
        var why = name.Length == 0 ? null : ScriptSource.CheckName(_project, name, full => _game.GetType(full) != null);
        var folder = Path.GetRelativePath(_project.Directory, ScriptSource.Folder(_project));
        Widgets.Dim(name.Length == 0 || why != null ? $"Saved in {folder}." : $"Saved as {Path.Combine(folder, name + ".cs")}.");
        Widgets.Dim(_scriptTargets.Length == 0 ? "The game is built and reloaded with it." : "The game is built and reloaded, then it is attached to what is selected.");
        if ((why ?? (_scriptError.Length > 0 ? _scriptError : null)) is { } problem) Widgets.Error(problem);
        ImGui.BeginDisabled(name.Length == 0 || why != null);
        var create = ImGui.Button("Create", DialogButton);
        ImGui.EndDisabled();
        if ((create || enter) && name.Length > 0 && why == null)
        {
            _scriptError = CreateScript(name, _scriptTargets) ?? "";
            if (_scriptError.Length == 0) ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", DialogButton) || ImGui.IsKeyPressed(ImGuiKey.Escape)) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawImportDialog()
    {
        if (!ImGui.BeginPopupModal(ImportDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;
        foreach (var file in _scriptImports) Widgets.Bold(Path.GetFileName(file));
        Widgets.Warning("A script is code. It runs on this computer as part of your game and can do anything you can. Import only scripts you trust.", UiScaling.Px(460));
        Widgets.Dim("It is copied into the game's Scripts folder; then the game is built and reloaded.");
        var taken = _scriptImports.Any(f => File.Exists(Path.Combine(ScriptSource.Folder(_project), Path.GetFileName(f))));
        if (taken) Widgets.Warning("The game already has a script file with this name.");
        if (_scriptError.Length > 0) Widgets.Error(_scriptError);
        if (ImGui.Button(taken ? "Replace It" : "Import", DialogButton))
        {
            _scriptError = ImportScripts(_scriptImports, replace: taken, _scriptTargets) ?? "";
            if (_scriptError.Length == 0) ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel", DialogButton) || ImGui.IsKeyPressed(ImGuiKey.Escape)) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawReadyDialog()
    {
        if (!ImGui.BeginPopupModal(ReadyDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextUnformatted($"{Path.GetFileName(_newScriptFile)} is part of the game now.");
        Widgets.Dim("After you change it, Rebuild & Reload (Ctrl+R) brings the changes in.");
        OpenOrClose();
        ImGui.EndPopup();
    }

    private void DrawFailedDialog()
    {
        if (!ImGui.BeginPopupModal(FailedDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.PushTextWrapPos(UiScaling.Px(560));
        ImGui.TextUnformatted("The game doesn't build with this script, so it wasn't reloaded. The file is kept, and the script is attached after the next build that succeeds (Ctrl+R).");
        foreach (var error in _scriptErrors.Take(6)) Widgets.Dim(error);
        ImGui.PopTextWrapPos();
        OpenOrClose();
        ImGui.EndPopup();
    }

    /// <summary>The buttons that open the new script's file, or just close the dialog.</summary>
    private void OpenOrClose()
    {
        ImGui.BeginDisabled(_newScriptFile == null);
        if (ImGui.Button("Open It", DialogButton))
        {
            ShellOpen(_newScriptFile!);
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        Widgets.Tooltip("Opens the file in your computer's editor for C# files");
        ImGui.SameLine();
        if (ImGui.Button("Close", DialogButton) || ImGui.IsKeyPressed(ImGuiKey.Escape)) ImGui.CloseCurrentPopup();
    }

    // ---------------------------------------------------------------- smoke (--smoke-scripts)

    private const string SmokeScript = "SmokeTurner", SmokeMistake = "this doesn't compile\n";
    private int _scriptsSmokeStep;
    private double _scriptsSmokeAt;

    /// <summary>The robot from the Forest sample, as if chosen in Import... and dragged into the 3D view.</summary>
    private Entity ImportAndPlaceModel()
    {
        var robot = Path.GetFullPath(Path.Combine(EditorPaths.EngineSource ?? ".", "..", "samples", "Forest", "assets", "robot.glb"));
        string? imported = null;
        _app.Resources.Get<EditorExtensions>().Importer!.Import([robot], "models", files => imported = files.Count > 0 ? files[0] : null);
        if (imported != "models/robot.glb") { SmokeDone(false, $"{robot} wasn't imported: {imported}"); return default; }
        var placed = _state.Ui!.PlacementTool.PlaceAt(imported, is3D: true, new Vector3(2, 0, 1));
        if (!placed.IsAlive || !placed.Has<Yeti.Graphics.ModelRenderer>() || !placed.Has<Yeti.Graphics.Animator>() || placed.Get<Name>().Value != "robot")
        { SmokeDone(false, "the model wasn't placed with its animations: " + _state.Ui.PlacementTool.LastError); return default; }
        return placed;
    }

    /// <summary>
    /// <c>--smoke-scripts</c>: imports a model, places it, and creates a script for it through the dialog's code, with a mistake
    /// in the game (the build fails, the file stays); repairs it, and checks after the reload that it is attached and selected.
    /// </summary>
    private void SmokeScriptsStep()
    {
        var t = _app.Time.RealElapsed;
        if (t < _scriptsSmokeAt) return;
        _scriptsSmokeAt = t + 0.5; // let each view draw before its screenshot
        var file = Path.Combine(ScriptSource.Folder(_project), SmokeScript + ".cs");
        switch (_scriptsSmokeStep++)
        {
            case 0 when _options.SmokeScripts == 1:
                if (ImportAndPlaceModel() is not { IsAlive: true } model) return;
                Create([model]);
                _scriptName = SmokeScript;
                break;
            case 1 when _options.SmokeScripts == 1:
                _window.Screenshot("yeti-editor-create-script.png");
                break;
            case 2 when _options.SmokeScripts == 1:
                if (CreateScript("2Fast", []) == null || CreateScript("class", []) == null) SmokeDone(false, "a bad script name was accepted");
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(_project.GameplayProjectPath)!, "SmokeMistake.cs"), SmokeMistake);
                if (CreateScript(SmokeScript, [_state.Selected]) is { } why) SmokeDone(false, "the script wasn't created: " + why);
                break;
            case 3 when _options.SmokeScripts == 1:
                if (_reloadBuild != null)
                {
                    _scriptsSmokeStep--; // still building
                    return;
                }
                if (_scriptErrors.Length == 0 || !File.Exists(file)) SmokeDone(false, "a script that doesn't build wasn't reported");
                File.Delete(Path.Combine(Path.GetDirectoryName(_project.GameplayProjectPath)!, "SmokeMistake.cs"));
                BeginReloadBuild();
                break;
            case 1 when _options.SmokeScripts == 2:
                _window.Screenshot("yeti-editor-script.png");
                break;
            case 2 when _options.SmokeScripts == 2:
                var entity = _state.Selected;
                var type = _game.GetType($"{ScriptSource.NamespaceOf(_project)}.{SmokeScript}");
                var ok = entity.IsAlive && type != null && CanOpen(type) && _state.Scripts!.GetScripts(entity).ToArray().Any(s => s?.GetType() == type);
                SmokeDone(ok, ok ? "the new script was attached to the selected object, after a failed build and a reload" : "the new script isn't on the selected object");
                break;
        }
    }
}
