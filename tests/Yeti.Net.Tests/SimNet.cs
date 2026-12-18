using Microsoft.Extensions.Logging;

namespace Yeti.Net.Tests;

/// <summary>
/// Deterministic network harness: servers and clients on one <see cref="LoopbackNetwork"/>, every endpoint on a
/// simulated clock (<see cref="Time"/>), no sockets, no wall clock and no sleeps. <see cref="Frame"/> advances the
/// clock by <see cref="Dt"/> and steps every app once (servers first). Each endpoint's transport is a
/// <see cref="SimTransport"/> that adds latency, jitter and loss to what it receives, from one seeded RNG, so a test
/// runs the same way every time and as fast as the machine allows. <see cref="NetHarness"/> stays for UDP tests.
/// </summary>
internal sealed class SimNet : IDisposable
{
    public const double Dt = 1.0 / 60;

    private readonly List<App> _apps = new();
    private readonly Dictionary<App, SimTransport> _transports = new();

    public SimNet(int seed = 1, int maxUnreliableSize = 1200)
    {
        Rng = new Random(seed);
        Network = new LoopbackNetwork { MaxUnreliableSize = maxUnreliableSize };
    }

    public LoopbackNetwork Network { get; }
    public Random Rng { get; }

    /// <summary>Simulated seconds since the start.</summary>
    public double Time { get; private set; }

    /// <summary>Link settings given to transports created from now on (what that endpoint receives).</summary>
    public double LatencyMs, JitterMs, Loss;

    public SimTransport TransportOf(App app) => _transports[app];

    public App Server(Action<App>? build = null, Func<NetServerConfig, NetServerConfig>? config = null, double fixedHz = 60,
        Action<ILoggingBuilder>? logging = null)
    {
        var app = new App(new AppConfig { Name = "server", FixedHz = fixedHz, ConfigureLogging = logging ?? NetHarness.Quiet });
        var cfg = new NetServerConfig { GameId = NetHarness.GameId, Port = 0 };
        if (config != null) cfg = config(cfg);
        cfg = cfg with { Transport = s => Wrap(app, s) };
        app.AddPlugin(new NetServerPlugin(cfg));
        app.Resources.Get<NetEndpoint>().Clock = () => Time;
        build?.Invoke(app);
        app.Startup();
        _apps.Insert(0, app); // servers update first in a frame
        app.Update(0);        // starts listening
        Assert.True(app.Resources.Get<NetServer>().IsRunning);
        return app;
    }

    public App Client(App? server, Action<App>? build = null, Func<NetClientConfig, NetClientConfig>? config = null, double fixedHz = 60)
    {
        var app = new App(new AppConfig { Name = "client", FixedHz = fixedHz, ConfigureLogging = NetHarness.Quiet });
        var cfg = new NetClientConfig
        {
            GameId = NetHarness.GameId,
            Address = server == null ? null : "loopback",
            Port = server == null ? 7777 : server.Resources.Get<NetServer>().Port,
        };
        if (config != null) cfg = config(cfg);
        cfg = cfg with { Transport = s => Wrap(app, s) };
        app.AddPlugin(new NetClientPlugin(cfg));
        app.Resources.Get<NetEndpoint>().Clock = () => Time;
        build?.Invoke(app);
        app.Startup();
        _apps.Add(app);
        return app;
    }

    public App ConnectedClient(App server, Action<App>? build = null, Func<NetClientConfig, NetClientConfig>? config = null)
    {
        var app = Client(server, build, config);
        var c = app.Resources.Get<NetClient>();
        var s = server.Resources.Get<NetServer>();
        WaitFor(() => c.State == NetClientState.Connected && s.IsConnected(c.ConnectionId), "client connected");
        return app;
    }

    private INetTransport Wrap(App app, NetTransportSettings settings)
    {
        // The simulation applies latency and loss itself, from the seeded RNG.
        var inner = Network.CreateTransport(settings with { SimulateLatencyMs = 0, SimulatePacketLoss = 0 });
        var t = new SimTransport(this, inner) { LatencyMs = LatencyMs, JitterMs = JitterMs, Loss = Loss };
        _transports[app] = t;
        return t;
    }

    /// <summary>Stops stepping an app (a stalled process).</summary>
    public void Forget(App app) => _apps.Remove(app);

    public void Resume(App app) => _apps.Add(app);

    /// <summary>Advances the clock by <see cref="Dt"/> and steps every app once.</summary>
    public void Frame()
    {
        Time += Dt;
        foreach (var app in _apps.ToArray()) app.Update(Dt);
    }

