using Platformer;
using Yeti;
using Yeti.Platform;

/// <summary>
/// Achievements and rich presence through the platform services (M21 ST2). The calls always run: without
/// <c>--steam</c> they reach Core's no-op defaults, and with it, <c>Yeti.Steam</c>'s implementations. The ids are those of
/// Valve's test app 480 (Spacewar), which every Steam account can run.
/// </summary>
internal static class SteamHooks
{
    /// <summary>The flag that adds <c>SteamPlugin</c>.</summary>
    public const string Flag = "--steam";

    /// <summary>
    /// With <c>--steam</c>, adds Steam for app 480. Valve's library is found next to the game (a publish with
    /// <c>YetiSteamSdk</c> copies it there) or in the SDK named by <c>YETI_STEAM_SDK</c>, for <c>dotnet run</c>.
    /// </summary>
    public static void Add(App app, string[] args)
    {
        if (!args.Contains(Flag)) return;
        app.AddPlugin(new Yeti.Steam.SteamPlugin(new Yeti.Steam.SteamConfig
        {
            AppId = 480,
            RestartIfNotLaunchedBySteam = false, // steam_appid.txt (dev only) makes Steam accept a launch from here
            LibraryPath = LibraryFromSdk(),
        }));
    }

    /// <summary>Connects the game's events to the platform services: call at startup.</summary>
    public static void Connect(App app)
    {
        var achievements = app.Resources.Get<IAchievements>();
        var presence = app.Resources.Get<IRichPresence>();
        var events = app.Resources.Get<GameEvents>();
        events.LevelStarted += level => presence.Set("status", $"Level {level.Number}");
        events.GoalReached += () => achievements.Unlock("ACH_WIN_ONE_GAME");
    }

    private static string? LibraryFromSdk()
    {
        var sdk = Environment.GetEnvironmentVariable("YETI_STEAM_SDK");
        if (string.IsNullOrEmpty(sdk)) return null;
        var bin = Directory.Exists(Path.Combine(sdk, "sdk")) ? Path.Combine(sdk, "sdk", "redistributable_bin") : Path.Combine(sdk, "redistributable_bin");
        var file = OperatingSystem.IsWindows() ? Path.Combine("win64", "steam_api64.dll")
            : OperatingSystem.IsMacOS() ? Path.Combine("osx", "libsteam_api.dylib") : Path.Combine("linux64", "libsteam_api.so");
        var path = Path.Combine(bin, file);
        return File.Exists(path) ? path : null;
    }
}
