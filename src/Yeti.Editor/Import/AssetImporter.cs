using System.Numerics;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Backend;

namespace Yeti.Editor;

/// <summary>
/// Brings files from outside into the project: the "Import..." buttons (the system's file dialog) and files dropped on the
/// window. It copies them with what they need, asks before it replaces a file, and says why a file can't be used
/// (<see cref="ImportPlan"/>). Then it hands the new assets to whoever asked.
/// </summary>
internal sealed class AssetImporter(App app, EditorState state, EditorExtensions extensions)
{
    private const string ConflictDialog = "Replace Files?", RefusedDialog = "Not Imported";

    private readonly AssetServer _assets = app.Resources.Get<AssetServer>();
    private readonly ILogger _log = app.CreateLogger<AssetImporter>();
    private (ImportPlan Plan, List<string> Conflicts, Action<IReadOnlyList<string>>? Done)? _asking;
    private IReadOnlyList<(string File, string Why)> _refused = [];
    private bool _openConflict, _openRefused;

    /// <summary>Called after files were copied, so the Assets panel lists them.</summary>
    public Action? Copied { get; set; }

    /// <summary>The plan waiting for an answer about files in the way (test support).</summary>
    internal IReadOnlyList<string> Conflicts => _asking?.Conflicts ?? [];

    /// <summary>What the last import refused, and why (test support).</summary>
    internal IReadOnlyList<(string File, string Why)> Refused => _refused;

    /// <summary>Whether this window can open the system's file dialog.</summary>
    public bool CanChoose => app.Resources.Contains<IPlatform>();

    /// <summary>
    /// Opens the system's file dialog, then imports what was chosen into <paramref name="folder"/>.
    /// </summary>
    /// <param name="folder">Relative to the asset root; empty for the root.</param>
    /// <param name="only">The kind of files to choose from: a name and extensions with their dots; null for everything Yeti reads.</param>
    /// <param name="many">Whether several files can be chosen.</param>
    /// <param name="done">Gets the imported assets' paths, relative to the asset root.</param>
    public void Choose(string folder, (string Name, IReadOnlyList<string> Extensions)? only, bool many, Action<IReadOnlyList<string>>? done)
    {
        // A dialog's pattern has single extensions: ".scene.json" is any .json there.
        var filters = new List<(string, string[])>();
        if (only is { Extensions.Count: > 0 } kind) filters.Add((kind.Name, [.. kind.Extensions.Select(static e => e[(e.LastIndexOf('.') + 1)..]).Distinct()]));
        else
        {
            filters.Add(("Everything Yeti reads", [.. Kinds.SelectMany(static k => k.Extensions)]));
            foreach (var (name, extensionsOf) in Kinds) filters.Add((name, extensionsOf));
        }
        filters.Add(("All files", ["*"]));
        Ask(filters, many, files => Import(files, folder, done));
    }

    /// <summary>Opens the system's file dialog; <paramref name="chosen"/> gets the files' full paths, unless it was cancelled.</summary>
    public void Ask(IReadOnlyList<(string, string[])> filters, bool many, Action<string[]> chosen)
    {
        var request = new FileDialogRequest(filters, many, (files, error) =>
        {
            if (error != null) Say("The file dialog couldn't open: " + error);
            else if (files.Length > 0) chosen(files);
        });
        if (!app.Resources.TryGet<IPlatform>(out var platform) || !platform.ShowOpenFileDialog(request))
            Say("This window can't open a file dialog. Drop the files onto the Assets panel instead, or copy them into the project's assets folder.");
    }

    /// <summary>Copies files, or whole folders, from anywhere into <paramref name="folder"/>; asks first when some are in the way.</summary>
    public void Import(IReadOnlyList<string> files, string folder, Action<IReadOnlyList<string>>? done = null)
    {
        ImportPlan plan;
        try { plan = ImportPlan.Make(files, _assets.Root, folder, IsKnown); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Refuse([(files.Count == 1 ? files[0] : "These files", e.Message)]);
            return;
        }
        if (plan.Scripts.Count > 0)
        {
            if (extensions.ScriptFiles is { } scripts) scripts.Import(plan.Scripts);
            else plan.Refused.AddRange(plan.Scripts.Select(static s => (s, "Scripts are part of the game's code. Import them in YetiEditor, or copy them into the gameplay project.")));
        }
        Refuse(plan.Refused);
        if (plan.Items.Count == 0) return;
        var conflicts = plan.Conflicts();
        if (conflicts.Count == 0)
        {
            Finish(plan, ImportConflict.Replace, done);
            return;
        }
        _asking = (plan, conflicts, done);
        _openConflict = true;
    }

