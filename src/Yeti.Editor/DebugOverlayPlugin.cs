using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ImGuiNET;
using Yeti.Backend;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.Editor;

/// <summary>
/// Sets up Dear ImGui on the window, drawn on Yeti's GPU device by the editor's own renderer and platform code, and
/// shows a stats overlay (toggled with <see cref="DebugOverlayConfig.ToggleKey"/>, F1 by default). Requires
/// <see cref="ClientPlugin"/>; add it after.
/// </summary>
/// <remarks>
/// Each frame it reports ImGui's mouse/keyboard capture to <see cref="InputDevices.MouseCapturedByUI"/> and
/// <see cref="InputDevices.KeyboardCapturedByUI"/> (and, while the editor's edit view is on, captures gamepads with
/// <see cref="InputDevices.GamepadCapturedByUI"/>), so clicking or typing in an ImGui window doesn't also
/// trigger game input actions (one frame of latency, as usual for ImGui).
/// The overlay system is appended to <see cref="Phase.RenderUI"/> at startup, after <see cref="ClientPlugin"/>'s, so it
/// draws on top of <see cref="Draw.Screen"/> and is included in <see cref="Window.Screenshot"/>.
/// <see cref="EditorPlugin"/> adds this plugin itself and draws its panels inside the same ImGui frame.
/// </remarks>
public sealed class DebugOverlayPlugin : IPlugin
{
    /// <summary>Creates the plugin with default options.</summary>
    public DebugOverlayPlugin() : this(new DebugOverlayConfig()) { }

    /// <summary>Creates the plugin.</summary>
    public DebugOverlayPlugin(DebugOverlayConfig config) => Config = config ?? throw new ArgumentNullException(nameof(config));

    /// <summary>The overlay settings the plugin was created with.</summary>
    public DebugOverlayConfig Config { get; }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.HasPlugin<ClientPlugin>())
            throw new InvalidOperationException($"{nameof(DebugOverlayPlugin)} requires {nameof(ClientPlugin)} to be added first.");

        var layers = app.Resources.GetOrInsert(() => new ImGuiLayers());
        var iniPath = IntPtr.Zero;
        ImGuiRenderer? renderer = null;
        app.OnStartup(a =>
        {
            ImGui.CreateContext();
            EditorTheme.Apply(Config.DarkTheme);
            ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.DockingEnable;
            // Without a GPU (the null platform) the frame system never runs: fonts are built, nothing is uploaded.
            renderer = GpuInterop.HasDevice ? new ImGuiRenderer(GpuInterop.Device) : null;
            var platform = new ImGuiPlatform(a.Resources.Get<InputDevices>(), a.Resources.TryGet<IPlatform>(out var p) ? p : null);
            UiScaling.Setup(renderer);
            platform.Install();
            UiScaling.CaptureBaseStyle();
            iniPath = SetLayoutFile(Config.LayoutFile);
            a.AddSystem(Phase.RenderUI, new ImGuiFrameSystem(a, layers, Config, platform, renderer), SystemOrder.Final); // after the client's screen pass
        });
        app.OnShutdown(_ =>
        {
            renderer?.Dispose();
            renderer = null;
            UiScaling.Shutdown();
            ImGui.DestroyContext(); // saves the layout file, so the path is freed after
            ImGuiPlatform.Shutdown();
            if (iniPath != IntPtr.Zero) Marshal.FreeCoTaskMem(iniPath);
        });
    }

    /// <summary>Points ImGui's settings file at <paramref name="path"/> (null: no file). Returns the native string to free at shutdown.</summary>
    private static unsafe IntPtr SetLayoutFile(string? path)
    {
        var io = ImGui.GetIO();
        if (path == null)
        {
            io.NativePtr->IniFilename = null;
            return IntPtr.Zero;
        }
        if (path == "imgui.ini") return IntPtr.Zero; // ImGui's own default
        var native = Marshal.StringToCoTaskMemUTF8(path);
        io.NativePtr->IniFilename = (byte*)native; // ImGui loads it on the first frame
        return native;
    }

    /// <summary>Builds the ImGui frame from the registered layers and draws it over the game.</summary>
    private sealed class ImGuiFrameSystem(App app, ImGuiLayers layers, DebugOverlayConfig config, ImGuiPlatform platform, ImGuiRenderer? renderer)
        : GameSystem
    {
        private readonly ImGuiIoEvents _events = new();
        private readonly WindowPass _pass = new();
        private readonly InputDevices _devices = app.Resources.Get<InputDevices>();
        private readonly Window _window = app.Resources.Get<Window>();
        private readonly StatsView _stats = new(app);
        private readonly ProfilerSummary _profiler = new(app.Profiler); // while the profiler is on
        private readonly string _hint = config.ToggleKey == Key.None ? "" : config.ToggleKey + " to hide";
        private bool _visible = config.StartVisible;

        protected override void OnUpdate()
        {
            // Display scale × the overlay's and the editor's UI scale; fonts and style are rebuilt only when it changes.
            var scale = _window.ContentScale * config.UiScale * layers.Scale;
            if (UiScaling.Differs(scale)) UiScaling.Apply(scale);

            var io = ImGui.GetIO();
            var surface = RenderSurface.Window(_window);
            var framebufferScale = new System.Numerics.Vector2(
                _window.Width > 0 ? (float)surface.PixelWidth / _window.Width : 1f, _window.Height > 0 ? (float)surface.PixelHeight / _window.Height : 1f);
            _events.Io = io;
            platform.NewFrame(io, _window, (float)app.Time.RealDelta, framebufferScale, _events);
            ImGui.NewFrame();
            if (config.ToggleKey != Key.None && _devices.WasKeyPressed(config.ToggleKey) && !io.WantTextInput)
                _visible = !_visible;

            var list = layers.List;
            for (var i = 0; i < list.Count; i++)
                list[i].Draw();
            if (_visible && !layers.HideOverlay) DrawOverlay();

            _devices.MouseCapturedByUI = io.WantCaptureMouse || layers.CaptureInput;
            _devices.KeyboardCapturedByUI = io.WantCaptureKeyboard || layers.CaptureInput;
            _devices.GamepadCapturedByUI = layers.CaptureInput; // ImGui doesn't navigate with pads; only the edit view takes them

            ImGui.Render();
            Draw(surface);
        }

        /// <summary>Draws the frame's ImGui output on the window, in a device pass of its own (on top of everything).</summary>
        private void Draw(in RenderSurface surface)
        {
            var data = ImGui.GetDrawData();
            if (renderer == null || data.CmdListsCount == 0 || data.TotalVtxCount == 0) return;
            if (_pass.Begin(surface, out var pass, out var viewport) is not { } cmd) return;
            renderer.Render(data, cmd, pass, viewport);
            _pass.End();
        }

        private void DrawOverlay()
        {
            ImGui.SetNextWindowPos(new System.Numerics.Vector2(UiScaling.Px(10)), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowBgAlpha(0.75f);
            if (ImGui.Begin("Yeti", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoDocking))
            {
                _stats.Draw();
                _profiler.Draw();
                if (_hint.Length > 0) Ui.Dim(_hint);
            }
            ImGui.End();
        }
    }
}

