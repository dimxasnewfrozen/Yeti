namespace Yeti.Steam;

/// <summary>Settings for <see cref="SteamPlugin"/>.</summary>
public sealed record SteamConfig
{
    /// <summary>The game's Steam app id. 480 is Valve's test app (Spacewar), for development.</summary>
    public uint AppId { get; init; }

    /// <summary>
    /// Whether a game not launched by Steam asks Steam to relaunch it and exits
    /// (<c>SteamAPI_RestartAppIfNecessary</c>). Null (the default) means on in optimized (Release) builds and off in
    /// Debug, so running from the IDE works.
    /// </summary>
    public bool? RestartIfNotLaunchedBySteam { get; init; }

    /// <summary>
    /// Whether Steam must be available (default false). False: without Steam (no client running, no library, a wrong
    /// app id) the plugin logs a warning and every service is a no-op. True: the plugin throws with a readable message.
    /// </summary>
    public bool Required { get; init; }

    /// <summary>How often changed stats and achievements are sent to Steam at most, in seconds (default 10). Unlocks go out on the next frame.</summary>
    public double StoreInterval { get; init; } = 10;

    /// <summary>
    /// Where Valve's library is; null (the default) loads <c>steam_api64.dll</c>, <c>libsteam_api.so</c> or
    /// <c>libsteam_api.dylib</c> from the app's folder, where the publish step copies it from the developer's SDK.
    /// </summary>
    public string? LibraryPath { get; init; }
}

/// <summary>A Steam user id (a 64-bit CSteamID).</summary>
/// <param name="Value">The 64-bit id; 0 when unknown.</param>
public readonly record struct SteamId(ulong Value)
{
    /// <summary>Whether the id is set.</summary>
    public bool IsValid => Value != 0;

    /// <inheritdoc/>
    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>The pages <see cref="SteamOverlay.Open"/> can show.</summary>
public enum SteamOverlayPage
{
    /// <summary>The friends list.</summary>
    Friends,

    /// <summary>The community hub.</summary>
    Community,

    /// <summary>Players met recently.</summary>
    Players,

    /// <summary>Steam settings.</summary>
    Settings,

    /// <summary>The game's official group.</summary>
    OfficialGameGroup,

    /// <summary>The player's stats for this game.</summary>
    Stats,

    /// <summary>The player's achievements for this game.</summary>
    Achievements,
}