    /// <summary>Answers the question about files in the way; null cancels the import.</summary>
    internal void Answer(ImportConflict? choice)
    {
        if (_asking is not { } asked) return;
        _asking = null;
        if (choice is { } how) Finish(asked.Plan, how, asked.Done);
        else Say("Nothing was imported");
    }

    private void Finish(ImportPlan plan, ImportConflict how, Action<IReadOnlyList<string>>? done)
    {
        List<string> imported;
        try { imported = plan.Copy(how); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Refuse([("The import stopped", e.Message)]);
            Copied?.Invoke();
            return;
        }
        Copied?.Invoke();
        Say(imported.Count == 1 ? $"Imported {imported[0]}" : $"Imported {imported.Count} files");
        foreach (var path in imported) _log.LogInformation("Editor: imported {Path}", path);
        done?.Invoke(imported);
    }

    private void Refuse(IReadOnlyList<(string File, string Why)> refused)
    {
        _refused = refused;
        _openRefused = refused.Count > 0;
        foreach (var (file, why) in refused) _log.LogWarning("Editor: import: {File}: {Why}", Path.GetFileName(file), why);
    }

    private void Say(string message)
    {
        if (state.Ui is { } ui) ui.Context.Status = message;
    }

    /// <summary>The question about files in the way, and what couldn't be imported.</summary>
    public void Draw()
    {
        if (_openConflict)
        {
            _openConflict = false;
            ImGui.OpenPopup(ConflictDialog);
        }
        else if (_openRefused && _asking == null)
        {
            _openRefused = false;
            ImGui.OpenPopup(RefusedDialog);
        }
        if (ImGui.BeginPopupModal(ConflictDialog, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var conflicts = Conflicts;
            ImGui.TextUnformatted(conflicts.Count == 1 ? "The project already has another file with this name:" : $"The project already has {conflicts.Count} other files with these names:");
            foreach (var path in conflicts.Take(12)) Ui.Dim(path);
            if (conflicts.Count > 12) Ui.Dim($"and {conflicts.Count - 12} more");
            var width = new Vector2(UiScaling.Px(110), 0);
            ImportConflict? choice = null;
            var answered = false;
            if (ImGui.Button("Replace", width)) (choice, answered) = (ImportConflict.Replace, true);
            Ui.Tooltip("Write over the project's files. Everything that uses them shows the new ones.");
            ImGui.SameLine();
            if (ImGui.Button("Keep Both", width)) (choice, answered) = (ImportConflict.KeepBoth, true);
            Ui.Tooltip("Give the new files another name.");
            ImGui.SameLine();
            if (ImGui.Button("Cancel", width) || ImGui.IsKeyPressed(ImGuiKey.Escape)) answered = true;
            if (answered)
            {
                ImGui.CloseCurrentPopup();
                Answer(choice);
            }
            ImGui.EndPopup();
        }
        if (!ImGui.BeginPopupModal(RefusedDialog, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.PushTextWrapPos(UiScaling.Px(480));
        foreach (var (file, why) in _refused.Take(12))
        {
            Ui.Bold(Path.GetFileName(file));
            ImGui.TextUnformatted(why);
        }
        if (_refused.Count > 12) Ui.Dim($"and {_refused.Count - 12} more: see the log");
        ImGui.PopTextWrapPos();
        if (ImGui.Button("OK", new Vector2(UiScaling.Px(110), 0)) || ImGui.IsKeyPressed(ImGuiKey.Escape)) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    // ---------------------------------------------------------------- kinds of files

    /// <summary>What people import, by kind, for the dialog's filters (extensions without dots).</summary>
    private static readonly (string Name, string[] Extensions)[] Kinds =
    [
        ("Models", ["glb", "gltf", "obj", "iqm", "vox", "m3d"]),
        ("Images", ["png", "jpg", "jpeg", "bmp", "gif", "qoi"]),
        ("Sounds and music", ["wav", "ogg", "mp3", "flac", "qoa"]),
        ("Fonts", ["ttf", "otf", "fnt"]),
        ("Scenes, prefabs and data", ["json"]),
        ("Shaders", ["vert", "frag", "vs", "fs", "glsl"]),
        ("Scripts", ["cs"]),
    ];

    /// <summary>Whether Yeti reads files with this extension (with its dot, lower case).</summary>
    internal bool IsKnown(string extension) =>
        Array.Exists(Kinds, k => Array.IndexOf(k.Extensions, extension[1..]) >= 0) || _assets.ReadsExtension(extension);

    /// <summary>The file endings an asset field of this type takes, with their dots; empty when any may do.</summary>
    internal IReadOnlyList<string> EndingsFor(Type assetType)
    {
        if (assetType == typeof(Graphics.Font) || assetType.Name == "FontAsset") return [".ttf", ".otf", ".fnt"];
        if (assetType.Name == "ShaderAsset") return [".frag", ".fs", ".glsl", ".vert", ".vs"];
        return _assets.ExtensionsOf(assetType);
    }

    /// <summary>The project's files that fit an asset field of this type: by ending, and data assets by the type they say they hold.</summary>
    internal List<string> FilesFor(Type assetType)
    {
        var files = ProjectFiles(EndingsFor(assetType));
        if (!assetType.IsGenericType || assetType.GetGenericTypeDefinition() != typeof(DataAssetValue<>)) return files;
        var name = GameTypes.NameOf(assetType.GetGenericArguments()[0]);
        files.RemoveAll(path =>
        {
            try { return DataAssets.ReadTypeName(_assets.Files.ReadAllBytes(Path.Combine(_assets.Root, path)), path) != name; }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
        });
        return files;
    }

    /// <summary>
    /// Where a file imported for an asset field goes: beside the asset the field has, else where the project keeps files of
    /// that kind, else a folder named after it.
    /// </summary>
    internal string FolderFor(string? current, IReadOnlyList<string> endings)
    {
        if (current is { Length: > 0 } && !current.Contains(':') && current.LastIndexOf('/') is > 0 and var slash) return current[..slash];
        if (endings.Count == 0) return "";
        var counts = new Dictionary<string, int>();
        foreach (var path in ProjectFiles(endings))
        {
            var folder = path.LastIndexOf('/') is > 0 and var at ? path[..at] : "";
            counts[folder] = counts.GetValueOrDefault(folder) + 1;
        }
        if (counts.Count > 0) return counts.MaxBy(static c => c.Value).Key;
        var kind = Array.Find(Kinds, k => Array.IndexOf(k.Extensions, endings[0][(endings[0].LastIndexOf('.') + 1)..]) >= 0).Name;
        return kind switch { "Models" => "models", "Images" => "textures", "Sounds and music" => "sounds", "Fonts" => "fonts", "Shaders" => "shaders", _ => "" };
    }

    /// <summary>The project's asset files with one of these endings (all for none), relative to the asset root, sorted.</summary>
    internal List<string> ProjectFiles(IReadOnlyList<string> endings)
    {
        var root = AssetServer.ToKey(Path.GetFullPath(_assets.Root)).TrimEnd('/') + "/";
        var found = new List<string>();
        try
        {
            foreach (var file in _assets.Files.EnumerateFiles(_assets.Root, recursive: true))
            {
                var path = file.Replace('\\', '/');
                if (!path.StartsWith(root, AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
                if (endings.Count > 0 && !endings.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase))) continue;
                found.Add(path[root.Length..]);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning("Editor: can't list the assets: {Message}", e.Message); }
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }
}

/// <summary>What a host with the game's source code (YetiEditor) does with script files. The in-game editor has none.</summary>
internal interface IScriptFiles
{
    /// <summary>Asks for a name and creates a script, which is attached to <paramref name="entities"/> once it is built.</summary>
    void Create(IReadOnlyList<Entity> entities);

    /// <summary>Asks for a script file and copies it into the game, attached like a new one.</summary>
    void ChooseImport(IReadOnlyList<Entity> entities);

    /// <summary>Copies script files into the game.</summary>
    void Import(IReadOnlyList<string> files);

    /// <summary>Whether the source file of <paramref name="script"/> is known.</summary>
    bool CanOpen(Type script);

    /// <summary>Opens a script's source file in the system's editor for it.</summary>
    void Open(Type script);
}
