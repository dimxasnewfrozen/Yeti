using Yeti.Assets;

namespace Yeti.Dialogue.Editor;

/// <summary>Where the Dialogue panel's edits go for undo: the editor's history (<c>EditorContext.Execute</c>), or a test's.</summary>
internal interface IDialogueHistory
{
    /// <summary>Runs <paramref name="apply"/> now and records it with <paramref name="revert"/> as one undo step.</summary>
    void Execute(Action apply, Action revert, object? mergeKey);
}

/// <summary>
/// A dialogue asset open in the Dialogue panel: the asset loaded through <see cref="DataAssets"/> (edited by swapping in
/// a changed copy per step, so running conversations follow edits as they would a hot reload), its layout sidecar,
/// the unsaved state, Save and Revert. Every change goes through <see cref="Edit"/>, one undo step.
/// </summary>
internal sealed class DialogueDocument : IDisposable
{
    private readonly DataAssets _data;
    private readonly AssetServer _assets;
    private DialogueAsset? _saved, _lastSeen;
    private DialogueLayout _savedLayout;

    /// <summary>Opens <paramref name="path"/> (relative to the asset root): loads it now and holds a reference until <see cref="Dispose"/>.</summary>
    public DialogueDocument(DataAssets data, AssetServer assets, string path)
    {
        _data = data;
        _assets = assets;
        Path = path;
        Handle = data.LoadNow<DialogueAsset>(path);
        Layout = _savedLayout = ReadLayout();
        _saved = _lastSeen = Asset;
    }

    /// <summary>The asset's path.</summary>
    public string Path { get; }

    /// <summary>The loaded asset's handle.</summary>
    public DataAsset<DialogueAsset> Handle { get; }

    /// <summary>The asset as it is now (null if it couldn't load).</summary>
    public DialogueAsset? Asset => _data.TryGet(Handle, out var a) ? a : null;

    /// <summary>Node positions.</summary>
    public DialogueLayout Layout { get; private set; }

    /// <summary>Grows on every change (edit, undo, redo, reload).</summary>
    public int Version { get; private set; }

    /// <summary>Whether the asset or its layout differ from the files.</summary>
    public bool IsDirty => !ReferenceEquals(Asset, _saved) || !ReferenceEquals(Layout, _savedLayout);

    /// <summary>The layout sidecar's path.</summary>
    public string LayoutPath => DialogueLayout.PathFor(Path);

    /// <summary>Follows a reload from outside (the file changed on disk): its content becomes the saved state. Call once per frame.</summary>
    public void Refresh()
    {
        var now = Asset;
        if (ReferenceEquals(now, _lastSeen)) return;
        _lastSeen = _saved = now;
        Version++;
    }

    /// <summary>One edit as one undo step: <paramref name="change"/> gets copies of the asset and layout to change. Does nothing if the asset isn't loaded.</summary>
    public void Edit(IDialogueHistory history, Action<DialogueAsset, DialogueLayout> change, object? mergeKey = null)
    {
        if (Asset is not { } before) return;
        var layoutBefore = Layout;
        var after = before.Clone();
        var layoutAfter = Layout.Clone();
        change(after, layoutAfter);
        history.Execute(() => Apply(after, layoutAfter), () => Apply(before, layoutBefore), mergeKey);
    }

    /// <summary>Starts a layout change made over several frames (a node drag): <see cref="Layout"/> becomes a copy to move nodes in. Returns the layout before.</summary>
    public DialogueLayout BeginLayoutChange()
    {
        var before = Layout;
        Layout = Layout.Clone();
        return before;
    }

    /// <summary>Ends <see cref="BeginLayoutChange"/>: one undo step if <paramref name="changed"/>, else the layout goes back.</summary>
    public void EndLayoutChange(IDialogueHistory history, DialogueLayout before, bool changed)
    {
        if (!changed || Asset is not { } asset)
        {
            Layout = before;
            return;
        }
        var after = Layout;
        history.Execute(() => Apply(asset, after), () => Apply(asset, before), null);
    }

    /// <summary>Places nodes without a position, without marking the document unsaved.</summary>
    public void EnsureLayout()
    {
        if (Asset is not { } asset || !Layout.IsMissing(asset)) return;
        var copy = Layout.Clone();
        if (!copy.EnsurePositions(asset)) return;
        var wasSaved = ReferenceEquals(Layout, _savedLayout);
        Layout = copy;
        if (wasSaved) _savedLayout = copy;
    }

