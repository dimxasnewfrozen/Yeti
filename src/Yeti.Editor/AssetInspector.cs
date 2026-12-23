using System.Globalization;
using System.Numerics;
using System.Text;
using ImGuiNET;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Audio;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Scenes;

namespace Yeti.Editor;

/// <summary>
/// The inspector for a file selected in the asset browser: a data asset's fields (Save, Revert, a dirty marker), and a
/// preview: a texture thumbnail (with sprite-sheet frames), a model turntable rendered into an offscreen target, audio
/// play/stop, the head of a text or JSON file, and a scene's summary (entities, components).
/// </summary>
/// <remarks>
/// Cheap by design: everything is loaded once when the file is selected and released when another is; the turntable
/// renders only on frames the inspector draws it (the window is open and the preview expanded), and nothing allocates
/// per frame while it shows.
/// </remarks>
internal sealed class AssetInspector
{
    private readonly App _app;
    private readonly EditorState _state;
    private readonly FieldEditor _fields;
    private readonly AssetServer _assets;
    private readonly DataAssets? _data;
    private readonly ILogger _log;
    private readonly int _previewSize;
    private readonly int _textLines;
    private readonly float _turnSpeed;

    private string? _path;
    private string _kind = "";
    private string? _error;

    // data asset
    private int _dataId;
    private Type? _dataType;
    private object? _dataBox; // a struct's working copy (classes are edited in place)
    private bool _dataDirty;
    private string _dataHeader = "";

    // previews
    private Texture _texture;
    private int _columns = 1, _rows = 1;
    private Model _model;
    private RenderTarget _target;
    private float _angle;

    // The turntable: drawn on the device into the target, unlit (raylib's default shader: texture × colour).
    private readonly MeshDraw _turntable = new();
    private GpuProgram? _unlit;
    private bool _unlitTried;

    private const string UnlitVertex = """
        #version 330
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        uniform mat4 mvp;
        out vec2 fragTexCoord;
        void main()
        {
            fragTexCoord = vertexTexCoord;
            gl_Position = mvp * vec4(vertexPosition, 1.0);
        }
        """;

    private const string UnlitFragment = """
        #version 330
        in vec2 fragTexCoord;
        uniform sampler2D texture0;
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = texture(texture0, fragTexCoord) * colDiffuse; }
        """;

    // The turntable program's v2 twin on the native full tier (the mesh record: mvp, the colour and texture0 by
    // heap slot), with v1's 0..1 depth fix-up so it depth-tests as the v1 program does.
    internal const string UnlitVertex2 = """
        #version 330
        #include "yeti_v2_draw.glsl"
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        out vec2 fragTexCoord;
        void main()
        {
            fragTexCoord = vertexTexCoord;
            gl_Position = mvp * vec4(vertexPosition, 1.0);
            gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
        }
        """;

    internal const string UnlitFragment2 = """
        #version 330
        #include "yeti_v2_draw.glsl"
        in vec2 fragTexCoord;
        out vec4 finalColor;
        void main() { finalColor = texture(texture0, fragTexCoord) * colDiffuse; }
        """;
    private Sound _sound;
    private Voice _voice;
    private string? _text;
    private string? _sceneSummary;
    private SceneHandle _scene;
    private bool _previewOpen = true;

    public AssetInspector(App app, EditorState state, FieldEditor fields)
    {
        _app = app;
        _state = state;
        _fields = fields;
        _assets = app.Resources.Get<AssetServer>();
        _data = app.Resources.TryGet<DataAssets>(out var data) ? data : null;
        _log = app.CreateLogger<AssetInspector>();
        _previewSize = Math.Clamp(state.Config.AssetPreviewSize, 32, 2048);
        _textLines = Math.Max(1, state.Config.AssetPreviewTextLines);
        _turnSpeed = state.Config.AssetPreviewTurntableSpeed;
        _materialPreview = new MaterialPreview(app, _log);
    }

