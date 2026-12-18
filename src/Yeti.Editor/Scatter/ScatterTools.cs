using System.Numerics;
using ImGuiNET;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scatter;
using Yeti.Transforms;

namespace Yeti.Editor.Scatter;

/// <summary>
/// The scatter brush (M18): paints and erases the instances of the selected entity's <see cref="ScatterRenderer"/> onto
/// any surface <see cref="EditorSurfaces"/> hits (meshes, and terrain through a raycast hook). Built on the public
/// extension API: a panel (Window &gt; Scatter: prototypes, brush settings, Save), a viewport gizmo (the brush outline and
/// painting) and an update hook (shortcuts from <see cref="ScatterEditorConfig"/>, viewport capture). Every stroke is
/// one undo step; Save writes the <c>.scatter</c> file.
/// </summary>
internal sealed class ScatterTools : IEditorGizmo, IEditorPanel
{
    private readonly App _app;
    private readonly ScatterEditorConfig _config;
    private readonly EditorSurfaces _surfaces;
    private readonly AssetServer _assets;
    internal readonly ScatterBrush Brush = new();
    private readonly HashSet<int> _unsaved = [];
    private Entity _strokeEntity;
    private Vector3 _lastDab;
    private string _newPath = "scatter/new.scatter";

    // The probe's frame for the current dab: the field's world matrix and its inverse, and the vertical range.
    private Matrix4x4 _field, _inverse;
    private float _probeTop;
    private readonly ScatterSurfaceProbe _probe;

    private ScatterTools(App app, ScatterEditorConfig config, EditorSurfaces surfaces)
    {
        _app = app;
        _config = config;
        _surfaces = surfaces;
        _assets = app.Resources.Get<AssetServer>();
        _probe = Probe;
    }

    /// <summary>Adds the scatter tools and the <see cref="EditorSurfaces"/> resource. Called by <see cref="EditorPlugin"/>.</summary>
    internal static void Install(App app, EditorExtensions extensions, ScatterEditorConfig config)
    {
        if (!app.Resources.TryGet<Meshes>(out _)) return; // no client rendering: nothing to paint on
        app.OnStartup(a =>
        {
            var surfaces = a.Resources.GetOrInsert(() => new EditorSurfaces(a));
            var tools = new ScatterTools(a, config, surfaces);
            extensions.AddPanel(tools, EditorDock.Bottom, open: false);
            extensions.AddGizmo(tools);
            extensions.AddUpdate(tools.Update);
        });
    }

    /// <inheritdoc />
    public string Title => "Scatter";

    /// <summary>The selected entity, if it has an editable <see cref="ScatterRenderer"/>.</summary>
    internal static Entity Target(EditorContext ctx)
    {
        var e = ctx.State.Selected;
        return e.IsAlive && e.Has<ScatterRenderer>() && !ctx.IsReadOnly(e) ? e : default;
    }

    private void Update(EditorContext ctx)
    {
        var target = Target(ctx);
        if (Brush.Stroking && (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || target != _strokeEntity || !ctx.IsEditView)) EndStroke(ctx);
        if (!ctx.IsEditView || !target.IsAlive || !ctx.Viewport.Is3D) return;
        if (!ImGui.GetIO().WantTextInput)
        {
            if (Tiles.TileEditor.Pressed(_config.Paint)) Brush.Tool = ScatterTool.Paint;
            else if (Tiles.TileEditor.Pressed(_config.Erase)) Brush.Tool = ScatterTool.Erase;
            else if (Tiles.TileEditor.Pressed(_config.Select)) Brush.Tool = ScatterTool.Select;
            else if (Bracket(_config.Smaller)) Brush.Settings.Radius = MathF.Max(0.25f, Brush.Settings.Radius / _config.RadiusStep);
            else if (Bracket(_config.Larger)) Brush.Settings.Radius = MathF.Min(500f, Brush.Settings.Radius * _config.RadiusStep);
        }
        if (Brush.Tool != ScatterTool.Select) ctx.CaptureViewport = true;
    }