    /// <summary>Like <see cref="Frame"/>, but returns the bytes each app's Update allocated on this thread (in update order).</summary>
    public long[] MeasuredFrame()
    {
        Time += Dt;
        var result = new long[_apps.Count];
        for (var i = 0; i < _apps.Count; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            _apps[i].Update(Dt);
            result[i] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        return result;
    }

    public void Frames(int count)
    {
        for (var i = 0; i < count; i++) Frame();
    }

    /// <summary>Steps until <paramref name="condition"/> holds (checked after each frame); false after <paramref name="seconds"/> of simulated time.</summary>
    public bool RunUntil(Func<bool> condition, double seconds = 10)
    {
        var deadline = Time + seconds;
        while (!condition())
        {
            if (Time > deadline) return false;
            Frame();
        }
        return true;
    }

    public void WaitFor(Func<bool> condition, string what, double seconds = 10) =>
        Assert.True(RunUntil(condition, seconds), $"Not within {seconds} simulated seconds: {what}");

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

/// <summary>A packet as a <see cref="SimTransport"/> sees it.</summary>
internal readonly ref struct SimPacket(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery)
{
    public TransportPeer Peer { get; } = peer;
    public ReadOnlySpan<byte> Data { get; } = data;
    public Delivery Delivery { get; } = delivery;

    /// <summary>The engine message id (plain sessions only; sealed ones start with the stream byte).</summary>
    public ushort WireId => Data.Length >= 2 ? (ushort)(Data[0] | (Data[1] << 8)) : ushort.MaxValue;

    public bool IsSnapshot => WireId == 3;

    /// <summary>A plain snapshot part's header.</summary>
    public SnapshotHeader Snapshot => SnapshotHeader.Read(Data);
}

/// <summary>The header of a snapshot part (see ServerReplicator.StartPart).</summary>
internal readonly record struct SnapshotHeader(uint Seq, byte BaseDistance, uint Tick, ushort Part, ushort Parts, uint Lo, uint Hi, uint InputTick)
{
    public static SnapshotHeader Read(ReadOnlySpan<byte> d)
    {
        var r = new NetReader(d);
        r.ReadUInt16();
        return new SnapshotHeader(r.ReadUInt32(), r.ReadByte(), r.ReadUInt32(), r.ReadUInt16(), r.ReadUInt16(), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32());
    }

    public bool Covers(uint netId) => netId >= Lo && (Hi == 0 || netId < Hi);
}

internal delegate bool SimFilter(in SimPacket packet);

internal delegate void SimTap(in SimPacket packet);

/// <summary>
/// Wraps a loopback transport: everything this endpoint receives is delayed by <see cref="LatencyMs"/> plus up to
/// <see cref="JitterMs"/>, unreliable packets are lost with chance <see cref="Loss"/>, all on the simulated clock.
/// Reliable traffic and connection events keep their order; unreliable packets may overtake each other. Tests can
/// drop chosen packets (<see cref="Drop"/>), watch sends (<see cref="OnSend"/>), hold delivery (<see cref="Hold"/>)
/// and inject raw payloads (<see cref="Inject"/>).
/// </summary>
internal sealed class SimTransport(SimNet sim, INetTransport inner) : INetTransport, INetTransportListener
{
    private enum Kind : byte { Connected, Disconnected, Data }

    private sealed class Item
    {
        public Kind Kind;
        public TransportPeer Peer;
        public byte[] Data = [];
        public int Length;
        public Delivery Delivery;
        public DisconnectCause Cause;
        public string Reason = "";
        public double Due;
        public long Seq;
    }

    private readonly List<Item> _queue = new();
    private readonly Stack<Item> _free = new(); // delivered data items, reused so steady state allocates nothing
    private INetTransportListener? _listener;
    private long _seq;
    private double _lastOrdered;

    public double LatencyMs, JitterMs, Loss;

    /// <summary>Received packets for which this returns true are dropped (before latency).</summary>
    public SimFilter? Drop { get; set; }

    /// <summary>Sees every payload this endpoint sends (after the engine's seal, if any).</summary>
    public SimTap? OnSend { get; set; }

    /// <summary>While true nothing is delivered; it piles up and arrives in one poll afterwards.</summary>
    public bool Hold { get; set; }

    /// <summary>Overrides the remote address of connect requests (to test per-address limits).</summary>
    public Func<string, string>? RemoteAddress { get; set; }

    /// <summary>Overrides the peer id of connect requests (a transport that reuses ids).</summary>
    public Func<TransportPeer, TransportPeer>? RequestPeer { get; set; }

    public int Dropped { get; private set; }

    public INetTransport Inner => inner;

    public bool IsRunning => inner.IsRunning;
    public int LocalPort => inner.LocalPort;
    public bool SecuresSessions => inner.SecuresSessions;
    public int ChannelCount => inner.ChannelCount;
    public NetTransportStatistics Statistics => inner.Statistics;

    public bool Start(int port, INetTransportListener listener)
    {
        _listener = listener;
        return inner.Start(port, this);
    }

    public bool TryConnect(string address, int port, ReadOnlySpan<byte> request, NetSessionKeys? keys, out TransportPeer peer, out string? error) =>
        inner.TryConnect(address, port, request, keys, out peer, out error);

    public void Poll()
    {
        inner.Poll();
        if (Hold) return;
        while (_queue.Count > 0 && _queue[0].Due <= sim.Time)
        {
            var item = _queue[0];
            _queue.RemoveAt(0);
            switch (item.Kind)
            {
                case Kind.Connected: _listener!.OnConnected(item.Peer); break;
                case Kind.Disconnected: _listener!.OnDisconnected(item.Peer, item.Cause, item.Reason); break;
                default:
                    _listener!.OnReceive(item.Peer, item.Data.AsSpan(0, item.Length), item.Delivery, 0);
                    _free.Push(item);
                    break;
            }
        }
    }

    public void Send(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel)
    {
        OnSend?.Invoke(new SimPacket(peer, data, delivery));
        inner.Send(peer, data, delivery, channel);
    }

    /// <summary>Sends raw bytes to <paramref name="peer"/> as if the engine had (a hostile or buggy peer).</summary>
    public void Inject(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery) => inner.Send(peer, data, delivery, 0);

    public void Flush() => inner.Flush();
    public void Disconnect(TransportPeer peer, string? reason) => inner.Disconnect(peer, reason);
    public void Stop() => inner.Stop();
    public void Dispose() => inner.Dispose();
    public int GetMaxUnreliableSize(TransportPeer peer) => inner.GetMaxUnreliableSize(peer);
    public double GetRoundTripTime(TransportPeer peer) => inner.GetRoundTripTime(peer);
    public string GetRemoteAddress(TransportPeer peer) => inner.GetRemoteAddress(peer);

    // ---- INetTransportListener (the inner transport's events, from inside its Poll) ----

    public NetConnectResponse OnConnectRequest(NetConnectRequest request) =>
        _listener!.OnConnectRequest(RemoteAddress == null && RequestPeer == null ? request
            : new NetConnectRequest(RequestPeer?.Invoke(request.Peer) ?? request.Peer, RemoteAddress?.Invoke(request.RemoteAddress) ?? request.RemoteAddress, request.Data));

    public void OnConnected(TransportPeer peer) => Enqueue(new Item { Kind = Kind.Connected, Peer = peer }, ordered: true);

    public void OnDisconnected(TransportPeer peer, DisconnectCause cause, string reason) =>
        Enqueue(new Item { Kind = Kind.Disconnected, Peer = peer, Cause = cause, Reason = reason }, ordered: true);

    public void OnReceive(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel)
    {
        if (Drop != null && Drop(new SimPacket(peer, data, delivery)))
        {
            Dropped++;
            return;
        }
        var unreliable = delivery is Delivery.Unreliable or Delivery.UnreliableSequenced;
        if (unreliable && Loss > 0 && sim.Rng.NextDouble() < Loss)
        {
            Dropped++;
            return;
        }
        var item = _free.Count > 0 ? _free.Pop() : new Item { Kind = Kind.Data };
        if (item.Data.Length < data.Length) item.Data = new byte[Math.Max(data.Length, 256)];
        data.CopyTo(item.Data);
        (item.Peer, item.Length, item.Delivery) = (peer, data.Length, delivery);
        Enqueue(item, ordered: delivery is Delivery.ReliableOrdered or Delivery.UnreliableSequenced);
    }

    private void Enqueue(Item item, bool ordered)
    {
        var due = sim.Time + (LatencyMs + (JitterMs > 0 ? JitterMs * sim.Rng.NextDouble() : 0)) / 1000;
        if (ordered)
        {
            due = Math.Max(due, _lastOrdered);
            _lastOrdered = due;
        }
        item.Due = due;
        item.Seq = _seq++;
        var at = _queue.Count;
        while (at > 0 && _queue[at - 1].Due > due) at--;
        _queue.Insert(at, item);
    }
}
