using System.Net;
using System.Text;
using LiteNetLib;
using LiteNetLib.Layers;
using LnlDisconnectReason = LiteNetLib.DisconnectReason;

namespace Yeti.Net;

/// <summary>
/// The default <see cref="INetTransport"/>: UDP with reliability, ordering, fragmentation and MTU discovery, backed by
/// LiteNetLib in manual mode (all socket work on the game thread). Secures connect-token sessions itself:
/// every packet of a session is sealed with ChaCha20-Poly1305 below LiteNetLib's own headers, so acknowledgements and
/// disconnects are authenticated too; a server with tokens rate-limits connect requests per source IP and ignores
/// plain connect requests from addresses that have a session.
/// </summary>
/// <remarks>
/// One channel per delivery mode. Honors <see cref="NetTransportSettings.SimulateLatencyMs"/> (received packets are
/// held back, in order) and <see cref="NetTransportSettings.SimulatePacketLoss"/> (received UDP packets are dropped,
/// so reliable messages arrive late through resends).
/// </remarks>
public sealed class UdpTransport : INetTransport
{
    private readonly NetTransportSettings _settings;
    private readonly Bridge _bridge;
    private readonly Queue<DelayedPacket> _delayed = new();
    private readonly BytePool _bytes = new();
    private readonly Dictionary<int, LiteNetPeer> _peers = new();
    private INetTransportListener? _listener;
    private double _lastManualUpdate;
    private double _nextPurge;
    private int _nextPeer;
    private int _accepting; // the peer id being accepted: LiteNetLib may report it connected from inside Accept()
    private bool _socketAccepted; // client: a server accepted a connection from this socket (it may keep a session)

    /// <summary>
    /// The smallest payload a reliable fragment carries: LiteNetLib's smallest MTU (1024 bytes) minus the secure
    /// layer's overhead (<see cref="SecureLayer.Overhead"/>, 25) and the fragment header (10), rounded down.
    /// Deriving the fragment cap from it means a message of the configured size always fits, whatever MTU the
    /// connection discovered and whether or not the session is encrypted.
    /// </summary>
    private const int MinFragmentPayload = 960;

    /// <summary>Creates the transport; nothing opens until <see cref="Start"/>.</summary>
    /// <param name="settings">The endpoint's settings (role, timeouts, limits, debug simulation, clock).</param>
    public UdpTransport(NetTransportSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _bridge = new Bridge(this);
    }

    internal LiteNetManager? Manager { get; private set; }

    /// <summary>The packet layer (encryption and/or loss simulation), if any.</summary>
    internal PacketLayerBase? Layer { get; private set; }

    /// <summary>The secure session layer, if this side uses one.</summary>
    internal SecureLayer? Secure => Layer as SecureLayer;

    /// <summary>Client: whether the socket is (re)opened with the secure layer: for token connections only.</summary>
    private bool _useSecureLayer;

    /// <inheritdoc />
    public bool IsRunning => Manager?.IsRunning == true;

    /// <inheritdoc />
    public int LocalPort => IsRunning ? Manager!.LocalPort : 0;

    /// <inheritdoc />
    public bool SecuresSessions => true;

    /// <inheritdoc />
    public int ChannelCount => 1;

    /// <inheritdoc />
    public NetTransportStatistics Statistics
    {
        get
        {
            var s = Manager?.Statistics;
            return s == null ? default : new NetTransportStatistics(s.BytesReceived, s.BytesSent, s.PacketsReceived, s.PacketsSent);
        }
    }

    /// <summary>The LiteNetLib peer behind <paramref name="peer"/> (tests and diagnostics).</summary>
    internal LiteNetPeer? PeerOf(TransportPeer peer) => _peers.GetValueOrDefault(peer.Id);

    /// <inheritdoc />
    public bool Start(int port, INetTransportListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _listener = listener;
        return Open(port);
    }

    private bool Open(int port)
    {
        var useSecure = _settings.IsServer ? _settings.RequiresTokens : _useSecureLayer;
        Layer = useSecure
            ? new SecureLayer(_settings.IsServer, _settings.SimulatePacketLoss, _settings.IsServer ? _settings.Clock : null, _settings.ConnectRateLimit)
            : _settings.SimulatePacketLoss > 0 ? new PacketLossLayer(_settings.SimulatePacketLoss) : null;
        Manager = new LiteNetManager(_bridge, Layer)
        {
            AutoRecycle = true,
            EnableStatistics = true,
            DisconnectTimeout = (int)Math.Round(_settings.DisconnectTimeout * 1000),
            UnconnectedMessagesEnabled = false,
            // Bounds what a peer can make this side buffer for one reliable message (fragments are kept until the
            // message completes). LiteNetLib's default, 65535 fragments, is ~90 MB.
            MaxFragmentsCount = (ushort)FragmentsFor(_settings.MaxReliableMessageBytes),
        };
        _lastManualUpdate = _settings.Clock();
        return Manager.StartInManualMode(port);
    }