    private readonly MaterialPreview _materialPreview;
    private IReadOnlyList<(string File, int Count)>? _uses;
    private List<Entity> _users = [];

    /// <summary>Draws the inspector for <paramref name="path"/> (relative to the asset root).</summary>
    public void Draw(string path)
    {
        if (!string.Equals(path, _path, StringComparison.Ordinal)) Select(path);
        Ui.Colored(EditorTheme.Current.Accent, ObjectIcons.ForAsset(_kind));
        ImGui.SameLine();
        ImGui.PushTextWrapPos(0);
        Ui.Bold(path);
        ImGui.PopTextWrapPos();
        Ui.Dim(_kind + (_dataDirty ? "  (unsaved changes)" : ""));
        if (_error != null)
        {
            Ui.Error(_error, wrap: 0f);
        }
        ImGui.Separator();
        if (_dataType == typeof(Graphics.Material) && _dataBox != null) // above its values: both show at once
        {
            _materialPreview.Draw((Graphics.Material)_dataBox, UiScaling.Px(Math.Min(_previewSize, 200)));
            DrawUses(path);
        }
        if (_dataType != null) DrawDataAsset();
        ImGui.SetNextItemOpen(_previewOpen, ImGuiCond.Once);
        var keep = true;
        _previewOpen = Ui.Section(Icons.Eye, "Preview", null, closable: false, ref keep);
        if (_previewOpen) DrawPreview();
    }

    /// <summary>What uses the selected file: the objects of the open scene (selected by a click), and the files that name it.</summary>
    private void DrawUses(string path)
    {
        if (ImGui.SmallButton("Find Uses")) FindUses(path);
        if (_uses == null) return;
        ImGui.SameLine();
        Ui.Dim($"{_users.Count} here, {_uses.Count} file(s)");
        if (_users.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Select Them")) _state.SetSelection(_users.Where(static e => e.IsAlive).ToList());
        }
        foreach (var (file, count) in _uses) Ui.Dim(count == 1 ? $"  {file}" : $"  {file}  x{count}");
    }

    /// <summary>Looks for the users of <paramref name="path"/>; the files are read once, now.</summary>
    internal (int Objects, int Files) FindUses(string path)
    {
        _users = MaterialTools.UsersOf(_app.World, _dataId);
        var root = Path.GetFullPath(_assets.Root);
        _uses = AssetReferences.Find(root, path, AssetReferences.FindFiles(root)).Select(u => (Path.GetRelativePath(root, u.File).Replace('\\', '/'), u.Count)).ToList();
        return (_users.Count, _uses.Count);
    }

    /// <summary>Releases what the selected file loaded; the next <see cref="Draw"/> loads its file again.</summary>
    public void Release()
    {
        if (_path == null) return;
        if (_voice != default && _app.Resources.TryGet<AudioPlayer>(out var audio)) audio.Stop(_voice);
        _voice = default;
        // Unsaved edits stay loaded until the scene is saved, or the file selected again.
        if (_dataDirty && _dataId > 0) _unsaved[_path] = _dataId;
        else if (_dataId > 0) _assets.Release(_dataId);
        if (_texture.IsValid && _app.Resources.TryGet<Textures>(out var textures)) textures.Release(_texture);
        if (_model.IsValid && _app.Resources.TryGet<Models>(out var models)) models.Release(_model);
        if (_sound.IsValid && _app.Resources.TryGet<Sounds>(out var sounds)) sounds.Release(_sound);
        if (_scene.IsValid && _app.Resources.TryGet<Scenes.Scenes>(out var scenes)) scenes.Release(_scene);
        _dataId = 0;
        _dataType = null;
        _dataBox = null;
        _dataDirty = false;
        _texture = default;
        _model = default;
        _sound = default;
        _scene = default;
        _text = _sceneSummary = _error = null;
        _uses = null;
        _users = [];
        _path = null;
    }

