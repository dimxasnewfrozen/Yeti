using System.Text;
using System.Text.Json;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// Carries the selection and the undo/redo history across Rebuild &amp; Reload, which restarts the editor
/// process. Entities are written as their stable <see cref="Authored.Id"/>s, which the session snapshot keeps; component
/// values go into a small scene (one entity per value, <see cref="SceneSaveOptions.Session"/>), so they are written the
/// way scenes write them.
/// </summary>
/// <remarks>
/// <para>Carried: component edits (inspector, gizmos, align), adds and removes of components and tags, and reparenting,
/// also inside a composite step.</para>
/// <para>Not carried, and everything older than it (or, for redo, everything after it): creating, deleting, pasting
/// and duplicating entities (their snapshots hold live handles), Make Local, script edits, edits that changed asset
/// references, values holding entity references, and edits of entities without an authored id (runtime entities,
/// linked content). The selection keeps its authored entities.</para>
/// </remarks>
internal static class UndoHistoryFile
{
    private const int Version = 1;

    /// <summary>How much of the history <see cref="Save"/> wrote.</summary>
    internal readonly record struct Result(int Undo, int Redo, int DroppedUndo, int DroppedRedo, int Selected);

    /// <summary>
    /// Writes the selection and the newest carriable part of the history to <paramref name="path"/>. Call after the
    /// world's authored ids are final (the session save assigns missing ones).
    /// </summary>
    /// <remarks><paramref name="sessionId"/> is the id of the session world written with it (<see cref="EditorState.SaveSession"/>);
    /// <see cref="Restore"/> refuses the file for any other world.</remarks>
    public static Result Save(EditorState state, World world, Scenes.Scenes scenes, string path, string sessionId)
    {
        var writer = new Writer(state.Undo, Authoring.ById(world));
        var data = new HistoryData { Session = sessionId };

        foreach (var e in state.Selection)
            if (writer.TryId(e, out var id)) data.Selection.Add(id);
        if (writer.TryId(state.Selected, out var active)) data.Active = active;

        // Undo: the newest commands, back to the first one that can't be carried.
        var done = state.Undo.Done;
        var kept = new List<CommandData>();
        for (var i = done.Count - 1; i >= 0 && writer.Encode(done[i]) is { } c; i--) kept.Add(c);
        kept.Reverse();
        data.Done = kept;
        // Redo: from the next one to redo (the last), back to the first that can't be carried.
        var undone = state.Undo.Undone;
        var redo = new List<CommandData>();
        for (var i = undone.Count - 1; i >= 0 && writer.Encode(undone[i]) is { } c; i--) redo.Add(c);
        redo.Reverse();
        data.Undone = redo;

        using (var stream = new MemoryStream())
        {
            scenes.Save(writer.Values, stream, SceneSaveOptions.Session);
            data.Values = Encoding.UTF8.GetString(stream.ToArray());
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(data));
        return new Result(data.Done.Count, data.Undone.Count, done.Count - data.Done.Count, undone.Count - data.Undone.Count, data.Selection.Count);
    }

    /// <summary>
    /// Reads what <see cref="Save"/> wrote into the editor after the session's world came back: the selection, then the
    /// history (replacing it), without changing the world. Commands whose entities are gone are dropped with everything
    /// older (or, for redo, newer). Returns how much came back.
    /// </summary>
    /// <remarks><paramref name="sessionId"/> is the id of the session world that came back; the file must have been written with it.</remarks>
    /// <exception cref="InvalidDataException">The file isn't a history this editor wrote, or was written for another
    /// session world.</exception>
    public static Result Restore(EditorState state, World world, Scenes.Scenes scenes, string path, string? sessionId)
    {
        HistoryData data;
        try { data = JsonSerializer.Deserialize<HistoryData>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty"); }
        catch (JsonException e) { throw new InvalidDataException($"{path} isn't an undo history: {e.Message}", e); }
        if (data.Version != Version) throw new InvalidDataException($"{path} has undo history version {data.Version}; this editor reads {Version}.");
        if (string.IsNullOrEmpty(sessionId) || data.Session != sessionId)
            throw new InvalidDataException($"{path} was written with another session world than the one restored; its entity ids may not match.");
        data.Selection ??= [];
        data.Done ??= [];
        data.Undone ??= [];

        var reader = new Reader(Authoring.ById(world));
        state.Selected = default;
        foreach (var id in data.Selection)
            if (reader.Entities.TryGetValue(id, out var e)) state.AddToSelection(e);
        if (reader.Entities.TryGetValue(data.Active, out var active) && state.IsSelected(active)) state.AddToSelection(active);

        var values = new World();
        Scene? scene = null;
        try
        {
            if (!string.IsNullOrEmpty(data.Values))
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data.Values));
                scene = scenes.Load(stream, "undo history");
                scenes.SpawnAll(scene, values, new Entity[scene.RootCount], default, SpawnOptions.None);
                foreach (var chunk in values.Query<Authored>().Chunks)
                    for (var i = 0; i < chunk.Length; i++)
                        reader.Values[chunk.Span1[i].Id] = chunk.Entities[i];
            }

