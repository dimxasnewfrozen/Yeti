using System.Buffers.Binary;
using System.Text;
using Xunit;
using Yeti.Persistence;
using Yeti.Platform;
using Yeti.Testing;

namespace Yeti.Steam.Tests;

public class SteamTests
{
    private static readonly SteamConfig Config = new() { AppId = 480, RestartIfNotLaunchedBySteam = false, StoreInterval = 10 };

    private static TestApp Create(FakeSteamApi api, SteamConfig? config = null, ISaveStorage? saves = null) =>
        TestApp.Create(new TestAppOptions { Saves = saves }, app => app.AddPlugin(new SteamPlugin(config ?? Config, api)));

    [Fact]
    public void Without_the_plugin_the_platform_services_are_no_ops()
    {
        using var t = TestApp.Create();
        var achievements = t.Get<IAchievements>();
        Assert.False(achievements.IsAvailable);
        achievements.Unlock("ACH_WIN");
        Assert.False(achievements.IsUnlocked("ACH_WIN"));
        t.Get<IRichPresence>().Set("status", "Menu");
    }

    [Fact]
    public void No_steam_client_is_a_graceful_no_op()
    {
        var api = new FakeSteamApi { InitResult = SteamInitResult.NoSteamClient };
        using var t = Create(api);
        var steam = t.Get<Steam>();
        Assert.False(steam.IsAvailable);
        Assert.Contains("NoSteamClient", steam.UnavailableReason);
        Assert.False(t.Get<IAchievements>().IsAvailable);           // the default stays
        steam.Overlay.Open(SteamOverlayPage.Friends);
        Assert.False(steam.Stats.Set("kills", 3));
        t.Step(3);
        Assert.Equal(0, api.RunFrames);                               // nothing is pumped
        Assert.Contains(t.Log.Entries, e => e.Message.Contains("Steam unavailable"));
    }

    [Fact]
    public void Missing_library_on_a_headless_app_is_a_graceful_no_op()
    {
        // The real binding: steam_api isn't next to the test assembly (Yeti never ships it).
        using var t = TestApp.Create(app => app.AddPlugin(new SteamPlugin(Config with { LibraryPath = "no-such-steam_api" })));
        Assert.False(t.Get<Steam>().IsAvailable);
        Assert.Contains("not found", t.Get<Steam>().UnavailableReason);
        t.Step(2);
    }

    [Fact]
    public void Required_turns_unavailable_into_an_error()
    {
        var api = new FakeSteamApi { LibraryPresent = false };
        var e = Assert.Throws<InvalidOperationException>(() => Create(api, Config with { Required = true }));
        Assert.Contains("steam_api", e.Message);
    }

    [Fact]
    public void Steam_resource_reports_the_user()
    {
        var api = new FakeSteamApi();
        using var t = Create(api);
        var steam = t.Get<Steam>();
        Assert.True(steam.IsAvailable);
        Assert.Equal(480u, steam.AppId);
        Assert.Equal(76561197960287930ul, steam.UserId.Value);
        Assert.Equal("Tester", steam.PersonaName);
        Assert.Equal("english", steam.Language);
    }

    [Fact]
    public void Achievement_unlock_is_stored_on_the_next_frame()
    {
        var api = new FakeSteamApi();
        using var t = Create(api);
        var achievements = t.Get<IAchievements>();
        Assert.True(achievements.IsAvailable);
        Assert.False(achievements.IsUnlocked("ACH_WIN"));

        achievements.Unlock("ACH_WIN");
        Assert.True(achievements.IsUnlocked("ACH_WIN"));
        Assert.Equal(0, api.StoreCalls);
        t.Step();
        Assert.Equal(1, api.StoreCalls);

        achievements.Unlock("ACH_WIN");                                // already unlocked: nothing to send
        t.Step();
        Assert.Equal(1, api.StoreCalls);

        achievements.SetProgress("ACH_COLLECT", 3, 10);
        Assert.Equal(("ACH_COLLECT", 3u, 10u), api.Progress.Single());
        achievements.SetProgress("ACH_COLLECT", 10, 10);               // reaching max unlocks
        Assert.True(achievements.IsUnlocked("ACH_COLLECT"));
        achievements.Clear("ACH_COLLECT");
        Assert.False(achievements.IsUnlocked("ACH_COLLECT"));
    }