    private void Select(string path)
    {
        Release();
        _path = path;
        _columns = _rows = 1;
        _kind = AssetBrowser.KindOf(Path.GetFileName(path));
        try
        {
            switch (_kind)
            {
                case "Data" or "Material":
                    LoadData(path);
                    break;
                case "Texture":
                    if (_app.Resources.TryGet<Textures>(out var textures)) _texture = textures.Load(path);
                    break;
                case "Model":
                    if (_app.Resources.TryGet<Models>(out var models)) _model = models.Load(path);
                    break;
                case "Audio":
                    if (_app.Resources.TryGet<Sounds>(out var sounds)) _sound = sounds.Load(path);
                    break;
                case "Scene" or "Prefab":
                    SummarizeScene(path);
                    break;
            }
            _error = ImageFiles.WhyUnsupported(path);
            if (_kind is "JSON" or "Data" or "Scene" or "Prefab" or "Shader" or "Map" or "Tileset" or "txt" or "md" or "csv" or "xml" or "ini" or "cfg")
                _text = Head(Path.Combine(_assets.Root, path), _textLines);
        }
        catch (Exception e)
        {
            _error = e.Message;
        }
    }

    // ---------------------------------------------------------------- data assets

    private void LoadData(string path)
    {
        if (_data == null) { _error = "No DataAssets resource (AssetsPlugin)."; return; }
        _dataId = _data.LoadNow(path);
        if (!_data.TryGetValue(_dataId, out var value)) { _error = "Not a loaded data asset."; return; }
        _dataType = value.DataType;
        _dataBox = _dataType.IsValueType ? value.GetData() : null;
        _dataHeader = $"Data asset: {_dataType.FullName}";
        if (!_unsaved.Remove(path, out var held)) return;
        _assets.Release(held); // this one has its own reference
        _dataDirty = true;
    }

    private readonly Dictionary<string, int> _unsaved = new(StringComparer.Ordinal); // edited, then another file was selected

