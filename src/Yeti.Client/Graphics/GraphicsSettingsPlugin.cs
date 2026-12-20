using System.Text;
using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Client;
using Yeti.Persistence;

namespace Yeti.Graphics;

/// <summary>
/// Saves and applies the player's <see cref="GraphicsSettings"/> (opt-in). Add it <b>before</b>
/// <see cref="ClientPlugin"/>, so the window opens with the saved size, mode, MSAA and backend; added after, everything
/// but MSAA and the backend still applies at the first frame, and those two wait for the next launch.
/// </summary>
/// <remarks>
/// <para>Adds <see cref="Settings{T}"/> of <see cref="GraphicsSettings"/> (key <see cref="Key"/>, saving only changes),
/// <see cref="ClientBackends"/> (<see cref="Backends"/>), <see cref="QualityTiers"/> (<see cref="Tiers"/>, or the
/// defaults), <see cref="RenderQuality"/> and <see cref="GraphicsSettingsState"/>. When the settings change
/// (<see cref="Settings{T}.Version"/>: a save, or <see cref="Settings{T}.NotifyChanged"/> for a preview), size, mode,
/// monitor, vsync, frame cap and quality apply at the next frame; MSAA and the backend are reported by
/// <see cref="GraphicsSettingsState.PendingRestart"/>.</para>
/// <para><b>Crash-loop guard.</b> Before opening a window on a backend the settings chose (not the game's default), it
/// stores the marker <see cref="PendingMarkerKey"/> and removes it once the first frame is presented, or at a clean
/// exit. If the marker is still there at the next launch, that backend failed to start (no Vulkan driver, say): the app
/// starts on the game's default, clears the setting, logs a warning and reports it as
/// <see cref="GraphicsSettingsState.BackendFallback"/>.</para>
/// </remarks>
public sealed class GraphicsSettingsPlugin : IPlugin
{
    /// <summary>The storage key of the crash-loop guard's marker: <c>settings/backend-pending</c>.</summary>
    public const string PendingMarkerKey = "settings/backend-pending";

    /// <summary>Where the settings are stored in <see cref="SaveGames.Storage"/>. Default <see cref="GraphicsSettings.DefaultKey"/>.</summary>
    public string Key { get; init; } = GraphicsSettings.DefaultKey;

    /// <summary>The backends the game ships, by name (<c>"raylib"</c> is always there): <c>Backends = { ["sdl3"] = Sdl3Backend.Create }</c>.</summary>
    public ClientBackends Backends { get; } = new();

    /// <summary>The quality tiers; null uses <see cref="QualityTiers.Defaults"/>.</summary>
    public QualityTiers? Tiers { get; init; }

    /// <inheritdoc />
    public void Build(App app)
    {
        app.AddSettings<GraphicsSettings>(Key, changesOnly: true);
        var settings = app.Resources.Get<Settings<GraphicsSettings>>();
        var saves = app.Resources.Get<SaveGames>();
        var log = app.CreateLogger<GraphicsSettingsPlugin>();
        var backends = app.Resources.GetOrInsert(() => Backends);
        var quality = app.Resources.GetOrInsert(() => new RenderQuality());
        var tiers = app.Resources.GetOrInsert(() => Tiers ?? new QualityTiers());
        tiers.Attach(app, quality);

        // The crash-loop guard: a marker left by the last launch means its backend never presented a frame.
        string? fallback = null;
        try
        {
            if (saves.Storage.TryRead(PendingMarkerKey, out var marker))
            {
                saves.Storage.Delete(PendingMarkerKey);
                if (LaunchGuard.LastLaunchUnclean?.Invoke(app) ?? true)
                {
                    fallback = Encoding.UTF8.GetString(marker).Trim();
                    log.LogWarning("The {Backend} backend didn't start at the last launch; starting on the game's default backend instead", fallback);
                    if (settings.Value.Backend != null)
                    {
                        settings.Value.Backend = null;
                        settings.Save();
                    }
                }
            }
        }
        catch (IOException e)
        {
            log.LogWarning("The graphics settings' backend marker couldn't be read or cleared ({Reason})", e.Message);
        }
        var requested = settings.Value.Backend;
        if (requested != null && !backends.Contains(requested))
        {
            log.LogWarning("The graphics settings ask for the backend '{Backend}', which this game doesn't register; using the default", requested);
            requested = null;
        }
        var state = app.Resources.Insert(new GraphicsSettingsState(settings, 0, ClientBackends.Raylib, fallback)
        {
            RequestedBackend = requested,
            Backends = backends,
            Storage = saves.Storage,
            Log = log,
        });
        if (app.Resources.TryGet<WindowConfig>(out var built))
        {
            // ClientPlugin was added first: the window opens with its own config; MSAA and the backend wait for a restart.
            var platform = app.Resources.TryGet<IPlatform>(out var p) ? p.Name : ClientBackends.Raylib;
            state.Launched(built, platform);
            log.LogInformation("GraphicsSettingsPlugin was added after ClientPlugin: saved MSAA and backend apply at the next launch");
        }

        var applier = new GraphicsApplier(settings, state, tiers);
        app.OnStartup(a =>
        {
            applier.Start(a.Resources.Get<Window>());
            a.AddSystem(Phase.First, new MarkerSystem(state), SystemOrder.Engine + 300);
            a.AddSystem(Phase.PostUpdate, new ApplySystem(applier), SystemOrder.Final);
        });
        app.OnShutdown(_ => state.ClearMarker()); // a clean exit, even before the first frame
    }

