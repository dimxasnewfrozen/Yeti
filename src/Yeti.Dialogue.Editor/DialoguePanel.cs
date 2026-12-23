using System.Numerics;
using Yeti.Assets;
using Yeti.Localization;

namespace Yeti.Dialogue.Editor;

/// <summary>
/// Adds the Dialogue panel to the editor (Window &gt; Dialogue) through <see cref="Yeti.Editor.EditorExtensions"/>. Add it
/// after <c>EditorPlugin</c>, in Debug builds like the editor; without the editor it does nothing.
/// </summary>
/// <remarks>
/// <code>
/// #if DEBUG
/// app.AddPlugin&lt;Yeti.Editor.EditorPlugin&gt;().AddPlugin(new Yeti.Dialogue.Editor.DialogueEditorPlugin());
/// #endif
/// </code>
/// </remarks>
/// <param name="open">Whether the panel starts open (else open it from Window &gt; Dialogue).</param>
/// <param name="asset">A dialogue asset to open in the panel at startup (a path under the asset root), or null.</param>
public sealed class DialogueEditorPlugin(bool open = false, string? asset = null) : IPlugin
{
    /// <summary>Creates the plugin with the panel closed.</summary>
    public DialogueEditorPlugin() : this(false) { }

    /// <inheritdoc />
    public void Build(App app)
    {
        var owners = app.Resources.GetOrInsert(static () => new DialogueOwners());
        app.OnStartup(a =>
        {
            if (!a.Resources.TryGet<Yeti.Editor.EditorExtensions>(out var editor)) return;
            var panel = new DialoguePanel(a, owners);
            editor.AddPanel(panel, Yeti.Editor.EditorDock.Floating, open);
            editor.AddSaveHook(panel.SaveWithScene);
            if (asset != null) panel.Open(asset);
        });
    }
}

/// <summary>
/// Tells the Dialogue panel which conversation belongs to the selected object, so that it opens by itself and a new one is given to
/// its owner. A resource added by <see cref="DialogueEditorPlugin"/>; YetiEditor fills it in for <c>Yeti.Gameplay</c>'s <c>Talk</c>,
/// and an editor extension can for a component of your own.
/// </summary>
public sealed class DialogueOwners
{
    /// <summary>
    /// The name of an object that has something to say, and its conversation (invalid when it has none yet), or null for any other.
    /// </summary>
    public Func<Entity, (string Name, DataAsset<DialogueAsset> Dialogue)?>? Find { get; set; }

    /// <summary>Gives an object a conversation, as one undoable edit.</summary>
    public Action<Yeti.Editor.EditorContext, Entity, DataAsset<DialogueAsset>>? Assign { get; set; }
}

/// <summary>
/// The Dialogue panel: a node canvas for <c>.dialogue.data.json</c> assets. Add, delete, move and connect nodes; edit
/// a node's text (with a localization key toggle), choices, conditions and assignments (syntax errors shown under the
/// field), and the declared variables; see validation issues; and play the conversation from any node. Edits are
/// undoable steps in the editor's history; Save writes the asset and its layout sidecar.
/// </summary>
internal sealed class DialoguePanel : Yeti.Editor.IEditorPanel, IDialogueHistory
{
    public const string WindowTitle = "Dialogue";

    private static readonly Color CanvasBack = new(28, 30, 36, 255);
    private static readonly Color GridLine = new(40, 43, 50, 255);
    private static readonly Color NodeFill = new(46, 50, 60, 255);
    private static readonly Color NodeBorder = new(80, 86, 100, 255);
    private static readonly Color Selected = new(255, 210, 80, 255);
    private static readonly Color IssueColor = new(230, 80, 70, 255);
    private static readonly Color PlayingColor = new(90, 220, 120, 255);
    private static readonly Color Text = new(225, 228, 235, 255);
    private static readonly Color Dim = new(150, 155, 165, 255);
    private static readonly Color ErrorText = new(255, 110, 100, 255);
    private static readonly Color WarningText = new(240, 190, 90, 255);
    private const float NodeWidth = DialogueLayout.NodeWidth, HeaderHeight = DialogueLayout.HeaderHeight, BodyHeight = DialogueLayout.BodyHeight, PortHeight = DialogueLayout.PortHeight;

    private readonly App _app;
    private readonly DialoguePreview _preview = new();
    private Yeti.Editor.EditorContext _ctx = null!;
    private Yeti.Editor.EditorGui _gui = null!;
    private DialogueDocument? _doc;
    private string _path = "", _importPath = "", _status = "";
    private string[] _files = [];
    private int _fileIndex = -1;
    private bool _scanned;
    private string? _selected;
    private string _rename = "";
    private string? _renameFor;
    private int _tab;
    private bool _copyVariables = true;

    // canvas
    private Vector2 _pan;
    private float _zoom = 1f;
    private float _zoomLabelFor = float.NaN;
    private string _zoomLabel = "";
    private bool _frame = true;
    private string? _dragNode;
    private DialogueLayout? _dragBefore;
    private bool _dragMoved;
    private (string Node, DialoguePortKind Kind, int Index)? _linkFrom, _pendingLink, _contextPort;
    private string? _contextNode;
    private bool _openMenu;
    private Vector2 _contextAt;

    // per-version caches
    private int _cacheVersion = -1;
    private DialogueAsset? _cacheAsset;
    private List<DialoguePort>[] _ports = [];
    private string[] _bodies = [];
    private string[] _targets = ["(end)"];
    private readonly Dictionary<(string?, string), DialogueSyntaxError> _errors = [];
    private List<DialogueIssue> _issues = [];
    private int _errorCount;
    private readonly HashSet<string> _issueNodes = new(StringComparer.Ordinal);

    private readonly DialogueOwners? _owners;
    private Entity _owner; // the selected object with something to say
    private string _ownerName = "";
    private bool _importing;

    public DialoguePanel(App app, DialogueOwners? owners = null) => (_app, _owners) = (app, owners);

    public string Title => WindowTitle;

    void IDialogueHistory.Execute(Action apply, Action revert, object? mergeKey)
    {
        _ctx.RecordAssetEdit(apply, revert, mergeKey);
        _ctx.MarkUnsaved();
    }

    /// <summary>Writes the open conversation with the scene, when it was edited.</summary>
    internal void SaveWithScene(Yeti.Editor.EditorContext context)
    {
        if (_doc is { IsDirty: true }) Save();
    }

