using ImGuiNET;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>What the editor does with material files: creating them, finding their users, and dropping them on objects in the view.</summary>
internal sealed class MaterialTools(App app, EditorState state, UndoStack undo, EntityLabels labels)
{
    private readonly AssetServer _assets = app.Resources.Get<AssetServer>();

    public Materials Materials { get; } = app.Resources.Get<Materials>();

    /// <summary>Shows a material file in the inspector.</summary>
    public void Edit(string key) => state.SelectedAsset = Authoring.RelativePath(_assets, key);

    /// <summary>A free path for a new material, named after an entity.</summary>
    public string Suggest(int entityId)
    {
        var name = "New";
        if (state.Selected is { IsAlive: true } e && e.Id == entityId) name = labels.Label(e);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
        return Free("materials/" + name.Replace(' ', '-').ToLowerInvariant());
    }

    /// <summary><paramref name="stem"/> with the material ending, numbered if there is such a file.</summary>
    public string Free(string stem)
    {
        var path = stem + Materials.Extension;
        for (var i = 2; File.Exists(Path.Combine(_assets.Root, path)); i++) path = $"{stem}-{i}{Materials.Extension}";
        return path;
    }

    /// <summary>Writes a new material file and loads it. Refuses to overwrite one.</summary>
    public bool Create(string path, in Material values, out SharedMaterial material, out string? error)
    {
        material = default;
        try
        {
            var file = EditorState.AssetFilePath(path, Materials.Extension);
            if (!file.EndsWith(Materials.Extension, StringComparison.OrdinalIgnoreCase)) file = file[..^".json".Length] + Materials.Extension;
            if (File.Exists(Path.Combine(_assets.Root, file)))
            {
                error = $"{file} already exists.";
                return false;
            }
            material = Materials.Create(file, values);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = e.Message;
            return false;
        }
        error = null;
        if (state.Ui is { } ui)
        {
            ui.AssetBrowser.MarkDirty();
            ui.Context.Status = $"Saved {Authoring.RelativePath(_assets, _assets.GetPath(material.Id))}";
        }
        return true;
    }

    // ---------------------------------------------------------------- users

    /// <summary>The objects of the open scene with a component that uses an asset, directly or in a list.</summary>
    public static List<Entity> UsersOf(World world, int asset)
    {
        var users = new List<Entity>();
        var ids = new List<int>();
        foreach (var archetype in world.Store.Archetypes)
        {
            if (archetype.Count == 0) continue;
            foreach (var type in archetype.ComponentTypes)
            {
                if (ComponentInfo.For(type.Type) is not { IsTag: false, Struct: { } fields } info || !Array.Exists(fields.Fields, static f => SceneSchema.HasReferences(f.Value))) continue;
                foreach (var handle in archetype.Entities)
                {
                    var entity = new Entity(handle);
                    ids.Clear();
                    var box = info.ReadShared(entity);
                    foreach (var field in fields.Fields)
                        if (SceneSchema.HasReferences(field.Value)) MultiEdit.CollectAssets(field.Value, field.Field.GetValue(box), ids);
                    if (ids.Contains(asset) && !users.Contains(entity)) users.Add(entity);
                }
            }
        }
        return users;
    }

    // ---------------------------------------------------------------- dropping on an object

    /// <summary>
    /// A material file dragged over the 3D view: says what a drop would change, and on release gives it to the mesh under the
    /// cursor, or to the part of the model hit. Returns whether such a drag is over the view.
    /// </summary>
    public bool UpdateDrop(in CameraView view, bool is3D, bool overViewport, Picking picking)
    {
        if (AssetBrowser.DraggedPath is not { } path || !is3D || !overViewport || !path.EndsWith(Materials.Extension, StringComparison.OrdinalIgnoreCase)) return false;
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left)) return false;
        var (origin, direction) = view.ScreenRay(ImGui.GetIO().MousePos);
        var found = picking.PickMesh(origin, direction, out var entity, out var slot);
        if (found && state.IsReadOnly(entity, labels)) found = false;
        ImGui.BeginTooltip();
        if (!found) Ui.Dim("Drop it on an object");
        else ImGui.TextUnformatted(entity.Has<ModelRenderer>() ? $"{labels.Label(entity)}, material {slot}" : labels.Label(entity));
        ImGui.EndTooltip();
        if (found && ImGui.IsMouseReleased(ImGuiMouseButton.Left)) Assign(entity, slot, path);
        return true;
    }

    /// <summary>Gives a mesh renderer, or one material of a model renderer, a material file, as one undo step.</summary>
    public bool Assign(Entity entity, int slot, string path)
    {
        SharedMaterial material;
        try
        {
            material = Materials.Load(path);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            if (state.Ui is { } ui) ui.Context.Status = $"Can't load {path}: {e.Message}";
            return false;
        }
        object before, after;
        ComponentInfo info;
        if (entity.TryGet<MeshRenderer>(out var mesh))
        {
            (info, before) = (ComponentInfo.For(typeof(MeshRenderer))!, mesh);
            after = mesh with { Material = new Material(material) };
        }
        else if (entity.TryGet<ModelRenderer>(out var model))
        {
            (info, before) = (ComponentInfo.For(typeof(ModelRenderer))!, model);
            var slots = (model.Materials ?? []).ToList(); // a new array: undo keeps the old one
            var at = slots.FindIndex(s => s.Index == slot);
            if (at >= 0) slots[at] = new MaterialSlot(slot, new Material(material));
            else slots.Add(new MaterialSlot(slot, new Material(material)));
            slots.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            after = model with { Materials = [.. slots] };
        }
        else
        {
            Materials.Release(material);
            return false;
        }
        var refs = MultiEdit.References(_assets, info.Struct!, before, after);
        Materials.Release(material); // References took one
        undo.Execute(new SetComponentCommand(entity, info, before, after, null, refs));
        state.Selected = entity;
        return true;
    }
}
