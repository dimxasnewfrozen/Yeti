using System.Numerics;
using ImGuiNET;
using Yeti.Assets;

namespace Yeti.Editor;

/// <summary>What the scene file dialog asks a path for.</summary>
internal enum SceneFileDialog
{
    /// <summary>No dialog.</summary>
    None,
    /// <summary>File &gt; New Scene: an empty scene at a new path.</summary>
    NewScene,
    /// <summary>File &gt; Save Scene As: the edited scene under another path.</summary>
    SaveSceneAs,
    /// <summary>Hierarchy &gt; Save as Prefab: a subtree as a prefab file, replaced by a linked instance.</summary>
    SavePrefab,
}

/// <summary>
/// File menu commands shared by the in-game editor's toolbar and YetiEditor's own File menu: New Scene, Save Scene, Save
/// Scene As, and the Hierarchy's Save as Prefab, with the path dialog they use.
/// </summary>
internal sealed partial class EditorUi
{
    private SceneFileDialog _fileDialog, _fileDialogOpen;
    private string _fileDialogPath = "";
    private Entity _fileDialogEntity;
    private string? _fileDialogError;
    private const string FileDialogTitle = "##scene-file";

    /// <summary>The toolbar's File menu (when <see cref="EditorConfig.ShowFileMenu"/> is on).</summary>
    private void DrawFileMenu()
    {
        if (!ImGui.BeginMenu("File")) return;
        DrawSceneFileMenuItems();
        ImGui.EndMenu();
    }

    /// <summary>New Scene..., Save Scene, Save Scene As...: for a File menu (the toolbar's, or a host's own).</summary>
    internal void DrawSceneFileMenuItems()
    {
        var editing = !_state.IsPlaying;
        if (ImGui.MenuItem("New Scene...", "", false, editing)) RequestSceneFileDialog(SceneFileDialog.NewScene);
        if (ImGui.MenuItem(_state.IsDirty ? "Save Scene *" : "Save Scene", _keys.SaveScene.ToString(), false, editing)) Save();
        if (ImGui.MenuItem("Save Scene As...", "", false, editing)) RequestSceneFileDialog(SceneFileDialog.SaveSceneAs);
    }

    /// <summary>Opens the path dialog for <paramref name="kind"/> on the next frame (for Save as Prefab, of <paramref name="entity"/>).</summary>
    internal void RequestSceneFileDialog(SceneFileDialog kind, Entity entity = default)
    {
        _fileDialog = kind;
        _fileDialogEntity = entity;
        _fileDialogError = null;
        _fileDialogPath = kind switch
        {
            SceneFileDialog.SaveSceneAs => _state.ScenePath,
            SceneFileDialog.SavePrefab => SuggestPrefabPath(entity),
            _ => SuggestNewScenePath(),
        };
    }

    /// <summary>Closes the path dialog, if it is up (test support).</summary>
    internal void CloseSceneFileDialog() => _fileDialog = SceneFileDialog.None;

    /// <summary>File &gt; New Scene: after the unsaved-changes prompt, an empty scene at <paramref name="path"/>.</summary>
    internal void StartNewScene(string path) => _state.ConfirmUnsaved("start a new scene", () =>
    {
        Try(() => $"New scene {_state.NewScene(path)}");
        _assets.MarkDirty();
    });

    /// <summary>File &gt; Save Scene As.</summary>
    internal void SaveSceneAs(string path)
    {
        Try(() => $"Saved {_state.SaveSceneAs(path)}");
        _assets.MarkDirty();
    }

    /// <summary>Hierarchy &gt; Save as Prefab. Returns the linked instance, or the null entity if it failed.</summary>
    internal Entity SavePrefab(Entity entity, string path)
    {
        var instance = default(Entity);
        Try(() =>
        {
            instance = _state.SaveAsPrefab(entity, path);
            return $"Saved {EditorState.AssetFilePath(path, ".prefab.json")} and linked it in place";
        });
        _assets.MarkDirty();
        return instance;
    }

    private string SuggestNewScenePath()
    {
        var folder = Path.GetDirectoryName(_state.ScenePath.Replace('\\', '/'))?.Replace('\\', '/');
        var prefix = string.IsNullOrEmpty(folder) ? "" : folder + "/";
        var root = _app.Resources.Get<AssetServer>().Root;
        for (var i = 1; ; i++)
        {
            var candidate = $"{prefix}new{(i == 1 ? "" : i.ToString(System.Globalization.CultureInfo.InvariantCulture))}.scene.json";
            if (!File.Exists(Path.Combine(root, candidate))) return candidate;
        }
    }

