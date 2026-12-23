using System.Numerics;
using System.Runtime.CompilerServices;
using Yeti.Assets;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>A window a game adds to the editor (<see cref="EditorExtensions.AddPanel"/>).</summary>
public interface IEditorPanel
{
    /// <summary>The window's title, unique among editor windows. Also its name in the toolbar's Window menu.</summary>
    string Title { get; }

    /// <summary>
    /// Draws the window's contents with <see cref="EditorContext.Gui"/>. Called every frame in edit mode while the window
    /// is open and not collapsed; the editor begins and ends the window around it.
    /// </summary>
    void Draw(EditorContext context);
}

/// <summary>
/// Viewport drawing a game adds to the editor (<see cref="EditorExtensions.AddGizmo"/>): markers, bounds, paths,
/// handles. Drawn in the edit view, over the scene and under the editor's windows.
/// </summary>
public interface IEditorGizmo
{
    /// <summary>
    /// Draws with <see cref="EditorContext.Gui"/>'s <c>Draw*</c> methods, mapping world positions through
    /// <see cref="EditorContext.Viewport"/>. Called every frame in the edit view, after the selection outlines.
    /// </summary>
    void Draw(EditorContext context);
}

/// <summary>
/// Draws a component in the inspector instead of its default field list (<see cref="EditorExtensions.AddInspector{T}"/>).
/// Return true after changing <paramref name="value"/>; the editor writes it to the entity as one undoable edit
/// (consecutive edits of the same component merge while a widget is held).
/// </summary>
/// <typeparam name="T">The component type.</typeparam>
/// <param name="context">The editor; draw with <see cref="EditorContext.Gui"/>.</param>
/// <param name="entity">The inspected entity.</param>
/// <param name="value">The component's current value.</param>
public delegate bool ComponentDrawer<T>(EditorContext context, Entity entity, ref T value) where T : struct, IComponent;

/// <summary>
/// Draws one field of type <typeparamref name="T"/> wherever the inspector (or <see cref="EditorGui.Fields{T}"/>) meets
/// it, in any component or nested struct (<see cref="EditorExtensions.AddFieldDrawer{T}"/>). Return true after changing
/// <paramref name="value"/>.
/// </summary>
/// <typeparam name="T">The field type.</typeparam>
/// <param name="gui">The widgets to draw with.</param>
/// <param name="label">The field's name, to use as the widget label.</param>
/// <param name="value">The field's current value.</param>
public delegate bool FieldDrawer<T>(EditorGui gui, string label, ref T value);

/// <summary>Where a panel docks in the editor's default layout.</summary>
public enum EditorDock
{
    /// <summary>A tab next to the Inspector (right).</summary>
    Right,
    /// <summary>A tab next to the Hierarchy (left).</summary>
    Left,
    /// <summary>A tab next to the Assets browser (along the bottom).</summary>
    Bottom,
    /// <summary>A floating window.</summary>
    Floating,
}

/// <summary>
/// Editor extension points, a resource added by <see cref="EditorPlugin"/>: games add their own panels, inspector
/// drawers, menu items, toolbar buttons, viewport gizmos and per-frame editor hooks. Register while building or at
/// startup (add <see cref="EditorPlugin"/> first; like the editor itself, only in Debug builds).
/// </summary>
/// <remarks>
/// Everything here uses Yeti types only (<see cref="EditorGui"/>, <see cref="EditorContext"/>), so the same extensions
/// work in any editor host. Extensions run on the main thread inside the editor's UI frame.
/// <example>
/// <code>
/// #if DEBUG
/// var editor = app.Resources.Get&lt;Yeti.Editor.EditorExtensions&gt;();
/// editor.AddPanel(new WavesPanel());
/// editor.AddMenuItem("Tools/Respawn all", ctx => RespawnAll(ctx.App));
/// editor.AddInspector&lt;Health&gt;((EditorContext ctx, Entity e, ref Health h) => ctx.Gui.IntField("HP", ref h.Value));
/// #endif
/// </code>
/// </example>
/// </remarks>
public sealed class EditorExtensions
{
    internal readonly List<PanelEntry> Panels = [];
    internal readonly List<IEditorGizmo> Gizmos = [];
    internal readonly List<MenuEntry> MenuItems = [];
    internal readonly List<ToolbarEntry> ToolbarButtons = [];
    internal readonly List<Action<EditorContext>> Updates = [];
    internal readonly Dictionary<Type, IComponentDrawer> Inspectors = new();
    internal readonly Dictionary<Type, IFieldDrawer> FieldDrawers = new();
    internal readonly ObjectIcons EntityIcons = new();

