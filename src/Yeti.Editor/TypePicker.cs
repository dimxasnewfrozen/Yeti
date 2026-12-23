using System.Numerics;
using ImGuiNET;

namespace Yeti.Editor;

/// <summary>
/// A searchable popup list of types (Add Component, Add Tag, Add Script, Create Data Asset): grouped by namespace (or
/// assembly), with the recently picked ones on top. The popup lists are built when it opens or the search changes,
/// never while it is closed.
/// </summary>
internal sealed class TypePicker(string popupId, string recentKey, EditorPreferences prefs, int recentCount)
{
    /// <summary>One pickable type.</summary>
    public sealed record Item(Type Type, string Label, string Group, string? Tooltip);

    private readonly List<(string Group, List<Item> Items)> _groups = [];
    private readonly List<Item> _recent = [];
    private string _search = "", _builtFor = "\0";
    private IReadOnlyList<Item>? _source;
    private bool _close;

    /// <summary>What to say after a type's name (the package it needs), or null.</summary>
    public Func<Type, string?>? Note { get; init; }

    /// <summary>Draws above the search box (buttons for what isn't in the list); returns true to close the popup.</summary>
    public Func<bool>? Top { get; init; }

    /// <summary>Closes the popup on its next draw (test support).</summary>
    public void Close() => _close = true;

    /// <summary>The namespace of a type, or its assembly's name when it has none: the group it is listed under.</summary>
    public static string GroupOf(Type type) => type.Namespace ?? type.Assembly.GetName().Name ?? "(global)";

    /// <summary>Opens the popup (call from the button's click, in the same ID scope as <see cref="Draw"/>).</summary>
    public void Open()
    {
        _search = "";
        _builtFor = "\0";
        ImGui.OpenPopup(popupId);
    }

    /// <summary>
    /// Draws the popup while it is open; returns the picked type on the frame one is picked (and remembers it as recent),
    /// else null. <paramref name="items"/> is read when the popup opens or the search changes; <paramref name="hidden"/>
    /// filters out types that can't be picked now (e.g. already on the entity).
    /// </summary>
    public Type? Draw(IReadOnlyList<Item> items, Func<Type, bool>? hidden = null, string? hint = null)
    {
        if (!ImGui.BeginPopup(popupId)) { _close = false; return null; }
        if (_close)
        {
            _close = false;
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return null;
        }
        Type? picked = null;
        if (Top?.Invoke() == true) ImGui.CloseCurrentPopup();
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(UiScaling.Px(320));
        var enter = ImGui.InputTextWithHint("##search", "Search", ref _search, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        if (!ReferenceEquals(_source, items) || _search != _builtFor) Build(items, hidden);
        if (hint != null) Ui.Dim(hint);
        if (ImGui.BeginChild("list", new Vector2(UiScaling.Px(320), UiScaling.Px(340))))
        {
            if (_groups.Count == 0) Ui.Dim(_search.Length > 0 ? "No match." : "Nothing to add.");
            if (_recent.Count > 0 && _search.Length == 0)
            {
                Ui.Dim("Recent");
                foreach (var item in _recent)
                    if (Row(item, "r")) picked = item.Type;
                ImGui.Separator();
            }
            foreach (var (group, list) in _groups)
            {
                if (_search.Length > 0) ImGui.SetNextItemOpen(true);
                if (!ImGui.TreeNodeEx(group, ImGuiTreeNodeFlags.SpanAvailWidth)) continue;
                foreach (var item in list)
                    if (Row(item, "g")) picked = item.Type;
                ImGui.TreePop();
            }
            // Enter picks the only (or first) match of a search.
            if (enter && picked == null && _search.Length > 0 && _groups.Count > 0) picked = _groups[0].Items[0].Type;
        }
        ImGui.EndChild();
        if (picked != null)
        {
            Remember(picked);
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
        return picked;
    }

    private bool Row(Item item, string scope)
    {
        ImGui.PushID(scope);
        ImGui.PushID(item.Type.GetHashCode());
        var clicked = ImGui.Selectable(item.Label);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(item.Tooltip ?? item.Type.FullName ?? item.Label);
        if (Note?.Invoke(item.Type) is { } note)
        {
            ImGui.SameLine();
            Ui.Dim(note);
        }
        ImGui.PopID();
        ImGui.PopID();
        return clicked;
    }

    private void Build(IReadOnlyList<Item> items, Func<Type, bool>? hidden)
    {
        _source = items;
        _builtFor = _search;
        _groups.Clear();
        _recent.Clear();
        var byGroup = new Dictionary<string, List<Item>>();
        foreach (var item in items)
        {
            if (hidden != null && hidden(item.Type)) continue;
            if (_search.Length > 0 && !FieldNames.Matches(item.Label, _search) // "mesh renderer" finds MeshRenderer too
                && !(item.Type.FullName ?? "").Contains(_search, StringComparison.OrdinalIgnoreCase)) continue;
            if (!byGroup.TryGetValue(item.Group, out var list)) byGroup[item.Group] = list = [];
            list.Add(item);
        }
        foreach (var (group, list) in byGroup)
        {
            list.Sort(static (a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
            _groups.Add((group, list));
        }
        // Game namespaces first (not Yeti.*), then alphabetical.
        _groups.Sort(static (a, b) =>
        {
            var ya = a.Group.StartsWith("Yeti", StringComparison.Ordinal);
            var yb = b.Group.StartsWith("Yeti", StringComparison.Ordinal);
            return ya != yb ? ya.CompareTo(yb) : string.Compare(a.Group, b.Group, StringComparison.OrdinalIgnoreCase);
        });
        if (recentCount <= 0) return;
        foreach (var name in prefs.Recent(recentKey))
        {
            foreach (var (_, list) in _groups)
            {
                var hit = list.Find(i => i.Type.FullName == name);
                if (hit == null) continue;
                _recent.Add(hit);
                break;
            }
            if (_recent.Count >= recentCount) break;
        }
    }

    private void Remember(Type type)
    {
        if (recentCount <= 0 || type.FullName == null) return;
        prefs.AddRecent(recentKey, type.FullName, Math.Max(recentCount, 1));
        _builtFor = "\0";
    }
}
