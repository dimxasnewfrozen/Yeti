namespace Yeti.Net;

/// <summary>
/// An in-process network: servers and clients whose transports come from the same <see cref="LoopbackNetwork"/> talk
/// through memory, with no sockets. For tests, tools, bots and single-process setups.
/// </summary>
/// <remarks>
/// <para>
/// Give each endpoint a transport through its config: <c>Transport = _network.CreateTransport</c>. A server listens on
/// a "port" of this network (0 picks a free one, from 1); a client connects to that port, and the address is
/// ignored. Endpoints may run on different threads: the network locks its queues.
/// </para>
/// <para>
/// Messages arrive at the receiver's next <see cref="INetTransport.Poll"/>, in order. Reliable messages are never
/// lost. <see cref="NetTransportSettings.SimulateLatencyMs"/> delays what an endpoint receives and
/// <see cref="NetTransportSettings.SimulatePacketLoss"/> drops its received <i>unreliable</i> messages. Session
/// security is left to the engine's message seal (<see cref="INetTransport.SecuresSessions"/> is false), so connect
/// tokens work here too.
/// </para>
/// <para>
/// A connect request is accepted as soon as the server polls, so this transport never times out a connection itself:
/// a client whose session never completes (keys that don't match the server's, a server that doesn't poll) gives up
/// after <see cref="NetClientConfig.ConnectTimeout"/>, and the server forgets it when the client disconnects.
/// </para>
/// </remarks>
public sealed class LoopbackNetwork
{
    private readonly Dictionary<int, LoopbackTransport> _listeners = new();
    private readonly Stack<byte[]>[] _pool = new Stack<byte[]>[24];
    private int _nextPort = 1;

    /// <summary>Creates an empty _network.</summary>
    public LoopbackNetwork()
    {
        for (var i = 0; i < _pool.Length; i++) _pool[i] = new Stack<byte[]>();
    }

    /// <summary>
    /// The largest unreliable payload (default 1200 bytes, like a typical UDP MTU, so snapshots split into parts as
    /// they would on a real network). Larger values must be set before transports start.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Below 256.</exception>
    public int MaxUnreliableSize
    {
        get => _maxUnreliableSize;
        init => _maxUnreliableSize = value >= 256 ? value : throw new ArgumentOutOfRangeException(nameof(MaxUnreliableSize), value, "At least 256.");
    }

    private readonly int _maxUnreliableSize = 1200;

    /// <summary>Creates a transport on this network; matches <see cref="NetServerConfig.Transport"/> and <see cref="NetClientConfig.Transport"/>.</summary>
    public INetTransport CreateTransport(NetTransportSettings settings) => new LoopbackTransport(this, settings);

    internal object Lock => _listeners;

    internal bool Listen(int port, LoopbackTransport transport, out int actual)
    {
        lock (Lock)
        {
            if (port == 0)
            {
                while (_listeners.ContainsKey(_nextPort)) _nextPort++;
                port = _nextPort++;
            }
            actual = port;
            return _listeners.TryAdd(port, transport);
        }
    }

    internal void Unlisten(int port, LoopbackTransport transport)
    {
        lock (Lock)
            if (_listeners.TryGetValue(port, out var t) && t == transport) _listeners.Remove(port);
    }

    internal LoopbackTransport? Find(int port)
    {
        lock (Lock) return _listeners.GetValueOrDefault(port);
    }

    internal byte[] Rent(int size)
    {
        var bucket = System.Numerics.BitOperations.Log2(System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(size, 64)));
        lock (Lock)
            if (bucket < _pool.Length && _pool[bucket].TryPop(out var array)) return array;
        return new byte[1 << bucket];
    }

    internal void Return(byte[] array)
    {
        var bucket = System.Numerics.BitOperations.Log2((uint)array.Length);
        if (bucket >= _pool.Length) return;
        lock (Lock) _pool[bucket].Push(array);
    }
}

/// <summary>One endpoint's transport on a <see cref="LoopbackNetwork"/>.</summary>
internal sealed class LoopbackTransport(LoopbackNetwork network, NetTransportSettings settings) : INetTransport
{
    /// <summary>What a queued item is.</summary>
    private enum Kind : byte { Request, Accepted, Data, Closed }

