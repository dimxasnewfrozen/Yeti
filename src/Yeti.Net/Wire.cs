using System.Net;
using LiteNetLib;
using LiteNetLib.Layers;

namespace Yeti.Net;

/// <summary>Wire format constants and the handshake. Internal: games see only message types.</summary>
/// <remarks>
/// Every packet starts with a little-endian <c>ushort</c> message id. Ids below <see cref="FirstUserId"/> are
/// engine messages; registered game messages follow in registration order.
/// </remarks>
internal static class Wire
{
    /// <summary>"YETI", little-endian. First field of the connect request.</summary>
    public const uint Magic = 0x49544559;

    /// <summary>Version of Yeti's own wire format (handshake, engine messages). Bump on incompatible changes.</summary>
    /// <remarks>
    /// 4: quantized replication, per-field deltas, compact snapshot entries, the applied input tick (M10).
    /// 5: a server salt in token sessions' keys, sent before the first sealed packet (<see cref="SaltMarker"/>, M15).
    /// </remarks>
    public const ushort Version = 5;

    /// <summary>
    /// First byte of the plain packet that carries a token session's server salt (D-024): <c>[0xFE][salt: 16]</c> as
    /// the engine's first message when the engine seals messages, or prefixed to the UDP layer's sealed packets until
    /// the session is established. Never the first byte of a sealed message (a <see cref="Delivery"/> stream, 0–3) or
    /// a sealed UDP packet (0xFF).
    /// </summary>
    public const byte SaltMarker = 0xFE;

    /// <summary>Server → client, reliable, first message: the assigned <see cref="ConnectionId"/>.</summary>
    public const ushort Welcome = 0;

    /// <summary>Client → server, unreliable: clock sync request.</summary>
    public const ushort Ping = 1;

    /// <summary>Server → client, unreliable: clock sync reply.</summary>
    public const ushort Pong = 2;

    /// <summary>Server → client, unreliable (reliable if huge): one part of a snapshot.</summary>
    public const ushort Snapshot = 3;

    /// <summary>Client → server, unreliable: the newest complete snapshot.</summary>
    public const ushort Ack = 4;

    /// <summary>Client → server, unreliable: the latest input commands of one input type.</summary>
    public const ushort Input = 5;

    /// <summary>The first id of game messages. Ids up to here are reserved for the engine (phase 2 adds more).</summary>
    public const ushort FirstUserId = 32;

    /// <summary>Longest accepted <c>GameId</c>.</summary>
    public const int MaxGameIdLength = 64;

    public static Delivery FromMethod(DeliveryMethod method) => method switch
    {
        DeliveryMethod.Unreliable => Delivery.Unreliable,
        DeliveryMethod.Sequenced => Delivery.UnreliableSequenced,
        DeliveryMethod.ReliableUnordered => Delivery.ReliableUnordered,
        _ => Delivery.ReliableOrdered,
    };

    public static DeliveryMethod ToMethod(Delivery delivery) => delivery switch
    {
        Delivery.Unreliable => DeliveryMethod.Unreliable,
        Delivery.UnreliableSequenced => DeliveryMethod.Sequenced,
        Delivery.ReliableOrdered => DeliveryMethod.ReliableOrdered,
        Delivery.ReliableUnordered => DeliveryMethod.ReliableUnordered,
        _ => throw new ArgumentOutOfRangeException(nameof(delivery), delivery, null),
    };

    public static void ValidateGameId(string gameId, string paramName)
    {
        if (string.IsNullOrEmpty(gameId) || gameId.Length > MaxGameIdLength)
            throw new ArgumentException($"GameId must be 1–{MaxGameIdLength} characters.", paramName);
    }
}

