namespace Yeti.Steam.Tests;

/// <summary>An in-memory Steam: what the real client would store, plus counters, so tests can check every call.</summary>
internal sealed class FakeSteamApi : ISteamApi
{
    public bool LibraryPresent = true;
    public SteamInitResult InitResult = SteamInitResult.Ok;
    public bool RestartRequired;
    public bool CloudEnabled = true;
    public bool CloudRefusesWrites;
    public int StoreCalls, ShutdownCalls, RunFrames;
    public readonly HashSet<string> DefinedAchievements = ["ACH_WIN", "ACH_COLLECT"];
    public readonly HashSet<string> Unlocked = [];
    public readonly List<(string Id, uint Current, uint Max)> Progress = [];
    public readonly Dictionary<string, int> IntStats = new() { ["kills"] = 0 };
    public readonly Dictionary<string, float> FloatStats = new() { ["distance"] = 0 };
    public readonly Dictionary<string, string> Presence = [];
    public readonly List<string> OverlayCalls = [];
    public readonly SortedDictionary<string, (byte[] Data, long Time)> Cloud = new(StringComparer.Ordinal);
    public readonly Queue<SteamEvent> Events = new();
    public long Clock = 1_700_000_000;

    public bool TryLoad(out string? error)
    {
        error = LibraryPresent ? null : "steam_api64.dll not found";
        return LibraryPresent;
    }

    public bool RestartAppIfNecessary(uint appId) => RestartRequired;

    public SteamInitResult Init(out string? error)
    {
        error = InitResult == SteamInitResult.Ok ? null : "Steam client not running";
        return InitResult;
    }

    public void Shutdown() => ShutdownCalls++;
    public void RunFrame() => RunFrames++;
    public bool TryGetNextEvent(out SteamEvent e) => Events.TryDequeue(out e);
    public uint GetAppId() => 480;
    public ulong GetSteamId() => 76561197960287930;
    public string GetPersonaName() => "Tester";
    public string GetLanguage() => "english";

    public bool GetAchievement(string name, out bool achieved)
    {
        achieved = Unlocked.Contains(name);
        return DefinedAchievements.Contains(name);
    }

    public bool SetAchievement(string name) => DefinedAchievements.Contains(name) && (Unlocked.Add(name) || true);
    public bool ClearAchievement(string name) => DefinedAchievements.Contains(name) && (Unlocked.Remove(name) || true);

    public bool IndicateAchievementProgress(string name, uint current, uint max)
    {
        Progress.Add((name, current, max));
        return DefinedAchievements.Contains(name);
    }

    public bool GetStat(string name, out int value) => IntStats.TryGetValue(name, out value);
    public bool SetStat(string name, int value) => IntStats.ContainsKey(name) && (IntStats[name] = value) == value;
    public bool GetStat(string name, out float value) => FloatStats.TryGetValue(name, out value);
    public bool SetStat(string name, float value) => FloatStats.ContainsKey(name) && (FloatStats[name] = value) == value;

    public bool StoreWorks = true;

    public bool StoreStats()
    {
        StoreCalls++;
        return StoreWorks;
    }

    public bool SetRichPresence(string key, string? value)
    {
        if (value is null) Presence.Remove(key);
        else Presence[key] = value;
        return true;
    }

    public void ClearRichPresence() => Presence.Clear();
    public bool IsOverlayEnabled() => true;
    public void ActivateOverlay(string dialog) => OverlayCalls.Add(dialog);
    public void ActivateOverlayToStore(uint appId) => OverlayCalls.Add("store:" + appId);
    public void ActivateOverlayToWebPage(string url) => OverlayCalls.Add(url);
    public bool IsCloudEnabled() => CloudEnabled;

    public bool FileWrite(string name, ReadOnlySpan<byte> data)
    {
        if (CloudRefusesWrites) return false;
        Cloud[name] = (data.ToArray(), Clock++);
        return true;
    }

    public byte[]? FileRead(string name) => Cloud.TryGetValue(name, out var f) ? f.Data : null;
    public bool FileExists(string name) => Cloud.ContainsKey(name);
    public bool FileDelete(string name) => Cloud.Remove(name);
    public long GetFileTimestamp(string name) => Cloud.TryGetValue(name, out var f) ? f.Time : 0;
    public int GetFileCount() => Cloud.Count;
    public string? GetFileName(int index) => index >= 0 && index < Cloud.Count ? Cloud.Keys.ElementAt(index) : null;
}
