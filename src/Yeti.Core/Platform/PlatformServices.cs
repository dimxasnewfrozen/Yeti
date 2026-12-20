using Microsoft.Extensions.Logging;

namespace Yeti.Platform;

/// <summary>
/// Achievements, independent of any store (docs/design/shipping-essentials.md 5.1), so gameplay code never references
/// Steam or another platform. Get it from <see cref="App.Resources"/>: the built-in persistence plugin inserts a no-op
/// default (<see cref="NoAchievements"/>), and a platform plugin such as <c>Yeti.Steam</c>'s <c>SteamPlugin</c>
/// replaces it. A game can insert its own (a local achievements file, a console's API).
/// </summary>
/// <remarks>Ids are the platform's API names (<c>"ACH_WIN_ONE_GAME"</c>); the game owns the list.</remarks>
public interface IAchievements
{
    /// <summary>Whether a real achievements backend is connected (false for the no-op default, or when the store isn't running).</summary>
    bool IsAvailable { get; }

    /// <summary>Unlocks an achievement. Unlocking one that is already unlocked does nothing.</summary>
    void Unlock(string id);

    /// <summary>Whether an achievement is unlocked; false when unknown or unavailable.</summary>
    bool IsUnlocked(string id);

    /// <summary>Reports progress towards an achievement (the store may show it); reaching <paramref name="max"/> unlocks it.</summary>
    void SetProgress(string id, int current, int max);

    /// <summary>Locks an achievement again (for testing and debug menus).</summary>
    void Clear(string id);
}

/// <summary>
/// Rich presence: what the player is doing, shown to friends by the platform (<c>"status"</c> = <c>"In the forest"</c>).
/// Same pattern as <see cref="IAchievements"/>: a no-op default, replaced by a platform plugin.
/// </summary>
public interface IRichPresence
{
    /// <summary>Sets a key; a null or empty value removes it. Keys and their meaning are the platform's.</summary>
    void Set(string key, string? value);

    /// <summary>Removes every key.</summary>
    void Clear();
}

/// <summary>The default <see cref="IAchievements"/>: nothing is stored; each call is logged at Debug level.</summary>
public sealed class NoAchievements(ILogger? log = null) : IAchievements
{
    /// <inheritdoc/>
    public bool IsAvailable => false;

    /// <inheritdoc/>
    public void Unlock(string id) => log?.LogDebug("Achievement {Id} unlocked (no achievements backend)", id);

    /// <inheritdoc/>
    public bool IsUnlocked(string id) => false;

    /// <inheritdoc/>
    public void SetProgress(string id, int current, int max) =>
        log?.LogDebug("Achievement {Id} progress {Current}/{Max} (no achievements backend)", id, current, max);

    /// <inheritdoc/>
    public void Clear(string id) => log?.LogDebug("Achievement {Id} cleared (no achievements backend)", id);
}

/// <summary>The default <see cref="IRichPresence"/>: nothing is shown; each call is logged at Debug level.</summary>
public sealed class NoRichPresence(ILogger? log = null) : IRichPresence
{
    /// <inheritdoc/>
    public void Set(string key, string? value) => log?.LogDebug("Rich presence {Key} = {Value} (no platform)", key, value);

    /// <inheritdoc/>
    public void Clear() => log?.LogDebug("Rich presence cleared (no platform)");
}
