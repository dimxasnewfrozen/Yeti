using System.Diagnostics;
using System.Reflection;
using LiteNetLib;
using Microsoft.Extensions.Logging;
using Yeti.Assets;
using Yeti.Systems;

namespace Yeti.Net.Tests;

/// <summary>
/// Hosts server and client <see cref="App"/>s in one process on loopback. Every server listens on a free port
/// (port 0). <see cref="Frame"/> steps every app once with <see cref="Dt"/>, paced to the wall clock (the network
/// layer measures time with a real clock, so simulated and real time must agree); <see cref="RunUntil"/> polls a
/// condition after each frame with a wall-clock timeout. Disposing shuts every app down, clients first.
/// </summary>
internal sealed class NetHarness : IDisposable
{
    public const double Dt = 1.0 / 60;
    public const string GameId = "yeti.tests";

    /// <summary>
    /// The disconnect timeout (seconds) of both sides, far above the engine's default of 5: a busy CI machine can take that
    /// long over a few seconds of frames, and would drop connections a test needs. A test of timeouts sets its own.
    /// </summary>
    public const double PatientTimeout = 60;

    private readonly List<App> _apps = new();
    private readonly Stopwatch _wall = Stopwatch.StartNew();
    private double _simTime;

    public static void Quiet(ILoggingBuilder b) => b.SetMinimumLevel(LogLevel.None);

    public App Server(Action<App>? build = null, Func<NetServerConfig, NetServerConfig>? config = null, double fixedHz = 60,
        Action<ILoggingBuilder>? logging = null)
    {
        var app = new App(new AppConfig { Name = "server", FixedHz = fixedHz, ConfigureLogging = logging ?? Quiet });
        var cfg = new NetServerConfig { GameId = GameId, Port = 0, DisconnectTimeout = PatientTimeout };
        if (config != null) cfg = config(cfg);
        app.AddPlugin(new NetServerPlugin(cfg));
        build?.Invoke(app);
        app.Startup();
        _apps.Insert(0, app); // servers update first in a frame
        app.Update(0);        // starts listening
        Assert.True(app.Resources.Get<NetServer>().IsRunning);
        return app;
    }

    public App Client(App? server, Action<App>? build = null, Func<NetClientConfig, NetClientConfig>? config = null,
        double fixedHz = 60)
    {
        var app = new App(new AppConfig { Name = "client", FixedHz = fixedHz, ConfigureLogging = Quiet });
        var cfg = new NetClientConfig
        {
            GameId = GameId,
            DisconnectTimeout = PatientTimeout,
            Address = server == null ? null : "127.0.0.1",
            Port = server == null ? 7777 : server.Resources.Get<NetServer>().Port,
        };
        if (config != null) cfg = config(cfg);
        app.AddPlugin(new NetClientPlugin(cfg));
        build?.Invoke(app);
        app.Startup();
        _apps.Add(app);
        return app;
    }

    /// <summary>Removes an app from stepping (e.g. after shutting it down in the test).</summary>
    public void Forget(App app) => _apps.Remove(app);

    /// <summary>Steps an app again after <see cref="Forget"/> (simulates a client that stalled).</summary>
    public void Resume(App app) => _apps.Add(app);

    /// <summary>Steps every app once. Normally by <see cref="Dt"/>; by more when the wall clock ran ahead.</summary>
    public void Frame()
    {
        var target = _simTime + Dt;
        var now = _wall.Elapsed.TotalSeconds;
        var dt = Dt;
        LastFrameHitched = now - _simTime > 3 * Dt;
        if (now > target + Dt)
        {
            dt = Math.Min(now - _simTime, 0.1); // fell behind: catch up like a real runner would
            target = _simTime + dt;
        }
        else
        {
            while (_wall.Elapsed.TotalSeconds < target) Thread.Sleep(1); // frame pacing, not a wait for a result
        }
        _simTime = target;
        foreach (var app in _apps.ToArray()) app.Update(dt);
    }

