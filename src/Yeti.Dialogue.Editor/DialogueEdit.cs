namespace Yeti.Dialogue.Editor;

/// <summary>Which outgoing link of a node: its <see cref="DialogueNode.Next"/>, an option's target or a case's target.</summary>
internal enum DialoguePortKind { Next, Option, Case }

/// <summary>An outgoing link of a node, as the canvas draws it.</summary>
internal readonly record struct DialoguePort(DialoguePortKind Kind, int Index, string Label, string? Target);

/// <summary>
/// The Dialogue panel's editing commands, without UI: each changes a <see cref="DialogueAsset"/> in place (the panel
/// runs them on a copy, one undo step each) and keeps the graph consistent: deleting a node clears the links to it,
/// renaming one rewrites them.
/// </summary>
internal static class DialogueEdit
{
    /// <summary>A node's outgoing links, in drawing order: options or cases first, then Next where the kind uses it.</summary>
    public static List<DialoguePort> Ports(in DialogueNode n)
    {
        var ports = new List<DialoguePort>();
        switch (n.Kind)
        {
            case DialogueNodeKind.Choice:
                for (var i = 0; i < (n.Options?.Length ?? 0); i++)
                    ports.Add(new DialoguePort(DialoguePortKind.Option, i, $"{i + 1}. {Short(n.Options![i].Text ?? n.Options[i].Key, 20)}", n.Options[i].Target));
                ports.Add(new DialoguePort(DialoguePortKind.Next, 0, "(else)", n.Next));
                break;
            case DialogueNodeKind.Branch:
                for (var i = 0; i < (n.Cases?.Length ?? 0); i++)
                    ports.Add(new DialoguePort(DialoguePortKind.Case, i, "if " + Short(n.Cases![i].Condition, 20), n.Cases[i].Target));
                ports.Add(new DialoguePort(DialoguePortKind.Next, 0, "else", n.Next));
                break;
            case DialogueNodeKind.End:
                break;
            default:
                ports.Add(new DialoguePort(DialoguePortKind.Next, 0, "next", n.Next));
                break;
        }
        return ports;
    }

    /// <summary>The first <paramref name="max"/> characters of <paramref name="text"/> on one line, with an ellipsis if cut.</summary>
    public static string Short(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        max = Math.Max(max, 6);
        var line = text.Replace('\n', ' ');
        return line.Length <= max ? line : line[..(max - 3)] + "...";
    }

    /// <summary>An id not used by any node: <paramref name="prefix"/>, else <c>prefix_2</c>, <c>prefix_3</c>...</summary>
    public static string UniqueId(DialogueAsset asset, string prefix)
    {
        if (asset.IndexOf(prefix) < 0) return prefix;
        for (var i = 2; ; i++)
            if (asset.IndexOf(prefix + "_" + i) < 0) return prefix + "_" + i;
    }

    /// <summary>Adds a node of <paramref name="kind"/> with a fresh id (a choice starts with two options, a branch with one case); returns its id.</summary>
    public static string AddNode(DialogueAsset asset, DialogueNodeKind kind, string? id = null)
    {
        var node = new DialogueNode
        {
            Id = UniqueId(asset, string.IsNullOrEmpty(id) ? kind.ToString().ToLowerInvariant() : id),
            Kind = kind,
        };
        switch (kind)
        {
            case DialogueNodeKind.Line: node.Text = ""; break;
            case DialogueNodeKind.Choice: node.Options = [new DialogueOption { Text = "Yes" }, new DialogueOption { Text = "No" }]; break;
            case DialogueNodeKind.Branch: node.Cases = [new DialogueCase { Condition = "true" }]; break;
            case DialogueNodeKind.Event: node.Event = "event"; break;
            case DialogueNodeKind.SetVariable: node.Set = "local.x = 1"; break;
        }
        asset.Nodes = [.. asset.Nodes ?? [], node];
        if (asset.Nodes.Length == 1 && asset.Start == null) asset.Start = node.Id;
        return node.Id!;
    }

    /// <summary>Removes the node <paramref name="id"/> and clears every link to it (and the start, if it was the start).</summary>
    public static bool DeleteNode(DialogueAsset asset, string id)
    {
        var index = asset.IndexOf(id);
        if (index < 0) return false;
        asset.Nodes = [.. asset.Nodes![..index], .. asset.Nodes[(index + 1)..]];
        RewriteTargets(asset, id, null);
        return true;
    }