    private sealed class ApplySystem(GraphicsApplier applier) : GameSystem
    {
        protected override void OnUpdate() => applier.Update();
    }

    /// <summary>Removes the guard's marker at the start of the second frame: the first one was presented.</summary>
    private sealed class MarkerSystem(GraphicsSettingsState state) : GameSystem
    {
        private int _frames;

        protected override void OnUpdate()
        {
            if (++_frames == 2) state.ClearMarker();
        }
    }
}

/// <summary>
/// The seam for the crash reporter's session marker (CR3, D-075): set it to say whether the last launch ended without
/// a clean exit. Until then the backend guard relies on its own marker alone (treated as unclean whenever it is left).
/// </summary>
internal static class LaunchGuard
{
    /// <summary>Whether the last launch ended uncleanly; null (the default) assumes it did whenever the backend marker is left.</summary>
    internal static Func<App, bool>? LastLaunchUnclean { get; set; }
}

/// <summary>Applies <see cref="GraphicsSettings"/> to the <see cref="Window"/> and the quality tiers, changing only what changed.</summary>
internal sealed class GraphicsApplier(Settings<GraphicsSettings> settings, GraphicsSettingsState state, QualityTiers tiers)
{
    private Window? _window;
    private GraphicsSettings _applied = new();
    private int _version = -1;

    public void Start(Window window)
    {
        _window = window;
        // What the window config already carries (ClientPlugin applied WindowConfig.With) needn't be requested again.
        if (state.ConfigHasSettings) _applied = settings.Value.Clone();
        Update();
    }

    public void Update()
    {
        if (_window == null || settings.Version == _version) return;
        _version = settings.Version;
        Apply(settings.Value);
    }

    private void Apply(GraphicsSettings s)
    {
        var w = _window!;
        var config = state.Config;
        if ((s.Width, s.Height) != (_applied.Width, _applied.Height))
        {
            var width = s.Width ?? config?.Width;
            var height = s.Height ?? config?.Height;
            if (width > 0 && height > 0) w.SetSize(width.Value, height.Value);
        }
        if (s.Mode != _applied.Mode)
        {
            var mode = s.Mode ?? (config is { Fullscreen: true } c
                ? c.FullscreenMode == FullscreenMode.Exclusive ? WindowDisplayMode.Exclusive : WindowDisplayMode.Borderless
                : WindowDisplayMode.Windowed);
            w.Fullscreen = mode != WindowDisplayMode.Windowed;
            if (mode != WindowDisplayMode.Windowed) w.FullscreenMode = mode == WindowDisplayMode.Exclusive ? FullscreenMode.Exclusive : FullscreenMode.Borderless;
        }
        if (s.Monitor != _applied.Monitor && (s.Monitor ?? config?.Monitor) is { } monitor && monitor >= 0
            && (!w.IsOpen || monitor < w.Monitors.Count))
            w.MonitorIndex = monitor;
        if (s.VSync != _applied.VSync) w.VSync = s.VSync ?? config?.VSync ?? true;
        if (s.TargetFps != _applied.TargetFps) w.TargetFps = Math.Max(0, s.TargetFps ?? config?.TargetFps ?? 0);
        tiers.Set(s.Quality); // cheap, and the tier list may have changed
        _applied = s.Clone();
    }
}