    [Fact]
    public void Stats_are_batched_and_flushed_at_shutdown()
    {
        var api = new FakeSteamApi();
        var t = Create(api, Config with { StoreInterval = 0.5 }); // frames are clamped to AppConfig.MaxFrameDelta
        var stats = t.Get<Steam>().Stats;
        Assert.True(stats.Set("kills", 5));
        Assert.True(stats.Set("distance", 2.5f));
        Assert.False(stats.Set("unknown", 1));
        Assert.True(stats.TryGet("kills", out int kills) && kills == 5);
        t.Frame(0.2).Frame(0.2);
        Assert.Equal(0, api.StoreCalls);
        t.Frame(0.2);                                                   // past the 0.5 s interval
        Assert.Equal(1, api.StoreCalls);
        t.Frame(5);
        Assert.Equal(1, api.StoreCalls);                                // nothing pending

        stats.Set("kills", 6);
        t.Dispose();                                                    // flushed, then Steam shut down
        Assert.Equal(2, api.StoreCalls);
        Assert.Equal(1, api.ShutdownCalls);
    }

    [Fact]
    public void Stats_that_fail_to_send_are_sent_again()
    {
        var api = new FakeSteamApi { StoreWorks = false };
        using var t = Create(api, Config with { StoreInterval = 0.5 });
        var stats = t.Get<Steam>().Stats;
        stats.Set("kills", 5);
        stats.Flush();
        Assert.True(stats.HasPendingChanges);
        api.StoreWorks = true;
        t.Frame(0.2).Frame(0.2).Frame(0.2);
        Assert.False(stats.HasPendingChanges);
        Assert.Equal(2, api.StoreCalls);
    }

    [Fact]
    public void Rich_presence_and_overlay()
    {
        var api = new FakeSteamApi();
        using var t = Create(api);
        var presence = t.Get<IRichPresence>();
        presence.Set("status", "In the forest");
        Assert.Equal("In the forest", api.Presence["status"]);
        presence.Set("status", null);
        Assert.Empty(api.Presence);

        var steam = t.Get<Steam>();
        var seen = new List<bool>();
        steam.Overlay.Activated += seen.Add;
        api.Events.Enqueue(new SteamEvent(SteamEventKind.OverlayActivated, Active: true));
        t.Step();
        Assert.True(steam.Overlay.IsActive);
        api.Events.Enqueue(new SteamEvent(SteamEventKind.OverlayActivated, Active: false));
        t.Step();
        Assert.Equal([true, false], seen);

        steam.Overlay.Open(SteamOverlayPage.Achievements);
        steam.Overlay.OpenStore(1234);
        steam.Overlay.OpenUrl("https://example.com");
        Assert.Equal(["achievements", "store:1234", "https://example.com"], api.OverlayCalls);

        (SteamId Friend, string Connect)? join = null;
        steam.JoinRequested += (friend, connect) => join = (friend, connect);
        api.Events.Enqueue(new SteamEvent(SteamEventKind.JoinRequested, SteamId: 42, Text: "+connect lobby1"));
        t.Step();
        Assert.Equal((new SteamId(42), "+connect lobby1"), join);
    }

    [Fact]
    public void Restart_through_steam_exits_the_app()
    {
        var api = new FakeSteamApi { RestartRequired = true };
        using var t = Create(api, Config with { RestartIfNotLaunchedBySteam = true });
        Assert.False(t.App.IsRunning);
        Assert.False(t.Get<Steam>().IsAvailable);
    }

