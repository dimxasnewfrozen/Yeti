namespace Yeti.Steam;

/// <summary>How <see cref="ISteamApi.Init"/> went (Valve's ESteamAPIInitResult, plus the library being absent).</summary>
internal enum SteamInitResult
{
    Ok = 0,
    FailedGeneric = 1,
    NoSteamClient = 2,
    VersionMismatch = 3,
    NoLibrary = 100,
}

/// <summary>The callbacks Yeti handles, parsed out of Valve's structs.</summary>
internal enum SteamEventKind
{
    None,
    OverlayActivated,
    UserStatsReceived,
    UserStatsStored,
    JoinRequested,
    Shutdown,
}

/// <summary>One parsed callback. <see cref="Text"/> is only set for <see cref="SteamEventKind.JoinRequested"/>.</summary>
internal readonly record struct SteamEvent(SteamEventKind Kind, bool Active = false, int Result = 0, ulong SteamId = 0, string? Text = null);

/// <summary>
/// The seam between Yeti.Steam and Valve's flat C API (docs/design/shipping-essentials.md 5.1), like <c>ISdlGpu</c>
/// for SDL3: <see cref="SteamNativeApi"/> P/Invokes <c>steam_api</c>, and the tests run against a fake. One method per
/// flat-API call Yeti uses, with Yeti's types; nothing here allocates per frame unless a callback carries text.
/// </summary>
internal interface ISteamApi
{
    /// <summary>Loads the native library; false (with a reason) when it isn't there. Called once, before anything else.</summary>
    bool TryLoad(out string? error);

    bool RestartAppIfNecessary(uint appId);
    SteamInitResult Init(out string? error);
    void Shutdown();

    /// <summary>Pumps manual dispatch (<c>SteamAPI_ManualDispatch_RunFrame</c>).</summary>
    void RunFrame();

    /// <summary>The next pending callback Yeti handles (others are skipped and freed); false when none is left.</summary>
    bool TryGetNextEvent(out SteamEvent e);

    uint GetAppId();
    ulong GetSteamId();
    string GetPersonaName();
    string GetLanguage();

    bool GetAchievement(string name, out bool achieved);
    bool SetAchievement(string name);
    bool ClearAchievement(string name);
    bool IndicateAchievementProgress(string name, uint current, uint max);
    bool GetStat(string name, out int value);
    bool SetStat(string name, int value);
    bool GetStat(string name, out float value);
    bool SetStat(string name, float value);
    bool StoreStats();

    bool SetRichPresence(string key, string? value);
    void ClearRichPresence();
    bool IsOverlayEnabled();
    void ActivateOverlay(string dialog);
    void ActivateOverlayToStore(uint appId);
    void ActivateOverlayToWebPage(string url);

    bool IsCloudEnabled();
    bool FileWrite(string name, ReadOnlySpan<byte> data);
    /// <summary>Reads a cloud file; null when it doesn't exist or can't be read.</summary>
    byte[]? FileRead(string name);
    bool FileExists(string name);
    bool FileDelete(string name);
    /// <summary>Unix seconds of the last write; 0 when unknown.</summary>
    long GetFileTimestamp(string name);
    int GetFileCount();
    string? GetFileName(int index);
}