    private static bool Bracket(EditorShortcut shortcut)
    {
        if (shortcut.Key is not (Input.Key.LeftBracket or Input.Key.RightBracket)) return Tiles.TileEditor.Pressed(shortcut);
        var io = ImGui.GetIO();
        if (io.KeyCtrl != shortcut.Ctrl || io.KeyShift != shortcut.Shift || io.KeyAlt != shortcut.Alt) return false;
        return ImGui.IsKeyPressed(shortcut.Key == Input.Key.LeftBracket ? ImGuiKey.LeftBracket : ImGuiKey.RightBracket, false);
    }

    // ---------------------------------------------------------------- viewport

    /// <inheritdoc />
    public void Draw(EditorContext ctx)
    {
        var target = Target(ctx);
        if (!ctx.IsEditView || !target.IsAlive || !ctx.Viewport.Is3D || Brush.Tool == ScatterTool.Select) return;
        var view = ctx.Viewport;
        var (origin, direction) = view.ScreenRay(ctx.Gui.MousePosition);
        if (!_surfaces.Raycast(origin, direction, _config.MaxRayDistance, out var hit, out _)) return;
        var color = Brush.Tool == ScatterTool.Erase ? _config.EraseColor : _config.PaintColor;
        DrawRing(ctx, hit, Brush.Settings.Radius, color);

        ref readonly var renderer = ref target.Get<ScatterRenderer>();
        if (!renderer.Data.TryGet(_assets, out var data)) return;
        Brush.Fit(renderer.Prototypes?.Length ?? 0);
        _field = target.TryGet<WorldMatrix>(out var wm) ? wm.Value : Matrix4x4.Identity;
        if (!Matrix4x4.Invert(_field, out _inverse)) return;
        var local = Vector3.Transform(hit, _inverse);
        if (view.Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            Brush.BeginStroke(renderer.Data.Id);
            _strokeEntity = target;
            Dab(data, local);
        }
        else if (Brush.Stroking && Vector3.Distance(local, _lastDab) >= Brush.Settings.Radius * _config.DabSpacing)
            Dab(data, local);
    }

    private void Dab(ScatterData data, Vector3 local)
    {
        _lastDab = local;
        if (Brush.Tool == ScatterTool.Erase) Brush.Erase(data, local);
        else
        {
            _probeTop = local.Y + _config.ProbeHeight;
            Brush.Paint(data, local, _probe);
        }
    }

    /// <summary>The surface under a local XZ point: a ray down through the field's frame.</summary>
    private bool Probe(Vector2 xz, out Vector3 point, out Vector3 normal)
    {
        point = normal = default;
        var origin = Vector3.Transform(new Vector3(xz.X, _probeTop, xz.Y), _field);
        var down = Vector3.TransformNormal(-Vector3.UnitY, _field);
        if (!_surfaces.Raycast(origin, down, down.Length() * _config.ProbeHeight * 2f, out var hit, out var n)) return false;
        point = Vector3.Transform(hit, _inverse);
        normal = Vector3.TransformNormal(n, _inverse);
        return true;
    }

    private void EndStroke(EditorContext ctx)
    {
        var command = Brush.EndStroke(ctx.UndoStack, _assets, id => _unsaved.Add(id));
        _strokeEntity = default;
        if (command == null) return;
        _unsaved.Add(command.AssetId);
        ctx.SetStatus(command.Added.Count > 0
            ? $"Scattered {command.Added.Count} instances" + (command.Removed.Count > 0 ? $", erased {command.Removed.Count}" : "")
            : $"Erased {command.Removed.Count} instances");
    }

    private static void DrawRing(EditorContext ctx, Vector3 center, float radius, Color color)
    {
        const int segments = 48;
        var view = ctx.Viewport;
        var have = view.TryWorldToScreen(center + new Vector3(radius, 0, 0), out var previous);
        for (var i = 1; i <= segments; i++)
        {
            var a = MathF.Tau * i / segments;
            var ok = view.TryWorldToScreen(center + new Vector3(MathF.Cos(a) * radius, 0, MathF.Sin(a) * radius), out var p);
            if (ok && have) ctx.Gui.DrawLine(previous, p, color, 2f);
            (previous, have) = (p, ok);
        }
        if (view.TryWorldToScreen(center, out var c)) ctx.Gui.DrawCircleFilled(c, 3f, color);
    }

    // ---------------------------------------------------------------- panel

