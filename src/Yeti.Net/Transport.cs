using System.Text;
using LiteNetLib;
using LiteNetLib.Layers;
using LnlDisconnectReason = LiteNetLib.DisconnectReason;

namespace Yeti.Net;

/// <summary>
/// Everything that touches LiteNetLib: the manager in manual mode, its callbacks, simulated latency and loss.
/// Internal, and only held in private fields of <see cref="NetServer"/>/<see cref="NetClient"/>, so no LiteNetLib
/// type appears in Yeti.Net's public (or reference-assembly) surface (D-012).
/// </summary>
internal abstract class Transport : ILiteNetEventListener
{
    private readonly Func<double> _clock;
    private readonly int _latencyMs;
    private readonly double _packetLoss;
    private readonly double _disconnectTimeout;
    private readonly int _maxReliableBytes;
    private readonly Queue<DelayedPacket> _delayed = new();
    private readonly BytePool _bytes = new();
    private double _lastManualUpdate;

    /// <summary>
    /// The smallest payload a reliable fragment carries: LiteNetLib's smallest MTU (1024 bytes) minus the secure
    /// layer's overhead (<see cref="SecureLayer.Overhead"/>, 25) and the fragment header (10), rounded down.
    /// Deriving the fragment cap from it means a message of the configured size always fits, whatever MTU the
    /// connection discovered and whether or not the session is encrypted.
    /// </summary>
    private const int MinFragmentPayload = 960;

    protected Transport(Func<double> clock, double disconnectTimeout, int latencyMs, double packetLoss, int maxReliableBytes)
    {
        _clock = clock;
        _maxReliableBytes = maxReliableBytes;
        _disconnectTimeout = disconnectTimeout;
        _latencyMs = latencyMs;
        _packetLoss = packetLoss;
    }

    public LiteNetManager? Manager { get; private set; }

    /// <summary>The packet layer (encryption and/or loss simulation), if any.</summary>
    public PacketLayerBase? Layer { get; private set; }

    /// <summary>The secure session layer, if this side uses one.</summary>
    public SecureLayer? Secure => Layer as SecureLayer;

    /// <summary>The packet layer to install: by default only the loss simulation, when enabled.</summary>
    protected virtual PacketLayerBase? CreateLayer(double packetLoss) => packetLoss > 0 ? new PacketLossLayer(packetLoss) : null;

    /// <summary>Creates and starts the manager in manual mode: all socket work happens on the game thread.</summary>
    public bool Start(int port)
    {
        Layer = CreateLayer(_packetLoss);
        Manager = new LiteNetManager(this, Layer)
        {
            AutoRecycle = true,
            EnableStatistics = true,
            DisconnectTimeout = (int)Math.Round(_disconnectTimeout * 1000),
            UnconnectedMessagesEnabled = false,
            // Bounds what a peer can make this side buffer for one reliable message (fragments are kept until the
            // message completes). LiteNetLib's default, 65535 fragments, is ~90 MB.
            MaxFragmentsCount = (ushort)FragmentsFor(_maxReliableBytes),
        };
        _lastManualUpdate = _clock();
        return Manager.StartInManualMode(port);
    }

    /// <summary>Runs LiteNetLib's socket poll and callbacks, then releases delayed packets that are due.</summary>
    public void Receive()
    {
        if (Manager == null) return;
        Manager.PollEvents();
        if (_delayed.Count == 0) return;
        var now = _clock();
        while (_delayed.TryPeek(out var packet) && packet.DueAt <= now)
        {
            _delayed.Dequeue();
            try
            {
                HandlePacket(packet.Peer, new ReadOnlySpan<byte>(packet.Data, 0, packet.Length));
            }
            finally
            {
                _bytes.Return(packet.Data);
            }
        }
    }

    /// <summary>Sends everything queued and runs LiteNetLib's timers (keepalive, resends, timeouts).</summary>
    public void Flush()
    {
        if (Manager == null) return;
        var now = _clock();
        Manager.ManualUpdate((float)((now - _lastManualUpdate) * 1000));
        _lastManualUpdate = now;
    }

    /// <summary>Cumulative traffic counters of the socket (0 before it starts).</summary>
    public void GetTraffic(out long bytesIn, out long bytesOut, out long packetsIn, out long packetsOut)
    {
        var s = Manager?.Statistics;
        bytesIn = s?.BytesReceived ?? 0;
        bytesOut = s?.BytesSent ?? 0;
        packetsIn = s?.PacketsReceived ?? 0;
        packetsOut = s?.PacketsSent ?? 0;
    }

    /// <summary>LiteNetLib's fragment cap for reliable messages of up to <paramref name="bytes"/> bytes.</summary>
    public static int FragmentsFor(int bytes) => Math.Clamp((bytes + MinFragmentPayload - 1) / MinFragmentPayload, 1, ushort.MaxValue);

    /// <summary>Sends a packet to one peer, checking the size limits with a clear message.</summary>
    public void Send(LiteNetPeer peer, ByteBuffer buffer, Delivery delivery)
    {
        var method = Wire.ToMethod(delivery);
        if (delivery is Delivery.Unreliable or Delivery.UnreliableSequenced)
        {
            var max = peer.GetMaxSinglePacketSize(method);
            if (buffer.Length > max)
                throw new InvalidOperationException(
                    $"Message is {buffer.Length} bytes, more than the {max} bytes an unreliable packet can carry. Use a reliable delivery for large messages.");
        }
        else if (buffer.Length > _maxReliableBytes)
        {
            throw new InvalidOperationException(
                $"Message is {buffer.Length} bytes, more than MaxReliableMessageBytes ({_maxReliableBytes}). Split it, or raise MaxReliableMessageBytes on both the server and the client.");
        }
        peer.Send(buffer.Span, method);
    }

    public static string DecodeReason(in DisconnectInfo info)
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

    public static DisconnectCause MapCause(LnlDisconnectReason reason) => reason switch
    {
        LnlDisconnectReason.Timeout => DisconnectCause.Timeout,
        LnlDisconnectReason.RemoteConnectionClose => DisconnectCause.Remote,
        LnlDisconnectReason.DisconnectPeerCalled => DisconnectCause.Local,
        LnlDisconnectReason.ConnectionRejected => DisconnectCause.Rejected,
        LnlDisconnectReason.ConnectionFailed => DisconnectCause.ConnectionFailed,
        _ => DisconnectCause.Error,
    };

    /// <summary>Handles one packet whose simulated delay (if any) has elapsed.</summary>
    protected abstract void HandlePacket(LiteNetPeer peer, ReadOnlySpan<byte> data);

    public abstract void OnConnectionRequest(LiteConnectionRequest request);

    public abstract void OnPeerConnected(LiteNetPeer peer);

    public abstract void OnPeerDisconnected(LiteNetPeer peer, DisconnectInfo disconnectInfo);

    public void OnNetworkReceive(LiteNetPeer peer, NetPacketReader reader, DeliveryMethod deliveryMethod)
    {
        var data = reader.GetRemainingBytesSpan();
        if (_latencyMs <= 0)
        {
            HandlePacket(peer, data);
            return;
        }
        var copy = _bytes.Rent(Math.Max(data.Length, 1));
        data.CopyTo(copy);
        _delayed.Enqueue(new DelayedPacket(_clock() + _latencyMs / 1000.0, peer, copy, data.Length));
    }

    private readonly record struct DelayedPacket(double DueAt, LiteNetPeer Peer, byte[] Data, int Length);
}
