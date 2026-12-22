using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>
/// The Packages panel: Yeti's optional features, a section each, with what it is for, whether the project has it, Add and
/// Remove, and its settings as a form. <see cref="ProjectHost"/> changes the project, builds and reloads.
/// </summary>
internal sealed class PackagesPanel(ProjectHost host, App app) : IEditorPanel
{
    public const string WindowTitle = "Packages";

    private const string RemovePopup = "Remove package";
    private const int ShownUses = 200;

    private readonly Dictionary<string, List<SettingsForm>> _forms = [];
    private PackageProject? _formsOf;
    private string? _reveal;     // the package to open and scroll to on the next draw
    private string? _settingsProblem, _problemOf;
    private PackageInfo? _removing;
    private bool _openRemove;
    private List<PackageUsage.Use> _uses = [];
    private List<PackageInfo> _dependents = [];

    public string Title => WindowTitle;

    /// <summary>Opens a package's section on the next draw.</summary>
    public void Reveal(PackageInfo package) => _reveal = package.Id;

    public void Draw(EditorContext context)
    {
        var packages = host.Packages;
        if (!ReferenceEquals(_formsOf, packages))
        {
            _formsOf = packages; // the project changed: read its settings again
            _forms.Clear();
        }
        ImGui.PushTextWrapPos(0f);
        Ui.Dim("Features to add to this game. Adding one needs no code; the editor then rebuilds and reloads.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        DrawFailure();

        ImGui.BeginDisabled(host.PackagesBusy);
        foreach (var package in packages.Catalog)
        {
            ImGui.PushID(package.Id);
            DrawPackage(context, packages, package);
            ImGui.PopID();
        }
        ImGui.EndDisabled();
        foreach (var entry in packages.Unknown) Ui.Warning($"\"{entry.Id}\" in {YetiProject.FileName} is a package this editor doesn't know.", wrap: 0f);
        DrawRemovePopup();
    }

    /// <summary>The last change that didn't build: why, and the way back.</summary>
    private void DrawFailure()
    {
        if (host.PackageError is { } error) Ui.Error(error, wrap: 0f);
        if (host.FailedChange is not { } failed) return;
        Ui.Error($"The game doesn't build after this change: {failed.What}.", wrap: 0f);
        ImGui.PushTextWrapPos(0f);
        foreach (var line in failed.Errors) ImGui.TextUnformatted(line);
        Ui.Dim("The Output panel has everything the build said. The game you see still runs the version before the change.");
        ImGui.PopTextWrapPos();
        if (Ui.FilledButton("Undo the Change", EditorTheme.Current.AccentFill)) host.UndoPackageChange();
        ImGui.SameLine();
        if (ImGui.Button("Keep It")) host.KeepPackageChange();
        Ui.Tooltip("Leaves the project as it is now, so you can fix the errors, then press Rebuild & Reload.");
        ImGui.Spacing();
    }

    private void DrawPackage(EditorContext context, PackageProject packages, PackageInfo package)
    {
        var state = packages.StateOf(package);
        if (_reveal == package.Id)
        {
            _reveal = null;
            ImGui.SetNextItemOpen(true);
            ImGui.SetScrollHereY(0f);
        }
        var note = state switch
        {
            PackageState.Added => "added",
            PackageState.InCode => "added in code",
            _ => host.IsUsedByScene(package) ? "not added, used by this scene" : "not added",
        };
        var keep = true;
        if (!Ui.Section(IconOf(package), package.Name, note, closable: false, ref keep, defaultOpen: false, dim: state == PackageState.NotAdded))
        {
            ImGui.PushTextWrapPos(0f);
            Ui.Dim(package.Summary);
            ImGui.PopTextWrapPos();
            if (state == PackageState.NotAdded && ImGui.SmallButton($"{Icons.Add} Add")) host.AddPackage(package);
            ImGui.Spacing();
            return;
        }

        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted(package.Summary);
        ImGui.PopTextWrapPos();
        if (package.Guide != null)
        {
            if (ImGui.SmallButton("Open the guide")) ProjectHost.OpenGuide(package.Guide);
            ImGui.Spacing();
        }
        switch (state)
        {
            case PackageState.NotAdded:
                var also = packages.AddedWith(package).Where(p => p != package).Select(static p => p.Name).ToArray();
                if (also.Length > 0) Ui.Dim("Also adds " + string.Join(", ", also) + ".");
                if (Ui.FilledButton($"{Icons.Add} Add {package.Name}", EditorTheme.Current.AccentFill)) host.AddPackage(package);
                break;
            case PackageState.Added:
                DrawSettings(context, packages, package);
                if (ImGui.Button($"Remove {package.Name}...")) AskToRemove(package);
                break;
            case PackageState.InCode:
                ImGui.PushTextWrapPos(0f);
                Ui.Dim("Your game's code adds this package, so that is where to remove it.");
                ImGui.PopTextWrapPos();
                DrawSettings(context, packages, package);
                break;
        }
        ImGui.Spacing();
    }

    // ------------------------------------------------------------------ settings

    private List<SettingsForm> FormsOf(PackageProject packages, PackageInfo package)
    {
        if (_forms.TryGetValue(package.Id, out var forms)) return forms;
        var saved = packages.EntryOf(package)?.Settings;
        forms = [];
        foreach (var part in package.Parts)
            foreach (var name in part.Settings)
                if (part.Find(name) is { } type) forms.Add(new SettingsForm(type, saved?.GetValueOrDefault(name)?.ToJsonString()));
        return _forms[package.Id] = forms;
    }

    private void DrawSettings(EditorContext context, PackageProject packages, PackageInfo package)
    {
        var forms = FormsOf(packages, package);
        if (forms.Count == 0) return;
        var (edited, usable) = (false, false);
        foreach (var form in forms)
        {
            ImGui.PushID(form.Type.Name);
            if (forms.Count > 1) Ui.GroupTitle(FieldNames.Readable(form.Type.Name));
            var fromCode = PackageHost.AreSettingsFromCode(app, form.Type);
            if (fromCode)
            {
                ImGui.PushTextWrapPos(0f);
                Ui.Dim($"Your code passes its own {form.Type.Name}, which is used instead of these.");
                ImGui.PopTextWrapPos();
            }
            if (form.Error is { } error) Ui.Error(error, wrap: 0f);
            ImGui.BeginDisabled(fromCode);
            form.Draw(context.Gui);
            ImGui.EndDisabled();
            edited |= form.IsEdited;
            usable |= !fromCode;
            ImGui.PopID();
        }
        if (!usable) return;
        ImGui.Spacing();
        if (_settingsProblem != null && _problemOf == package.Id) Ui.Error(_settingsProblem, wrap: 0f);
        ImGui.BeginDisabled(!edited);
        if (Ui.FilledButton("Save and Reload", EditorTheme.Current.AccentFill)) SaveSettings(package);
        ImGui.SameLine();
        if (ImGui.Button("Revert"))
        {
            _forms.Remove(package.Id); // read again from the project
            _settingsProblem = null;
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Use Defaults"))
            foreach (var form in forms) form.Reset();
        Ui.Tooltip("Puts every setting here back to the engine's default. Save to keep it.");
        ImGui.Spacing();
    }

    /// <summary>The form of one of a package's settings types (test support).</summary>
    internal SettingsForm? Form(PackageInfo package, Type type) => FormsOf(host.Packages, package).Find(f => f.Type == type);

    /// <summary>Checks a package's form the way its plugin does, then saves it. What Save and Reload does.</summary>
    internal void SaveSettings(PackageInfo package)
    {
        _settingsProblem = null;
        _problemOf = package.Id;
        var values = new Dictionary<string, JsonObject?>();
        foreach (var form in FormsOf(host.Packages, package))
        {
            var plugin = package.Parts.Find(p => p.Settings.Contains(form.Type.FullName!)) is { Plugin: { } name } part ? part.Find(name) : null;
            if (plugin != null && PackageHost.Problem(plugin, form.Value) is { } problem)
            {
                _settingsProblem = problem;
                return;
            }
            values[form.Type.FullName!] = form.ToJson();
        }
        host.SavePackageSettings(package, values);
    }

    // ------------------------------------------------------------------ remove

    private void AskToRemove(PackageInfo package)
    {
        _removing = package;
        _openRemove = true;
        _dependents = host.Packages.Dependents(package);
        _uses = host.FindUses(package);
    }

    private void DrawRemovePopup()
    {
        if (_openRemove)
        {
            _openRemove = false;
            ImGui.OpenPopup(RemovePopup);
        }
        if (_removing is not { } package) return;
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        if (!ImGui.BeginPopupModal(RemovePopup, ImGuiWindowFlags.AlwaysAutoResize)) return;
        Ui.Bold($"Remove {package.Name}?");
        if (_dependents.Count > 0)
            Ui.Warning($"{string.Join(", ", _dependents.Select(static p => p.Name))} can't work without it. Remove that first.");
        else if (_uses.Count == 0) Ui.Dim("Nothing in the project uses it. Its settings are removed too.");
        else
        {
            Ui.Warning(_uses.Count == 1 ? "1 file still uses it:" : $"{_uses.Count} files still use it:");
            var rows = Math.Min(_uses.Count, 10);
            if (ImGui.BeginChild("##uses", new Vector2(UiScaling.Px(560f), rows * ImGui.GetTextLineHeightWithSpacing() + UiScaling.Px(14f)), ImGuiChildFlags.Borders))
                foreach (var use in _uses.Take(ShownUses))
                {
                    ImGui.TextUnformatted(use.Line > 0 ? $"{use.File}:{use.Line}" : use.File);
                    ImGui.SameLine();
                    Ui.Dim(use.What);
                }
            ImGui.EndChild();
            ImGui.TextUnformatted("Objects keep these components, but they do nothing without the package, and the game leaves them out.");
            ImGui.TextUnformatted("Code that uses it won't compile; you can undo the change if so.");
        }
        ImGui.Spacing();
        ImGui.BeginDisabled(_dependents.Count > 0);
        if (ImGui.Button("Remove", new Vector2(UiScaling.Px(110f), 0)))
        {
            ImGui.CloseCurrentPopup();
            _removing = null;
            host.RemovePackage(package);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(UiScaling.Px(110f), 0)) || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            ImGui.CloseCurrentPopup();
            _removing = null;
        }
        ImGui.EndPopup();
    }

    private static string IconOf(PackageInfo package) => package.Id switch
    {
        "physics2d" or "physics3d" => Icons.Physics,
        "navigation" => Icons.Route,
        "ai" => Icons.Person,
        "dialogue" => Icons.Text,
        "networking" => Icons.Network,
        "tiled" => Icons.Map,
        _ => Icons.Component,
    };
}