    [Fact]
    public void Cloud_save_round_trip()
    {
        var api = new FakeSteamApi();
        var cloud = new SteamCloudStorage(new MemorySaveStorage());
        using (var t = Create(api, saves: cloud))
        {
            Assert.True(cloud.IsCloudActive);
            t.Get<SaveGames>().Storage.Write("saves/slot1.json", "{\"level\":3}"u8);
            cloud.Write("settings/graphics.json", "{}"u8);                 // per machine: stays local
        }
        Assert.Equal("{\"level\":3}", Encoding.UTF8.GetString(api.Cloud["saves/slot1.json"].Data));
        Assert.False(api.Cloud.ContainsKey("settings/graphics.json"));

        // Another machine: empty local storage, the same Steam Cloud. The save is copied down when Steam connects.
        var local = new MemorySaveStorage();
        var other = new SteamCloudStorage(local);
        using (var t = Create(api, saves: other))
        {
            Assert.True(local.Exists("saves/slot1.json"));
            Assert.True(other.TryRead("saves/slot1.json", out var data));
            Assert.Equal("{\"level\":3}", Encoding.UTF8.GetString(data));
            Assert.Contains("saves/slot1.json", other.List("saves"));
            Assert.True(other.Delete("saves/slot1.json"));
            Assert.Empty(api.Cloud);
        }
    }

    [Fact]
    public void Cloud_storage_without_steam_is_the_local_storage()
    {
        var local = new MemorySaveStorage();
        var cloud = new SteamCloudStorage(local);
        using var t = Create(new FakeSteamApi { InitResult = SteamInitResult.FailedGeneric }, saves: cloud);
        Assert.False(cloud.IsCloudActive);
        cloud.Write("saves/a.json", "1"u8);
        Assert.Equal("1", local.GetText("saves/a.json"));
    }

    [Fact]
    public void Cloud_quota_failure_reports_after_the_local_write()
    {
        var api = new FakeSteamApi { CloudRefusesWrites = true };
        var local = new MemorySaveStorage();
        var cloud = new SteamCloudStorage(local);
        using var t = Create(api, saves: cloud);
        Assert.Throws<IOException>(() => cloud.Write("saves/a.json", "1"u8));
        Assert.Equal("1", local.GetText("saves/a.json"));
    }

    [Fact]
    public void Cloud_names_that_escape_are_ignored()
    {
        var api = new FakeSteamApi();
        api.Cloud["saves/../../evil.json"] = ("x"u8.ToArray(), api.Clock);
        var local = new MemorySaveStorage();
        using var t = Create(api, saves: new SteamCloudStorage(local));
        Assert.Empty(local.Keys);
    }

    [Theory]
    [InlineData(true, 16)]
    [InlineData(false, 12)]
    public void Callback_structs_parse_with_each_platform_pack(bool largePack, int userOffset)
    {
        var stats = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(stats.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(stats.AsSpan(userOffset), 99);
        Assert.True(SteamCallbacks.TryParse(SteamCallbacks.UserStatsReceived, stats, largePack, out var e));
        Assert.Equal((SteamEventKind.UserStatsReceived, 1, 99ul), (e.Kind, e.Result, e.SteamId));

        Assert.True(SteamCallbacks.TryParse(SteamCallbacks.GameOverlayActivated, [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], largePack, out e));
        Assert.True(e.Active);

        var join = new byte[8 + 256];
        BinaryPrimitives.WriteUInt64LittleEndian(join, 7);
        "+connect 1.2.3.4"u8.CopyTo(join.AsSpan(8));
        Assert.True(SteamCallbacks.TryParse(SteamCallbacks.GameRichPresenceJoinRequested, join, largePack, out e));
        Assert.Equal("+connect 1.2.3.4", e.Text);

        Assert.False(SteamCallbacks.TryParse(SteamCallbacks.UserStatsReceived, new byte[10], largePack, out _)); // too short
        Assert.False(SteamCallbacks.TryParse(12345, [], largePack, out _));
    }

    [Fact]
    public void Steam_assembly_exposes_no_third_party_types()
    {
        Assert.Empty(SdkBoundary.FindViolations(typeof(SteamPlugin).Assembly));
    }
}