    /// <summary>Writes the selected file and those selected before it, where they have unsaved edits.</summary>
    internal void SaveAll()
    {
        if (_dataDirty) SaveData();
        foreach (var (path, id) in _unsaved.ToArray())
        {
            try
            {
                _data!.Save(id);
                _state.AfterFileSaved(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _log.LogWarning("Editor: saving {Path} failed: {Message}", path, e.Message);
                continue;
            }
            _unsaved.Remove(path);
            _assets.Release(id);
        }
    }

    private void DrawDataAsset()
    {
        if (_data == null || _dataType == null || !_data.TryGetValue(_dataId, out var value)) return;
        // A reload (hot reload, Revert) swaps in a new object: follow it unless there are edits to keep.
        if (_dataBox != null && !_dataDirty && ReloadedNow()) _dataBox = value.GetData();
        if (_dataType != typeof(Graphics.Material)) Ui.Dim(_dataHeader);
        if (ImGui.Button(_dataDirty ? "Save *" : "Save")) SaveData();
        ImGui.SameLine();
        ImGui.BeginDisabled(!_dataDirty);
        if (ImGui.Button("Revert")) RevertData();
        ImGui.EndDisabled();
        if (_dataType == typeof(AnimationGraph))
        {
            ImGui.SameLine();
            if (ImGui.Button("Open in Animation Graph"))
            {
                _state.ShowPanel(AnimationGraphPanel.WindowTitle);
                _state.AnimationGraph?.Open(_path!);
            }
        }
        ImGui.Separator();
        var target = _dataBox ?? value.GetData();
        if (target == null) return;
        SerializedType meta;
        try { meta = SerializedType.For(_dataType); }
        catch (NotSupportedException e) { Ui.Dim(e.Message); return; }
        if (_fields.DrawStruct(meta.Meta, target, _dataId, only: _dataType == typeof(Graphics.Material) ? IsMaterialValue : null))
        {
            _fields.TakeAssetChanges(); // the data asset holds the new handles; Save writes their paths
            if (_dataBox != null) _data.SetData(_dataId, _dataBox);
            AfterEdit(target);
            _dataDirty = true;
            _state.MarkDirty(); // saving the scene saves it
        }
        if (_fields.Error is { } error) Ui.Error(error, wrap: 0f);
    }

    /// <summary>A material file's fields: all but the two that point an object at a file.</summary>
    private static readonly Func<FieldMeta, bool> IsMaterialValue = static f => Graphics.Materials.FieldOf(f.Name) != Graphics.MaterialFields.None;

    /// <summary>Announces an in-place edit to a data asset that tracks changes (<see cref="IChangeTracked"/>, e.g. a tileset's revision).</summary>
    internal static void AfterEdit(object target)
    {
        if (target is IChangeTracked tracked) tracked.MarkChanged();
    }

    private bool ReloadedNow()
    {
        foreach (var e in _assets.Events)
            if (e.Id == _dataId && e.Kind == AssetEventKind.Reloaded) return true;
        return false;
    }

    /// <summary>Writes the selected data asset to its file.</summary>
    internal bool SaveData()
    {
        if (_data == null || _dataId <= 0 || _path == null) return false;
        try
        {
            _data.Save(_dataId);
            _dataDirty = false;
            _state.AfterFileSaved(_path);
            if (_state.Ui is { } ui) ui.Context.Status = $"Saved {_path}";
            return true;
        }
        catch (Exception e)
        {
            _error = "Save failed: " + e.Message;
            return false;
        }
    }

    /// <summary>Throws away the edits: reads the file again.</summary>
    internal void RevertData()
    {
        if (_data == null || _dataId <= 0) return;
        _assets.Reload(_dataId);
        _dataDirty = false;
        if (_data.TryGetValue(_dataId, out var value) && _dataBox != null) _dataBox = value.GetData();
    }

    // ---------------------------------------------------------------- previews

    private void DrawPreview()
    {
        var size = UiScaling.Px(_previewSize);
        if (_texture.IsValid) DrawTexture(size);
        else if (_model.IsValid) DrawModel(size);
        else if (_sound.IsValid) DrawSound();
        if (_sceneSummary != null)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextUnformatted(_sceneSummary);
            ImGui.PopTextWrapPos();
        }
        if (_text != null)
        {
            Ui.Dim($"First lines (up to {_textLines}):");
            if (ImGui.BeginChild("text", new Vector2(-1, Math.Min(size * 1.5f, ImGui.GetTextLineHeightWithSpacing() * (_textLines + 1))), ImGuiChildFlags.Borders))
            {
                ImGui.PushFont(UiScaling.Code);
                ImGui.TextUnformatted(_text);
                ImGui.PopFont();
            }
            ImGui.EndChild();
        }
        if (!_texture.IsValid && !_model.IsValid && !_sound.IsValid && _text == null && _sceneSummary == null && _dataType == null)
            Ui.Dim("No preview for this kind of file.");
    }

