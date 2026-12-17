using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>
/// The Output panel: the editor log, build output and game process output. Build errors and warnings are coloured;
/// double-click one to open its file at the line (VS Code if <c>code</c> is on PATH, else the system's editor).
/// </summary>
/// <remarks>Copies the log only when it changed and draws with a list clipper, so a long log costs nothing per frame.</remarks>
internal sealed class OutputView(OutputLog log)
{
    private readonly List<OutputLine> _lines = [];
    private int _version = -1;
    private bool _errorsOnly;
    private readonly List<OutputLine> _filtered = [];
    private bool _follow = true;

    public void Draw(float height = 0)
    {
        if (ImGui.SmallButton("Clear")) log.Clear();
        ImGui.SameLine();
        if (ImGui.Checkbox("Errors and warnings only", ref _errorsOnly)) _version = -1;
        ImGui.SameLine();
        ImGui.Checkbox("Follow", ref _follow);

        if (log.Version != _version)
        {
            _version = log.CopyTo(_lines);
            _filtered.Clear();
            foreach (var l in _lines)
                if (!_errorsOnly || l.Kind is OutputKind.Error or OutputKind.Warning) _filtered.Add(l);
        }

        if (!ImGui.BeginChild("##output", new Vector2(0, height), ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar))
        {
            ImGui.EndChild();
            return;
        }
        var clipper = Ui.NewClipper();
        clipper.Begin(_filtered.Count);
        while (clipper.Step())
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                DrawLine(_filtered[i], i);
        clipper.End();
        clipper.Destroy();
        if (_follow && ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 4) ImGui.SetScrollHereY(1f);
        ImGui.EndChild();
    }

    private static void DrawLine(OutputLine line, int index)
    {
        var color = line.Kind switch
        {
            OutputKind.Error => new Vector4(1f, 0.45f, 0.4f, 1f),
            OutputKind.Warning => new Vector4(1f, 0.8f, 0.35f, 1f),
            OutputKind.Process => new Vector4(0.6f, 0.8f, 1f, 1f),
            _ => new Vector4(0.85f, 0.85f, 0.85f, 1f),
        };
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        if (line.File != null)
        {
            ImGui.PushID(index);
            if (ImGui.Selectable(line.Text, false, ImGuiSelectableFlags.AllowDoubleClick) && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                OpenInEditor(line.File, line.Line, line.Column);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Double-click to open " + Path.GetFileName(line.File));
            ImGui.PopID();
        }
        else ImGui.TextUnformatted(line.Text);
        ImGui.PopStyleColor();
    }

    /// <summary>Opens a source file at a line: <c>code --goto</c> if VS Code is installed, else the system's default app.</summary>
    public static void OpenInEditor(string file, int line, int column)
    {
        try
        {
            var code = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "code") { UseShellExecute = false, CreateNoWindow = true };
            if (OperatingSystem.IsWindows()) { code.ArgumentList.Add("/c"); code.ArgumentList.Add("code"); }
            code.ArgumentList.Add("--goto");
            code.ArgumentList.Add($"{file}:{line}:{Math.Max(1, column)}");
            using var p = Process.Start(code);
            if (p != null && p.WaitForExit(5000) && p.ExitCode == 0) return;
        }
        catch (Exception) { }
        try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { Console.Error.WriteLine($"Could not open {file}: {e.Message}"); }
    }
}

/// <summary>The Output panel in the project editor, docked next to the asset browser.</summary>
internal sealed class OutputPanel(OutputLog log) : IEditorPanel
{
    public const string WindowTitle = "Output";
    private readonly OutputView _view = new(log);

    public string Title => WindowTitle;

    public void Draw(EditorContext context) => _view.Draw();
}
