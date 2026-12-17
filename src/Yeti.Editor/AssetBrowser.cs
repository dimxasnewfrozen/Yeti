using ImGuiNET;
using Yeti.Assets;

namespace Yeti.Editor;

/// <summary>
/// The files under <see cref="AssetServer.Root"/> (as <see cref="AssetServer.Files"/> lists them) as a folder tree, with a filter. Rescanned on Refresh, after a hot
/// reload event or a scene save; never per frame. Drag a file onto an asset field in the inspector to assign it, or a
/// scene, prefab or (2D) texture into the viewport to place it (<see cref="Placement"/>); double-click a scene to open it.
/// </summary>
internal sealed class AssetBrowser(AssetServer assets, Action<string> openScene)
{
    public const string Window = "Assets", Payload = "YETI_ASSET";

    /// <summary>The path (relative to the asset root) being dragged, read by the inspector's drop targets.</summary>
    public static string? DraggedPath { get; private set; }

    private sealed class Folder(string name, string path)
    {
        public readonly string Name = name, Path = path;
        public readonly List<Folder> Folders = [];
        public readonly List<FileEntry> Files = [];
    }

    private sealed record FileEntry(string Name, string Path, string Kind);

    private Folder? _root;
    private readonly List<FileEntry> _all = [];
    private bool _dirty = true;
    private string _filter = "";
    private string? _error;

    public void MarkDirty() => _dirty = true;

    public void Draw()
    {
        foreach (var e in assets.Events)
            if (e.Kind == AssetEventKind.Reloaded) _dirty = true;

        if (ImGui.Begin(Window))
        {
            if (ImGui.Button("Refresh")) _dirty = true;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##filter", "Filter files", ref _filter, 64);
            if (_dirty) Scan();
            if (_error != null || _root == null) Ui.Dim(_error ?? "");
            else
            {
                if (ImGui.BeginChild("files"))
                {
                    if (_filter.Length == 0) DrawFolder(_root, true);
                    else
                        foreach (var file in _all)
                            if (file.Path.Contains(_filter, StringComparison.OrdinalIgnoreCase) || file.Kind.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                                DrawFile(file, file.Path);
                }
                ImGui.EndChild();
            }
        }
        ImGui.End();
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left)) DraggedPath = null;
    }

    private void DrawFolder(Folder folder, bool isRoot)
    {
        if (!isRoot && !ImGui.TreeNodeEx(folder.Name + "/", ImGuiTreeNodeFlags.SpanAvailWidth)) return;
        foreach (var sub in folder.Folders) DrawFolder(sub, false);
        foreach (var file in folder.Files) DrawFile(file, file.Name);
        if (!isRoot) ImGui.TreePop();
    }

    private void DrawFile(FileEntry file, string label)
    {
        ImGui.PushID(file.Path);
        ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(file.Kind == "Scene" ? $"{file.Path}  (double-click to open; drag into the view to place)"
                : file.Kind == "Prefab" ? $"{file.Path}  (drag into the view to place)" : file.Path);
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && file.Kind == "Scene") openScene(file.Path);
        }
        if (ImGui.BeginDragDropSource())
        {
            DraggedPath = file.Path;
            ImGui.SetDragDropPayload(Payload, IntPtr.Zero, 0);
            ImGui.TextUnformatted(file.Path);
            ImGui.EndDragDropSource();
        }
        ImGui.SameLine();
        Ui.Dim(file.Kind);
        ImGui.PopID();
    }

    /// <summary>
    /// Lists the files through <see cref="AssetServer.Files"/>, so zip archives and layered providers show what the game
    /// would actually load, and builds the folder tree from their paths.
    /// </summary>
    private void Scan()
    {
        _dirty = false;
        _all.Clear();
        _error = null;
        _root = null;
        var root = AssetServer.ToKey(Path.GetFullPath(assets.Root)).TrimEnd('/') + "/";
        var comparison = AssetServer.FilePathsIgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var relativePaths = new List<string>();
        try
        {
            foreach (var path in assets.Files.EnumerateFiles(assets.Root, recursive: true))
            {
                var key = path.Replace('\\', '/'); // providers return absolute forward-slash paths
                if (key.StartsWith(root, comparison) && key.Length > root.Length) relativePaths.Add(key[root.Length..]);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { _error = e.Message; return; }
        if (relativePaths.Count == 0)
        {
            _error = $"No asset files under {assets.Root}.";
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
    }

    private static void SortFolders(Folder folder)
    {
        folder.Folders.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        foreach (var sub in folder.Folders) SortFolders(sub);
    }

    private static string KindOf(string fileName)
    {
        var name = fileName.ToLowerInvariant();
        if (name.EndsWith(".prefab.json")) return "Prefab";
        if (name.EndsWith(".scene.json") || name.EndsWith(".scene")) return "Scene";
        return Path.GetExtension(name) switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" or ".gif" or ".qoi" => "Texture",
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