    private void Apply(DialogueAsset asset, DialogueLayout layout)
    {
        if (_data.TryGet(Handle, out _)) _data.Set(Handle, asset);
        _lastSeen = asset;
        Layout = layout;
        Version++;
    }

    /// <summary>Writes the asset (one node per line, <see cref="DialogueAsset.ToJson"/>) and its layout sidecar.</summary>
    public void Save()
    {
        if (Asset is not { } asset) return;
        asset.Save(_assets, Path);
        var file = System.IO.Path.GetFullPath(LayoutPath, _assets.Root);
        File.WriteAllText(file, Layout.Pruned(asset).ToJson());
        _saved = asset;
        _savedLayout = Layout;
    }

    /// <summary>Throws away unsaved edits: reloads the file and the sidecar.</summary>
    public void Revert()
    {
        _assets.ReloadNow(Handle.Id);
        Layout = _savedLayout = ReadLayout();
        _saved = _lastSeen = Asset;
        Version++;
    }

    private DialogueLayout ReadLayout()
    {
        var file = System.IO.Path.GetFullPath(LayoutPath, _assets.Root);
        try { return File.Exists(file) ? DialogueLayout.FromJson(File.ReadAllText(file)) : new DialogueLayout(); }
        catch (IOException) { return new DialogueLayout(); }
    }

    /// <summary>Releases the asset reference.</summary>
    public void Dispose() => _data.Release(Handle);
}

/// <summary>
/// The panel's "play from node" preview: a private runner with its own variables (optionally a copy of the game's),
/// the game's functions and localizer, and a transcript of what happened. Follows edits to the asset as a hot reload.
/// </summary>
internal sealed class DialoguePreview
{
    private readonly List<string> _transcript = [];

    public DialogueRunner? Runner { get; private set; }
    public DialogueSession? Session { get; private set; }
    public IReadOnlyList<string> Transcript => _transcript;
    public string? StartNode { get; private set; }

    /// <summary>The most transcript lines kept.</summary>
    public int MaxTranscript { get; set; } = 200;

    public void Start(DialogueAsset asset, string? node, DialogueRunner? game, bool copyGameVariables)
    {
        var variables = new DialogueVariables();
        if (copyGameVariables && game != null) variables.Restore(game.Variables.Capture());
        Runner = new DialogueRunner(variables, game?.Functions ?? new DialogueFunctions()) { Localizer = game?.Localizer };
        StartNode = node;
        _transcript.Clear();
        _transcript.Add(node == null ? "> play from the start" : "> play from " + node);
        Session = Runner.Start(asset, node);
        Record();
    }

    public void Restart(DialogueAsset asset, DialogueRunner? game, bool copyGameVariables) => Start(asset, StartNode, game, copyGameVariables);

    /// <summary>Follows an edit of the asset: the session keeps its place by node id.</summary>
    public void Follow(DialogueAsset asset)
    {
        if (Runner == null || Session == null || ReferenceEquals(Session.Asset, asset)) return;
        Session.Reload(Runner.Compile(asset));
        Record();
    }

    public bool Advance()
    {
        if (Session == null || !Session.Advance()) return false;
        Record();
        return true;
    }

    public bool Choose(int index)
    {
        if (Session == null || (uint)index >= (uint)Session.Choices.Length) return false;
        var text = Session.Choices[index].Text;
        if (!Session.Choose(index)) return false;
        _transcript.Add("> " + text);
        Record();
        return true;
    }

    public void Stop()
    {
        if (Session?.Stop() == true) Record();
    }

    private void Record()
    {
        if (Runner == null) return;
        foreach (var e in Runner.Events)
        {
            switch (e.Kind)
            {
                case DialogueEventKind.LineShown:
                {
                    ref readonly var line = ref e.Session.Line;
                    _transcript.Add(line.Speaker != null ? $"{line.Speaker}: {line.Text}" : line.Text);
                    break;
                }
                case DialogueEventKind.Event:
                    _transcript.Add($"[event {e.Name}({string.Join(", ", e.Parameters.ToArray().Select(p => p.ToLiteral()))})]");
                    break;
                case DialogueEventKind.Ended:
                    _transcript.Add(e.EndReason == DialogueEndReason.Error ? "[ended with an error: " + e.Session.LastError + "]" : "[ended: " + e.EndReason.ToString().ToLowerInvariant() + "]");
                    break;
            }
        }
        Runner.ClearEvents();
        if (_transcript.Count > MaxTranscript) _transcript.RemoveRange(0, _transcript.Count - MaxTranscript);
    }
}