    private void DrawTexture(float size)
    {
        if (!_app.Resources.TryGet<Textures>(out var textures)) return;
        var handle = textures.Handle(_texture.Id);
        if (handle.IsNull || !GpuInterop.HasDevice) { Ui.Dim("Loading..."); return; }
        var desc = GpuInterop.Device.Describe(handle);
        var w = desc.Width;
        var h = desc.Height;
        Ui.Dim($"{w} x {h} px");
        var scale = Math.Min(size / Math.Max(1, w), size / Math.Max(1, h));
        if (scale > 1 && w > 0) scale = MathF.Floor(scale); // pixel art stays crisp
        var shown = new Vector2(w * scale, h * scale);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Image(ImGuiRenderer.TextureId(handle), new Vector2((int)shown.X, (int)shown.Y));
        // Sprite-sheet frames: a grid over the image and the frames cycling below.
        ImGui.SetNextItemWidth(UiScaling.Px(120));
        if (ImGui.InputInt("Columns", ref _columns)) _columns = Math.Clamp(_columns, 1, 256);
        ImGui.SetNextItemWidth(UiScaling.Px(120));
        if (ImGui.InputInt("Rows", ref _rows)) _rows = Math.Clamp(_rows, 1, 256);
        if (_columns * _rows <= 1) return;
        var dl = ImGui.GetWindowDrawList();
        var col = ImGui.GetColorU32(EditorTheme.Current.OverlayLine);
        for (var c = 1; c < _columns; c++)
        {
            var x = origin.X + shown.X * c / _columns;
            dl.AddLine(new Vector2(x, origin.Y), new Vector2(x, origin.Y + shown.Y), col);
        }
        for (var r = 1; r < _rows; r++)
        {
            var y = origin.Y + shown.Y * r / _rows;
            dl.AddLine(new Vector2(origin.X, y), new Vector2(origin.X + shown.X, y), col);
        }
        var frames = _columns * _rows;
        var frame = (int)(_app.Time.RealElapsed * 8) % frames; // 8 frames per second
        var fw = (float)w / _columns;
        var fh = (float)h / _rows;
        var fscale = Math.Min(size * 0.5f / fw, size * 0.5f / fh);
        var uv0 = new Vector2(frame % _columns * fw / w, frame / _columns * fh / h);
        ImGui.Image(ImGuiRenderer.TextureId(handle), new Vector2((int)(fw * fscale), (int)(fh * fscale)), uv0, uv0 + new Vector2(fw / w, fh / h));
        ImGui.SameLine();
        Ui.Dim($"frame {frame + 1}/{frames}");
    }

    /// <summary>
    /// Renders the model into the offscreen target, turning it, and shows it. Only while drawn. The model draws unlit
    /// (each mesh's albedo texture times its colour, as raylib's <c>DrawModelEx</c> with its default shader drew it) in a
    /// device pass on the target (<see cref="MeshDraw"/>), outside the frame's other passes.
    /// </summary>
    private void DrawModel(float size)
    {
        if (!_app.Resources.TryGet<Models>(out var models) || !_app.Resources.TryGet<RenderTargets>(out var targets)) return;
        if (!models.TryGet(_model.Id, out var asset)) { Ui.Dim("Loading..."); return; }
        var px = Math.Max(32, (int)size);
        if (!_target.IsValid) _target = targets.Create(px, px);
        else if (targets.Size(_target).X != px) targets.Resize(_target, px, px);
        if (!targets.TryGet(_target.Id, out var native)) return;

        _angle = (_angle + _turnSpeed * (float)_app.Time.RealDelta) % 360f;
        var radius = Math.Max(asset.Bounds.Radius, 0.001f);
        var center = Vector3.Transform(asset.Bounds.Center, asset.Transform);
        if (GpuInterop.HasDevice && Unlit() is { } program) RenderTurntable(GpuInterop.Device, program, asset, native, center, radius);
        // Off-screen images are rendered with row 0 at the top (RenderSurface), so the colour texture shows as it is.
        if (!native.Color.IsNull) ImGui.Image(ImGuiRenderer.TextureId(native.Color), new Vector2(native.Width, native.Height));
        Ui.Dim($"bounds radius {radius:0.###}");
    }

    /// <summary>The turntable's unlit program, compiled on first use; null if it failed.</summary>
    private GpuProgram? Unlit()
    {
        if (_unlitTried) return _unlit;
        _unlitTried = true;
        _unlit = GpuProgram.Compile(UnlitVertex, UnlitFragment, "", "asset preview", out var log);
        if (_unlit == null) _log.LogWarning("Editor: the asset preview shader failed to compile; models don't preview. {Log}", log);
        // On the native full tier the turntable draws through the program's v2 twin (MeshDraw's v2 path).
        else LitInterface2.AttachTwinSource(_unlit, V2ProgramKind.Plain, false, UnlitVertex2, UnlitFragment2, "", "asset preview (v2)", _log);
        return _unlit;
    }