    private float S => _gui.UiScale;
    private float Z => S * _zoom;
    private DataAssets Data => _app.Resources.Get<DataAssets>();
    private AssetServer Assets => _app.Resources.Get<AssetServer>();
    private DialogueRunner? GameRunner => _app.Resources.TryGet<DialogueRunner>(out var r) ? r : null;
    private Localizer? Localizer => _app.Resources.TryGet<Localizer>(out var l) ? l : GameRunner?.Localizer;

    public void Draw(Yeti.Editor.EditorContext context)
    {
        _ctx = context;
        _gui = context.Gui;
        if (!_scanned) Scan();
        FollowSelection();
        DrawHeader();
        if (_doc?.Asset is not { } asset)
        {
            _gui.LabelWrapped(_owner.IsAlive
                ? $"{_ownerName} has no conversation yet. Click New to make one for it."
                : "Choose a conversation from the list, or type a name and click New. Or select somebody with a Talk component.");
            return;
        }
        _doc.Refresh();
        _doc.EnsureLayout();
        if (_doc.Version != _cacheVersion || !ReferenceEquals(asset, _cacheAsset)) Rebuild(asset);
        _preview.Follow(asset);

        _gui.BeginCanvas("##dialogue-canvas", new Vector2(-360, 0), CanvasBack);
        DrawCanvas(asset);
        _gui.EndCanvas();
        _gui.SameLine();
        if (_gui.BeginChild("##dialogue-side", Vector2.Zero)) DrawSide(asset);
        _gui.EndChild();
    }

    // ================================================================ files