    /// <summary>What applies while a nullable field isn't set (the engine's or game's own value), shown greyed out in its place and used when it is switched on.</summary>
    internal readonly Dictionary<System.Reflection.FieldInfo, Func<object?>> InEffect = new();

    /// <summary>Turns such a value into a useful start when the field is switched on: fog that is off starts on. It gets null when nothing is in effect.</summary>
    internal readonly Dictionary<System.Reflection.FieldInfo, Func<object?, object?>> StartValues = new();

    /// <summary>What the editor does with material files; null without 3D rendering.</summary>
    internal MaterialTools? MaterialTools { get; set; }

    /// <summary>Creates, imports and opens script files; null without the game's source code (the in-game editor). Set by YetiEditor.</summary>
    internal IScriptFiles? ScriptFiles { get; set; }

    /// <summary>Imports files from outside the project; set by the editor's UI.</summary>
    internal AssetImporter? Importer { get; set; }

    /// <summary>The package a component type needs that the project doesn't have; null for a component that works. Set by YetiEditor.</summary>
    internal Func<Type, PackageNeed?>? NeededPackage { get; set; }

    internal EditorExtensions() { }

    /// <summary>
    /// Adds a window. It docks at <paramref name="dock"/> in the default layout (or, with a saved layout that doesn't
    /// know it, the first time it shows), has a close button, and is listed in the toolbar's Window menu.
    /// </summary>
    public void AddPanel(IEditorPanel panel, EditorDock dock = EditorDock.Right, bool open = true)
    {
        ArgumentNullException.ThrowIfNull(panel);
        foreach (var p in Panels)
            if (p.Panel.Title == panel.Title) throw new ArgumentException($"An editor panel titled '{panel.Title}' already exists.", nameof(panel));
        Panels.Add(new PanelEntry(panel, dock) { Open = open });
    }

    /// <summary>Adds viewport drawing for the edit view.</summary>
    public void AddGizmo(IEditorGizmo gizmo) => Gizmos.Add(gizmo ?? throw new ArgumentNullException(nameof(gizmo)));