    private static string SuggestPrefabPath(Entity entity)
    {
        var name = entity.IsAlive && entity.TryGet<Name>(out var n) && !string.IsNullOrWhiteSpace(n.Value) ? n.Value : "prefab";
        var chars = name.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '-').ToArray();
        var stem = new string(chars).Trim('-');
        return (stem.Length > 0 ? stem : "prefab") + ".prefab.json";
    }

    /// <summary>The path dialog: a path relative to the asset folder, checked as it is typed.</summary>
    private void DrawSceneFileDialog()
    {
        if (_fileDialog == SceneFileDialog.None)
        {
            if (_fileDialogOpen != SceneFileDialog.None && ImGui.BeginPopupModal(FileDialogTitle)) // closed from outside
            {
                ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
            _fileDialogOpen = SceneFileDialog.None;
            return;
        }
        if (_fileDialogOpen != _fileDialog)
        {
            _fileDialogOpen = _fileDialog;
            ImGui.OpenPopup(FileDialogTitle);
        }
        if (!ImGui.BeginPopupModal(FileDialogTitle, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar))
        {
            _fileDialog = SceneFileDialog.None;
            return;
        }
        var kind = _fileDialog;
        var (title, extension, action) = kind switch
        {
            SceneFileDialog.NewScene => ("New Scene", ".scene.json", "Create"),
            SceneFileDialog.SaveSceneAs => ("Save Scene As", ".scene.json", "Save"),
            _ => ("Save as Prefab", ".prefab.json", "Save"),
        };
        ImGui.TextUnformatted(title);
        ImGui.Separator();
        if (kind == SceneFileDialog.SavePrefab)
        {
            var label = _fileDialogEntity.IsAlive ? _labels.Label(_fileDialogEntity) : "(deleted)";
            ImGui.TextUnformatted($"Writes {label} and its children as a prefab, then puts a linked instance in its place.");
            Ui.Dim("One undo step; the file stays if you undo.");
        }
        ImGui.TextUnformatted("Path, relative to the asset folder:");
        ImGui.SetNextItemWidth(UiScaling.Px(360));
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        var enter = ImGui.InputText("##path", ref _fileDialogPath, 260, ImGuiInputTextFlags.EnterReturnsTrue);

        string? problem = null, note = null, file = null;
        try
        {
            file = EditorState.AssetFilePath(_fileDialogPath, extension);
            var exists = File.Exists(Path.Combine(_app.Resources.Get<AssetServer>().Root, file));
            if (kind == SceneFileDialog.NewScene && exists) problem = $"{file} already exists: open it instead.";
            else if (exists) note = $"{file} exists and will be replaced.";
            else if (file != _fileDialogPath.Trim().Replace('\\', '/')) note = $"Saves {file}";
            if (kind == SceneFileDialog.SavePrefab && !_fileDialogEntity.IsAlive) problem = "The entity no longer exists.";
            if (kind == SceneFileDialog.SavePrefab && string.Equals(file, _state.ScenePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                problem = "That is the open scene; pick another name.";
        }
        catch (ArgumentException e) { problem = e.Message; }
        if (problem != null) ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f), problem);
        else if (note != null) Ui.Dim(note);
        if (_fileDialogError != null) ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f), _fileDialogError);

        var width = UiScaling.Px(110);
        ImGui.BeginDisabled(problem != null);
        var ok = ImGui.Button(action, new Vector2(width, 0)) || (enter && problem == null);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(width, 0)) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            _fileDialog = SceneFileDialog.None;
            _fileDialogOpen = SceneFileDialog.None;
            ImGui.CloseCurrentPopup();
        }
        else if (ok && file != null)
        {
            var path = file;
            _fileDialog = SceneFileDialog.None;
            _fileDialogOpen = SceneFileDialog.None;
            ImGui.CloseCurrentPopup();
            switch (kind)
            {
                case SceneFileDialog.NewScene: StartNewScene(path); break;
                case SceneFileDialog.SaveSceneAs: SaveSceneAs(path); break;
                case SceneFileDialog.SavePrefab: SavePrefab(_fileDialogEntity, path); break;
            }
        }
        ImGui.EndPopup();
    }
}