/// <summary>Something drawn inside the single ImGui frame of <see cref="DebugOverlayPlugin"/>.</summary>
internal interface IImGuiLayer
{
    void Draw();
}

/// <summary>Layers drawn in the overlay's ImGui frame, before the stats overlay. A resource.</summary>
internal sealed class ImGuiLayers
{
    public readonly List<IImGuiLayer> List = [];

    /// <summary>Set by a layer (the editor in edit mode) that shows the stats itself.</summary>
    public bool HideOverlay;

    /// <summary>Set by a layer (the editor while editing) that takes all mouse and keyboard input from game actions.</summary>
    public bool CaptureInput;

    /// <summary>A layer's extra UI scale (the editor's <see cref="EditorConfig.UiScale"/> × zoom), on top of the overlay's.</summary>
    public float Scale = 1f;
}

/// <summary>The frame stats, shared by the F1 overlay and the editor's Stats panel.</summary>
internal sealed class StatsView(App app)
{
    private readonly Window _window = app.Resources.Get<Window>();
    private readonly Cameras _cameras = app.Resources.Get<Cameras>();
    private readonly RenderStats? _render = app.Resources.TryGet<RenderStats>(out var stats) ? stats : null;
    private readonly Yeti.Backend.IPlatform? _platform = app.Resources.TryGet<Yeti.Backend.IPlatform>(out var platform) ? platform : null;
    private readonly StatsText _text = new();