    /// <summary>
    /// Adds a menu item to the toolbar. <paramref name="path"/> is the menu, any submenus and the item, separated by
    /// <c>/</c> ("Tools/Bake/Lighting"); a top-level menu is created the first time it is named,
    /// and items under Edit, View or Window (and File, where the editor has one) join the editor's own menu. A
    /// <paramref name="shortcut"/> also runs the item from the keyboard in edit mode (and is shown next to it).
    /// <paramref name="enabled"/>, if given, greys the item out while it returns false. <paramref name="tooltip"/> says what it does.
    /// </summary>
    public void AddMenuItem(string path, Action<EditorContext> onClick, EditorShortcut shortcut = default, Func<EditorContext, bool>? enabled = null, string? tooltip = null)
    {
        ArgumentNullException.ThrowIfNull(onClick);
        var parts = (path ?? throw new ArgumentNullException(nameof(path))).Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) throw new ArgumentException("A menu item path needs a menu and an item: \"Menu/Item\".", nameof(path));
        MenuItems.Add(new MenuEntry(parts, onClick, shortcut, shortcut.ToString(), enabled) { Tooltip = tooltip });
    }

    internal readonly List<CreateEntry> CreateItems = [];

    /// <summary>Adds the packages a starting point needs; null when the host can't (the in-game editor). Set by YetiEditor.</summary>
    internal ICreateHost? CreateHost { get; set; }

    /// <summary>Gives the models of a scatter set shapes to bump into; null without 3D physics. Set by YetiEditor.</summary>
    internal Action<EditorContext, Entity>? MakeScatterSolid { get; set; }

    /// <summary>
    /// Adds a starting point to the Create menu and the Hierarchy's + button: a ready object to build on, such as your game's own
    /// enemy.
    /// </summary>
    /// <param name="name">Its name in the menu; <c>"Enemies/Archer"</c> makes a submenu.</param>
    /// <param name="create">
    /// Makes it at a point (the surface in the middle of the view) and returns its root, which the editor marks as part of the
    /// scene, records as one undo step and selects. Other edits it makes through the context join that step.
    /// </param>
    /// <param name="tooltip">What it is for.</param>
    /// <exception cref="ArgumentException">There is one with this name.</exception>
    public void AddCreateItem(string name, Func<EditorContext, Vector3, Entity> create, string? tooltip = null)
    {
        ArgumentNullException.ThrowIfNull(create);
        AddCreateItem(name, create, tooltip, null);
    }

    internal void AddCreateItem(string name, Func<EditorContext, Vector3, Entity> create, string? tooltip, Func<bool, string[]>? packages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (CreateItems.Exists(c => c.Name == name)) throw new ArgumentException($"There is a starting point called '{name}' already.", nameof(name));
        var entry = new CreateEntry(name, create, tooltip, packages);
        CreateItems.Add(entry);
        AddMenuItem("Create/" + name, context => context.State.Ui?.Create(entry), default, static context => !context.IsNetworked, tooltip);
    }

    /// <summary>A starting point (<see cref="AddCreateItem(string, Func{EditorContext, Vector3, Entity}, string?)"/>).</summary>
    /// <param name="Name">Its name in the menu.</param>
    /// <param name="Create">Makes it at a point.</param>
    /// <param name="Tooltip">What it is for.</param>
    /// <param name="Packages">The ids of the packages it needs, in a 3D view or a 2D one.</param>
    internal sealed record CreateEntry(string Name, Func<EditorContext, Vector3, Entity> Create, string? Tooltip, Func<bool, string[]>? Packages);

    /// <summary>
    /// Adds a toolbar button, left of the scene's. In a window too narrow for the whole toolbar it is an item of the folded menu.
    /// <paramref name="isOn"/>, if given, shows it pressed while it
    /// returns true (a toggle).
    /// </summary>
    public void AddToolbarButton(string label, Action<EditorContext> onClick, string? tooltip = null, Func<EditorContext, bool>? isOn = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(onClick);
        ToolbarButtons.Add(new ToolbarEntry(label, onClick, tooltip, isOn));
    }

    /// <summary>
    /// Runs <paramref name="update"/> every frame inside the editor's UI frame, in edit mode and in the game view, after
    /// the edit-mode key and before the panels draw. For tools that watch the game or drive the editor (see
    /// <see cref="EditorContext.State"/>).
    /// </summary>
    public void AddUpdate(Action<EditorContext> update) => Updates.Add(update ?? throw new ArgumentNullException(nameof(update)));

    /// <summary>
    /// Runs <paramref name="save"/> whenever the scene is saved (Ctrl+S), before its file is written: for a tool that edits files
    /// of its own, so that one key saves everything. Call <see cref="EditorContext.MarkUnsaved"/> when it has something to save.
    /// </summary>
    public void AddSaveHook(Action<EditorContext> save) => SaveHooks.Add(save ?? throw new ArgumentNullException(nameof(save)));

    internal readonly List<Action<EditorContext>> SaveHooks = [];

    /// <summary>
    /// Draws components of type <typeparamref name="T"/> in the inspector with <paramref name="drawer"/> instead of their
    /// field list (under the same collapsible header). Replaces an earlier drawer for the type. Components the inspector
    /// shows read-only (<c>[Transient]</c>, or with fields scenes can't store) stay read-only.
    /// </summary>
    public void AddInspector<T>(ComponentDrawer<T> drawer) where T : struct, IComponent =>
        Inspectors[typeof(T)] = new ComponentDrawerBox<T>(drawer ?? throw new ArgumentNullException(nameof(drawer)));

    /// <summary>Draws every field of type <typeparamref name="T"/> with <paramref name="drawer"/>. Replaces an earlier drawer for the type.</summary>
    public void AddFieldDrawer<T>(FieldDrawer<T> drawer) =>
        FieldDrawers[typeof(T)] = new FieldDrawerBox<T>(drawer ?? throw new ArgumentNullException(nameof(drawer)));

    /// <summary>
    /// Shows <paramref name="icon"/> in the hierarchy and the inspector for entities with a <typeparamref name="T"/>, and on
    /// that component's section. It wins over the built-in icons (lights, cameras, terrain, ...) and over those added
    /// earlier, so add the most telling kind last.
    /// </summary>
    /// <param name="icon">One Font Awesome 6 Free Solid character, such as <c>"\uf091"</c> (a trophy).</param>
    public void AddEntityIcon<T>(string icon) where T : struct, IComponent
    {
        ArgumentException.ThrowIfNullOrEmpty(icon);
        if (icon.Length != 1 || icon[0] < UiScaling.IconMin || icon[0] > UiScaling.IconMax)
            throw new ArgumentException("An icon is one Font Awesome 6 Free Solid character (U+E005 to U+F8FF).", nameof(icon));
        EntityIcons.Add(typeof(T), icon);
    }

    /// <summary>
    /// A toolbar button that shows an icon, with <paramref name="name"/> for the menu a narrow window folds it into and
    /// <paramref name="tooltip"/> saying what it does (YetiEditor's own buttons).
    /// </summary>
    internal void AddToolbarIcon(string icon, string name, Action<EditorContext> onClick, string tooltip, Func<EditorContext, bool>? isOn = null) =>
        ToolbarButtons.Add(new ToolbarEntry(icon + "##" + name, onClick, tooltip, isOn) { Name = name });

    /// <summary>A registered panel, where it docks and whether it is open.</summary>
    internal sealed class PanelEntry(IEditorPanel panel, EditorDock dock)
    {
        public readonly IEditorPanel Panel = panel;
        public readonly EditorDock Dock = dock;
        public bool Open;

        /// <summary>A settings panel of the editor's own beside the inspector: its fields are laid out like the inspector's.</summary>
        public readonly bool LeftLabels = dock == EditorDock.Right && panel.GetType().Assembly == typeof(EditorExtensions).Assembly;
    }

    /// <summary>A registered menu item.</summary>
    internal sealed record MenuEntry(string[] Path, Action<EditorContext> OnClick, EditorShortcut Shortcut, string ShortcutText, Func<EditorContext, bool>? Enabled)
    {
        /// <summary>What the item does.</summary>
        public string? Tooltip { get; init; }
    }

    /// <summary>A registered toolbar button.</summary>
    internal sealed record ToolbarEntry(string Label, Action<EditorContext> OnClick, string? Tooltip, Func<EditorContext, bool>? IsOn)
    {
        /// <summary>The button's text in a menu.</summary>
        public string Name { get; init; } = Label;
    }

    /// <summary>A component drawer without its type argument, over a boxed component.</summary>
    internal interface IComponentDrawer
    {
        /// <summary>Draws the boxed component; on true the box holds the edited value.</summary>
        bool Draw(EditorContext context, Entity entity, object box);
    }

    /// <summary>A field drawer without its type argument, over a boxed value.</summary>
    internal interface IFieldDrawer
    {
        bool Draw(EditorGui gui, string label, ref object? value);
    }

    /// <summary>Calls a typed component drawer and writes the changed value back into the box.</summary>
    private sealed class ComponentDrawerBox<T>(ComponentDrawer<T> drawer) : IComponentDrawer where T : struct, IComponent
    {
        public bool Draw(EditorContext context, Entity entity, object box)
        {
            var value = Unsafe.Unbox<T>(box);
            if (!drawer(context, entity, ref value)) return false;
            Unsafe.Unbox<T>(box) = value;
            return true;
        }
    }

    /// <summary>Calls a typed field drawer with an unboxed value.</summary>
    private sealed class FieldDrawerBox<T>(FieldDrawer<T> drawer) : IFieldDrawer
    {
        public bool Draw(EditorGui gui, string label, ref object? value)
        {
            var v = value is T t ? t : default!;
            if (!drawer(gui, label, ref v)) return false;
            value = v;
            return true;
        }
    }
}

