using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Yeti.Platform;

namespace Yeti.Steam;

/// <summary>
/// Connects the game to Steam (docs/design/shipping-essentials.md 5): achievements and stats, rich presence, the
/// overlay, and cloud saves through <see cref="SteamCloudStorage"/>. Opt-in, never added by default:
/// <c>app.AddPlugin(new SteamPlugin(new SteamConfig { AppId = 480 }))</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Without Steam</b> (no client running, no <c>steam_api</c> library, a wrong app id, a headless server) the plugin
/// logs one warning, <see cref="Steam.IsAvailable"/> is false and every service is a no-op, unless
/// <see cref="SteamConfig.Required"/> asks for an error instead. The library is loaded only here, so a project that
/// references <c>Yeti.Steam</c> without adding the plugin never touches it.
/// </para>
/// <para>
/// <b>With Steam</b> it replaces the default <see cref="IAchievements"/> and <see cref="IRichPresence"/>, pumps Steam's
/// callbacks once per frame in <see cref="Phase.First"/>, sends stats in batches, and shuts Steam down with the app.
/// </para>
/// <para>
/// <b>What ships:</b> <c>Yeti.Steam.dll</c> and Valve's library, which the developer copies from their own Steamworks
/// SDK (D-075's exception: never stored in Yeti's repo, packages or CI artifacts).
/// </para>
/// </remarks>
public sealed class SteamPlugin : IPlugin
{
    private readonly ISteamApi _api;

    /// <summary>Creates the plugin.</summary>
    public SteamPlugin(SteamConfig config)
        : this(config, new SteamNativeApi(config?.LibraryPath))
    {
    }

    internal SteamPlugin(SteamConfig config, ISteamApi api)
    {
        ArgumentNullException.ThrowIfNull(config);
        Config = config;
        _api = api;
    }

    /// <summary>The plugin's settings.</summary>
    public SteamConfig Config { get; }

    /// <inheritdoc/>
    public void Build(App app)
    {
        var log = app.CreateLogger<SteamPlugin>();
        if (!_api.TryLoad(out var loadError))
        {
            Unavailable(app, log, loadError ?? "the Steam library couldn't be loaded");
            return;
        }

        var restart = Config.RestartIfNotLaunchedBySteam ?? IsOptimizedBuild();
        if (restart && Config.AppId != 0 && _api.RestartAppIfNecessary(Config.AppId))
        {
            log.LogInformation("Not launched by Steam: Steam relaunches app {AppId}; this instance exits", Config.AppId);
            var steam = new Steam(null, Config.AppId, Config) { UnavailableReason = "relaunching through Steam" };
            app.Resources.Insert(steam);
            app.OnStartup(a => a.RequestExit());
            return;
        }

        var result = _api.Init(out var initError);
        if (result != SteamInitResult.Ok)
        {
            Unavailable(app, log, $"SteamAPI_InitFlat failed ({result}){(string.IsNullOrEmpty(initError) ? "" : ": " + initError)}");
            return;
        }

        var resource = new Steam(_api, _api.GetAppId(), Config)
        {
            UserId = new SteamId(_api.GetSteamId()),
            PersonaName = _api.GetPersonaName(),
            Language = _api.GetLanguage(),
        };
        app.Resources.Insert(resource);
        app.Resources.Insert<IAchievements>(new SteamAchievements(_api, resource.Stats));
        app.Resources.Insert<IRichPresence>(new SteamRichPresence(_api, log));
        if (app.Config.SaveStorage is SteamCloudStorage cloud) cloud.Attach(_api, log);
        app.AddSystem(Phase.First, new SteamPump(_api, resource), SystemOrder.Engine);
        app.OnShutdown(_ =>
        {
            resource.Stats.Flush();
            _api.Shutdown();
        });
        log.LogInformation("Steam ready: app {AppId}, user {User}", resource.AppId, resource.UserId);
    }

    private void Unavailable(App app, ILogger log, string reason)
    {
        if (Config.Required)
            throw new InvalidOperationException($"Steam is required (SteamConfig.Required) but unavailable: {reason}. Start the Steam client, check the app id, and copy Valve's steam_api library next to the game.");
        log.LogWarning("Steam unavailable, its services are no-ops: {Reason}", reason);
        app.Resources.Insert(new Steam(null, Config.AppId, Config) { UnavailableReason = reason });
    }

    /// <summary>Whether the game was built optimized (Release): its entry assembly doesn't disable the JIT optimizer.</summary>
    private static bool IsOptimizedBuild()
    {
        var debuggable = Assembly.GetEntryAssembly()?.GetCustomAttribute<DebuggableAttribute>();
        return debuggable is null || !debuggable.IsJITOptimizerDisabled;
    }

    /// <summary>Pumps Steam's callbacks and the stats batch, once per frame.</summary>
    private sealed class SteamPump(ISteamApi api, Steam steam) : GameSystem
    {
        protected override void OnUpdate()
        {
            api.RunFrame();
            while (api.TryGetNextEvent(out var e)) steam.Dispatch(e);
            steam.Stats.Tick(App.Time.RealDelta);
        }
    }
}

/// <summary><see cref="IAchievements"/> on Steam user stats; changes go out with the next stats batch (the next frame).</summary>
internal sealed class SteamAchievements(ISteamApi api, SteamStats stats) : IAchievements
{
    public bool IsAvailable => true;

    public void Unlock(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (api.GetAchievement(id, out var achieved) && achieved) return;
        stats.Changed(api.SetAchievement(id), urgent: true);
    }

    public bool IsUnlocked(string id) => api.GetAchievement(id, out var achieved) && achieved;

    public void SetProgress(string id, int current, int max)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        if (max <= 0) throw new ArgumentOutOfRangeException(nameof(max), "max must be positive.");
        current = Math.Clamp(current, 0, max);
        if (current >= max) Unlock(id);
        else api.IndicateAchievementProgress(id, (uint)current, (uint)max);
    }

    public void Clear(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        stats.Changed(api.ClearAchievement(id), urgent: true);
    }
}

/// <summary><see cref="IRichPresence"/> on <c>ISteamFriends::SetRichPresence</c>.</summary>
internal sealed class SteamRichPresence(ISteamApi api, ILogger log) : IRichPresence
{
    public void Set(string key, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!api.SetRichPresence(key, string.IsNullOrEmpty(value) ? null : value))
            log.LogDebug("Steam refused rich presence {Key} (keys are at most 64 bytes, values 256, 30 keys per user)", key);
    }

    public void Clear() => api.ClearRichPresence();
}