    public unsafe void Draw()
    {
        var time = app.Time;
        _text.Format(new StatsSample(_platform?.Fps ?? 0, time.RealDelta, time.Scale, time.Paused, time.FixedTick,
            time.FixedStepsThisFrame, app.World.Count, _window.Width, _window.Height, _cameras.Count,
            _render?.DrawCalls ?? 0, _render?.InstancedDraws ?? 0, _render?.Instances ?? 0, _render?.ShadowPasses ?? 0));
        for (var i = 0; i < StatsText.LineCount; i++)
        {
            if (i == StatsText.Line3D && !_cameras.Has3D) continue; // 3D draw counts only where there is a 3D camera
            // UTF-8 straight from the buffer: no per-frame string. The label's padding is cut; the values share a column.
            var line = _text.Line(i);
            if (line.Length <= StatsText.LabelLength) continue;
            var label = line[..StatsText.LabelLength].TrimEnd((byte)' ');
            var value = line[StatsText.LabelLength..];
            var start = ImGui.GetCursorPosX();
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Current.Muted);
            fixed (byte* p = label) ImGuiNative.igTextUnformatted(p, p + label.Length);
            ImGui.PopStyleColor();
            ImGui.SameLine(start + UiScaling.Px(80));
            fixed (byte* p = value) ImGuiNative.igTextUnformatted(p, p + value.Length);
        }
    }
}

/// <summary>One frame's numbers for <see cref="StatsText"/>.</summary>
internal readonly record struct StatsSample(int Fps, double FrameSeconds, double TimeScale, bool Paused, long FixedTick,
    int FixedSteps, int Entities, int WindowWidth, int WindowHeight, int Cameras,
    int DrawCalls3D = 0, int InstancedDraws = 0, int Instances = 0, int ShadowTiles = 0);

/// <summary>
/// Formats the stats lines as UTF-8 into one reused buffer, so the overlay builds its text without allocating
/// (rule 7). Each line is a span of the buffer, valid until the next <see cref="Format"/>; a line too long for its slot
/// is left empty.
/// </summary>
internal sealed class StatsText
{
    public const int LineCount = 7;

    /// <summary>The line with the 3D draw counts (<see cref="RenderStats"/>).</summary>
    public const int Line3D = 6;

    /// <summary>The bytes of a line its padded label takes; the value follows.</summary>
    public const int LabelLength = 11;
    private const int LineCapacity = 96;
    private readonly byte[] _buffer = new byte[LineCount * LineCapacity];
    private readonly int[] _lengths = new int[LineCount];

    public void Format(in StatsSample s)
    {
        // Literals are copied as UTF-8 and numbers formatted straight into the slot (TryFormat): Utf8.TryWrite's
        // interpolation handler allocates a little on every call.
        new LineWriter(this, 0).Text("FPS        ").Number(s.Fps).End();
        new LineWriter(this, 1).Text("Frame      ").Number(s.FrameSeconds * 1000, "F2").Text(" ms").End();
        var scale = new LineWriter(this, 2).Text("Time scale ").Number(s.TimeScale, "0.###");
        (s.Paused ? scale.Text("  PAUSED") : scale).End();
        new LineWriter(this, 3).Text("Fixed tick ").Number(s.FixedTick).Text("  (").Number(s.FixedSteps).Text("/frame)").End();
        new LineWriter(this, 4).Text("Entities   ").Number(s.Entities).End();
        new LineWriter(this, 5).Text("Window     ").Number(s.WindowWidth).Text("x").Number(s.WindowHeight).Text("  cameras ").Number(s.Cameras).End();
        new LineWriter(this, Line3D).Text("3D draws   ").Number(s.DrawCalls3D).Text("  instanced ").Number(s.InstancedDraws).Text(" (")
            .Number(s.Instances).Text(")  shadow tiles ").Number(s.ShadowTiles).End();
    }

    /// <summary>Writes one line into its slot; what doesn't fit is cut off.</summary>
    private readonly ref struct LineWriter
    {
        private readonly Span<byte> _slot;
        private readonly ref int _length;

        public LineWriter(StatsText owner, int index)
        {
            _slot = owner._buffer.AsSpan(index * LineCapacity, LineCapacity);
            _length = ref owner._lengths[index];
            _length = 0;
        }

        public LineWriter Text(string literal)
        {
            var room = _slot[Start()..];
            if (Encoding.UTF8.GetByteCount(literal) <= room.Length) _length += Encoding.UTF8.GetBytes(literal, room);
            return this;
        }

        public LineWriter Number<T>(T value, string? format = null) where T : IUtf8SpanFormattable
        {
            if (value.TryFormat(_slot[Start()..], out var written, format, CultureInfo.InvariantCulture)) _length += written;
            return this;
        }

        public void End() { }

        private int Start() => _length;
    }

    /// <summary>Line <paramref name="index"/> as UTF-8.</summary>
    public ReadOnlySpan<byte> Line(int index) => _buffer.AsSpan(index * LineCapacity, _lengths[index]);

}