    /// <summary>A packet or a connection event on its way to the other end.</summary>
    private struct Item
    {
        public Kind Kind;
        public Link Link;
        public byte[]? Data;
        public int Length;
        public Delivery Delivery;
        public DisconnectCause Cause;
        public string? Reason;
        public double DueAt;
    }

    /// <summary>One connection: both ends' peer ids, and whether it is open.</summary>
    private sealed class Link
    {
        public LoopbackTransport Client = null!;
        public LoopbackTransport? Server;
        public int ClientPeer;
        public int ServerPeer;
        public bool Open;
        public bool Closed;
        public string ClientAddress = "";
    }

    private readonly LoopbackNetwork _network = network;
    private readonly NetTransportSettings _settings = settings;
    private readonly List<Item> _inbox = new();
    private readonly List<Item> _work = new();
    private readonly Dictionary<int, Link> _links = new();
    private readonly Random _random = new();
    private INetTransportListener? _listener;
    private int _port;
    private int _nextPeer;
    private bool _running;
    private long _bytesIn, _bytesOut, _packetsIn, _packetsOut;
    private static int _nextClientAddress;

    public bool IsRunning => _running;
    public int LocalPort => _running ? _port : 0;
    public bool SecuresSessions => false;
    public int ChannelCount => 1;
    public NetTransportStatistics Statistics => new(_bytesIn, _bytesOut, _packetsIn, _packetsOut);

    public bool Start(int port, INetTransportListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _listener = listener;
        if (_settings.IsServer)
        {
            if (!_network.Listen(port, this, out _port)) return false;
        }
        else
        {
            _port = 0;
        }
        _running = true;
        return true;
    }

    public bool TryConnect(string address, int port, ReadOnlySpan<byte> request, NetSessionKeys? keys, out TransportPeer peer, out string? error)
    {
        if (!_running) throw new InvalidOperationException("Start the transport first.");
        var link = new Link { Client = this, ClientPeer = ++_nextPeer, ClientAddress = "loopback:" + Interlocked.Increment(ref _nextClientAddress) };
        _links[link.ClientPeer] = link;
        peer = new TransportPeer(link.ClientPeer);
        error = null;
        var server = _network.Find(port);
        if (server == null)
        {
            Post(this, new Item { Kind = Kind.Closed, Link = link, Cause = DisconnectCause.ConnectionFailed, Reason = "" });
            return true;
        }
        link.Server = server;
        var copy = _network.Rent(request.Length);
        request.CopyTo(copy);
        Post(server, new Item { Kind = Kind.Request, Link = link, Data = copy, Length = request.Length });
        return true;
    }

    public void Poll()
    {
        if (!_running) return;
        _work.Clear();
        var now = _settings.Clock();
        lock (_network.Lock)
        {
            var due = 0;
            while (due < _inbox.Count && _inbox[due].DueAt <= now) due++;
            for (var i = 0; i < due; i++) _work.Add(_inbox[i]);
            _inbox.RemoveRange(0, due);
        }
        foreach (var item in _work)
        {
            try
            {
                Handle(item);
            }
            finally
            {
                if (item.Data != null) _network.Return(item.Data);
            }
        }
        _work.Clear();
    }