    /// <inheritdoc />
    public bool TryConnect(string address, int port, ReadOnlySpan<byte> request, NetSessionKeys? keys, out TransportPeer peer, out string? error)
    {
        peer = TransportPeer.None;
        if (Manager == null) throw new InvalidOperationException("Start the transport first.");
        IPEndPoint endPoint;
        try
        {
            endPoint = NetUtils.MakeEndPoint(address, port);
        }
        catch (Exception e) when (e is ArgumentException or System.Net.Sockets.SocketException)
        {
            error = $"Couldn't resolve '{address}'.";
            return false;
        }

        // A token connection needs the secure layer; a plain one runs without (no per-packet copy). Switching
        // reopens the socket. So does a token connection from a socket a server accepted before: that server keeps
        // the old session for a while and ignores plain connect requests from its endpoint.
        if (_useSecureLayer != (keys != null) || (keys != null && _socketAccepted))
        {
            Manager.Stop();
            _peers.Clear();
            _useSecureLayer = keys != null;
            _socketAccepted = false;
            if (!Open(0)) throw new InvalidOperationException("NetClient couldn't open a UDP socket.");
        }
        // A new connection starts a new session: forget the previous one's keys (its disconnect is long sent).
        Secure?.Clear();
        if (keys != null)
            Secure!.SetSession(endPoint, keys);
        var lnl = Manager.Connect(endPoint, request);
        if (lnl == null)
        {
            error = $"Couldn't start a connection to {endPoint}.";
            return false;
        }
        peer = new TransportPeer(++_nextPeer);
        lnl.Tag = new PeerTag(peer.Id);
        _peers[peer.Id] = lnl;
        error = null;
        return true;
    }

    /// <inheritdoc />
    public void Poll()
    {
        if (Manager == null) return;
        Manager.PollEvents();
        if (_delayed.Count == 0) return;
        var now = _settings.Clock();
        while (_delayed.TryPeek(out var packet) && packet.DueAt <= now)
        {
            _delayed.Dequeue();
            try
            {
                if (_peers.ContainsKey(packet.Peer))
                    _listener!.OnReceive(new TransportPeer(packet.Peer), new ReadOnlySpan<byte>(packet.Data, 0, packet.Length), packet.Delivery, 0);
            }
            finally
            {
                _bytes.Return(packet.Data);
            }
        }
    }

    /// <inheritdoc />
    public void Flush()
    {
        if (Manager == null) return;
        var now = _settings.Clock();
        Manager.ManualUpdate((float)((now - _lastManualUpdate) * 1000));
        _lastManualUpdate = now;
        if (Secure is { } secure && _settings.IsServer && now >= _nextPurge)
        {
            _nextPurge = now + 1;
            secure.Purge(now);
        }
    }

    /// <inheritdoc />
    public void Send(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel)
    {
        if (channel != 0) throw new ArgumentOutOfRangeException(nameof(channel), channel, "UdpTransport has one channel (0).");
        if (_peers.TryGetValue(peer.Id, out var lnl))
            lnl.Send(data, Wire.ToMethod(delivery));
    }

    /// <inheritdoc />
    public void Disconnect(TransportPeer peer, string? reason)
    {
        if (Manager == null || !_peers.Remove(peer.Id, out var lnl)) return;
        if (reason == null) Manager.DisconnectPeer(lnl);
        else Manager.DisconnectPeer(lnl, Encoding.UTF8.GetBytes(reason));
        Linger(lnl);
    }