    /// <summary>Whether the last <see cref="Frame"/> or <see cref="MeasuredFrame"/> ran late (the machine was busy), so it stepped more than one frame's time.</summary>
    public bool LastFrameHitched { get; private set; }

    /// <summary>Like <see cref="Frame"/>, but returns the bytes each app's Update allocated on this thread (in update order).</summary>
    public long[] MeasuredFrame()
    {
        var target = _simTime + Dt;
        while (_wall.Elapsed.TotalSeconds < target) Thread.Sleep(1);
        var dt = Math.Clamp(_wall.Elapsed.TotalSeconds - _simTime, Dt, 0.1);
        LastFrameHitched = dt > 3 * Dt; // Sleep(1) can overshoot by a timer tick (~15 ms) on Windows; that is not a hitch
        _simTime += dt;
        var result = new long[_apps.Count];
        for (var i = 0; i < _apps.Count; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            _apps[i].Update(dt);
            result[i] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        return result;
    }

    public void Frames(int count)
    {
        for (var i = 0; i < count; i++) Frame();
    }

    /// <summary>Steps until <paramref name="condition"/> holds (checked after each frame); false on timeout.</summary>
    public bool RunUntil(Func<bool> condition, double timeoutSeconds = 5)
    {
        var deadline = _wall.Elapsed.TotalSeconds + timeoutSeconds;
        while (!condition())
        {
            if (_wall.Elapsed.TotalSeconds > deadline) return false;
            Frame();
        }
        return true;
    }

    public void WaitFor(Func<bool> condition, string what, double timeoutSeconds = 30) =>
        Assert.True(RunUntil(condition, timeoutSeconds), "Timed out waiting for: " + what);

    /// <summary>Connects a client and waits until both sides agree it is connected.</summary>
    public App ConnectedClient(App server, Action<App>? build = null, Func<NetClientConfig, NetClientConfig>? config = null)
    {
        var app = Client(server, build, config);
        var client = app.Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        WaitFor(() => client.State == NetClientState.Connected && s.IsConnected(client.ConnectionId), "client connected");
        return app;
    }

    public void Dispose()
    {
        for (var i = _apps.Count - 1; i >= 0; i--)
        {
            try { _apps[i].Shutdown(); }
            catch (ObjectDisposedException) { }
        }
        _apps.Clear();
    }
}

/// <summary>Records connection events of one endpoint across frames.</summary>
internal sealed class EventLog
{
    public readonly List<NetConnectedEvent> Connected = new();
    public readonly List<NetDisconnectedEvent> Disconnected = new();

    public static EventLog Attach(App app)
    {
        var log = new EventLog();
        var events = app.Resources.Get<NetEvents>();
        app.AddSystem(Phase.PreUpdate, new ActionSystem(() =>
        {
            foreach (var e in events.Connected) log.Connected.Add(e);
            foreach (var e in events.Disconnected) log.Disconnected.Add(e);
        }));
        return log;
    }
}

/// <summary>Reaches the private state the hostile-client and review tests need.</summary>
internal static class Internals
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    public static object? Field(object target, string name) =>
        target.GetType().GetField(name, Any)?.GetValue(target)
        ?? throw new MissingFieldException(target.GetType().Name, name);

    /// <summary>The client's LiteNetLib peer, to send raw bytes as a hostile client would.</summary>
    public static LiteNetPeer Peer(NetClient client) =>
        ((UdpTransport)Field(client, "_net")!).PeerOf((TransportPeer)Field(client, "_peer")!)!;

    /// <summary>The server's LiteNetLib peer for one connected client.</summary>
    public static LiteNetPeer Peer(NetServer server, ConnectionId id)
    {
        var clients = (System.Collections.IDictionary)Field(server, "_clients")!;
        return ((UdpTransport)Field(server, "_net")!).PeerOf((TransportPeer)Field(clients[id.Value]!, "Peer")!)!;
    }

    public static void SendRaw(NetClient client, byte[] bytes, DeliveryMethod method = DeliveryMethod.ReliableOrdered) =>
        Peer(client).Send(bytes, method);