    /// <inheritdoc />
    void IEditorPanel.Draw(EditorContext ctx)
    {
        var gui = ctx.Gui;
        var target = Target(ctx);
        if (!target.IsAlive)
        {
            gui.LabelWrapped("Select an entity with a ScatterRenderer to paint its instances, or create one with a new .scatter file:");
            gui.TextField("File", ref _newPath);
            if (gui.Button("Create Scatter Set")) Create(ctx);
            return;
        }
        ref readonly var renderer = ref target.Get<ScatterRenderer>();
        var prototypes = renderer.Prototypes ?? [];
        Brush.Fit(prototypes.Length);
        var path = _assets.GetPath(renderer.Data.Id);
        if (!renderer.Data.TryGet(_assets, out var data))
        {
            gui.LabelDim(renderer.Data.IsValid ? $"Loading {path}..." : "The ScatterRenderer has no data: set its Data to a .scatter file.");
            return;
        }
        gui.Label($"{data.Count} instances in {data.Chunks.Count} chunks of {data.ChunkSize:0.#} m");
        gui.LabelDim(path ?? "");
        var unsaved = _unsaved.Contains(renderer.Data.Id);
        gui.BeginDisabled(!unsaved || path == null);
        if (gui.Button(unsaved ? "Save *" : "Save")) Save(ctx, renderer.Data.Id, data, path!);
        gui.EndDisabled();

        gui.Separator();
        if (gui.Selectable($"Select ({_config.Select})", Brush.Tool == ScatterTool.Select)) Brush.Tool = ScatterTool.Select;
        if (gui.Selectable($"Paint ({_config.Paint})", Brush.Tool == ScatterTool.Paint)) Brush.Tool = ScatterTool.Paint;
        if (gui.Selectable($"Erase ({_config.Erase})", Brush.Tool == ScatterTool.Erase)) Brush.Tool = ScatterTool.Erase;
        gui.LabelDim($"Radius: {_config.Smaller} / {_config.Larger}");

        if (gui.CollapsingHeader("Prototypes"))
        {
            if (prototypes.Length == 0) gui.LabelDim("None yet: add them to the ScatterRenderer in the Inspector.");
            for (var i = 0; i < prototypes.Length; i++)
            {
                gui.PushId(i);
                gui.Checkbox(prototypes[i].Name is { Length: > 0 } name ? name : $"Prototype {i}", ref Brush.Enabled[i]);
                gui.SameLine();
                gui.SetNextWidth(80);
                var weight = Brush.Weights[i];
                if (gui.FloatField("Weight", ref weight, 0.05f, 0f, 100f)) Brush.Weights[i] = MathF.Max(0, weight);
                gui.PopId();
            }
            gui.Checkbox("Erase only checked prototypes", ref Brush.EraseCheckedOnly);
        }
        if (gui.CollapsingHeader("Brush")) gui.Fields(ref Brush.Settings, 7101);
    }

    private void Save(EditorContext ctx, int id, ScatterData data, string path)
    {
        try
        {
            data.Save(path);
            _unsaved.Remove(id);
            ctx.SetStatus($"Saved {Path.GetFileName(path)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ctx.SetStatus("Save failed: " + e.Message);
        }
    }

    private void Create(EditorContext ctx)
    {
        try
        {
            var path = _newPath.EndsWith(ScatterData.Extension, StringComparison.OrdinalIgnoreCase) ? _newPath : _newPath + ScatterData.Extension;
            var full = Path.GetFullPath(path, _assets.Root);
            if (!File.Exists(full)) new ScatterData().Save(full);
            var handle = ScatterAsset.LoadNow(_assets, full);
            var e = _app.World.CreateEntity(new Transform3D(), new Name(Path.GetFileNameWithoutExtension(path)),
                new ScatterRenderer(handle, ScatterPrototype.ForMesh(_app.Resources.Get<Meshes>().Cube(1f), new Material(), "Cube")));
            Tiles.TileEditor.MarkAuthored(e);
            ctx.RecordCreated(e);
            ctx.State.Selected = e;
            Brush.Tool = ScatterTool.Paint;
            ctx.SetStatus($"Created a scatter set ({path}); set its prototypes in the Inspector");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            ctx.SetStatus("Create Scatter Set failed: " + ex.Message);
        }
    }
}