/// <summary>
/// What editor extensions work with: the app, the editor's state and options, the widgets, the viewport, and undoable
/// edits. One per editor, handed to every extension call.
/// </summary>
public sealed class EditorContext
{
    private readonly UndoStack _undo;
    private readonly AssetServer _assets;
    private readonly EntityLabels _labels;

    internal EditorContext(App app, EditorState state, EditorConfig config, EditorGui gui, UndoStack undo, EntityLabels labels)
    {
        App = app;
        State = state;
        Config = config;
        Gui = gui;
        _undo = undo;
        _labels = labels;
        _assets = app.Resources.Get<AssetServer>();
    }

    /// <summary>The app being edited.</summary>
    public App App { get; }

    /// <summary>Edit mode, the selection, Play/Stop and scene Open/Save.</summary>
    public EditorState State { get; }

    /// <summary>The editor's options.</summary>
    public EditorConfig Config { get; }

    /// <summary>The widgets to draw with.</summary>
    public EditorGui Gui { get; }

    /// <summary>
    /// The scene as the editor camera shows it. Valid while <see cref="IsEditView"/>; otherwise it keeps the last edit
    /// view's mapping.
    /// </summary>
    public EditorViewport Viewport { get; } = new();

    /// <summary>
    /// Whether the edit view is on: edit mode while the game isn't running (before Play, or paused). The scene is drawn
    /// through the editor camera, and the editor takes all game input.
    /// </summary>
    public bool IsEditView { get; internal set; }