    private void Scan()
    {
        _scanned = true;
        var root = Assets.Root;
        try
        {
            _files = Assets.Files.EnumerateFiles(root)
                .Where(f => f.EndsWith(DialogueAsset.Suffix, StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _files = [];
        }
        _fileIndex = _doc != null ? Array.IndexOf(_files, _doc.Path) : -1;
    }

    private void DrawHeader()
    {
        _gui.SetNextWidth(260);
        if (_gui.Combo("##dialogue-files", ref _fileIndex, _files) && (uint)_fileIndex < (uint)_files.Length) Open(_files[_fileIndex]);
        _gui.Tooltip("The project's conversations.");
        _gui.SameLine();
        if (_gui.SmallButton("Rescan")) Scan();
        _gui.SameLine();
        _gui.Label("Name");
        _gui.SameLine();
        _gui.SetNextWidth(220);
        _gui.TextField("##dialogue-path", ref _path, 512);
        _gui.Tooltip("A file name, or a path in the assets folder: people/robot");
        _gui.SameLine();
        if (_gui.SmallButton("New")) New(_path);
        _gui.SameLine();
        if (_gui.SmallButton("Open")) Open(_path);
        _gui.SameLine();
        if (_gui.SmallButton("Import text...")) _importing = !_importing;
        _gui.Tooltip("Makes a conversation from a text file (see the Dialogue guide).");
        if (_importing)
        {
            _gui.Label("Text file");
            _gui.SameLine();
            _gui.SetNextWidth(260);
            _gui.TextField("##dialogue-import", ref _importPath, 512);
            _gui.Tooltip("A path in the assets folder. The conversation is saved next to it.");
            _gui.SameLine();
            if (_gui.SmallButton("Import"))
            {
                Import(_importPath);
                _importing = false;
            }
        }
        if (_doc != null)
        {
            _gui.Label(_doc.Path + (_doc.IsDirty ? " *" : ""));
            _gui.SameLine();
            _gui.BeginDisabled(!_doc.IsDirty);
            if (_gui.SmallButton("Save")) Save();
            _gui.SameLine();
            if (_gui.SmallButton("Revert")) { _doc.Revert(); _status = "Reverted."; }
            _gui.EndDisabled();
            _gui.SameLine();
            if (_gui.SmallButton("Close")) Close();
            _gui.SameLine();
            var errors = _errorCount;
            _gui.LabelColored(errors > 0 ? ErrorText : _issues.Count > 0 ? WarningText : Dim,
                errors > 0 ? $"{errors} error(s), {_issues.Count - errors} warning(s)" : _issues.Count > 0 ? $"{_issues.Count} warning(s)" : "No issues");
        }
        if (_status.Length > 0) _gui.LabelDim(_status);
    }

    /// <summary>Opens the conversation of the selected object, unless there is unsaved work in the open one.</summary>
    private void FollowSelection()
    {
        var selected = _ctx.State.Selected;
        // A part of somebody, such as their model, stands for them.
        for (var e = selected; e.IsAlive && _owners?.Find != null; e = e.Parent)
            if (_owners.Find(e) != null)
            {
                selected = e;
                break;
            }
        if (selected.IsAlive && _owners?.Find?.Invoke(selected) is { } found)
        {
            if (selected == _owner) return;
            (_owner, _ownerName) = (selected, found.Name);
            if (_doc is { IsDirty: true }) return;
            if (found.Dialogue.IsValid && Assets.GetPath(found.Dialogue.Id) is { } full)
            {
                var path = Path.GetRelativePath(Assets.Root, Path.GetFullPath(full, Assets.Root)).Replace('\\', '/');
                if (path != _doc?.Path) Open(path);
                return;
            }
            Close();
            _path = FileNameOf(found.Name);
        }
        else if (selected.IsAlive) _owner = default;
    }

    private static string FileNameOf(string name) =>
        new([.. name.Trim().ToLowerInvariant().Select(static c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')]);

    internal void Open(string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.Length == 0) return;
        try
        {
            var doc = new DialogueDocument(Data, Assets, path);
            Close();
            _doc = doc;
            _path = path;
            _frame = true;
            _cacheVersion = -1;
            _fileIndex = Array.IndexOf(_files, path);
            Select(doc.Asset?.Start ?? (doc.Asset?.Nodes is { Length: > 0 } nodes ? nodes[0].Id : null)); // the inspector shows the start
            _status = "Opened " + path;
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException or NotSupportedException or ArgumentException or IOException)
        {
            _status = "Can't open " + path + ": " + e.Message;
        }
    }

    private void New(string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.Length == 0)
        {
            _status = "Type a name for the new conversation first.";
            return;
        }
        if (!path.EndsWith(DialogueAsset.Suffix, StringComparison.OrdinalIgnoreCase)) path += DialogueAsset.Suffix;
        if (File.Exists(Path.GetFullPath(path, Assets.Root)))
        {
            _status = path + " already exists: Open it instead.";
            return;
        }
        var forOwner = _owner.IsAlive && _owners?.Find?.Invoke(_owner) is { Dialogue.IsValid: false };
        new DialogueAsset { Start = "start", Nodes = [new DialogueNode { Id = "start", Kind = DialogueNodeKind.Line, Speaker = forOwner ? _ownerName : "npc", Text = "Hello." }] }
            .Save(Assets, path);
        Scan();
        Open(path);
        if (!forOwner || _doc == null) return;
        _owners!.Assign?.Invoke(_ctx, _owner, Data.LoadNow<DialogueAsset>(path));
        _status = $"{_ownerName} says this now.";
    }

    private void Import(string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.Length == 0) return;
        try
        {
            var asset = DialogueScript.Import(File.ReadAllText(Path.GetFullPath(path, Assets.Root)));
            var target = Path.ChangeExtension(path, null);
            if (target.EndsWith(".dialogue", StringComparison.OrdinalIgnoreCase)) target = target[..^".dialogue".Length];
            target += DialogueAsset.Suffix;
            asset.Save(Assets, target);
            Scan();
            Open(target);
            if (_doc?.Asset != null && !ReferenceEquals(_doc.Asset, asset)) Assets.ReloadNow(_doc.Handle.Id); // it was open: read the new file
            _status = $"Imported {path} into {target}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DialogueScriptException)
        {
            _status = "Import failed: " + e.Message;
        }
    }

    private void Save()
    {
        try
        {
            _doc!.Save();
            _status = "Saved " + _doc.Path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _status = "Save failed: " + e.Message;
        }
    }

    private void Close()
    {
        _doc?.Dispose();
        _doc = null;
        _selected = null;
        _cacheAsset = null;
    }

    // ================================================================ caches

    private void Rebuild(DialogueAsset asset)
    {
        _cacheVersion = _doc!.Version;
        _cacheAsset = asset;
        var nodes = asset.Nodes ?? [];
        _ports = new List<DialoguePort>[nodes.Length];
        _bodies = new string[nodes.Length];
        for (var i = 0; i < nodes.Length; i++)
        {
            _ports[i] = DialogueEdit.Ports(nodes[i]);
            _bodies[i] = Body(nodes[i]);
        }
        _targets = ["(end)", .. nodes.Where(n => !string.IsNullOrEmpty(n.Id)).Select(n => n.Id!)];
        _errors.Clear();
        foreach (var e in new DialogueGraph(asset).Errors) _errors.TryAdd((e.NodeId, e.Field), e.Error);
        var game = GameRunner;
        _issues = DialogueValidator.Validate(asset, new DialogueValidationOptions
        {
            Functions = game?.Functions ?? new DialogueFunctions(),
            Variables = game?.Variables,
            Localizer = Localizer,
        });
        _errorCount = _issues.Count(i => i.Severity == DialogueSeverity.Error);
        _issueNodes.Clear();
        foreach (var i in _issues)
            if (i.NodeId != null && i.Severity == DialogueSeverity.Error) _issueNodes.Add(i.NodeId);
    }

    private static string Body(in DialogueNode n) => n.Kind switch
    {
        DialogueNodeKind.Line => (n.Speaker != null ? n.Speaker + ": " : "") + DialogueEdit.Short(n.Text ?? n.Key, 24 - (n.Speaker?.Length + 2 ?? 0)),
        DialogueNodeKind.Choice => string.IsNullOrEmpty(n.Text) ? "(choice)" : DialogueEdit.Short(n.Text, 24),
        DialogueNodeKind.Branch => "(branch)",
        DialogueNodeKind.Event => (n.Wait ? "wait " : "") + n.Event + "(" + string.Join(", ", n.Parameters ?? []) + ")",
        DialogueNodeKind.SetVariable => DialogueEdit.Short(n.Set, 24),
        DialogueNodeKind.Jump => "-> " + n.Next,
        _ => "(end)",
    };

    // ================================================================ canvas

    private Vector2 Local(Vector2 p) => (p + _pan) * Z;

    private Vector2 Size(int index) => new(NodeWidth, DialogueLayout.Height(_ports[index].Count));

    /// <summary>Whether labels are drawn: canvas text doesn't scale, so far out only the ids show.</summary>
    private bool Detailed => _zoom >= 0.75f;

    private void DrawCanvas(DialogueAsset asset)
    {
        var doc = _doc!;
        var nodes = asset.Nodes ?? [];
        var layout = doc.Layout;
        var s = Z;
        var size = _gui.CanvasSize;
        if (_frame) Frame(asset, size);
        var hovered = _gui.CanvasHovered;
        var mouse = _gui.CanvasMouse;

        var step = 40f * s;
        var off = new Vector2(Mod(_pan.X * s, step), Mod(_pan.Y * s, step));
        for (var x = off.X; x < size.X; x += step) _gui.CanvasLine(new Vector2(x, 0), new Vector2(x, size.Y), GridLine);
        for (var y = off.Y; y < size.Y; y += step) _gui.CanvasLine(new Vector2(0, y), new Vector2(size.X, y), GridLine);

        // Links.
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Id is not { } id) continue;
            var ports = _ports[i];
            for (var p = 0; p < ports.Count; p++)
            {
                var target = ports[p].Target;
                if (string.IsNullOrEmpty(target)) continue;
                var from = PortAnchor(layout, id, p);
                var j = asset.IndexOf(target);
                var color = ports[p].Kind switch { DialoguePortKind.Option => new Color(110, 170, 255), DialoguePortKind.Case => new Color(240, 160, 70), _ => new Color(170, 175, 185) };
                if (j < 0)
                {
                    _gui.CanvasLine(from, from + new Vector2(30, 0) * s, IssueColor, 2f);
                    _gui.CanvasText(from + new Vector2(34, -7) * s, IssueColor, "? " + target);
                    continue;
                }
                Curve(from, Local(layout.Get(target)) + new Vector2(0, HeaderHeight / 2) * s, color, 1.6f);
            }
        }

        // The link being dragged.
        if (_linkFrom is { } link)
        {
            var i = asset.IndexOf(link.Node);
            if (i >= 0)
            {
                var p = _ports[i].FindIndex(x => x.Kind == link.Kind && x.Index == link.Index);
                if (p >= 0) Curve(PortAnchor(layout, link.Node, p), mouse, Selected, 2f);
            }
            if (!_gui.IsMouseDown(Yeti.Editor.EditorMouseButton.Left))
            {
                var target = NodeAt(asset, layout, mouse);
                if (target != null) Connect(link, target);
                else if (hovered)
                {
                    // Dropped on empty canvas: offer to create a node there, connected.
                    _pendingLink = link;
                    _contextNode = null;
                    _contextPort = null;
                    _contextAt = mouse / Z - _pan;
                    _gui.OpenPopup("dialogue-menu");
                }
                _linkFrom = null;
            }
        }

        // Nodes.
        var nodeHovered = false;
        var playing = _preview.Session is { IsActive: true } ps ? ps.NodeId : null;
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Id is not { } id) continue;
            _gui.PushId(i);
            DrawNode(asset, i, id, layout, playing == id, ref nodeHovered);
            _gui.PopId();
        }

