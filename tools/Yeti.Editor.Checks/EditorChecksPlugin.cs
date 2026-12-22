using System.Globalization;

namespace Yeti.Editor.Checks;

/// <summary>
/// Adds the editor self-checks when a check flag is on the command line, and does nothing otherwise. Add it after
/// <see cref="EditorPlugin"/>, in Debug builds only.
/// </summary>
/// <remarks>
/// Flags (each starts in edit mode, logs its results and exits; see README.md):
/// <list type="bullet">
/// <item><c>--editor-playtest &lt;seconds&gt;</c>: Play, wait, Stop, and log what was restored.</item>
/// <item><c>--editor-undotest</c>: a merged move of the selection, undo, redo, delete and undo.</item>
/// <item><c>--editor-leveltest</c>: place a prefab, multi-select, snapped move, align, copy/paste, undo/redo; saves editor-leveltest.png.</item>
/// <item><c>--editor-m8test</c>: scene settings create/undo, UI rect resize/undo, triangle picking, physics after Stop; saves screenshots.</item>
/// <item><c>--editor-reftest</c>: entity references across paste, multi-delete and duplicate, and the default camera's undo.</item>
/// <item><c>--editor-m17test</c>: the Animation Graph panel on an animated character (3D samples): edits, undo, live state, PlayState; saves editor-m17-graph.png.</item>
/// <item><c>--editor-m25test</c>: the scene's look through the Lighting panel, Play and Stop, and several objects in the inspector (3D samples); saves editor-m25-*.png.</item>
/// <item><c>--editor-prefabtest</c>: overrides on a linked prefab instance and a material file (3D samples); saves editor-prefab-*.png.</item>
/// </list>
/// Each check asserts what it logs: every assertion logs <c>PASS</c> or <c>FAIL</c>, the last line is
/// <c>&lt;Check&gt; done: PASS</c> or <c>FAIL</c>, and a failure (or <c>--editor-check-timeout &lt;seconds&gt;</c>, default 120,
/// running out) sets the process exit code to 1, so a test runner needs only the exit code.
/// </remarks>
public sealed class EditorChecksPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.HasPlugin<EditorPlugin>())
            throw new InvalidOperationException($"{nameof(EditorChecksPlugin)} requires {nameof(EditorPlugin)} to be added first.");
        var args = Environment.GetCommandLineArgs();
        var playtestAt = Array.IndexOf(args, "--editor-playtest");
        double? playtest = playtestAt >= 0 && playtestAt + 1 < args.Length
            ? double.Parse(args[playtestAt + 1], CultureInfo.InvariantCulture)
            : null;
        var undotest = Array.IndexOf(args, "--editor-undotest") >= 0;
        var leveltest = Array.IndexOf(args, "--editor-leveltest") >= 0;
        var m8test = Array.IndexOf(args, "--editor-m8test") >= 0;
        var reftest = Array.IndexOf(args, "--editor-reftest") >= 0;
        var m17test = Array.IndexOf(args, "--editor-m17test") >= 0;
        var m25test = Array.IndexOf(args, "--editor-m25test") >= 0;
        var prefabtest = Array.IndexOf(args, "--editor-prefabtest") >= 0;
        if (playtest == null && !undotest && !leveltest && !m8test && !reftest && !m17test && !m25test && !prefabtest) return;
        var timeoutAt = Array.IndexOf(args, "--editor-check-timeout");
        var timeout = timeoutAt >= 0 && timeoutAt + 1 < args.Length
            ? double.Parse(args[timeoutAt + 1], CultureInfo.InvariantCulture)
            : 120;

        var checks = new EditorChecks(app, playtest, undotest, leveltest, m8test, reftest, timeout) { M17 = m17test, M25 = m25test, Prefab = prefabtest };
        app.Resources.Get<EditorExtensions>().AddUpdate(checks.Update);
        app.OnStartup(a => a.Resources.Get<EditorState>().EditMode = true); // after the editor's own startup
    }
}