/// <summary>
/// What a client sends in its connect request. Ends with the connect token's request form (public header and
/// sealed part, D-024), or a zero length without a token.
/// </summary>
internal readonly record struct Handshake(string GameId, int ProtocolVersion, double FixedHz, uint MessageHash, int MessageCount)
{
    public void Write(ByteBuffer buffer, ConnectToken? token, int tokenAddressIndex = 0)
    {
        buffer.Reset();
        var w = new NetWriter(buffer);
        w.Write(Wire.Magic);
        w.Write(Wire.Version);
        w.Write(GameId);
        w.Write(ProtocolVersion);
        w.Write(FixedHz);
        w.Write(MessageHash);
        w.Write(MessageCount);
        if (token == null) w.Write((ushort)0);
        else token.WriteRequest(ref w, tokenAddressIndex);
    }

    /// <summary>Parses a connect request, or returns a rejection reason. <paramref name="token"/> is empty without a token.</summary>
    public static string? TryRead(ReadOnlySpan<byte> data, out Handshake handshake, out ReadOnlySpan<byte> token)
    {
        handshake = default;
        token = default;
        try
        {
            var r = new NetReader(data);
            if (r.ReadUInt32() != Wire.Magic)
                return "Not a Yeti client.";
            var version = r.ReadUInt16();
            if (version != Wire.Version)
                return $"Yeti network version mismatch: server {Wire.Version}, client {version}. Update the client.";
            handshake = new Handshake(r.ReadString(), r.ReadInt32(), r.ReadDouble(), r.ReadUInt32(), r.ReadInt32());
            token = r.ReadBytes(r.ReadUInt16());
            return r.Remaining == 0 ? null : "Malformed connect request.";
        }
        catch (InvalidDataException)
        {
            return "Malformed connect request.";
        }
    }
}

/// <summary>Debug packet loss: drops a share of incoming UDP packets before LiteNetLib sees them.</summary>
/// <remarks>LiteNetLib's own simulation is compiled out of its release package, hence this layer.</remarks>
internal sealed class PacketLossLayer(double chance) : PacketLayerBase(0)
{
    public override void ProcessInboundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int length)
    {
        if (Random.Shared.NextDouble() < chance)
            length = 0; // LiteNetLib drops empty packets
    }

    public override void ProcessOutBoundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int offset, ref int length) { }
}

/// <summary>
/// Estimates the server's tick on a client from ping/pong samples, as a smooth function of the local clock.
/// </summary>
/// <remarks>
/// Each sample gives an offset: the server's tick at the moment the pong arrived (its stamped tick plus half the
/// round trip) minus the local clock in ticks. The target offset is the sample with the lowest round trip among the
/// last <see cref="Window"/> samples, since queueing delay only ever adds to a round trip and skews it. The published
/// offset slews toward the target by at most <see cref="MaxSlew"/> (5% speed change), so the estimate never jumps or
/// runs backwards. When the target is more than <see cref="SnapTicks"/> ahead (first sample, or the client stalled)
/// it snaps forward; when it is that far behind (the server stalled) the estimate holds still until the target
/// catches up, never moving backwards.
/// </remarks>
internal sealed class TickEstimator(double fixedHz)
{
    private const int Window = 16;
    private const double MaxSlew = 0.05;
    private const double SnapTicks = 8;

    private readonly double[] _offsets = new double[Window];
    private readonly double[] _rtts = new double[Window];
    private int _samples;
    private double _offset;
    private double _lastClock;
    private double _lastTick = double.NegativeInfinity;

    public bool Synced { get; private set; }

    public bool HasSamples => _samples > 0;

    /// <summary>Smoothed round trip, in seconds.</summary>
    public double Rtt { get; private set; }

    public void AddSample(double clock, double serverTick, double rtt)
    {
        rtt = Math.Max(rtt, 0);
        var slot = _samples % Window;
        _offsets[slot] = serverTick + rtt * 0.5 * fixedHz - clock * fixedHz;
        _rtts[slot] = rtt;
        _samples++;
        Rtt = _samples == 1 ? rtt : Rtt + (rtt - Rtt) * 0.1;
    }

    /// <summary>Advances the published offset to <paramref name="clock"/> and returns the estimated server tick.</summary>
    public double Update(double clock)
    {
        if (_samples == 0) return 0;
        var count = Math.Min(_samples, Window);
        var best = 0;
        for (var i = 1; i < count; i++)
            if (_rtts[i] < _rtts[best]) best = i;
        var target = _offsets[best];

        var error = target - _offset;
        var elapsedTicks = Math.Max(clock - _lastClock, 0) * fixedHz;
        if (!Synced || error > SnapTicks)
        {
            _offset = target;
            Synced = true;
        }
        else if (error < -SnapTicks)
        {
            // Far ahead of the server (it stalled): hold the tick where it is until the target catches up.
            _offset = Math.Max(target, _offset - elapsedTicks);
        }
        else
        {
            var maxStep = MaxSlew * elapsedTicks;
            _offset += Math.Clamp(error, -maxStep, maxStep);
        }
        _lastClock = clock;
        _lastTick = Math.Max(_lastTick, clock * fixedHz + _offset);
        return _lastTick;
    }

    public void Reset()
    {
        _samples = 0;
        _offset = 0;
        _lastTick = double.NegativeInfinity;
        Synced = false;
        Rtt = 0;
    }
}
