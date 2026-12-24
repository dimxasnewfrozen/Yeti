namespace Yeti.Steam;

/// <summary>
/// The Steam resource (<c>app.Resources.Get&lt;Steam&gt;()</c>), inserted by <see cref="SteamPlugin"/>: the user, the
/// overlay, stats and Steam's events. When Steam isn't available every member is safe to call and does nothing.
/// Gameplay should prefer the platform-neutral <see cref="Platform.IAchievements"/> and <see cref="Platform.IRichPresence"/>.
/// </summary>
public sealed class Steam
{
    private readonly ISteamApi? _api;

    internal Steam(ISteamApi? api, uint appId, SteamConfig config)
    {
        _api = api;
        AppId = appId;
        Overlay = new SteamOverlay(api);
        Stats = new SteamStats(api, config.StoreInterval);
    }

    /// <summary>Whether Steam initialized: the client is running, the library loaded and the app id is accepted.</summary>
    public bool IsAvailable => _api is not null;

    /// <summary>Why Steam isn't available (null when it is).</summary>
    public string? UnavailableReason { get; internal set; }

    /// <summary>The app id Steam reports (or the configured one when unavailable).</summary>
    public uint AppId { get; internal set; }

    /// <summary>The signed-in user.</summary>
    public SteamId UserId { get; internal set; }

    /// <summary>The user's display name ("" when unavailable).</summary>
    public string PersonaName { get; internal set; } = "";

    /// <summary>The game language the user picked in Steam (<c>"english"</c>; "" when unavailable).</summary>
    public string Language { get; internal set; } = "";

    /// <summary>The Steam overlay.</summary>
    public SteamOverlay Overlay { get; }

    /// <summary>Int and float stats, sent to Steam in batches.</summary>
    public SteamStats Stats { get; }

    /// <summary>Raised when Steam has sent the user's stats and achievements (the result is a Steam EResult; 1 is OK).</summary>
    public event Action<int>? StatsReceived;

    /// <summary>Raised when a friend joins through rich presence: the friend, and the <c>connect</c> value they used.</summary>
    public event Action<SteamId, string>? JoinRequested;

    /// <summary>Raised when Steam asks the game to quit (the client is shutting down). Whether and how to save and exit is the game's choice.</summary>
    public event Action? ShutdownRequested;

    internal void Dispatch(in SteamEvent e)
    {
        switch (e.Kind)
        {
            case SteamEventKind.OverlayActivated: Overlay.SetActive(e.Active); break;
            case SteamEventKind.UserStatsReceived: StatsReceived?.Invoke(e.Result); break;
            case SteamEventKind.JoinRequested: JoinRequested?.Invoke(new SteamId(e.SteamId), e.Text ?? ""); break;
            case SteamEventKind.Shutdown: ShutdownRequested?.Invoke(); break;
        }
    }
}

/// <summary>
/// The Steam overlay. It draws itself (Steam hooks the swapchain); Yeti reports when it opens and closes, and the
/// game decides whether to pause.
/// </summary>
public sealed class SteamOverlay
{
    private readonly ISteamApi? _api;

    internal SteamOverlay(ISteamApi? api) => _api = api;

    /// <summary>Whether the overlay is showing.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Whether the overlay is enabled for this game (false when Steam is unavailable, or the user turned it off).</summary>
    public bool IsEnabled => _api?.IsOverlayEnabled() ?? false;

    /// <summary>Raised when the overlay opens (true) or closes (false).</summary>
    public event Action<bool>? Activated;

    /// <summary>Opens the overlay on a page.</summary>
    public void Open(SteamOverlayPage page) => _api?.ActivateOverlay(page switch
    {
        SteamOverlayPage.Friends => "friends",
        SteamOverlayPage.Community => "community",
        SteamOverlayPage.Players => "players",
        SteamOverlayPage.Settings => "settings",
        SteamOverlayPage.OfficialGameGroup => "officialgamegroup",
        SteamOverlayPage.Stats => "stats",
        _ => "achievements",
    });

    /// <summary>Opens the overlay on an app's store page (a DLC, a sequel).</summary>
    public void OpenStore(uint appId) => _api?.ActivateOverlayToStore(appId);

    /// <summary>Opens the overlay's web browser on <paramref name="url"/>.</summary>
    public void OpenUrl(string url)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);
        _api?.ActivateOverlayToWebPage(url);
    }

    internal void SetActive(bool active)
    {
        if (IsActive == active) return;
        IsActive = active;
        Activated?.Invoke(active);
    }
}

/// <summary>
/// Steam user stats (int and float, defined on the Steamworks partner site). Changes are kept by Steam's client right
/// away and sent to the servers in a batch: at most every <see cref="SteamConfig.StoreInterval"/> seconds, on the next
/// frame after an achievement changes, on <see cref="Flush"/>, and at shutdown.
/// </summary>
public sealed class SteamStats
{
    private readonly ISteamApi? _api;
    private readonly double _interval;
    private double _sinceStore;
    private bool _dirty;
    private bool _urgent;

    internal SteamStats(ISteamApi? api, double interval)
    {
        _api = api;
        _interval = interval;
    }

    /// <summary>Reads an int stat; false when it doesn't exist or Steam is unavailable.</summary>
    public bool TryGet(string name, out int value)
    {
        value = 0;
        return _api is not null && _api.GetStat(name, out value);
    }

    /// <summary>Reads a float stat; false when it doesn't exist or Steam is unavailable.</summary>
    public bool TryGet(string name, out float value)
    {
        value = 0;
        return _api is not null && _api.GetStat(name, out value);
    }

    /// <summary>Sets an int stat; false when it doesn't exist (or isn't an int) or Steam is unavailable.</summary>
    public bool Set(string name, int value) => Changed(_api?.SetStat(name, value) ?? false, urgent: false);

    /// <summary>Sets a float stat; false when it doesn't exist (or isn't a float) or Steam is unavailable.</summary>
    public bool Set(string name, float value) => Changed(_api?.SetStat(name, value) ?? false, urgent: false);

    /// <summary>Sends pending changes on the next frame instead of waiting for the interval.</summary>
    public void Store()
    {
        if (_dirty) _urgent = true;
    }

    /// <summary>Sends pending changes now. If Steam doesn't take them, they stay pending and are sent again after the interval.</summary>
    public void Flush()
    {
        if (!_dirty || _api is null) return;
        _dirty = !_api.StoreStats();
        _urgent = false;
        _sinceStore = 0;
    }

    /// <summary>Whether changes are waiting to be sent.</summary>
    public bool HasPendingChanges => _dirty;

    internal bool Changed(bool ok, bool urgent)
    {
        if (ok)
        {
            _dirty = true;
            _urgent |= urgent;
        }
        return ok;
    }

    internal void Tick(double delta)
    {
        _sinceStore += delta;
        if (_dirty && (_urgent || _sinceStore >= _interval)) Flush();
    }
}