        if (_dragNode != null && !_gui.IsMouseDown(Yeti.Editor.EditorMouseButton.Left))
        {
            doc.EndLayoutChange(this, _dragBefore!, _dragMoved);
            _dragNode = null;
            _dragBefore = null;
        }

        if (hovered && !nodeHovered && _linkFrom == null)
        {
            if (_gui.IsMouseClicked(Yeti.Editor.EditorMouseButton.Left)) _selected = null;
            if (_gui.IsMouseDown(Yeti.Editor.EditorMouseButton.Middle)) _pan += _gui.MouseDelta / s;
            if (_gui.MouseWheel != 0)
            {
                var under = mouse / s - _pan;
                _zoom = Math.Clamp(_zoom * MathF.Pow(1.15f, _gui.MouseWheel), 0.3f, 2.5f);
                _pan = mouse / Z - under;
            }
            if (_gui.IsMouseClicked(Yeti.Editor.EditorMouseButton.Right))
            {
                _contextNode = null;
                _contextPort = null;
                _pendingLink = null;
                _contextAt = mouse / Z - _pan;
                _gui.OpenPopup("dialogue-menu");
            }
        }
        if (_openMenu) _gui.OpenPopup("dialogue-menu"); // out here: a popup goes by the ids around it, and a node has its own
        _openMenu = false;
        DrawMenu(asset);
        if (_zoomLabelFor != _zoom)
            (_zoomLabelFor, _zoomLabel) = (_zoom, $"{_zoom * 100:0}%   Right-click: add nodes. Drag from an output (right) onto a node to connect. Middle-drag: pan. Wheel: zoom.");
        _gui.CanvasText(new Vector2(6, size.Y - 20 * S), Dim, _zoomLabel);
    }

    private void DrawNode(DialogueAsset asset, int index, string id, DialogueLayout layout, bool playing, ref bool hovered)
    {
        ref readonly var n = ref asset.Nodes![index];
        var s = Z;
        var min = Local(layout.Get(id));
        var max = min + Size(index) * s;
        var headerMax = new Vector2(max.X, min.Y + HeaderHeight * s);
        _gui.CanvasRectFilled(min, max, NodeFill, 5f * s);
        _gui.CanvasRectFilled(min, headerMax, KindColor(n.Kind), 5f * s);
        var selected = _selected == id;
        var border = selected ? Selected : playing ? PlayingColor : _issueNodes.Contains(id) ? IssueColor : NodeBorder;
        _gui.CanvasRect(min, max, border, selected || playing ? 2.5f : 1f, 5f * s);
        var title = (asset.Start == id || asset.Start == null && index == 0 ? "> " : "") + id + (n.Entry ? "  (entry)" : "");
        _gui.CanvasText(min + new Vector2(8, 4) * s, Text, title);
        _gui.CanvasText(new Vector2(max.X - 8 * s - _gui.TextSize(KindLabel(n.Kind)).X, min.Y + 4 * s), Dim, KindLabel(n.Kind));
        if (Detailed) _gui.CanvasText(min + new Vector2(8, HeaderHeight + 3) * s, Text, _bodies[index]);

        _gui.CanvasHandle("##node", min, new Vector2(max.X, min.Y + (HeaderHeight + BodyHeight) * s));
        if (_gui.IsItemHovered) hovered = true;
        if (_gui.IsItemClicked(Yeti.Editor.EditorMouseButton.Left))
        {
            Select(id);
            if (_gui.IsMouseDoubleClicked()) _tab = 0;
        }
        if (_gui.IsItemActive && _linkFrom == null && _gui.IsMouseDown(Yeti.Editor.EditorMouseButton.Left) && _gui.MouseDelta != Vector2.Zero)
        {
            if (_dragNode == null)
            {
                _dragNode = id;
                _dragBefore = _doc!.BeginLayoutChange();
                _dragMoved = false;
            }
            if (_dragNode == id)
            {
                var l = _doc!.Layout;
                l.Set(id, l.Get(id) + _gui.MouseDelta / Z);
                _dragMoved = true;
            }
        }
        if (_gui.IsItemClicked(Yeti.Editor.EditorMouseButton.Right))
        {
            _contextNode = id;
            _contextPort = null;
            _pendingLink = null;
            _openMenu = true;
        }

        var ports = _ports[index];
        for (var p = 0; p < ports.Count; p++)
        {
            var rowMin = new Vector2(min.X, min.Y + (HeaderHeight + BodyHeight + p * PortHeight) * s);
            var rowMax = new Vector2(max.X, rowMin.Y + PortHeight * s);
            var port = ports[p];
            var connected = !string.IsNullOrEmpty(port.Target);
            if (Detailed) _gui.CanvasText(rowMin + new Vector2(14, 2) * s, port.Kind == DialoguePortKind.Next ? Dim : Text, port.Label);
            var anchor = PortAnchor(layout, id, p);
            if (connected) _gui.CanvasCircleFilled(anchor, 4.5f * s, Text);
            else _gui.CanvasCircle(anchor, 4.5f * s, Dim, 1.5f);
            _gui.PushId(p);
            _gui.CanvasHandle("##port", rowMin, rowMax);
            _gui.PopId();
            if (_gui.IsItemHovered)
            {
                hovered = true;
                _gui.CanvasRect(rowMin, rowMax, new Color(255, 255, 255, 40));
            }
            if (_gui.IsItemActive && _linkFrom == null && _gui.IsMouseDown(Yeti.Editor.EditorMouseButton.Left)) _linkFrom = (id, port.Kind, port.Index);
            if (_gui.IsItemClicked(Yeti.Editor.EditorMouseButton.Right))
            {
                _contextNode = null;
                _contextPort = (id, port.Kind, port.Index);
                _pendingLink = null;
                _openMenu = true;
            }
        }
    }

    private Vector2 PortAnchor(DialogueLayout layout, string id, int port) =>
        Local(layout.Get(id)) + new Vector2(NodeWidth - 2, HeaderHeight + BodyHeight + (port + 0.5f) * PortHeight) * Z;

    private string? NodeAt(DialogueAsset asset, DialogueLayout layout, Vector2 canvasPoint)
    {
        var nodes = asset.Nodes ?? [];
        for (var i = nodes.Length - 1; i >= 0; i--)
        {
            if (nodes[i].Id is not { } id) continue;
            var min = Local(layout.Get(id));
            var max = min + Size(i) * Z;
            if (canvasPoint.X >= min.X && canvasPoint.Y >= min.Y && canvasPoint.X <= max.X && canvasPoint.Y <= max.Y) return id;
        }
        return null;
    }

    private void DrawMenu(DialogueAsset asset)
    {
        if (!_gui.BeginPopup("dialogue-menu")) return;
        if (_contextNode is { } node)
        {
            var index = asset.IndexOf(node);
            var entry = index >= 0 && asset.Nodes![index].Entry;
            if (_gui.MenuItem("Set as Start", asset.Start != node)) _doc!.Edit(this, (a, _) => a.Start = node);
            if (_gui.MenuItem(entry ? "Unmark Entry" : "Mark as Entry"))
                _doc!.Edit(this, (a, _) => DialogueEdit.SetNode(a, node, (ref DialogueNode n) => n.Entry = !n.Entry));
            if (_gui.MenuItem("Play from Here"))
            {
                _preview.Start(asset, node, GameRunner, _copyVariables);
                _tab = 3;
            }
            if (_gui.MenuItem("Delete Node"))
            {
                _doc!.Edit(this, (a, l) =>
                {
                    DialogueEdit.DeleteNode(a, node);
                    l.Remove(node);
                });
                if (_selected == node) _selected = null;
            }
        }
        else if (_contextPort is { } port)
        {
            if (_gui.MenuItem("Disconnect")) Connect(port, null);
        }
        else
        {
            var at = _contextAt;
            var pending = _pendingLink;
            foreach (var kind in Enum.GetValues<DialogueNodeKind>())
            {
                if (!_gui.MenuItem("Add " + KindLabel(kind))) continue;
                string? id = null;
                _doc!.Edit(this, (a, l) =>
                {
                    id = DialogueEdit.AddNode(a, kind);
                    l.Set(id, at);
                    if (kind is DialogueNodeKind.Line or DialogueNodeKind.Choice) DialogueEdit.SetNode(a, id, (ref DialogueNode n) => n.Speaker = LastSpeaker(a));
                    if (pending is { } p) DialogueEdit.Connect(a, p.Node, p.Kind, p.Index, id);
                });
                Select(id);
                _tab = 0;
                _pendingLink = null;
            }
            if (pending == null && _gui.MenuItem("Frame All")) _frame = true;
        }
        _gui.EndPopup();
    }

    /// <summary>Who a new line is most likely by: whoever speaks in this conversation.</summary>
    private static string? LastSpeaker(DialogueAsset asset) => (asset.Nodes ?? []).LastOrDefault(static n => !string.IsNullOrEmpty(n.Speaker)).Speaker;

    private void Connect((string Node, DialoguePortKind Kind, int Index) port, string? target) =>
        _doc!.Edit(this, (a, _) => DialogueEdit.Connect(a, port.Node, port.Kind, port.Index, target));

    private void Frame(DialogueAsset asset, Vector2 size)
    {
        _frame = false;
        var lo = new Vector2(float.MaxValue);
        var hi = new Vector2(float.MinValue);
        var nodes = asset.Nodes ?? [];
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Id is not { } id || !_doc!.Layout.TryGet(id, out var p)) continue;
            lo = Vector2.Min(lo, p);
            hi = Vector2.Max(hi, p + Size(i));
        }
        if (lo.X > hi.X)
        {
            _pan = Vector2.Zero;
            _zoom = 1f;
            return;
        }
        var margin = new Vector2(30);
        var extent = hi - lo + margin * 2;
        // Fit everything, but no further out than the labels stay readable: a big graph starts at its top-left.
        _zoom = Math.Clamp(MathF.Min(size.X / (extent.X * S), (size.Y - 24 * S) / (extent.Y * S)), 0.8f, 1f);
        _pan = margin - lo;
    }

    private void Curve(Vector2 a, Vector2 b, Color color, float thickness)
    {
        // A cubic Bézier, horizontal at both ends, as 16 segments.
        var bend = MathF.Max(40 * Z, MathF.Abs(b.X - a.X) * 0.5f);
        Vector2 c1 = a + new Vector2(bend, 0), c2 = b - new Vector2(bend, 0), prev = a;
        for (var i = 1; i <= 16; i++)
        {
            var t = i / 16f;
            var u = 1 - t;
            var p = u * u * u * a + 3 * u * u * t * c1 + 3 * u * t * t * c2 + t * t * t * b;
            _gui.CanvasLine(prev, p, color, thickness);
            prev = p;
        }
        var s = 6f * S;
        _gui.CanvasTriangleFilled(b, b + new Vector2(-s, -s * 0.6f), b + new Vector2(-s, s * 0.6f), color);
    }

    private static float Mod(float x, float m) => ((x % m) + m) % m;

    private static string KindLabel(DialogueNodeKind kind) => kind == DialogueNodeKind.SetVariable ? "Set Variable" : kind.ToString();

    private static Color KindColor(DialogueNodeKind kind) => kind switch
    {
        DialogueNodeKind.Line => new Color(60, 90, 140),
        DialogueNodeKind.Choice => new Color(70, 110, 170),
        DialogueNodeKind.Branch => new Color(150, 100, 50),
        DialogueNodeKind.Event => new Color(120, 70, 140),
        DialogueNodeKind.SetVariable => new Color(60, 120, 90),
        DialogueNodeKind.Jump => new Color(90, 94, 104),
        _ => new Color(120, 60, 60),
    };

    private void Select(string? id)
    {
        _selected = id;
        _renameFor = null;
    }

    // ================================================================ side panel

    private void DrawSide(DialogueAsset asset)
    {
        string[] tabs = ["Node", "Variables", _issues.Count > 0 ? $"Issues ({_issues.Count})" : "Issues", "Preview"];
        for (var i = 0; i < tabs.Length; i++)
        {
            if (i > 0) _gui.SameLine();
            if (_gui.SmallButton((_tab == i ? "[" + tabs[i] + "]" : tabs[i]) + "##tab" + i)) _tab = i;
        }
        _gui.Separator();
        // Only what is under the tabs scrolls.
        if (_gui.BeginChild("##dialogue-tab" + _tab, Vector2.Zero))
            switch (_tab)
            {
                case 0: DrawNodeTab(asset); break;
                case 1: DrawVariables(asset); break;
                case 2: DrawIssues(); break;
                default: DrawPreview(asset); break;
            }
        _gui.EndChild();
    }

    private void DrawNodeTab(DialogueAsset asset)
    {
        var index = _selected != null ? asset.IndexOf(_selected) : -1;
        if (index < 0)
        {
            _gui.LabelWrapped("Select a node on the canvas to edit it here.");
            return;
        }
        var n = asset.Nodes![index];
        var id = n.Id!;
        if (_renameFor != id)
        {
            _renameFor = id;
            _rename = id;
        }
        _gui.TextField("Id", ref _rename, 128);
        if (_gui.IsItemDeactivatedAfterEdit && _rename != id)
        {
            var newId = _rename.Trim();
            if (asset.IndexOf(newId) >= 0 || newId.Length == 0) _status = $"Can't rename to '{newId}': empty or taken.";
            else
            {
                _doc!.Edit(this, (a, l) =>
                {
                    DialogueEdit.RenameNode(a, id, newId);
                    l.Rename(id, newId);
                });
                Select(newId);
                return;
            }
        }
        var kind = n.Kind;
        if (_gui.EnumField("Kind", ref kind)) _doc!.Edit(this, (a, _) => DialogueEdit.ChangeKind(a, id, kind));
        var entry = n.Entry;
        if (_gui.Checkbox("Entry point", ref entry)) _doc!.Edit(this, (a, _) => DialogueEdit.SetNode(a, id, (ref DialogueNode x) => x.Entry = entry));
        _gui.Tooltip("Game code starts conversations here (validation won't call it unreachable).");
        _gui.Separator();

        switch (n.Kind)
        {
            case DialogueNodeKind.Line:
                Prop("Speaker", n.Speaker, id, "Speaker", v => (ref DialogueNode x) => x.Speaker = v);
                LocalizedText(id, -1, n.Text, n.Key);
                Prop("Audio", n.Audio, id, "Audio", v => (ref DialogueNode x) => x.Audio = v);
                Prop("Portrait", n.Portrait, id, "Portrait", v => (ref DialogueNode x) => x.Portrait = v);
                Prop("Animation", n.Animation, id, "Animation", v => (ref DialogueNode x) => x.Animation = v);
                Target("Next", n.Next, id, DialoguePortKind.Next, 0);
                break;
            case DialogueNodeKind.Choice:
                _gui.LabelDim("Prompt (optional): shown with the choices.");
                Prop("Speaker", n.Speaker, id, "Speaker", v => (ref DialogueNode x) => x.Speaker = v);
                LocalizedText(id, -1, n.Text, n.Key);
                var options = n.Options ?? [];
                for (var o = 0; o < options.Length; o++)
                {
                    _gui.PushId(1000 + o);
                    var oi = o;
                    if (_gui.CollapsingHeader($"Option {o + 1}: {DialogueEdit.Short(options[o].Text ?? options[o].Key, 24)}###opt"))
                    {
                        LocalizedText(id, o, options[o].Text, options[o].Key);
                        Expression("Condition", options[o].Condition, id, $"Options[{o}].Condition", v => (ref DialogueNode x) => x.Options![oi].Condition = v);
                        Expression("Set", options[o].Set, id, $"Options[{o}].Set", v => (ref DialogueNode x) => x.Options![oi].Set = v);
                        Target("Target", options[o].Target, id, DialoguePortKind.Option, o);
                        var show = options[o].ShowUnavailable;
                        if (_gui.Checkbox("Show when unavailable", ref show))
                            _doc!.Edit(this, (a, _) => DialogueEdit.SetNode(a, id, (ref DialogueNode x) => x.Options![oi].ShowUnavailable = show));
                        if (_gui.SmallButton("Up")) _doc!.Edit(this, (a, _) => DialogueEdit.MoveOption(a, id, oi, -1));
                        _gui.SameLine();
                        if (_gui.SmallButton("Down")) _doc!.Edit(this, (a, _) => DialogueEdit.MoveOption(a, id, oi, +1));
                        _gui.SameLine();
                        if (_gui.SmallButton("Remove")) _doc!.Edit(this, (a, _) => DialogueEdit.RemoveOption(a, id, oi));
                    }
                    _gui.PopId();
                }
                if (_gui.Button("Add Option")) _doc!.Edit(this, (a, _) => DialogueEdit.AddOption(a, id));
                Target("Else", n.Next, id, DialoguePortKind.Next, 0);
                _gui.LabelDim("Else: options without a target, or when none is available.");
                break;
            case DialogueNodeKind.Branch:
                var cases = n.Cases ?? [];
                for (var c = 0; c < cases.Length; c++)
                {
                    _gui.PushId(2000 + c);
                    var ci = c;
                    _gui.Label($"Case {c + 1}");
                    Expression("If", cases[c].Condition, id, $"Cases[{c}].Condition", v => (ref DialogueNode x) => x.Cases![ci].Condition = v);
                    Target("Then", cases[c].Target, id, DialoguePortKind.Case, c);
                    if (_gui.SmallButton("Remove")) _doc!.Edit(this, (a, _) => DialogueEdit.RemoveCase(a, id, ci));
                    _gui.Separator();
                    _gui.PopId();
                }
                if (_gui.Button("Add Case")) _doc!.Edit(this, (a, _) => DialogueEdit.AddCase(a, id));
                Target("Else", n.Next, id, DialoguePortKind.Next, 0);
                break;
            case DialogueNodeKind.Event:
                Prop("Event", n.Event, id, "Event", v => (ref DialogueNode x) => x.Event = v);
                var wait = n.Wait;
                if (_gui.Checkbox("Wait for Advance", ref wait)) _doc!.Edit(this, (a, _) => DialogueEdit.SetNode(a, id, (ref DialogueNode x) => x.Wait = wait));
                var parameters = n.Parameters ?? [];
                for (var p = 0; p < parameters.Length; p++)
                {
                    _gui.PushId(3000 + p);
                    var pi = p;
                    Expression($"Param {p + 1}", parameters[p], id, $"Parameters[{p}]", v => (ref DialogueNode x) => x.Parameters![pi] = v ?? "");
                    _gui.SameLine();
                    if (_gui.SmallButton("x")) _doc!.Edit(this, (a, _) => DialogueEdit.RemoveParameter(a, id, pi));
                    _gui.PopId();
                }
                if (_gui.Button("Add Parameter")) _doc!.Edit(this, (a, _) => DialogueEdit.AddParameter(a, id));
                Target("Next", n.Next, id, DialoguePortKind.Next, 0);
                break;
            case DialogueNodeKind.SetVariable:
                Expression("Set", n.Set, id, "Set", v => (ref DialogueNode x) => x.Set = v);
                _gui.LabelDim("e.g. global.met = true; local.tries += 1");
                Target("Next", n.Next, id, DialoguePortKind.Next, 0);
                break;
            case DialogueNodeKind.Jump:
                Target("To", n.Next, id, DialoguePortKind.Next, 0);
                break;
        }
        _gui.Separator();
        Prop("Comment", n.Comment, id, "Comment", v => (ref DialogueNode x) => x.Comment = v);
        foreach (var issue in _issues)
            if (issue.NodeId == id)
                _gui.LabelColored(issue.Severity == DialogueSeverity.Error ? ErrorText : WarningText, (issue.Field != null ? issue.Field + ": " : "") + issue.Message);
    }

    /// <summary>A text field for a node field; typing merges into one undo step per field.</summary>
    private void Prop(string label, string? value, string id, string field, Func<string?, DialogueEdit.RefAction<DialogueNode>> setter)
    {
        var text = value ?? "";
        if (!_gui.TextField(label + "##" + field, ref text, 2048)) return;
        var set = setter(text.Length == 0 ? null : text);
        _doc!.Edit(this, (a, _) => DialogueEdit.SetNode(a, id, set), (id, field));
    }

    /// <summary>An expression field, with its syntax error marked under it.</summary>
    private void Expression(string label, string? value, string id, string field, Func<string?, DialogueEdit.RefAction<DialogueNode>> setter)
    {
        Prop(label, value, id, field, setter);
        if (value != null && _errors.TryGetValue((id, field), out var error)) SyntaxError(value, error);
    }

    private void SyntaxError(string source, DialogueSyntaxError error)
    {
        // The editor's font is monospaced: a caret line under the source marks the spot.
        var at = Math.Clamp(error.Position, 0, source.Length);
        _gui.LabelColored(ErrorText, "  " + source);
        _gui.LabelColored(ErrorText, "  " + new string(' ', at) + new string('^', Math.Max(1, Math.Min(error.Length, source.Length - at))));
        _gui.LabelColored(ErrorText, "  " + error.Message);
    }

    /// <summary>A line's (or option's, <paramref name="option"/> &gt;= 0) text with the localization key toggle.</summary>
    private void LocalizedText(string id, int option, string? text, string? key)
    {
        var field = option < 0 ? "" : $"Options[{option}].";
        var useKey = !string.IsNullOrEmpty(key);
        if (_gui.Checkbox("Localized##" + field + "key", ref useKey))
        {
            var suggested = DialogueEdit.SuggestKey(_doc!.Path, id, option);
            _doc.Edit(this, (a, _) => DialogueEdit.SetUseKey(a, id, option, useKey, suggested));
        }
        _gui.Tooltip("Use a localization key: the Localizer's string for the key replaces the text (kept as the fallback).");
        if (useKey)
        {
            Prop("Key", key, id, field + "Key", option < 0 ? v => (ref DialogueNode x) => x.Key = v : v => (ref DialogueNode x) => x.Options![option].Key = v);
            var loc = Localizer;
            if (loc == null) _gui.LabelDim("(no Localizer in this app: add LocalizationPlugin to preview keys)");
            else if (loc.TryGet(key!, out var localized)) _gui.LabelDim($"[{loc.Locale}] {localized}");
            else _gui.LabelColored(WarningText, $"Missing in the {loc.Locale} strings.");
        }
        Prop(useKey ? "Fallback" : "Text", text, id, field + "Text", option < 0 ? v => (ref DialogueNode x) => x.Text = v : v => (ref DialogueNode x) => x.Options![option].Text = v);
        if (text is { Length: > 36 }) _gui.LabelWrapped(text); // longer than the field shows
    }

    private void Target(string label, string? target, string id, DialoguePortKind kind, int index)
    {
        var current = string.IsNullOrEmpty(target) ? 0 : Array.IndexOf(_targets, target);
        if (current < 0) _gui.LabelColored(ErrorText, $"{label}: '{target}' names no node.");
        var pick = current;
        if (_gui.Combo(label + "##target" + kind + index, ref pick, _targets) && pick != current)
            Connect((id, kind, index), pick <= 0 ? null : _targets[pick]);
    }

    private void DrawVariables(DialogueAsset asset)
    {
        _gui.LabelWrapped("Declared variables: unprefixed names in this asset mean these. Undeclared names are conversation-local.");
        var vars = asset.Variables ?? [];
        for (var i = 0; i < vars.Length; i++)
        {
            _gui.PushId(i);
            var v = vars[i];
            var vi = i;
            var name = v.Name ?? "";
            _gui.SetNextWidth(130);
            if (_gui.TextField("##name", ref name, 64))
                _doc!.Edit(this, (a, _) => DialogueEdit.SetVariable(a, vi, a.Variables![vi] with { Name = name }), ("var", i, "name"));
            _gui.SameLine();
            var scope = v.Scope;
            _gui.SetNextWidth(110);
            if (_gui.EnumField("##scope", ref scope)) _doc!.Edit(this, (a, _) => DialogueEdit.SetVariable(a, vi, a.Variables![vi] with { Scope = scope }));
            _gui.SameLine();
            if (_gui.SmallButton("x")) _doc!.Edit(this, (a, _) => DialogueEdit.RemoveVariable(a, vi));
            var def = v.Default ?? "";
            _gui.SetNextWidth(-1);
            if (_gui.TextField("##default", ref def, 256))
                _doc!.Edit(this, (a, _) => DialogueEdit.SetVariable(a, vi, a.Variables![vi] with { Default = def.Length == 0 ? null : def }), ("var", i, "default"));
            _gui.Tooltip("The default, a literal: false, 0, 1.5, \"text\".");
            if (v.Default != null && _errors.TryGetValue((null, "Default of " + v.Name), out var error)) SyntaxError(v.Default, error);
            var note = v.Description ?? "";
            _gui.SetNextWidth(-1);
            if (_gui.TextField("##note", ref note, 512))
                _doc!.Edit(this, (a, _) => DialogueEdit.SetVariable(a, vi, a.Variables![vi] with { Description = note.Length == 0 ? null : note }), ("var", i, "note"));
            _gui.Separator();
            _gui.PopId();
        }
        if (_gui.Button("Add Global")) _doc!.Edit(this, (a, _) => DialogueEdit.AddVariable(a, "flag", DialogueVariableScope.Global, "false"));
        _gui.SameLine();
        if (_gui.Button("Add Local")) _doc!.Edit(this, (a, _) => DialogueEdit.AddVariable(a, "count", DialogueVariableScope.Conversation, "0"));
        _gui.SameLine();
        if (_gui.Button("Add Actor")) _doc!.Edit(this, (a, _) => DialogueEdit.AddVariable(a, "trust", DialogueVariableScope.Actor, "0"));

        if (GameRunner is { } game && _gui.CollapsingHeader("Game values", defaultOpen: false))
        {
            foreach (var (k, value) in game.Variables.Globals) _gui.Label($"global.{k} = {value.ToLiteral()}");
            foreach (var actor in game.Variables.Actors)
                foreach (var (k, value) in game.Variables.GetActorVariables(actor)) _gui.Label($"{actor}.{k} = {value.ToLiteral()}");
        }
    }

    private void DrawIssues()
    {
        if (_issues.Count == 0)
        {
            _gui.LabelDim("No issues: no syntax errors, dangling targets, unreachable nodes, unknown variables or functions, or missing keys.");
            return;
        }
        for (var i = 0; i < _issues.Count; i++)
        {
            var issue = _issues[i];
            _gui.PushId(i);
            if (issue.NodeId != null && _gui.SmallButton("Go"))
            {
                Select(issue.NodeId);
                _tab = 0;
            }
            if (issue.NodeId != null) _gui.SameLine();
            _gui.LabelColored(issue.Severity == DialogueSeverity.Error ? ErrorText : WarningText,
                $"{issue.Kind} at {issue.NodeId ?? "(asset)"}{(issue.Field != null ? "." + issue.Field : "")}");
            _gui.LabelWrapped("    " + issue.Message);
            _gui.PopId();
        }
    }

    private void DrawPreview(DialogueAsset asset)
    {
        _gui.Checkbox("Start with the game's variables", ref _copyVariables);
        _gui.Tooltip("Copy the running game's global and actor variables into the preview (it never writes them back).");
        if (_gui.Button("Play from Start")) _preview.Start(asset, null, GameRunner, _copyVariables);
        _gui.SameLine();
        _gui.BeginDisabled(_selected == null);
        if (_gui.Button("Play from Selected")) _preview.Start(asset, _selected, GameRunner, _copyVariables);
        _gui.EndDisabled();
        var s = _preview.Session;
        if (s == null)
        {
            _gui.LabelDim("Play the conversation here: lines, choices, events and variables, without running the game.");
            return;
        }
        _gui.SameLine();
        if (_gui.Button("Restart")) _preview.Restart(asset, GameRunner, _copyVariables);
        _gui.Separator();
        switch (s.State)
        {
            case DialogueState.Line:
            case DialogueState.Choices:
            {
                ref readonly var line = ref s.Line;
                if (line.Speaker != null) _gui.LabelColored(Selected, line.Speaker);
                _gui.LabelWrapped(line.Text);
                if (s.State == DialogueState.Line)
                {
                    if (_gui.Button("Advance", -1)) _preview.Advance();
                    break;
                }
                var choices = s.Choices;
                for (var i = 0; i < choices.Length; i++)
                {
                    _gui.BeginDisabled(!choices[i].IsAvailable);
                    if (_gui.Button($"{i + 1}. {choices[i].Text}##choice{i}", -1)) _preview.Choose(i);
                    _gui.EndDisabled();
                }
                break;
            }
            case DialogueState.Waiting:
                _gui.Label($"Waiting on event '{s.WaitingEvent}'.");
                if (_gui.Button("Continue", -1)) _preview.Advance();
                break;
            default:
                _gui.LabelColored(s.EndReason == DialogueEndReason.Error ? ErrorText : Dim, $"Ended: {s.EndReason}" + (s.LastError != null ? " (" + s.LastError + ")" : ""));
                break;
        }
        if (s.IsActive && _gui.SmallButton("Stop")) _preview.Stop();
        if (s.LastError != null && s.IsActive) _gui.LabelColored(WarningText, s.LastError);
        if (_gui.CollapsingHeader("Transcript"))
        {
            if (_gui.BeginChild("##transcript", new Vector2(0, 180), border: true))
                foreach (var t in _preview.Transcript) _gui.LabelWrapped(t);
            _gui.EndChild();
        }
        if (_gui.CollapsingHeader("Variables", defaultOpen: false))
        {
            foreach (var (k, v) in s.Locals) _gui.Label($"local.{k} = {v.ToLiteral()}");
            foreach (var (k, v) in _preview.Runner!.Variables.Globals) _gui.Label($"global.{k} = {v.ToLiteral()}");
            foreach (var actor in _preview.Runner.Variables.Actors)
                foreach (var (k, v) in _preview.Runner.Variables.GetActorVariables(actor)) _gui.Label($"{actor}.{k} = {v.ToLiteral()}");
        }
    }
}