            var done = new List<EditorCommand>();
            for (var i = data.Done.Count - 1; i >= 0 && reader.Decode(data.Done[i]) is { } c; i--) done.Add(c);
            done.Reverse();
            var undone = new List<EditorCommand>();
            for (var i = data.Undone.Count - 1; i >= 0 && reader.Decode(data.Undone[i]) is { } c; i--) undone.Add(c);
            undone.Reverse();
            state.Undo.Load(done, undone);
            return new Result(done.Count, undone.Count, data.Done.Count - done.Count, data.Undone.Count - undone.Count, state.Selection.Count);
        }
        finally
        {
            if (scene != null) scenes.Unload(scene);
        }
    }

    // ------------------------------------------------------------------ data

    /// <summary>The file's contents. Component values are entities of an embedded scene (<c>Values</c>), named by index.</summary>
    internal sealed class HistoryData
    {
        public int Version { get; set; } = UndoHistoryFile.Version;
        /// <summary>The session world this history belongs to (see <see cref="EditorState.SessionId"/>).</summary>
        public string? Session { get; set; }
        public List<int> Selection { get; set; } = [];
        public int Active { get; set; }
        public List<CommandData> Done { get; set; } = [];
        public List<CommandData> Undone { get; set; } = [];

        /// <summary>A session scene with one entity per stored value; its <see cref="Authored.Id"/> is the value's slot.</summary>
        public string? Values { get; set; }
    }

    /// <summary>One command; which fields are used depends on <c>Kind</c>.</summary>
    internal sealed class CommandData
    {
        public string Kind { get; set; } = "";
        /// <summary>The component's scene name (<see cref="ComponentMeta.Name"/>).</summary>
        public string? Component { get; set; }
        public int Entity { get; set; }
        public int OldParent { get; set; }
        public int NewParent { get; set; }
        /// <summary>Value slots; 0 for none.</summary>
        public int Before { get; set; }
        public int After { get; set; }
        public List<ItemData>? Items { get; set; }
        public List<CommandData>? Children { get; set; }
    }

    /// <summary>One entity's values in a command that changed several.</summary>
    internal sealed class ItemData
    {
        public int Entity { get; set; }
        public int Before { get; set; }
        public int After { get; set; }
    }

    // ------------------------------------------------------------------ encode

    /// <summary>Turns the undo stack into <see cref="HistoryData"/>.</summary>
    private sealed class Writer(UndoStack undo, Dictionary<int, Entity> byId)
    {
        private readonly Dictionary<Entity, int> _ids = Invert(byId);

        /// <summary>The scratch world holding one entity per value.</summary>
        public readonly World Values = new();
        private int _slots;

        private static Dictionary<Entity, int> Invert(Dictionary<int, Entity> byId)
        {
            var ids = new Dictionary<Entity, int>(byId.Count);
            foreach (var (id, e) in byId) ids[e] = id;
            return ids;
        }

        /// <summary>The authored id of the entity a command names (followed through the history), if it has a unique one.</summary>
        public bool TryId(Entity e, out int id)
        {
            id = 0;
            var now = undo.Resolve(e);
            return now.IsAlive && _ids.TryGetValue(now, out id);
        }

        /// <summary>A parent: 0 for none (a root's parent is the null entity, id 0), or its authored id.</summary>
        private bool TryParent(Entity e, out int id)
        {
            id = 0;
            return e.Id == 0 || TryId(e, out id);
        }

        /// <summary>Components whose values can be written: saved, editable, not entity references (they'd point nowhere).</summary>
        private static bool Storable(ComponentInfo info) =>
            !info.IsTag && !info.ReadOnly && info.Type != typeof(Authored) && !EntityFields.Has(info.Type);

        private int Slot(ComponentInfo info, object value)
        {
            var e = Values.CreateEntity(new Authored { Id = ++_slots });
            info.Add!(e, info.Copy(value));
            return _slots;
        }

        public CommandData? Encode(EditorCommand command)
        {
            switch (command)
            {
                case SetComponentCommand set when !set.HasAssets && Storable(set.Info) && TryId(set.Entity, out var id):
                    return new CommandData { Kind = "set", Component = set.Info.Meta.Name, Entity = id, Before = Slot(set.Info, set.Before), After = Slot(set.Info, set.After) };

                case MultiSetCommand multi when Storable(multi.Info):
                {
                    var items = new List<ItemData>();
                    foreach (var (e, before, after) in multi.Items)
                    {
                        if (!TryId(e, out var itemId)) return null;
                        items.Add(new ItemData { Entity = itemId, Before = Slot(multi.Info, before), After = Slot(multi.Info, after) });
                    }
                    return new CommandData { Kind = "multi", Component = multi.Info.Meta.Name, Items = items };
                }

                case AddComponentCommand add when (add.Info.IsTag || Storable(add.Info)) && TryId(add.Entity, out var id):
                    return new CommandData
                    {
                        Kind = "add", Component = add.Info.Meta.Name, Entity = id,
                        After = add.Info.IsTag || add.Value == null ? 0 : Slot(add.Info, add.Value),
                    };

                case RemoveComponentCommand remove when (remove.Info.IsTag || Storable(remove.Info)) && TryId(remove.Entity, out var id):
                    return new CommandData
                    {
                        Kind = "remove", Component = remove.Info.Meta.Name, Entity = id,
                        Before = remove.Info.IsTag || remove.Value == null ? 0 : Slot(remove.Info, remove.Value),
                    };

                case ReparentCommand re when TryId(re.Entity, out var id) && TryParent(re.OldParent, out var oldParent) && TryParent(re.NewParent, out var newParent)
                                             && (re.Transform == null || Storable(re.Transform)):
                    return new CommandData
                    {
                        Kind = "reparent", Component = re.Transform?.Meta.Name, Entity = id, OldParent = oldParent, NewParent = newParent,
                        Before = re.Transform != null && re.OldLocal != null ? Slot(re.Transform, re.OldLocal) : 0,
                        After = re.Transform != null && re.NewLocal != null ? Slot(re.Transform, re.NewLocal) : 0,
                    };

                case CompositeCommand composite:
                {
                    var children = new List<CommandData>(composite.Count);
                    foreach (var child in composite.Commands)
                    {
                        if (Encode(child) is not { } c) return null;
                        children.Add(c);
                    }
                    return new CommandData { Kind = "composite", Children = children };
                }

                default:
                    return null;
            }
        }
    }

    // ------------------------------------------------------------------ decode

    /// <summary>Rebuilds commands from <see cref="HistoryData"/>; one whose entities are gone is dropped.</summary>
    private sealed class Reader(Dictionary<int, Entity> entities)
    {
        public readonly Dictionary<int, Entity> Entities = entities;
        public readonly Dictionary<int, Entity> Values = new();

        private bool TryEntity(int id, out Entity e) => Entities.TryGetValue(id, out e) && e.IsAlive;

        private bool TryParent(int id, out Entity e)
        {
            e = default;
            return id == 0 || TryEntity(id, out e);
        }

        private static ComponentInfo? Info(string? name) =>
            name != null && SceneSchema.Find(name) is { } meta ? ComponentInfo.For(meta.Type) : null;

        private bool TryValue(ComponentInfo info, int slot, out object value)
        {
            value = null!;
            if (!Values.TryGetValue(slot, out var e) || !info.Has(e)) return false;
            value = info.Get!(e);
            return true;
        }

        public EditorCommand? Decode(CommandData c)
        {
            switch (c.Kind)
            {
                case "set" when Info(c.Component) is { } info && TryEntity(c.Entity, out var e)
                                && TryValue(info, c.Before, out var before) && TryValue(info, c.After, out var after):
                    return new SetComponentCommand(e, info, before, after, mergeKey: null);

                case "multi" when Info(c.Component) is { } info && c.Items != null:
                {
                    var items = new List<(Entity, object, object)>();
                    foreach (var item in c.Items)
                    {
                        if (!TryEntity(item.Entity, out var e) || !TryValue(info, item.Before, out var before) || !TryValue(info, item.After, out var after))
                            return null;
                        items.Add((e, before, after));
                    }
                    return new MultiSetCommand(info, items, mergeKey: null);
                }

                case "add" when Info(c.Component) is { } info && TryEntity(c.Entity, out var e):
                {
                    object? value = null;
                    if (c.After != 0 && !TryValue(info, c.After, out value!)) return null;
                    return new AddComponentCommand(e, info, value);
                }

                case "remove" when Info(c.Component) is { } info && TryEntity(c.Entity, out var e):
                {
                    object? value = null;
                    if (c.Before != 0 && !TryValue(info, c.Before, out value!)) return null;
                    return new RemoveComponentCommand(e, info) { Value = value };
                }

                case "reparent" when TryEntity(c.Entity, out var e) && TryParent(c.OldParent, out var oldParent) && TryParent(c.NewParent, out var newParent):
                {
                    var info = Info(c.Component);
                    if (c.Component != null && info == null) return null;
                    object? oldLocal = null, newLocal = null;
                    if (info != null && c.Before != 0 && !TryValue(info, c.Before, out oldLocal!)) return null;
                    if (info != null && c.After != 0 && !TryValue(info, c.After, out newLocal!)) return null;
                    return new ReparentCommand(e, oldParent, newParent, info, oldLocal, newLocal);
                }

                case "composite" when c.Children != null:
                {
                    var children = new List<EditorCommand>(c.Children.Count);
                    foreach (var child in c.Children)
                    {
                        if (Decode(child) is not { } decoded) return null;
                        children.Add(decoded);
                    }
                    return new CompositeCommand(children);
                }

                default:
                    return null;
            }
        }
    }
}
