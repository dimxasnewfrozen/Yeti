using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Assets;

namespace Yeti.Editor;

/// <summary>
/// The files under <see cref="AssetServer.Root"/> (as <see cref="AssetServer.Files"/> lists them): one folder at a time as
/// tiles with an icon per kind, or all of them as a folder tree (<see cref="EditorPreferences.AssetList"/>), with a filter. Rescanned on Refresh, after a hot reload event or a scene save; never per frame.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Click a file to inspect it (data assets are edited there; other files get a preview). Double-click a scene to
/// open it, a folder's tile to go into it; the path above the tiles goes back up.</item>
/// <item>Drag a file onto an asset field in the inspector to assign it, or a scene, prefab, model or (2D) texture into the
/// viewport or the hierarchy to place it (<see cref="Placement"/>). Drag a file or folder onto a folder to move it.</item>
/// <item>Import..., or files dropped on the window from outside, are copied into the folder shown (<see cref="AssetImporter"/>).</item>
/// <item>Right-click: Rename, and Create Data Asset (also a toolbar button), which lists the game's
/// <see cref="DataAssetAttribute"/> types.</item>
/// <item><b>Safe renames and moves:</b> references in scenes, prefabs and data assets are rewritten first
/// (<see cref="AssetReferences.Rewrite(AssetServer, string, string, IEnumerable{string})"/>), then the file is moved.
/// An existing file is never overwritten. Warnings (files that couldn't be checked) are shown. If the open scene
/// changed, it is opened again from disk, so its handles use the new path (unsaved changes are asked about first).</item>
/// </list>
/// </remarks>
internal sealed class AssetBrowser
{
    public const string Window = "Assets", Payload = "YETI_ASSET";

    /// <summary>The path (relative to the asset root) being dragged, read by the inspector's drop targets.</summary>
    public static string? DraggedPath { get; private set; }

    /// <summary>A folder of the asset tree.</summary>
    private sealed class Folder(string name, string path)
    {
        public FittedText Tile;
        public readonly string Name = name, Path = path;
        public readonly List<Folder> Folders = [];
        public readonly List<FileEntry> Files = [];
    }

    /// <summary>An asset file with what its tile shows.</summary>
    private sealed class FileEntry(string name, string path, string kind)
    {
        public FittedText Tile;
        public readonly string Name = name, Path = path, Kind = kind, ShortName = ShortNameOf(name), Icon = ObjectIcons.ForAsset(kind);
    }

    private readonly App _app;
    private readonly AssetServer _assets;
    private readonly EditorState _state;
    private readonly Action<string> _openScene;
    private readonly ILogger _log;
    private readonly TypePicker _dataPicker;
    private readonly EditorPreferences _prefs;
    private Folder? _root;
    private readonly List<Folder> _trail = []; // the folder the tiles show, from the root down
    private readonly List<FileEntry> _matches = [];
    private string _matchesFor = "";
    private readonly List<FileEntry> _all = [];
    private bool _dirty = true;
    private string _filter = "";
    private string? _error;
    private bool _draggingFolder;

    /// <summary>Whether the drag in progress (<see cref="DraggedPath"/>) is a folder rather than a file.</summary>
    internal static bool DraggingFolder { get; private set; }

    // dialogs
    private string? _renameFrom;
    private string _renameTo = "";
    private bool _openRename, _openCreate, _openWarnings, _openDataPicker;
    private Type? _createType;
    private string _createPath = "";
    private string _dialogError = "";
    private IReadOnlyList<string> _warnings = [];
    private string _warningsTitle = "";
    private List<TypePicker.Item>? _dataItems;
    private int _dataAssemblies = -1;
    private string _currentFolder = "";

    public AssetBrowser(App app, EditorState state, Action<string> openScene, EditorPreferences prefs)
    {
        _app = app;
        _assets = app.Resources.Get<AssetServer>();
        _state = state;
        _openScene = openScene;
        _prefs = prefs;
        _log = app.CreateLogger<AssetBrowser>();
        _dataPicker = new TypePicker("create-data", "data-assets", prefs, state.Config.RecentTypeCount);
    }

    public void MarkDirty() => _dirty = true;

    /// <summary>The folder new files go into: the one shown, relative to the asset root.</summary>
    public string CurrentFolder => _currentFolder;

    /// <summary>Copies files from outside into the folder shown and selects the first (an <see cref="AssetImporter"/> does the asking).</summary>
    public void Import(IReadOnlyList<string> files) => _app.Resources.Get<EditorExtensions>().Importer?.Import(files, _currentFolder, SelectImported);