    public static LiteNetManager Manager(NetEndpoint endpoint)
    {
        var transport = Field(endpoint, "_net")!;
        return (LiteNetManager)transport.GetType().GetProperty("Manager", Any)!.GetValue(transport)!;
    }

    /// <summary>The server's per-client replication state (ServerReplicator's ClientReplication).</summary>
    public static object Replication(NetServer server, ConnectionId id)
    {
        var clients = (System.Collections.IDictionary)Field(server, "_clients")!;
        return Field(clients[id.Value]!, "Replication")!;
    }

    /// <summary>Entries the server tracks per string table entry for a client (fixed by the table's size).</summary>
    public static int TrackedStrings(NetServer server, ConnectionId id)
    {
        var replication = Replication(server, id);
        return (int)replication.GetType().GetProperty("TrackedStrings")!.GetValue(replication)!;
    }

    public static uint ProtocolHash(NetEndpoint endpoint) =>
        (uint)typeof(NetEndpoint).GetMethod("ProtocolHash", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(endpoint, null)!;
}

// ---------- Test data ----------

/// <summary>An unmanaged message.</summary>
public struct Bump
{
    public int A;
    public float B;
}

/// <summary>A message with a custom serializer (string).</summary>
public struct Chat
{
    public int From;
    public string Text;

    public static void Write(ref NetWriter w, in Chat m)
    {
        w.Write(m.From);
        w.Write(m.Text);
    }

    public static void Read(ref NetReader r, out Chat m) => m = new Chat { From = r.ReadInt32(), Text = r.ReadString() };
}

public struct Health : IComponent
{
    public int Value;
    public string? Name;
}

public struct Target : IComponent
{
    public Entity Value;
}

public struct Skin : IComponent
{
    public SkinHandle Handle;
}

/// <summary>An input command.</summary>
public struct Cmd
{
    public int Seq;
    public float X;
}

/// <summary>Procedural asset used for the replicated asset-path tests.</summary>
public sealed class SkinAsset
{
    public string Path = "";
}

public readonly struct SkinHandle(int id) : IAssetHandle<SkinHandle>
{
    public int AssetId { get; } = id;
    public static Type AssetType => typeof(SkinAsset);
    public static SkinHandle FromAssetId(int id) => new(id);
}

internal sealed class SkinLoader : IAssetLoader<SkinAsset>
{
    public IReadOnlyList<string> Extensions => [];
    public SkinAsset LoadOnWorker(AssetLoadContext context) => new() { Path = context.Path };
}

internal static class Proto
{
    /// <summary>The shared registration both sides of most tests use, in the same order.</summary>
    public static void Configure(NetEndpoint net)
    {
        net.RegisterMessage<Bump>();
        net.RegisterMessage<Chat>(Chat.Write, Chat.Read);
        net.Replicate<Yeti.Transforms.Transform2D>();
        net.Replicate<Health>();
        net.Replicate<Target>();
        net.Replicate<Skin>();
        net.RegisterInput<Cmd>();
    }

    public static void Build(App app)
    {
        Configure(app.Resources.Get<NetEndpoint>());
        app.Resources.Get<AssetServer>().Register(new SkinLoader());
    }

    public static List<Entity> All<T>(World world) where T : struct, IComponent
    {
        var list = new List<Entity>();
        world.Query<T>().ForEach((ref T _, Entity e) => list.Add(e));
        return list;
    }

    public static Entity Mirror(App client, Entity serverEntity)
    {
        if (!serverEntity.IsAlive || !serverEntity.TryGet<NetId>(out var id)) return default;
        return client.Resources.Get<NetClient>().TryGetEntity(id, out var e) ? e : default;
    }

    /// <summary>The mirror's component, if the mirror exists and has it.</summary>
    public static bool TryGet<T>(App client, Entity serverEntity, out T value) where T : struct, IComponent
    {
        var m = Mirror(client, serverEntity);
        if (m.IsAlive) return m.TryGet(out value);
        value = default;
        return false;
    }
}
