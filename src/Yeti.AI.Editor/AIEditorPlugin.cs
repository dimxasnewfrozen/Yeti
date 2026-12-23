using Yeti.Editor;

namespace Yeti.AI.Editor;

/// <summary>
/// Adds the AI editor tools through <see cref="EditorExtensions"/>: Window &gt; Behaviour Tree (edit trees, debug agents
/// live) and the perception gizmo (sight cones, hearing radii and known targets of the selected agents; View &gt;
/// Perception toggles it). Add it after <see cref="EditorPlugin"/> and <see cref="AIPlugin"/>, in Debug builds, or list it
/// in your YetiEditor project's <c>editorPlugins</c>.
/// </summary>
public sealed class AIEditorPlugin : IPlugin
{
    /// <summary>Whether the Behaviour Tree panel starts open. False by default (it's in the Window menu).</summary>
    public bool OpenPanel { get; init; }

    /// <summary>Where the panel docks. <see cref="EditorDock.Bottom"/> by default.</summary>
    public EditorDock Dock { get; init; } = EditorDock.Bottom;

    /// <inheritdoc />
    public void Build(App app)
    {
        var extensions = app.Resources.Require<EditorExtensions>(nameof(AIEditorPlugin), "add EditorPlugin before AIEditorPlugin");
        var trees = new BehaviourTreePanel(app);
        extensions.AddPanel(trees, Dock, OpenPanel);
        extensions.AddSaveHook(trees.SaveWithScene);
        var gizmo = new PerceptionGizmo(app);
        extensions.AddGizmo(gizmo);
        extensions.AddMenuItem("View/Perception (selected)", _ => gizmo.Show = !gizmo.Show);
        extensions.AddMenuItem("View/Perception of all agents", _ => gizmo.SelectedOnly = !gizmo.SelectedOnly);
    }
}
