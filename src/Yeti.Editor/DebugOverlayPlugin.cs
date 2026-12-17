using System.Runtime.InteropServices;
using ImGuiNET;
using rlImGui_cs;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Input;

namespace Yeti.Editor;

/// <summary>
/// Sets up Dear ImGui on the raylib window and shows a stats overlay (toggled with <see cref="DebugOverlayConfig.ToggleKey"/>,
/// F1 by default). Requires <see cref="ClientPlugin"/>; add it after.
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

    /// <summary>The options.</summary>
    public DebugOverlayConfig Config { get; }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (!app.HasPlugin<ClientPlugin>())
            throw new InvalidOperationException($"{nameof(DebugOverlayPlugin)} requires {nameof(ClientPlugin)} to be added first.");

        var layers = app.Resources.GetOrInsert(() => new ImGuiLayers());
        var iniPath = IntPtr.Zero;
        app.OnStartup(a =>
        {
            rlImGui.Setup(darkTheme: Config.DarkTheme, enableDocking: true);
            UiScaling.CaptureBaseStyle();
            iniPath = SetLayoutFile(Config.LayoutFile);
            a.AddSystem(Phase.RenderUI, new ImGuiFrameSystem(a, layers, Config), SystemOrder.Final); // after the client's screen pass
        });
        app.OnShutdown(_ =>
        {
            rlImGui.Shutdown(); // saves the layout file, so the path is freed after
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

    private sealed class ImGuiFrameSystem(App app, ImGuiLayers layers, DebugOverlayConfig config) : GameSystem
    {
        private readonly InputDevices _devices = app.Resources.Get<InputDevices>();
        private readonly Window _window = app.Resources.Get<Window>();
        private readonly StatsView _stats = new(app);
        private readonly string _hint = config.ToggleKey == Key.None ? "" : config.ToggleKey + " to hide";
        private bool _visible = config.StartVisible;

        protected override void OnUpdate()
        {
            // The raylib input backend drains raylib's char queue in First (into InputDevices.Text), so rlImGui's own
            // GetCharPressed loop in Begin finds it empty: hand ImGui the typed characters here instead (no doubling).
            var typed = _devices.Text;
            if (!typed.IsEmpty)
            {
                var input = ImGui.GetIO();
                for (var i = 0; i < typed.Length; i++)
                    input.AddInputCharacterUTF16(typed[i]);
            }

            // Display scale × the overlay's and the editor's UI scale; fonts and style are rebuilt only when it changes.
            var scale = _window.ContentScale * config.UiScale * layers.Scale;
            if (UiScaling.Differs(scale)) UiScaling.Apply(scale);

            rlImGui.Begin();
            var io = ImGui.GetIO();
            if (config.ToggleKey != Key.None && _devices.WasKeyPressed(config.ToggleKey) && !io.WantTextInput)
                _visible = !_visible;

            var list = layers.List;
            for (var i = 0; i < list.Count; i++)
                list[i].Draw();
            if (_visible && !layers.HideOverlay) DrawOverlay();

            _devices.MouseCapturedByUI = io.WantCaptureMouse || layers.CaptureInput;
            _devices.KeyboardCapturedByUI = io.WantCaptureKeyboard || layers.CaptureInput;
            _devices.GamepadCapturedByUI = layers.CaptureInput; // ImGui doesn't navigate with pads; only the edit view takes them

            rlImGui.End();
        }

        private void DrawOverlay()
        {
            ImGui.SetNextWindowPos(new System.Numerics.Vector2(UiScaling.Px(10)), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowBgAlpha(0.75f);
            if (ImGui.Begin("Yeti", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoDocking))
            {
                _stats.Draw();
                if (_hint.Length > 0) ImGui.TextDisabled(_hint);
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

    public void Draw()
    {
        var time = app.Time;
        ImGui.Text($"FPS        {Raylib_cs.Raylib.GetFPS()}");
        ImGui.Text($"Frame      {time.RealDelta * 1000:F2} ms");
        ImGui.Text($"Time scale {time.Scale:0.###}{(time.Paused ? "  PAUSED" : "")}");
        ImGui.Text($"Fixed tick {time.FixedTick}  ({time.FixedStepsThisFrame}/frame)");
        ImGui.Text($"Entities   {app.World.Count}");
        ImGui.Text($"Window     {_window.Width}x{_window.Height}  cameras {_cameras.Count}");
    }
}