    /// <inheritdoc />
    public void Stop()
    {
        if (Manager == null) return;
        Manager.Stop();
        Secure?.Clear();
        _peers.Clear();
        while (_delayed.TryDequeue(out var packet)) _bytes.Return(packet.Data);
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    /// <inheritdoc />
    public int GetMaxUnreliableSize(TransportPeer peer) =>
        _peers.TryGetValue(peer.Id, out var lnl)
            ? Math.Min(lnl.GetMaxSinglePacketSize(DeliveryMethod.Unreliable), lnl.GetMaxSinglePacketSize(DeliveryMethod.Sequenced))
            : 0;

    /// <inheritdoc />
    public double GetRoundTripTime(TransportPeer peer) =>
        _peers.TryGetValue(peer.Id, out var lnl) ? lnl.RoundTripTime / 1000.0 : 0;

    /// <inheritdoc />
    public string GetRemoteAddress(TransportPeer peer) =>
        _peers.TryGetValue(peer.Id, out var lnl) ? lnl.ToString() : "";

    /// <summary>LiteNetLib's fragment cap for reliable messages of up to <paramref name="bytes"/> bytes.</summary>
    internal static int FragmentsFor(int bytes) => Math.Clamp((bytes + MinFragmentPayload - 1) / MinFragmentPayload, 1, ushort.MaxValue);

    /// <summary>A server keeps an ended session for a while so the disconnect handshake still gets through.</summary>
    private void Linger(LiteNetPeer lnl)
    {
        if (_settings.IsServer) Secure?.Linger(lnl, _settings.Clock() + _settings.DisconnectTimeout + 1);
    }

    private static string DecodeReason(in DisconnectInfo info)
    {
        var data = info.AdditionalData;
        if (data == null || data.AvailableBytes == 0) return "";
        try
        {
            return Encoding.UTF8.GetString(data.GetRemainingBytesSpan());
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    private static DisconnectCause MapCause(LnlDisconnectReason reason) => reason switch
    {
        LnlDisconnectReason.Timeout => DisconnectCause.Timeout,
        LnlDisconnectReason.RemoteConnectionClose => DisconnectCause.Remote,
        LnlDisconnectReason.DisconnectPeerCalled => DisconnectCause.Local,
        LnlDisconnectReason.ConnectionRejected => DisconnectCause.Rejected,
        LnlDisconnectReason.ConnectionFailed => DisconnectCause.ConnectionFailed,
        _ => DisconnectCause.Error,
    };

    private void OnConnectionRequest(LiteConnectionRequest request)
    {
        if (!_settings.IsServer)
        {
            request.RejectForce();
            return;
        }
        // Everything here runs before any per-connection state exists: a rejected request leaves nothing behind.
        var id = _nextPeer + 1;
        var response = _listener!.OnConnectRequest(new NetConnectRequest(new TransportPeer(id), request.RemoteEndPoint.ToString(),
            request.Data.GetRemainingBytesSpan()));
        if (!response.Accepted)
        {
            var bytes = Encoding.UTF8.GetBytes(response.Reason ?? "");
            // With tokens the secure layer only passes requests from endpoints without a session, so the reason goes
            // out in the clear; and no reject peer (RejectForce): a rejected token leaves no per-connection state.
            if (response.LeaveNoTrace) request.RejectForce(bytes, 0, bytes.Length);
            else request.Reject(bytes);
            return;
        }
        _nextPeer = id;
        // Before Accept(): the accept packet itself is already sealed with the session keys.
        if (response.Keys != null)
        {
            if (Secure == null) throw new InvalidOperationException("Session keys given to a server transport started without connect tokens.");
            Secure.SetSession(request.RemoteEndPoint, response.Keys);
        }
        _accepting = id;
        try
        {
            var lnl = request.Accept();
            lnl.Tag ??= new PeerTag(id);
            _peers[id] = lnl;
        }
        finally
        {
            _accepting = 0;
        }
    }

    private void OnPeerConnected(LiteNetPeer lnl)
    {
        int id;
        if (lnl.Tag is PeerTag tag) id = tag.Id;
        else if (_accepting != 0)
        {
            id = _accepting;
            lnl.Tag = new PeerTag(id);
            _peers[id] = lnl;
        }
        else return;
        if (!_peers.ContainsKey(id)) return; // already disconnected locally
        if (!_settings.IsServer) _socketAccepted = true;
        _listener!.OnConnected(new TransportPeer(id));
    }

    private void OnPeerDisconnected(LiteNetPeer lnl, DisconnectInfo info)
    {
        if (lnl.Tag is not PeerTag tag || !_peers.Remove(tag.Id)) return; // ended locally: already forgotten
        Linger(lnl);
        _listener!.OnDisconnected(new TransportPeer(tag.Id), MapCause(info.Reason), DecodeReason(info));
    }

    private void OnNetworkReceive(LiteNetPeer lnl, NetPacketReader reader, DeliveryMethod method)
    {
        if (lnl.Tag is not PeerTag tag || !_peers.ContainsKey(tag.Id)) return;
        var data = reader.GetRemainingBytesSpan();
        var delivery = Wire.FromMethod(method);
        if (_settings.SimulateLatencyMs <= 0)
        {
            _listener!.OnReceive(new TransportPeer(tag.Id), data, delivery, 0);
            return;
        }
        var copy = _bytes.Rent(Math.Max(data.Length, 1));
        data.CopyTo(copy);
        _delayed.Enqueue(new DelayedPacket(_settings.Clock() + _settings.SimulateLatencyMs / 1000.0, tag.Id, copy, data.Length, delivery));
    }

    /// <summary>The connection id stored on a LiteNetLib peer.</summary>
    private sealed class PeerTag(int id)
    {
        public readonly int Id = id;
    }

    /// <summary>A packet held back to simulate latency.</summary>
    private readonly record struct DelayedPacket(double DueAt, int Peer, byte[] Data, int Length, Delivery Delivery);

    /// <summary>LiteNetLib's callbacks, kept off the public type so no LiteNetLib type shows in Yeti's API.</summary>
    private sealed class Bridge(UdpTransport transport) : ILiteNetEventListener
    {
        public void OnConnectionRequest(LiteConnectionRequest request) => transport.OnConnectionRequest(request);

        public void OnPeerConnected(LiteNetPeer peer) => transport.OnPeerConnected(peer);

        public void OnPeerDisconnected(LiteNetPeer peer, DisconnectInfo disconnectInfo) => transport.OnPeerDisconnected(peer, disconnectInfo);

        public void OnNetworkReceive(LiteNetPeer peer, NetPacketReader reader, DeliveryMethod deliveryMethod) =>
            transport.OnNetworkReceive(peer, reader, deliveryMethod);
    }
}
