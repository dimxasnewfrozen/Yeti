using System.Runtime.CompilerServices;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// The Scene Settings tab (docked with the Inspector): edits the effective <see cref="SceneSettings"/>
/// (<see cref="ActiveSceneSettings.Source"/>) with the inspector's field editors and undo. Each nullable field has a
/// checkbox that sets or clears it. With none in effect, "Create Scene Settings" adds one on a new root entity named
/// "Scene Settings" (one undo step); while a <see cref="SceneManager"/> scene is active, the entity joins that scene
/// (its <see cref="SceneMember"/>) so it is the one in effect.
/// </summary>
internal sealed class SceneSettingsPanel
{
    public const string Window = "Scene Settings";

    private readonly App _app;
    private readonly EditorState _state;
    private readonly UndoStack _undo;
    private readonly EntityLabels _labels;
    private readonly FieldEditor _fields;
    private readonly AssetServer _assets;
    private readonly ActiveSceneSettings? _active;
    private readonly Query<SceneSettings> _all;
    private readonly ComponentInfo _info = ComponentInfo.For(typeof(SceneSettings))!;

    public SceneSettingsPanel(App app, EditorState state, UndoStack undo, EntityLabels labels)
    {
        _app = app;
        _state = state;
        _undo = undo;
        _labels = labels;
        _assets = app.Resources.Get<AssetServer>();
        _fields = new FieldEditor(_assets, app.World, labels);
        app.Resources.TryGet(out _active);
        _all = app.World.Query<SceneSettings>();
    }

    /// <summary>
    /// The entity whose settings are in effect: <see cref="ActiveSceneSettings.Source"/>, or (before the resource has
    /// caught up this frame, e.g. right after Create or an undo) the lowest-id entity carrying them.
    /// </summary>
    public Entity Source
    {
        get
        {
            var source = _active?.Source ?? default;
            if (source.IsAlive && source.Has<SceneSettings>()) return source;
            if (_active != null && _app.Resources.TryGet<SceneManager>(out var manager) && manager.Active.IsValid) return default;
            var best = default(Entity);
            foreach (var chunk in _all.Chunks)
                for (var i = 0; i < chunk.Length; i++)
                    if (!best.IsAlive || chunk.Entities[i].Id < best.Id) best = chunk.Entities[i];
            return best;
        }
    }

    public void Draw()
    {
        if (ImGui.Begin(Window)) DrawContents();
        ImGui.End();
    }

    private void DrawContents()
    {
        var source = Source;
        if (!source.IsAlive)
        {
            Ui.Dim("No SceneSettings in effect: the engine uses its own gravity, clear colour, lighting and camera.");
            ImGui.Spacing();
            ImGui.BeginDisabled(_state.NetworkRole != null);
            if (ImGui.Button("Create Scene Settings", new System.Numerics.Vector2(-1, 0))) Create();
            ImGui.EndDisabled();
            return;
        }

        ImGui.TextUnformatted("On");
        ImGui.SameLine();
        if (ImGui.SmallButton(_labels.Label(source) + "##source")) _state.Selected = source;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Entity #{source.Id}: click to select it.");
        Ui.Dim("Tick a field to set it; unticked fields leave the engine's value alone.");
        ImGui.Separator();
        if (_fields.Error is { } error) ImGui.TextWrapped(error.Replace("%", "%%"));

        // Networked (D-025 net guard): settings are shared simulation state (gravity), so they are read-only here.
        var readOnly = _state.NetworkRole != null || _state.IsReadOnly(source, _labels);
        if (_state.NetworkRole != null) Ui.Dim($"Networked {_state.NetworkRole}: read-only.");
        ImGui.BeginDisabled(readOnly);
        ImGui.PushID(source.Id);
        var box = _info.ReadShared(source);
        if (_fields.DrawStruct(_info.Struct!, box, source.Id))
        {
            var before = _info.Get!(source);
            var after = RuntimeHelpers.GetObjectValue(box)!;
            var refs = _fields.TakeAssetChanges() is { } changes ? new AssetRefs(_assets, changes) : null;
            _undo.Execute(new SetComponentCommand(source, _info, before, after, (source, _info), refs));
        }
        ImGui.PopID();
        ImGui.EndDisabled();
    }

    /// <summary>Adds a root entity "Scene Settings" with an empty <see cref="SceneSettings"/>: one undo step. Returns it.</summary>
    public Entity Create()
    {
        var entity = _app.World.CreateEntity(new Name("Scene Settings"), new SceneSettings());
        // Under an active managed scene, only that scene's settings count: make the new entity part of it.
        if (_app.Resources.TryGet<SceneManager>(out var manager) && manager.Active.IsValid)
            entity.Add(new SceneMember { Instance = manager.Active.Id });
        _undo.Execute(SubtreeCommand.Created(entity));
        _state.Selected = entity;
        return entity;
    }
}