    /// <summary>
    /// Set by a viewport tool (in an <see cref="EditorExtensions.AddUpdate"/> hook, every frame it wants it) to own the
    /// edit view's left mouse button and single-key tool shortcuts this frame: the editor then skips click selection, box
    /// select, the transform gizmo and its W/E/R keys. Camera pan and zoom still work. Reset by the editor at the start
    /// of every frame, before the update hooks run.
    /// </summary>
    public bool CaptureViewport { get; set; }

    /// <summary>Whether the app is networked (a <c>NetClient</c> or <c>NetServer</c>): Play/Stop are off and replicated entities are read-only.</summary>
    public bool IsNetworked => State.NetworkRole != null;

    /// <summary>
    /// Whether the editor must not change <paramref name="entity"/>'s values (a replicated entity in a networked app). The
    /// entities of a linked prefab instance can be changed: the instance keeps the difference. They can't be deleted or moved to
    /// another parent.
    /// </summary>
    public bool IsReadOnly(Entity entity) => State.IsReadOnly(entity, _labels);

    /// <summary>The entity's display label: its <see cref="Name"/>, or "Entity #id".</summary>
    public string Label(Entity entity) => _labels.Label(entity);

    /// <summary>Shows a short message in the toolbar.</summary>
    public void SetStatus(string message) => Status = message ?? "";

    internal string Status = "";

    /// <summary>
    /// Sets (or adds) a component as one undoable edit. Consecutive edits of the same component on the same entity
    /// merge into one undo step while a widget is held (a drag); asset loads made by <see cref="EditorGui.Fields{T}"/>
    /// just before are owned by the edit. Ignored for read-only entities.
    /// </summary>
    public void SetComponent<T>(Entity entity, in T value) where T : struct, IComponent
    {
        if (!entity.IsAlive || IsReadOnly(entity)) return;
        var info = ComponentInfo.For(typeof(T)) ?? throw new ArgumentException($"{typeof(T).Name} isn't a scene component the editor can edit.");
        var refs = Gui.TakeAssetChanges() is { } changes ? new AssetRefs(_assets, changes) : null;
        if (entity.TryGet<T>(out var before))
            _undo.Execute(new SetComponentCommand(entity, info, before, value, (entity, info), refs));
        else
            _undo.Execute(new AddComponentCommand(entity, info, value, (entity, info)));
    }

    /// <summary>Records entities the extension just created (each with its subtree) as one undoable step; undo deletes them.</summary>
    public void RecordCreated(params Entity[] entities)
    {
        if (entities.Length > 0) _undo.Execute(SubtreeCommand.Created(entities));
    }

    /// <summary>Deletes an entity with its subtree as one undoable step. Ignored for read-only entities.</summary>
    public void Delete(Entity entity)
    {
        if (entity.IsAlive && !State.IsFixed(entity, _labels)) _undo.Execute(SubtreeCommand.Delete(entity));
    }

    /// <summary>
    /// The asset file selected in the Assets browser (a path relative to the asset root), or null. Panels that edit an
    /// asset type (a graph, a table) open it when it is selected.
    /// </summary>
    public string? SelectedAsset => State.SelectedAsset;

    /// <summary>
    /// Records an edit of something outside the scene (an asset an extension edits) as one undoable step: runs
    /// <paramref name="apply"/> now, <paramref name="revert"/> on undo and <paramref name="apply"/> again on redo. It
    /// doesn't mark the scene unsaved (see <see cref="MarkUnsaved"/>) and is recorded while playing (Stop keeps
    /// asset edits). With a <paramref name="mergeKey"/>, consecutive edits with an equal key while a widget is held (a
    /// drag) merge into one step: the first edit's revert, the last edit's apply.
    /// </summary>
    /// <remarks>Make both actions set complete states (snapshots) rather than apply deltas, so merging stays correct.</remarks>
    public void RecordAssetEdit(Action apply, Action revert, object? mergeKey = null)
    {
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(revert);
        _undo.Execute(new AssetEditCommand(apply, revert, mergeKey));
    }

