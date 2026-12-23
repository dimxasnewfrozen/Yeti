using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// The Scene Settings tab (docked with the Inspector): edits the effective <see cref="SceneSettings"/>
/// (<see cref="ActiveSceneSettings.Source"/>) with the inspector's field editors and undo. Each nullable field has a
/// checkbox that sets or clears it. With none in effect, "Create Scene Settings" adds one on a new root entity named
/// "Scene Settings" (one undo step); while a <see cref="SceneManager"/> scene is active, the entity joins that scene
/// (its <see cref="SceneMember"/>) so it is the one in effect.
/// </summary>
/// <remarks>
/// Built only on the public extension API (<see cref="IEditorPanel"/>, <see cref="EditorGui"/>,
/// <see cref="EditorContext"/>), the same way a game's own panel would be.
/// </remarks>
internal sealed class SceneSettingsPanel : IEditorPanel
{
    public const string Window = "Scene Settings";

    private readonly App _app;
    private readonly ActiveSceneSettings? _active;
    private readonly Query<SceneSettings> _all;

    public SceneSettingsPanel(App app)
    {
        _app = app;
        app.Resources.TryGet(out _active);
        _all = app.World.Query<SceneSettings>();
    }

    public string Title => Window;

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

    public void Draw(EditorContext context)
    {
        var gui = context.Gui;
        var source = Source;
        if (!source.IsAlive)
        {
            gui.LabelDim("No SceneSettings in effect: the engine uses its own gravity, clear colour, lighting and camera.");
            gui.Spacing();
            gui.BeginDisabled(context.IsNetworked);
            if (gui.Button("Create Scene Settings", -1)) Create(context);
            gui.EndDisabled();
            return;
        }

        gui.Label("On");
        gui.SameLine();
        if (gui.SmallButton(context.Label(source) + "##source")) context.State.Selected = source;
        gui.Tooltip("Click to select this entity.");
        gui.LabelDim("Tick a field to set it; the others keep the engine's value. Lighting has the rest of the look.");
        gui.Separator();
        if (gui.FieldError is { } error) gui.LabelWrapped(error);

        // Networked: settings are shared simulation state (gravity), so they are read-only here.
        var readOnly = context.IsNetworked || context.IsReadOnly(source);
        if (context.IsNetworked) gui.LabelDim("Networked: read-only.");
        gui.BeginDisabled(readOnly);
        gui.PushId(source.Id);
        var settings = source.Get<SceneSettings>();
        if (gui.Fields(ref settings, source.Id)) context.SetComponent(source, settings);
        gui.PopId();
        gui.EndDisabled();
    }

    /// <summary>
    /// Adds a root entity "Scene Settings" with an empty <see cref="SceneSettings"/> and <see cref="Graphics.SceneLook"/>:
    /// one undo step. Returns it.
    /// </summary>
    public Entity Create(EditorContext context)
    {
        var entity = _app.World.CreateEntity(new Name("Scene Settings"), new SceneSettings(), new Graphics.SceneLook());
        // Under an active managed scene, only that scene's settings count: make the new entity part of it.
        if (_app.Resources.TryGet<SceneManager>(out var manager) && manager.Active.IsValid)
            entity.Add(new SceneMember { Instance = manager.Active.Id });
        Authoring.MarkNew(entity); // part of the scene, so it is saved with it
        context.RecordCreated(entity);
        context.State.Selected = entity;
        return entity;
    }
}