    private void Handle(in Item item)
    {
        var link = item.Link;
        switch (item.Kind)
        {
            case Kind.Request:
            {
                if (link.Closed) return; // the client gave up first
                var id = _nextPeer + 1;
                var response = _listener!.OnConnectRequest(new NetConnectRequest(new TransportPeer(id), link.ClientAddress,
                    new ReadOnlySpan<byte>(item.Data, 0, item.Length)));
                if (!response.Accepted)
                {
                    Post(link.Client, new Item { Kind = Kind.Closed, Link = link, Cause = DisconnectCause.Rejected, Reason = response.Reason ?? "" });
                    return;
                }
                _nextPeer = id;
                link.ServerPeer = id;
                link.Open = true;
                _links[id] = link;
                Post(link.Client, new Item { Kind = Kind.Accepted, Link = link });
                _listener.OnConnected(new TransportPeer(id));
                break;
            }
            case Kind.Accepted:
                if (link.Closed || !_links.ContainsKey(link.ClientPeer)) return;
                _listener!.OnConnected(new TransportPeer(link.ClientPeer));
                break;
            case Kind.Data:
            {
                var id = Mine(link);
                if (!_links.ContainsKey(id)) return;
                _packetsIn++;
                _bytesIn += item.Length;
                _listener!.OnReceive(new TransportPeer(id), new ReadOnlySpan<byte>(item.Data, 0, item.Length), item.Delivery, 0);
                break;
            }
            case Kind.Closed:
            {
                var id = Mine(link);
                if (!_links.Remove(id)) return; // ended here already
                _listener!.OnDisconnected(new TransportPeer(id), item.Cause, item.Reason ?? "");
                break;
            }
        }
    }

    private int Mine(Link link) => link.Client == this ? link.ClientPeer : link.ServerPeer;

    private LoopbackTransport? Other(Link link) => link.Client == this ? link.Server : link.Client;

    /// <summary>Queues an item for <paramref name="to"/>, applying the receiver's simulated latency and loss.</summary>
    private static void Post(LoopbackTransport to, Item item)
    {
        item.DueAt = to._settings.SimulateLatencyMs > 0 ? to._settings.Clock() + to._settings.SimulateLatencyMs / 1000.0 : double.NegativeInfinity;
        lock (to._network.Lock)
        {
            if (item.Kind == Kind.Data && item.Delivery is Delivery.Unreliable or Delivery.UnreliableSequenced
                && to._settings.SimulatePacketLoss > 0 && to._random.NextDouble() < to._settings.SimulatePacketLoss)
            {
                to._network.Return(item.Data!);
                return;
            }
            if (!to._running && item.Data != null)
            {
                to._network.Return(item.Data);
                return;
            }
            to._inbox.Add(item);
        }
    }

    public void Send(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel)
    {
        if (channel != 0) throw new ArgumentOutOfRangeException(nameof(channel), channel, "The loopback transport has one channel (0).");
        if (!_links.TryGetValue(peer.Id, out var link) || !link.Open || link.Closed) return;
        var other = Other(link);
        if (other == null) return;
        var copy = _network.Rent(data.Length);
        data.CopyTo(copy);
        _packetsOut++;
        _bytesOut += data.Length;
        Post(other, new Item { Kind = Kind.Data, Link = link, Data = copy, Length = data.Length, Delivery = delivery });
    }

    public void Flush() { }

    public void Disconnect(TransportPeer peer, string? reason)
    {
        if (!_links.Remove(peer.Id, out var link)) return;
        Close(link, reason);
    }

    private void Close(Link link, string? reason)
    {
        if (link.Closed) return;
        link.Closed = true;
        var other = Other(link);
        if (other != null && (link.Open || other == link.Server))
            Post(other, new Item { Kind = Kind.Closed, Link = link, Cause = DisconnectCause.Remote, Reason = reason ?? "" });
    }

    public void Stop()
    {
        if (!_running) return;
        foreach (var link in _links.Values)
            Close(link, _settings.IsServer ? "The server shut down." : null);
        _links.Clear();
        if (_settings.IsServer) _network.Unlisten(_port, this);
        _running = false;
        lock (_network.Lock)
        {
            foreach (var item in _inbox)
                if (item.Data != null) _network.Return(item.Data);
            _inbox.Clear();
        }
    }

    public void Dispose() => Stop();

    public int GetMaxUnreliableSize(TransportPeer peer) => _network.MaxUnreliableSize;

    public double GetRoundTripTime(TransportPeer peer) => 0;

    public string GetRemoteAddress(TransportPeer peer)
    {
        if (!_links.TryGetValue(peer.Id, out var link)) return "";
        return link.Client == this ? "loopback:" + (link.Server?.LocalPort ?? 0) : link.ClientAddress;
    }
}