    /// <summary>An extension's asset edit (<see cref="RecordAssetEdit"/>).</summary>
    private sealed class AssetEditCommand(Action apply, Action revert, object? mergeKey) : EditorCommand
    {
        private Action _apply = apply;

        public override object? MergeKey => mergeKey;
        public override bool ChangesScene => false;
        public override bool RecordWhilePlaying => true;

        public override void Do(UndoStack stack) => _apply();

        public override void Undo(UndoStack stack) => revert();

        public override bool TryMerge(EditorCommand next, UndoStack stack)
        {
            if (next is not AssetEditCommand c || !Equals(c.MergeKey, MergeKey)) return false;
            _apply = c._apply;
            return true;
        }
    }

    /// <summary>Shows that there is something to save, for a tool whose edits <see cref="EditorExtensions.AddSaveHook"/> writes with the scene.</summary>
    public void MarkUnsaved() => State.MarkDirty();

    /// <summary>Runs <paramref name="edits"/>: what it changes through this context is undone and redone as one step.</summary>
    public void AsOneStep(Action edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        _undo.AsOne(edits);
    }

    /// <summary>The undo history, for editor tools with their own commands (the scatter brush).</summary>
    internal UndoStack UndoStack => _undo;

    /// <summary>Undoes the last edit; false if there was none.</summary>
    public bool Undo() => _undo.Undo();

    /// <summary>Redoes the last undone edit; false if there was none.</summary>
    public bool Redo() => _undo.Redo();
}

/// <summary>
/// The edit view's mapping between the world and the screen (the editor camera), for gizmos and tools. Positions are
/// in screen pixels.
/// </summary>
public sealed class EditorViewport
{
    internal CameraView View;

    internal EditorViewport() { }

    /// <summary>Whether the editor camera is the 3D one (else 2D).</summary>
    public bool Is3D => View.Is3D;

    /// <summary>The viewport's top-left corner, in screen pixels.</summary>
    public Vector2 Position => new(View.ViewportX, View.ViewportY);

    /// <summary>The viewport's size, in pixels.</summary>
    public Vector2 Size => new(View.ViewportWidth, View.ViewportHeight);

    /// <summary>2D: pixels per world unit.</summary>
    public float Zoom => View.Zoom;

    /// <summary>3D: the camera's position.</summary>
    public Vector3 CameraPosition => View.Position;

    /// <summary>3D: the camera's forward direction.</summary>
    public Vector3 CameraForward => View.Forward;

    /// <summary>
    /// Whether the mouse is over the scene rather than over an editor window (so a tool may react to clicks).
    /// </summary>
    public bool Hovered { get; internal set; }

    /// <summary>2D: a world point on screen.</summary>
    public Vector2 WorldToScreen(Vector2 world) => View.WorldToScreen(world);

    /// <summary>2D: the world point under a screen position.</summary>
    public Vector2 ScreenToWorld(Vector2 screen) => View.ScreenToWorld(screen);

    /// <summary>A world point on screen; false if it is behind the 3D camera. In 2D, uses X and Y.</summary>
    public bool TryWorldToScreen(Vector3 world, out Vector2 screen)
    {
        if (View.Is3D) return View.TryWorldToScreen(world, out screen);
        screen = View.WorldToScreen(new Vector2(world.X, world.Y));
        return true;
    }

    /// <summary>3D: the camera ray through a screen position (origin on the near plane, normalized direction).</summary>
    public (Vector3 Origin, Vector3 Direction) ScreenRay(Vector2 screen) => View.ScreenRay(screen);
}

/// <summary>What YetiEditor does for starting points whose packages the project doesn't have.</summary>
internal interface ICreateHost
{
    /// <summary>The names of the packages of these ids that the project lacks: "Gameplay and 3D physics"; null for none.</summary>
    string? Missing(IReadOnlyList<string> packages);

    /// <summary>Adds the packages, rebuilds and reloads, then creates the starting point.</summary>
    void AddThenCreate(IReadOnlyList<string> packages, string item);
}