    /// <summary>Gives node <paramref name="oldId"/> the id <paramref name="newId"/> and rewrites every link to it. False if the new id is empty or taken.</summary>
    public static bool RenameNode(DialogueAsset asset, string oldId, string newId)
    {
        newId = newId.Trim();
        var index = asset.IndexOf(oldId);
        if (index < 0 || newId.Length == 0 || newId == oldId) return false;
        if (asset.IndexOf(newId) >= 0) return false;
        asset.Nodes![index].Id = newId;
        RewriteTargets(asset, oldId, newId);
        return true;
    }

    private static void RewriteTargets(DialogueAsset asset, string from, string? to)
    {
        if (asset.Start == from) asset.Start = to;
        var nodes = asset.Nodes ?? [];
        for (var i = 0; i < nodes.Length; i++)
        {
            ref var n = ref nodes[i];
            if (n.Next == from) n.Next = to;
            if (n.Options != null)
                for (var o = 0; o < n.Options.Length; o++)
                    if (n.Options[o].Target == from) n.Options[o].Target = to;
            if (n.Cases != null)
                for (var c = 0; c < n.Cases.Length; c++)
                    if (n.Cases[c].Target == from) n.Cases[c].Target = to;
        }
    }

    /// <summary>Points the link <paramref name="kind"/>/<paramref name="index"/> of node <paramref name="from"/> at <paramref name="to"/> (null disconnects).</summary>
    public static bool Connect(DialogueAsset asset, string from, DialoguePortKind kind, int index, string? to)
    {
        var i = asset.IndexOf(from);
        if (i < 0) return false;
        ref var n = ref asset.Nodes![i];
        switch (kind)
        {
            case DialoguePortKind.Next:
                n.Next = to;
                return true;
            case DialoguePortKind.Option when n.Options != null && (uint)index < (uint)n.Options.Length:
                n.Options[index].Target = to;
                return true;
            case DialoguePortKind.Case when n.Cases != null && (uint)index < (uint)n.Cases.Length:
                n.Cases[index].Target = to;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Changes a node's kind, keeping the fields both kinds use.</summary>
    public static bool ChangeKind(DialogueAsset asset, string id, DialogueNodeKind kind)
    {
        var i = asset.IndexOf(id);
        if (i < 0) return false;
        ref var n = ref asset.Nodes![i];
        n.Kind = kind;
        if (kind == DialogueNodeKind.Choice && n.Options is not { Length: > 0 }) n.Options = [new DialogueOption { Text = "Yes" }, new DialogueOption { Text = "No" }];
        if (kind == DialogueNodeKind.Branch && n.Cases is not { Length: > 0 }) n.Cases = [new DialogueCase { Condition = "true" }];
        return true;
    }

    /// <summary>Changes node <paramref name="id"/> through <paramref name="change"/> (a field edit).</summary>
    public static bool SetNode(DialogueAsset asset, string id, RefAction<DialogueNode> change)
    {
        var i = asset.IndexOf(id);
        if (i < 0) return false;
        change(ref asset.Nodes![i]);
        return true;
    }

    /// <summary>An edit made to a value in place.</summary>
    public delegate void RefAction<T>(ref T value);

    /// <summary>Adds an option to a choice node; returns its index (-1 if the node isn't a choice).</summary>
    public static int AddOption(DialogueAsset asset, string id, string text = "Option")
    {
        var i = asset.IndexOf(id);
        if (i < 0 || asset.Nodes![i].Kind != DialogueNodeKind.Choice) return -1;
        ref var n = ref asset.Nodes[i];
        n.Options = [.. n.Options ?? [], new DialogueOption { Text = text }];
        return n.Options.Length - 1;
    }

    /// <summary>Removes option <paramref name="index"/>.</summary>
    public static bool RemoveOption(DialogueAsset asset, string id, int index)
    {
        var i = asset.IndexOf(id);
        if (i < 0) return false;
        ref var n = ref asset.Nodes![i];
        if (n.Options == null || (uint)index >= (uint)n.Options.Length) return false;
        n.Options = [.. n.Options[..index], .. n.Options[(index + 1)..]];
        return true;
    }

    /// <summary>Moves option <paramref name="index"/> by <paramref name="delta"/> places; false at the ends.</summary>
    public static bool MoveOption(DialogueAsset asset, string id, int index, int delta)
    {
        var i = asset.IndexOf(id);
        if (i < 0) return false;
        var options = asset.Nodes![i].Options;
        var to = index + delta;
        if (options == null || (uint)index >= (uint)options.Length || (uint)to >= (uint)options.Length) return false;
        (options[index], options[to]) = (options[to], options[index]);
        return true;
    }

    /// <summary>Adds a case to a branch node; returns its index (-1 if the node isn't a branch).</summary>
    public static int AddCase(DialogueAsset asset, string id, string condition = "true")
    {
        var i = asset.IndexOf(id);
        if (i < 0 || asset.Nodes![i].Kind != DialogueNodeKind.Branch) return -1;
        ref var n = ref asset.Nodes[i];
        n.Cases = [.. n.Cases ?? [], new DialogueCase { Condition = condition }];
        return n.Cases.Length - 1;
    }

    /// <summary>Removes case <paramref name="index"/>.</summary>
    public static bool RemoveCase(DialogueAsset asset, string id, int index)
    {
        var i = asset.IndexOf(id);
        if (i < 0) return false;
        ref var n = ref asset.Nodes![i];
        if (n.Cases == null || (uint)index >= (uint)n.Cases.Length) return false;
        n.Cases = [.. n.Cases[..index], .. n.Cases[(index + 1)..]];
        return true;
    }

    /// <summary>Adds an event parameter (an expression).</summary>
    public static int AddParameter(DialogueAsset asset, string id, string expression = "0")
    {
        var i = asset.IndexOf(id);
        if (i < 0) return -1;
        ref var n = ref asset.Nodes![i];
        n.Parameters = [.. n.Parameters ?? [], expression];
        return n.Parameters.Length - 1;
    }

    /// <summary>Removes event parameter <paramref name="index"/>.</summary>
    public static bool RemoveParameter(DialogueAsset asset, string id, int index)
    {
        var i = asset.IndexOf(id);
        if (i < 0) return false;
        ref var n = ref asset.Nodes![i];
        if (n.Parameters == null || (uint)index >= (uint)n.Parameters.Length) return false;
        n.Parameters = [.. n.Parameters[..index], .. n.Parameters[(index + 1)..]];
        return true;
    }

    /// <summary>
    /// Switches a line's (or a choice option's) text between written text and a localization key. Turning keys on
    /// fills an empty key with <paramref name="suggestedKey"/>; turning them off clears the key (the text stays as the
    /// fallback). <paramref name="option"/> -1 means the node's own text.
    /// </summary>
    public static bool SetUseKey(DialogueAsset asset, string id, int option, bool useKey, string suggestedKey)
    {
        var i = asset.IndexOf(id);
        if (i < 0) return false;
        ref var n = ref asset.Nodes![i];
        if (option < 0)
        {
            n.Key = useKey ? (string.IsNullOrEmpty(n.Key) ? suggestedKey : n.Key) : null;
            return true;
        }
        if (n.Options == null || (uint)option >= (uint)n.Options.Length) return false;
        ref var o = ref n.Options[option];
        o.Key = useKey ? (string.IsNullOrEmpty(o.Key) ? suggestedKey : o.Key) : null;
        return true;
    }

    /// <summary>The key <see cref="SetUseKey"/> suggests: <c>&lt;asset name&gt;.&lt;node&gt;</c>, plus <c>.&lt;option&gt;</c>.</summary>
    public static string SuggestKey(string assetPath, string nodeId, int option = -1)
    {
        var name = Path.GetFileName(assetPath);
        if (name.EndsWith(DialogueAsset.Suffix, StringComparison.OrdinalIgnoreCase)) name = name[..^DialogueAsset.Suffix.Length];
        return option < 0 ? $"{name}.{nodeId}" : $"{name}.{nodeId}.{option + 1}";
    }

    /// <summary>Declares a variable with a unique name; returns its index.</summary>
    public static int AddVariable(DialogueAsset asset, string name, DialogueVariableScope scope, string? defaultValue = null)
    {
        var vars = asset.Variables ?? [];
        var unique = name;
        for (var i = 2; vars.Any(v => v.Name == unique); i++) unique = name + i;
        asset.Variables = [.. vars, new DialogueVariable { Name = unique, Scope = scope, Default = defaultValue }];
        return asset.Variables.Length - 1;
    }

    /// <summary>Removes variable declaration <paramref name="index"/> (expressions using it are reported by validation).</summary>
    public static bool RemoveVariable(DialogueAsset asset, int index)
    {
        var vars = asset.Variables;
        if (vars == null || (uint)index >= (uint)vars.Length) return false;
        asset.Variables = [.. vars[..index], .. vars[(index + 1)..]];
        return true;
    }

    /// <summary>Changes variable declaration <paramref name="index"/>.</summary>
    public static bool SetVariable(DialogueAsset asset, int index, DialogueVariable value)
    {
        var vars = asset.Variables;
        if (vars == null || (uint)index >= (uint)vars.Length) return false;
        vars[index] = value;
        return true;
    }
}