    /// <summary>
    /// raylib's <c>BeginMode3D</c> (45° perspective, the target's aspect) looking at the model from slightly above, and
    /// its <c>DrawModelEx</c> turned <see cref="_angle"/> degrees about Y around its bounds' centre, on a grey background.
    /// </summary>
    private void RenderTurntable(IGpuDevice device, GpuProgram program, ModelAsset asset, DeviceTarget target, Vector3 center, float radius)
    {
        if (GpuInterop.Commands(device) == null || _turntable.InCamera) return;
        var whole = new RectI(0, 0, target.Width, target.Height);
        var view = Matrix4x4.CreateLookAt(new Vector3(0, radius * 0.9f, radius * 2.6f), Vector3.Zero, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(45f * MathF.PI / 180f, (float)target.Width / Math.Max(1, target.Height), 0.01f, 1000f);
        var state = ViewState.Create(view, projection, offscreen: true, device.Conventions, whole, null);
        if (!_turntable.BeginCamera(device, target.Color, target.Depth, whole, state, fullTarget: true, clearColor: new Color(48, 52, 60, 255))) return;
        try
        {
            var turn = Matrix4x4.CreateRotationY(_angle * MathF.PI / 180f);
            var world = asset.Transform * turn * Matrix4x4.CreateTranslation(Vector3.Transform(-center, turn));
            var transform = Matrix4x4.Transpose(world); // raylib order
            var model = asset.Native;
            Span<TextureBinding> textures = stackalloc TextureBinding[1];
            for (var i = 0; i < model.MeshCount; i++)
            {
                if (model.Meshes[i].Gpu is not { } gpu) continue;
                var material = ModelRendererKind.MeshMaterial(model, i);
                var albedo = material.Maps[DrawMaterial.Albedo];
                textures[0] = new TextureBinding(TextureUnits.Albedo, albedo.Texture.IsNull ? device.White : albedo.Texture);
                _turntable.Draw(gpu, program, transform, albedo.Color, textures, twoSided: false);
            }
        }
        finally
        {
            _turntable.EndCamera();
        }
    }

    private void DrawSound()
    {
        if (!_app.Resources.TryGet<AudioPlayer>(out var audio) || !_app.Resources.TryGet<Sounds>(out var sounds)) return;
        var playing = _voice != default && audio.IsPlaying(_voice);
        if (ImGui.Button(playing ? "Stop" : "Play"))
        {
            if (playing) audio.Stop(_voice);
            else _voice = audio.Play(_sound, bus: AudioBus.UI); // the UI bus doesn't pause with the edited game
        }
        ImGui.SameLine();
        Ui.Dim(sounds.IsLoaded(_sound) ? $"{sounds.Duration(_sound):0.00} s" : "Loading...");
    }

    private void SummarizeScene(string path)
    {
        if (!_app.Resources.TryGet<Scenes.Scenes>(out var scenes)) return;
        _scene = scenes.Load(path);
        var scene = scenes.Get(_scene);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var links = 0;
        foreach (var e in scene.Entities)
            foreach (var c in e.Components)
            {
                var name = c.Meta.Type.Name;
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (c.Meta.Type == typeof(SceneLink)) links++;
            }
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{scene.EntityCount} entities, {scene.RootCount} at the top level");
        if (links > 0) sb.Append(CultureInfo.InvariantCulture, $", {links} linked scene instance(s)");
        sb.Append(".\nComponents: ");
        var first = true;
        foreach (var (name, n) in counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!first) sb.Append(", ");
            sb.Append(name).Append(" x").Append(n);
            first = false;
        }
        _sceneSummary = sb.ToString();
    }

    private static string Head(string file, int lines)
    {
        var sb = new StringBuilder();
        var n = 0;
        foreach (var line in File.ReadLines(file))
        {
            if (n++ >= lines) { sb.Append("..."); break; }
            sb.Append(line.Length > 200 ? line[..200] + "..." : line).Append('\n');
        }
        return sb.ToString();
    }
}