    private void ChooseImport() => _app.Resources.Get<EditorExtensions>().Importer?.Choose(_currentFolder, null, many: true, SelectImported);

    private void SelectImported(IReadOnlyList<string> imported)
    {
        _dirty = true;
        if (imported.Count > 0) _state.SelectedAsset = imported[0];
    }

    public void Draw()
    {
        foreach (var e in _assets.Events)
            if (e.Kind == AssetEventKind.Reloaded) _dirty = true;

        if (Ui.BeginWindow(Window))
        {
            if (_dirty) Scan();
            DrawHeader();
            if (_error != null || _root == null) Ui.Dim(_error ?? "");
            else
            {
                if (ImGui.BeginChild("files"))
                {
                    if (!_prefs.AssetList) DrawTiles();
                    else if (_filter.Length == 0) DrawFolder(_root, true);
                    else
                        foreach (var file in _all)
                            if (Matches(file)) DrawFile(file, file.Path);
                    // Empty space: the root folder as a drop target, and its menu.
                    var avail = ImGui.GetContentRegionAvail();
                    ImGui.InvisibleButton("##root", new System.Numerics.Vector2(Math.Max(avail.X, 1), Math.Max(avail.Y, UiScaling.Px(24))));
                    var shown = _prefs.AssetList || _trail.Count == 0 ? "" : _trail[^1].Path;
                    FolderDropTarget(shown);
                    if (ImGui.BeginPopupContextItem("##root-menu"))
                    {
                        _currentFolder = shown;
                        if (ImGui.MenuItem("Import...")) ChooseImport();
                        if (ImGui.MenuItem("Create Material")) CreateMaterial();
                        if (ImGui.MenuItem("Create Data Asset...")) _openDataPicker = true;
                        ImGui.EndPopup();
                    }
                }
                ImGui.EndChild();
            }
            DrawDialogs();
        }
        ImGui.End();
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            DraggedPath = null;
            _draggingFolder = false;
            DraggingFolder = false;
        }
    }

    /// <summary>The path of the folder shown, then Create Data Asset, Refresh, the tiles/list switch and the filter.</summary>
    private void DrawHeader()
    {
        if (!_prefs.AssetList) DrawTrail();
        var filter = UiScaling.Px(170);
        const string import = Icons.Import + " Import...";
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var buttons = UiScaling.Px(EditorTheme.Current.IconButton) * 3 + spacing * 2 + ImGui.CalcTextSize(import).X + ImGui.GetStyle().FramePadding.X * 2;
        var at = ImGui.GetWindowWidth() - ImGui.GetStyle().WindowPadding.X - filter - buttons;
        if (!_prefs.AssetList) ImGui.SameLine();
        if (at > ImGui.GetCursorPosX()) ImGui.SetCursorPosX(at); // else right after a long path
        if (ImGui.Button(import)) ChooseImport();
        Ui.Tooltip("Copy models, images, sounds and other files from your computer into this folder.\nYou can also drop them onto this panel.");
        ImGui.SameLine();
        if (Ui.IconButton(Icons.Add + "##create", "Create Data Asset: a new .data.json file of one of the game's [DataAsset] types, in the selected folder"))
            _openDataPicker = true;
        ImGui.SameLine(0, 0);
        if (Ui.IconButton(Icons.Refresh + "##refresh", "Refresh: scan the asset folder again")) _dirty = true;
        ImGui.SameLine(0, 0);
        if (Ui.IconButton(_prefs.AssetList ? Icons.Tiles + "##view" : Icons.List + "##view", _prefs.AssetList ? "Show tiles" : "Show a list"))
        {
            _prefs.AssetList = !_prefs.AssetList;
            _prefs.Save();
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Ui.Fill);
        ImGui.InputTextWithHint("##filter", Icons.Search + "  Filter files", ref _filter, 64);
    }

    /// <summary>The folders from the asset root down to the one shown: click to go there, or drop a file on one to move it.</summary>
    private void DrawTrail()
    {
        var go = -1;
        for (var i = 0; i < _trail.Count; i++)
        {
            ImGui.PushID(i);
            if (i > 0)
            {
                ImGui.SameLine(0, 0);
                ImGui.AlignTextToFramePadding();
                Ui.Dim("/");
                ImGui.SameLine(0, 0);
            }
            if (Ui.FlatButton(i == 0 ? Icons.Folder + " assets" : _trail[i].Name)) go = i;
            FolderDropTarget(_trail[i].Path);
            ImGui.PopID();
        }
        if (go >= 0) Show(_trail[go]);
    }

    /// <summary>Shows <paramref name="folder"/> as tiles and makes it the folder new files go to.</summary>
    private void Show(Folder folder)
    {
        _currentFolder = folder.Path;
        FindTrail();
    }

    /// <summary>The trail to <see cref="_currentFolder"/>, as far as it still exists.</summary>
    private void FindTrail()
    {
        _trail.Clear();
        if (_root == null) return;
        _trail.Add(_root);
        while (_trail[^1].Folders.Find(f => _currentFolder == f.Path || _currentFolder.StartsWith(f.Path + "/", StringComparison.Ordinal)) is { } next)
            _trail.Add(next);
    }

    /// <summary>The shown folder's folders and files, or every file matching the filter, as tiles; only the visible rows are drawn.</summary>
    private void DrawTiles()
    {
        if (_trail.Count == 0 || _trail[^1].Path != _currentFolder) FindTrail(); // the selection moved, or files changed
        var folder = _trail[^1];
        _currentFolder = folder.Path; // the folder it named may be gone
        var files = folder.Files;
        var folders = folder.Folders.Count;
        if (_filter.Length > 0)
        {
            if (_matchesFor != _filter)
            {
                _matchesFor = _filter;
                _matches.Clear();
                foreach (var file in _all)
                    if (Matches(file)) _matches.Add(file);
            }
            (files, folders) = (_matches, 0);
            if (files.Count == 0) Ui.Dim("No file matches the filter.");
        }
        var theme = EditorTheme.Current;
        var gap = UiScaling.Px(theme.Gap);
        var size = new System.Numerics.Vector2(UiScaling.Px(theme.Tile.X), UiScaling.Px(theme.Tile.Y + 3f) + ImGui.GetFontSize());
        var columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + gap) / (size.X + gap)));
        var count = folders + files.Count;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new System.Numerics.Vector2(gap));
        Folder? open = null;
        var clipper = Ui.NewClipper();
        clipper.Begin((count + columns - 1) / columns, size.Y + gap);
        while (clipper.Step())
            for (var i = clipper.DisplayStart * columns; i < Math.Min(count, clipper.DisplayEnd * columns); i++)
            {
                if (i % columns != 0) ImGui.SameLine();
                if (i >= folders) FileTile(files[i - folders], size);
                else if (FolderTile(folder.Folders[i], size)) open = folder.Folders[i];
            }
        clipper.End();
        clipper.Destroy();
        ImGui.PopStyleVar();
        if (open != null) Show(open);
    }

    private bool Matches(FileEntry file) =>
        file.Path.Contains(_filter, StringComparison.OrdinalIgnoreCase) || file.Kind.Contains(_filter, StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder's tile; true when it is double-clicked.</summary>
    private bool FolderTile(Folder folder, System.Numerics.Vector2 size)
    {
        ImGui.PushID(folder.Path);
        ImGui.InvisibleButton("##tile", size);
        var open = ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
        DrawTile(Icons.Folder, folder.Name, ref folder.Tile, selected: false);
        Ui.Tooltip(folder.Path + "/");
        FolderInteractions(folder);
        ImGui.PopID();
        return open;
    }

    private void FileTile(FileEntry file, System.Numerics.Vector2 size)
    {
        ImGui.PushID(file.Path);
        ImGui.InvisibleButton("##tile", size);
        DrawTile(file.Icon, file.ShortName, ref file.Tile, string.Equals(_state.SelectedAsset, file.Path, StringComparison.Ordinal));
        FileInteractions(file);
        ImGui.PopID();
    }

    /// <summary>A tile over the button just drawn: a box with the icon (outlined when selected), and the name below, cut to the tile.</summary>
    private static void DrawTile(string icon, string name, ref FittedText fitted, bool selected)
    {
        var theme = EditorTheme.Current;
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var box = new System.Numerics.Vector2(max.X, min.Y + UiScaling.Px(theme.Tile.Y));
        var dl = ImGui.GetWindowDrawList();
        var rounding = ImGui.GetStyle().FrameRounding;
        dl.AddRectFilled(min, box, ImGui.GetColorU32(ImGui.IsItemHovered() ? theme.Hover : theme.Field), rounding);
        if (selected) dl.AddRect(min, box, ImGui.GetColorU32(theme.Accent), rounding, ImDrawFlags.None, MathF.Max(1f, UiScaling.Px(1.5f)));

        ImGui.PushFont(UiScaling.Title); // it has the large icons
        var iconSize = ImGui.CalcTextSize(icon);
        var center = (min + box) * 0.5f;
        dl.AddText(new System.Numerics.Vector2(MathF.Floor(center.X - iconSize.X * 0.5f), MathF.Floor(center.Y - iconSize.Y * 0.5f)), ImGui.GetColorU32(theme.Accent), icon);
        ImGui.PopFont();

        var text = fitted.Get(name, max.X - min.X);
        var width = ImGui.CalcTextSize(text).X;
        dl.AddText(new System.Numerics.Vector2(MathF.Floor((min.X + max.X - width) * 0.5f), max.Y - ImGui.GetFontSize()),
            ImGui.GetColorU32(selected ? theme.Text : theme.Muted), text);
    }

    /// <summary>A file's name without the endings its icon already tells: "campfire" for campfire.prefab.json.</summary>
    internal static string ShortNameOf(string name)
    {
        foreach (var ending in (ReadOnlySpan<string>)[".prefab.json", ".scene.json", ".data.json", ".material.json", ".input.json"])
            if (name.Length > ending.Length && name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return name[..^ending.Length];
        return KindOf(name) is "Texture" or "Model" or "Audio" or "Font" ? Path.GetFileNameWithoutExtension(name) : name;
    }

    private void DrawFolder(Folder folder, bool isRoot)
    {
        if (!isRoot)
        {
            var open = ImGui.TreeNodeEx(folder.Name + "/", ImGuiTreeNodeFlags.SpanAvailWidth); // the name says it is a folder
            if (ImGui.IsItemClicked()) _currentFolder = folder.Path;
            FolderInteractions(folder);
            if (!open) return;
        }
        foreach (var sub in folder.Folders)
        {
            ImGui.PushID(sub.Name);
            DrawFolder(sub, false);
            ImGui.PopID();
        }
        foreach (var file in folder.Files) DrawFile(file, file.Name);
        if (!isRoot) ImGui.TreePop();
    }

    /// <summary>Dragging a folder, dropping onto it, and its menu: for the row or tile just drawn.</summary>
    private void FolderInteractions(Folder folder)
    {
        if (ImGui.BeginDragDropSource())
        {
            DraggedPath = folder.Path;
            _draggingFolder = true;
            DraggingFolder = true;
            ImGui.SetDragDropPayload(Payload, IntPtr.Zero, 0);
            ImGui.TextUnformatted(folder.Path + "/");
            ImGui.EndDragDropSource();
        }
        FolderDropTarget(folder.Path);
        if (!ImGui.BeginPopupContextItem("##folder-menu")) return;
        if (_prefs.AssetList) _currentFolder = folder.Path; // among tiles that would go into the folder
        else if (ImGui.MenuItem("Open")) _currentFolder = folder.Path;
        if (ImGui.MenuItem("Rename...")) BeginRename(folder.Path);
        if (ImGui.MenuItem("Create Material"))
        {
            _currentFolder = folder.Path;
            CreateMaterial();
        }
        if (ImGui.MenuItem("Create Data Asset..."))
        {
            _currentFolder = folder.Path;
            _openDataPicker = true;
        }
        ImGui.EndPopup();
    }

    /// <summary>Dropping a dragged file or folder onto a folder moves it there (with reference rewriting).</summary>
    private unsafe void FolderDropTarget(string folder)
    {
        if (!ImGui.BeginDragDropTarget()) return;
        if (ImGui.AcceptDragDropPayload(Payload).NativePtr != null && DraggedPath is { } dragged)
        {
            var name = dragged.TrimEnd('/');
            name = name[(name.LastIndexOf('/') + 1)..];
            var target = folder.Length == 0 ? name : folder + "/" + name;
            if (!string.Equals(target, dragged, StringComparison.OrdinalIgnoreCase)
                && !(_draggingFolder && (folder + "/").StartsWith(dragged + "/", StringComparison.OrdinalIgnoreCase)))
                RequestMove(dragged, target);
        }
        ImGui.EndDragDropTarget();
    }

    private void DrawFile(FileEntry file, string label)
    {
        ImGui.PushID(file.Path);
        var selected = string.Equals(_state.SelectedAsset, file.Path, StringComparison.Ordinal);
        var flags = ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (selected) flags |= ImGuiTreeNodeFlags.Selected;
        ImGui.TreeNodeEx("##row", flags);
        var theme = EditorTheme.Current;
        var end = Ui.IconText(file.Icon, label, ImGui.GetItemRectMin().X + ImGui.GetTreeNodeToLabelSpacing(), ImGui.GetItemRectMax().X, selected ? theme.Text : theme.Muted, theme.Text);
        if (selected) Ui.MarkLeft();
        ImGui.GetWindowDrawList().AddText(new System.Numerics.Vector2(end + UiScaling.Px(10f), ImGui.GetItemRectMin().Y), ImGui.GetColorU32(selected ? theme.Text : theme.Muted), file.Kind);
        FileInteractions(file);
        ImGui.PopID();
    }

    /// <summary>Selecting a file, opening a scene, its tooltip, dragging it and its menu: for the row or tile just drawn.</summary>
    private void FileInteractions(FileEntry file)
    {
        if (Ui.ClickedWithoutDrag()) // a press may start a drag onto a field of the inspector, which must stay
        {
            _state.SelectedAsset = file.Path;
            var slash = file.Path.LastIndexOf('/');
            _currentFolder = slash < 0 ? "" : file.Path[..slash];
        }
        if (ImGui.IsItemHovered())
        {
            Ui.Tooltip(file.Kind == "Scene" ? $"{file.Path}  (double-click to open; drag into the view to place)"
                : file.Kind is "Prefab" or "Model" ? $"{file.Path}  (drag into the view to place)" : file.Path);
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && file.Kind == "Scene")
                _state.ConfirmUnsaved("open " + file.Path, () => _openScene(file.Path));
            else if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && file.Kind == "Input") _state.ShowPanel(InputPanel.WindowTitle);
        }
        if (ImGui.BeginDragDropSource())
        {
            DraggedPath = file.Path;
            _draggingFolder = false;
            DraggingFolder = false;
            ImGui.SetDragDropPayload(Payload, IntPtr.Zero, 0);
            ImGui.TextUnformatted(file.Path);
            ImGui.EndDragDropSource();
        }
        if (ImGui.BeginPopupContextItem("##file-menu"))
        {
            var slash = file.Path.LastIndexOf('/');
            _currentFolder = slash < 0 ? "" : file.Path[..slash];
            if (ImGui.MenuItem("Rename...")) BeginRename(file.Path);
            if (ImGui.MenuItem("Duplicate")) Duplicate(file.Path);
            if (ImGui.MenuItem("Create Material")) CreateMaterial();
            if (ImGui.MenuItem("Create Data Asset...")) _openDataPicker = true;
            if (file.Kind == "Scene" && ImGui.MenuItem("Open Scene")) _state.ConfirmUnsaved("open " + file.Path, () => _openScene(file.Path));
            ImGui.EndPopup();
        }
    }

    // ---------------------------------------------------------------- dialogs

    private void BeginRename(string path)
    {
        _renameFrom = path;
        _renameTo = path;
        _dialogError = "";
        _openRename = true;
    }

    private void DrawDialogs()
    {
        if (_openRename) { _openRename = false; ImGui.OpenPopup("Rename Asset"); }
        if (_openCreate) { _openCreate = false; ImGui.OpenPopup("New Data Asset"); }
        if (_openWarnings) { _openWarnings = false; ImGui.OpenPopup("Rename Warnings"); }
        if (_openDataPicker) { _openDataPicker = false; _dataPicker.Open(); }

        if (_dataPicker.Draw(DataItems(), null, DataItems().Count == 0 ? "No [DataAsset] types are loaded." : "[DataAsset] types, by namespace") is { } type)
        {
            _createType = type;
            var folder = _currentFolder.Length > 0 ? _currentFolder + "/" : "";
            _createPath = $"{folder}{type.Name}.data.json";
            _dialogError = "";
            _openCreate = true;
        }

        if (ImGui.BeginPopupModal("Rename Asset", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextUnformatted($"Rename or move {_renameFrom}");
            Ui.Dim("References in scenes, prefabs and data assets are updated first.");
            ImGui.SetNextItemWidth(UiScaling.Px(380));
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            var enter = ImGui.InputText("##to", ref _renameTo, 260, ImGuiInputTextFlags.EnterReturnsTrue);
            if (_dialogError.Length > 0) Ui.Error(_dialogError);
            if (ImGui.Button("Rename") || enter)
            {
                var to = _renameTo.Trim().Replace('\\', '/');
                if (_renameFrom != null && CheckMove(_renameFrom, to) is { } why) _dialogError = why;
                else
                {
                    ImGui.CloseCurrentPopup();
                    if (_renameFrom != null) RequestMove(_renameFrom, to);
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopupModal("New Data Asset", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextUnformatted($"New {_createType?.FullName}");
            ImGui.SetNextItemWidth(UiScaling.Px(380));
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            var enter = ImGui.InputText("Path", ref _createPath, 260, ImGuiInputTextFlags.EnterReturnsTrue);
            if (_dialogError.Length > 0) Ui.Error(_dialogError);
            if (ImGui.Button("Create") || enter)
            {
                var error = "Pick a type.";
                if (_createType != null && CreateDataAsset(_createType, _createPath.Trim(), out error)) ImGui.CloseCurrentPopup();
                else _dialogError = error ?? "";
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        if (ImGui.BeginPopupModal("Rename Warnings", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextUnformatted(_warningsTitle);
            Ui.Dim("Some references couldn't be checked:");
            if (ImGui.BeginChild("list", new System.Numerics.Vector2(UiScaling.Px(560), UiScaling.Px(200)), ImGuiChildFlags.Borders))
                foreach (var w in _warnings) ImGui.TextWrapped(w.Replace("%", "%%"));
            ImGui.EndChild();
            if (ImGui.Button("OK")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
    }

    private IReadOnlyList<TypePicker.Item> DataItems()
    {
        var count = AppDomain.CurrentDomain.GetAssemblies().Length;
        if (_dataItems != null && count == _dataAssemblies) return _dataItems;
        _dataAssemblies = count;
        _dataItems = [];
        foreach (var type in GameTypes.FindDataAssets())
            _dataItems.Add(new TypePicker.Item(type, type.Name, TypePicker.GroupOf(type), $"{type.FullName}\nfile type name: {GameTypes.NameOf(type)}"));
        return _dataItems;
    }

    /// <summary>
    /// Creates a data asset file of <paramref name="type"/> with its defaults at <paramref name="path"/> and selects it.
    /// Refuses to overwrite a file.
    /// </summary>
    internal bool CreateDataAsset(Type type, string path, out string? error)
    {
        error = null;
        if (!_app.Resources.TryGet<DataAssets>(out var data)) { error = "No DataAssets resource."; return false; }
        if (path.Length == 0) { error = "Give it a path."; return false; }
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path += ".data.json";
        if (File.Exists(Path.Combine(_assets.Root, path))) { error = $"{path} already exists."; return false; }
        try
        {
            var id = data.Create(type, path);
            _assets.Release(id); // the inspector holds its own reference while it shows the file
        }
        catch (Exception e) { error = e.Message; return false; }
        _dirty = true;
        _state.SelectedAsset = path.Replace('\\', '/');
        Status($"Created {path}");
        _log.LogInformation("Editor: created data asset {Path} ({Type})", path, type.FullName);
        return true;
    }

    /// <summary>Creates a white material file in the shown folder and selects it, to edit in the inspector. Rename it from its menu.</summary>
    internal void CreateMaterial()
    {
        if (_app.Resources.Get<EditorExtensions>().MaterialTools is not { } tools) return;
        if (!tools.Create(tools.Free((_currentFolder.Length > 0 ? _currentFolder + "/" : "") + "material"), new Graphics.Material(), out var material, out var error))
        {
            Status(error ?? "");
            return;
        }
        _state.SelectedAsset = Authoring.RelativePath(_assets, _assets.GetPath(material.Id));
        _assets.Release(material.Id); // the inspector holds its own reference while it shows the file
        _dirty = true;
    }

    /// <summary>Copies a file beside itself under a free name ("bark-2.material.json") and selects the copy.</summary>
    internal string? Duplicate(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var ending = name.IndexOf('.') is > 0 and var dot ? name[dot..] : "";
        var stem = path[..^ending.Length];
        var copy = "";
        for (var i = 2; copy.Length == 0 || File.Exists(Path.Combine(_assets.Root, copy)); i++) copy = $"{stem}-{i}{ending}";
        try
        {
            File.Copy(Path.Combine(_assets.Root, path), Path.Combine(_assets.Root, copy));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status($"Can't copy {path}: {e.Message}");
            return null;
        }
        _dirty = true;
        _state.SelectedAsset = copy;
        Status($"Created {copy}");
        return copy;
    }

    // ---------------------------------------------------------------- rename and move

    /// <summary>Why <paramref name="from"/> can't move to <paramref name="to"/>, or null if it can.</summary>
    internal string? CheckMove(string from, string to)
    {
        if (to.Length == 0) return "Give it a name.";
        if (string.Equals(from, to, StringComparison.Ordinal)) return "That's its current name.";
        if (_state.IsPlaying) return "Stop first: renames rewrite scene files.";
        // Reject traversal segments only: "a..b.png" is a legal name.
        if (Path.IsPathRooted(to) || to.Split('/', '\\').Any(part => part is ".." or ".")) return "Stay inside the asset folder.";
        var source = Path.Combine(_assets.Root, from);
        var target = Path.Combine(_assets.Root, to);
        if (!File.Exists(source) && !Directory.Exists(source)) return $"{from} doesn't exist.";
        // A case-only rename on a case-insensitive file system names the same file: allow it.
        var sameFile = string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase) && AssetServer.FilePathsIgnoreCase;
        if (!sameFile && (File.Exists(target) || Directory.Exists(target))) return $"{to} already exists; nothing is overwritten.";
        // An asset in use still cached under the new path would make the re-key fail after the files changed: ask first.
        return _assets.CheckRename(from, to);
    }

    /// <summary>
    /// Renames or moves <paramref name="from"/> to <paramref name="to"/> (paths relative to the asset root). The open
    /// scene stays as it is in memory, unsaved changes included: its asset handles follow the rename
    /// (<see cref="AssetServer.Rename"/>).
    /// </summary>
    internal void RequestMove(string from, string to)
    {
        if (CheckMove(from, to) is { } why)
        {
            Status(why);
            return;
        }
        Move(from, to);
    }

    /// <summary>
    /// The rename itself: rewrite references, move the file, re-key loaded assets (<see cref="AssetServer.Rename"/>) so
    /// the open world's handles name the new path. Returns the result, or null on failure.
    /// </summary>
    internal AssetRewriteResult? Move(string from, string to)
    {
        if (CheckMove(from, to) is { } why) { Status(why); return null; }
        var source = Path.Combine(_assets.Root, from);
        var target = Path.Combine(_assets.Root, to);
        AssetRewriteResult result;
        try
        {
            result = AssetReferences.Rewrite(_assets, from, to, AssetReferences.FindFiles(_assets.Root));
        }
        catch (Exception e)
        {
            Status("Rename stopped: " + e.Message);
            return null;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
            if (Directory.Exists(source)) Directory.Move(source, target);
            else File.Move(source, target);
        }
        catch (Exception e)
        {
            // Put the references back: the file is where it was.
            var undo = AssetReferences.Rewrite(_assets, to, from, result.ChangedFiles);
            Status($"Rename failed ({e.Message}); {undo.References} reference(s) restored.");
            _log.LogError("Editor: rename of {From} to {To} failed: {Message}", from, to, e.Message);
            return null;
        }
        _dirty = true;
        var message = $"Renamed {from} to {to}: {result.References} reference(s) in {result.ChangedFiles.Count} file(s) updated";
        Status(message + (result.Warnings.Count > 0 ? $"; {result.Warnings.Count} warning(s)" : ""));
        _log.LogInformation("Editor: {Message}", message);
        foreach (var w in result.Warnings) _log.LogWarning("Editor: rename: {Warning}", w);

        // Selection and the open scene follow.
        if (_state.SelectedAsset is { } sel && (sel == from || sel.StartsWith(from + "/", StringComparison.Ordinal)))
            _state.SelectedAsset = to + sel[from.Length..];
        var scenePath = _state.ScenePath.Replace('\\', '/');
        var sceneMoved = scenePath == from || scenePath.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase);
        if (sceneMoved) _state.ScenePath = to + scenePath[from.Length..];
        try
        {
            // Loaded assets keep their ids under the new path, so the open world (unsaved edits included) already
            // matches the rewritten files and saves the new path; no reopen. CheckMove ruled out conflicts, and unused
            // assets cached under the new path are evicted.
            _assets.Rename(from, to);
        }
        catch (InvalidOperationException e)
        {
            // Never reopen here: that would discard unsaved edits without asking. The world keeps the old handles.
            _log.LogError("Editor: rename: {Message}; the open scene keeps its old asset paths, save or reopen it to pick up the rename", e.Message);
            Status("Renamed, but " + e.Message);
        }
        if (!_assets.HotReload)
        {
            // Linked instances and data follow the rewritten files. Files inside a moved folder now live at the new path.
            var fromFull = AssetServer.ToKey(Path.GetFullPath(source)).TrimEnd('/');
            var toFull = AssetServer.ToKey(Path.GetFullPath(target)).TrimEnd('/');
            var comparison = AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var f in result.ChangedFiles)
            {
                var key = AssetServer.ToKey(f);
                if (string.Equals(key, fromFull, comparison)) key = toFull;
                else if (key.StartsWith(fromFull + "/", comparison)) key = toFull + key[fromFull.Length..];
                _assets.ReloadFile(key);
            }
        }
        if (result.Warnings.Count > 0)
        {
            _warnings = result.Warnings;
            _warningsTitle = message;
            _openWarnings = true;
        }
        else _warnings = [];
        return result;
    }

    private void Status(string message)
    {
        if (_state.Ui is { } ui) ui.Context.Status = message;
    }

    // ---------------------------------------------------------------- scan

    /// <summary>
    /// Lists the files through <see cref="AssetServer.Files"/>, so zip archives and layered providers show what the game
    /// would actually load, and builds the folder tree from their paths.
    /// </summary>
    private void Scan()
    {
        _dirty = false;
        _all.Clear();
        _trail.Clear();
        _error = null;
        _root = null;
        var root = AssetServer.ToKey(Path.GetFullPath(_assets.Root)).TrimEnd('/') + "/";
        var comparison = AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var relativePaths = new List<string>();
        try
        {
            foreach (var path in _assets.Files.EnumerateFiles(_assets.Root, recursive: true))
            {
                var key = path.Replace('\\', '/'); // providers return absolute forward-slash paths
                if (key.StartsWith(root, comparison) && key.Length > root.Length) relativePaths.Add(key[root.Length..]);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { _error = e.Message; return; }
        if (relativePaths.Count == 0)
        {
            _error = $"No asset files under {_assets.Root}.";
            return;
        }
        relativePaths.Sort(StringComparer.OrdinalIgnoreCase);

        _root = new Folder("", "");
        foreach (var relative in relativePaths)
        {
            var folder = _root;
            var start = 0;
            for (var slash = relative.IndexOf('/'); slash >= 0; slash = relative.IndexOf('/', start))
            {
                var name = relative[start..slash];
                var next = folder.Folders.Find(f => string.Equals(f.Name, name, comparison));
                if (next == null)
                {
                    next = new Folder(name, relative[..slash]);
                    folder.Folders.Add(next);
                }
                folder = next;
                start = slash + 1;
            }
            var fileName = relative[start..];
            var entry = new FileEntry(fileName, relative, KindOf(fileName));
            folder.Files.Add(entry);
            _all.Add(entry);
        }
        SortFolders(_root);
        _matchesFor = "";
        FindTrail();
    }

    private static void SortFolders(Folder folder)
    {
        folder.Folders.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        foreach (var sub in folder.Folders) SortFolders(sub);
    }

    private const string InputMapEnding = Input.InputMap.Extension;

    /// <summary>A short kind label for a file name ("Scene", "Texture", "Data"...).</summary>
    internal static string KindOf(string fileName)
    {
        var name = fileName.ToLowerInvariant();
        if (name.EndsWith(".prefab.json", StringComparison.Ordinal)) return "Prefab";
        if (name.EndsWith(".scene.json", StringComparison.Ordinal) || name.EndsWith(".scene", StringComparison.Ordinal)) return "Scene";
        if (name.EndsWith(".data.json", StringComparison.Ordinal)) return "Data";
        if (name.EndsWith(".material.json", StringComparison.Ordinal)) return "Material";
        if (name.EndsWith(InputMapEnding, StringComparison.Ordinal)) return "Input";
        return Path.GetExtension(name) switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".qoi" => "Texture",
            ".tmj" or ".tmx" => "Map",
            ".tsj" or ".tsx" => "Tileset",
            ".glb" or ".gltf" or ".obj" or ".iqm" or ".m3d" or ".vox" => "Model",
            ".wav" or ".ogg" or ".mp3" or ".flac" or ".qoa" => "Audio",
            ".ttf" or ".otf" or ".fnt" => "Font",
            ".vert" or ".frag" or ".vs" or ".fs" or ".glsl" => "Shader",
            ".json" => "JSON",
            var ext => ext.Length > 1 ? ext[1..] : "file",
        };
    }
}
