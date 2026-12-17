using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using LiteNetLib.Layers;

namespace Yeti.Net;

/// <summary>
/// The encrypted session layer (D-024): a LiteNetLib packet layer that seals every packet of a token session with
/// ChaCha20-Poly1305 and drops anything forged, tampered with or replayed before LiteNetLib parses it. It also
/// applies the debug packet-loss simulation, so both stack.
/// </summary>
/// <remarks>
/// <para>
/// <b>Packet format.</b> <c>[0xFF][sequence: 8 bytes LE][ciphertext][tag: 16 bytes]</c>, 25 bytes of overhead
/// (<see cref="Overhead"/>, reported to LiteNetLib as <c>ExtraPacketSizeForLayer</c>, so its MTU and fragment sizes
/// shrink to match). A LiteNetLib packet never starts with 0xFF (its low 5 bits are the packet type, at most 18), so
/// sealed and plain packets can't be confused. The nonce is a 4-byte direction (0 client→server, 1 server→client)
/// and the sequence; the directions also use different keys, so no nonce is ever reused under one key. The
/// associated data is the 0xFF marker.
/// </para>
/// <para>
/// <b>Replay window.</b> Per session and direction, the highest sequence seen and a 256-bit bitmap: a packet older
/// than 256 sequences, or already seen, is dropped. A sequence is recorded only after its tag verifies.
/// </para>
/// <para>
/// <b>Handshake.</b> The connect request is the one packet sent in the clear: it carries the connect token, which
/// is already sealed (and replay-checked by the server). Sessions are keyed by remote endpoint.
/// <list type="bullet">
/// <item>The client registers its session (keys from the token) before connecting. It sends the connect request in
/// the clear and seals everything else. Until the first sealed packet from the server verifies, it accepts plain
/// <c>Disconnect</c> packets from it, which is how a rejection (and its reason) arrives; after that, nothing
/// plain.</item>
/// <item>The server, in token mode, accepts only plain connect requests from endpoints <i>without</i> a session (live
/// or lingering), and sealed packets from endpoints with one. Ignoring connect requests from session endpoints keeps a
/// spoofed request from making LiteNetLib drop the live peer as a "reconnect" (netcode.io does the same). Connect
/// requests are also rate-limited per source IP (<see cref="ConnectRateLimiter"/>) before LiteNetLib or token
/// validation sees them. The server registers the session from the validated token just before accepting, so the
/// accept packet is already sealed. A rejection goes out in the clear (no session).</item>
/// <item>When a connection ends, the server keeps its session for a while (<see cref="Linger"/>) so the disconnect
/// handshake still gets through, then forgets it.</item>
/// </list>
/// An attacker who can spoof a client's source address can still send a plain connect request in its name before it
/// connects (or after its session is forgotten); that is the same exposure as netcode.io's connection request packet.
/// </para>
/// <para>
/// <b>Cost.</b> Sealing and opening work in place in LiteNetLib's packet buffer and allocate nothing; only a packet
/// that fails authentication allocates (the exception .NET throws for a tag mismatch), and only for endpoints that
/// have a session.
/// </para>
/// </remarks>
internal sealed class SecureLayer : PacketLayerBase
{
    public const byte Marker = 0xFF;
    public const int HeaderSize = 1 + 8;
    public const int TagSize = 16;
    public const int Overhead = HeaderSize + TagSize;

    // LiteNetLib's PacketProperty values (internal there).
    private const int ConnectRequest = 6;
    private const int Disconnect = 8;

    private static ReadOnlySpan<byte> AssociatedData => [Marker];

    private readonly bool _isServer;
    private readonly double _loss;
    private readonly Dictionary<EndpointKey, Session> _sessions = new();
    private readonly List<EndpointKey> _expired = new();
    private readonly ConnectRateLimiter? _limiter;
    private readonly Func<double>? _clock;

    /// <param name="isServer">Server side (rate limits and only admits connect requests in the clear).</param>
    /// <param name="packetLoss">Debug packet-loss chance.</param>
    /// <param name="clock">Seconds, for the server's connect rate limit.</param>
    /// <param name="rateLimit">The server's per-IP connect request limit; null for none.</param>
    public SecureLayer(bool isServer, double packetLoss, Func<double>? clock = null, NetConnectRateLimit? rateLimit = null) : base(Overhead)
    {
        _isServer = isServer;
        _loss = packetLoss;
        if (isServer)
        {
            _clock = clock ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
            if (rateLimit != null) _limiter = new ConnectRateLimiter(rateLimit);
        }
    }

    /// <summary>Packets dropped for failing authentication, replay or session checks (for diagnostics and tests).</summary>
    public long Dropped { get; private set; }

    /// <summary>Connect requests dropped by the per-IP rate limit.</summary>
    public long RateLimited { get; private set; }

    public int SessionCount => _sessions.Count;

    /// <summary>Registers (or replaces) the session with <paramref name="endPoint"/>.</summary>
    public void SetSession(IPEndPoint endPoint, byte[] clientToServerKey, byte[] serverToClientKey)
    {
        var key = EndpointKey.From(endPoint);
        if (_sessions.Remove(key, out var old)) old.Dispose();
        _sessions[key] = _isServer
            ? new Session(serverToClientKey, clientToServerKey, sendDirection: 1)
            : new Session(clientToServerKey, serverToClientKey, sendDirection: 0);
    }

    /// <summary>Lets the session with <paramref name="endPoint"/> finish its disconnect, then forgets it at <paramref name="at"/>.</summary>
    public void Linger(IPEndPoint endPoint, double at)
    {
        if (_sessions.TryGetValue(EndpointKey.From(endPoint), out var s) && double.IsNaN(s.ExpiresAt)) s.ExpiresAt = at;
    }

    public void Clear()
    {
        foreach (var s in _sessions.Values) s.Dispose();
        _sessions.Clear();
    }

    /// <summary>Forgets lingering sessions whose time is up.</summary>
    public void Purge(double now)
    {
        _expired.Clear();
        foreach (var (key, s) in _sessions)
            if (s.ExpiresAt <= now) _expired.Add(key);
        foreach (var key in _expired)
        {
            _sessions.Remove(key, out var s);
            s!.Dispose();
        }
    }

    public override void ProcessInboundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int length)
    {
        if (_loss > 0 && Random.Shared.NextDouble() < _loss)
        {
            length = 0; // LiteNetLib drops empty packets
            return;
        }
        if (length <= 0) return;
        if (_sessions.Count == 0 && !_isServer) return; // a plain (NetSecurity.None) connection: nothing to do
        _sessions.TryGetValue(EndpointKey.From(endPoint), out var session);

        if (data[0] == Marker)
        {
            if (session == null || length <= Overhead || !session.TryOpen(data, ref length)) Drop(ref length);
            return;
        }

        var property = data[0] & 0x1F;
        if (_isServer)
        {
            // Only the token-carrying request travels in the clear, and never from an endpoint with a session: LiteNetLib
            // would treat it as a reconnect and drop the live peer before Yeti sees the token.
            if (property != ConnectRequest || session != null) Drop(ref length);
            else if (_limiter != null && !_limiter.Allow(EndpointKey.From(endPoint) with { Port = 0 }, _clock!()))
            {
                length = 0;
                RateLimited++;
            }
        }
        else if (session != null && (session.Established || property != Disconnect))
        {
            Drop(ref length); // a token session: only a rejection may come in the clear, and only before it's established
        }
    }

    public override void ProcessOutBoundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int offset, ref int length)
    {
        if (endPoint == null || length <= 0 || _sessions.Count == 0) return;
        if (!_sessions.TryGetValue(EndpointKey.From(endPoint), out var session)) return;
        if ((data[offset] & 0x1F) == ConnectRequest) return; // carries the sealed token
        if (data.Length - offset < length + Overhead)
        {
            length = 0; // LiteNetLib always reserves the layer's overhead; never send a packet unsealed
            return;
        }
        session.Seal(data, offset, ref length);
    }

    private void Drop(ref int length)
    {
        length = 0;
        Dropped++;
    }

    /// <summary>One endpoint's keys, send sequence and receive replay window.</summary>
    private sealed class Session : IDisposable
    {
        private const int Window = 256;

        private readonly ChaCha20Poly1305 _send;
        private readonly ChaCha20Poly1305 _receive;
        private readonly uint _sendDirection;
        private readonly ulong[] _seen = new ulong[Window / 64];
        private ulong _nextSend;
        private ulong _highest;
        private bool _any;

        public Session(byte[] sendKey, byte[] receiveKey, uint sendDirection)
        {
            _send = new ChaCha20Poly1305(sendKey);
            _receive = new ChaCha20Poly1305(receiveKey);
            _sendDirection = sendDirection;
        }

        /// <summary>Whether a sealed packet from the peer has verified.</summary>
        public bool Established;

        /// <summary>When a lingering session is forgotten; NaN while the connection lives.</summary>
        public double ExpiresAt = double.NaN;

        public void Seal(byte[] data, int offset, ref int length)
        {
            var n = length;
            Buffer.BlockCopy(data, offset, data, offset + HeaderSize, n); // overlapping move is fine
            data[offset] = Marker;
            var seq = _nextSend++;
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset + 1, 8), seq);
            Span<byte> nonce = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(nonce, _sendDirection);
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);
            var text = data.AsSpan(offset + HeaderSize, n);
            _send.Encrypt(nonce, text, text, data.AsSpan(offset + HeaderSize + n, TagSize), AssociatedData);
            length = n + Overhead;
        }

        public bool TryOpen(byte[] data, ref int length)
        {
            var seq = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1, 8));
            if (!Fresh(seq)) return false;
            var n = length - Overhead;
            Span<byte> nonce = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(nonce, 1 - _sendDirection);
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);
            var text = data.AsSpan(HeaderSize, n);
            try
            {
                _receive.Decrypt(nonce, text, data.AsSpan(HeaderSize + n, TagSize), text, AssociatedData);
            }
            catch (AuthenticationTagMismatchException)
            {
                return false;
            }
            Record(seq);
            Buffer.BlockCopy(data, HeaderSize, data, 0, n);
            length = n;
            Established = true;
            return true;
        }

        private bool Fresh(ulong seq)
        {
            if (!_any || seq > _highest) return true;
            if (_highest - seq >= Window) return false;
            var bit = (int)(seq % Window);
            return (_seen[bit >> 6] & (1UL << (bit & 63))) == 0;
        }

        private void Record(ulong seq)
        {
            if (!_any || seq > _highest)
            {
                if (!_any || seq - _highest >= Window) Array.Clear(_seen);
                else
                    for (var s = _highest + 1; s < seq; s++)
                    {
                        var b = (int)(s % Window);
                        _seen[b >> 6] &= ~(1UL << (b & 63));
                    }
                _highest = seq;
                _any = true;
            }
            var bit = (int)(seq % Window);
            _seen[bit >> 6] |= 1UL << (bit & 63);
        }

        public void Dispose()
        {
            _send.Dispose();
            _receive.Dispose();
        }
    }
}

/// <summary>
/// Per-address token buckets for connect requests (<see cref="NetConnectRateLimit.PerSecond"/> a second, bursts of
/// <see cref="NetConnectRateLimit.Burst"/>), in a fixed-size table that evicts the least recently seen address when
/// full. Allocation-free after construction, so a flood from many addresses costs a dictionary lookup per request and
/// nothing more.
/// </summary>
internal class ConnectRateLimiter<TKey> where TKey : notnull
{
    private readonly double _rate;
    private readonly double _burst;
    private readonly Dictionary<TKey, int> _index;
    private readonly TKey[] _keys;
    private readonly double[] _tokens;
    private readonly double[] _stamp;
    private readonly int[] _prev;
    private readonly int[] _next;
    private int _head = -1; // most recently seen
    private int _tail = -1; // least recently seen
    private int _count;

    public ConnectRateLimiter(NetConnectRateLimit limit)
    {
        limit.Validate(nameof(limit));
        _rate = limit.PerSecond;
        _burst = limit.Burst;
        var capacity = limit.MaxAddresses;
        _index = new Dictionary<TKey, int>(capacity);
        _keys = new TKey[capacity];
        _tokens = new double[capacity];
        _stamp = new double[capacity];
        _prev = new int[capacity];
        _next = new int[capacity];
    }

    /// <summary>Addresses forgotten because the table was full.</summary>
    public long Evictions { get; private set; }

    public int Count => _count;

    /// <summary>Takes one request from <paramref name="ip"/>'s bucket; false if it's empty.</summary>
    public bool Allow(TKey ip, double now)
    {
        if (_index.TryGetValue(ip, out var i))
        {
            _tokens[i] = Math.Min(_burst, _tokens[i] + Math.Max(now - _stamp[i], 0) * _rate);
            Unlink(i);
        }
        else
        {
            if (_count < _keys.Length)
            {
                i = _count++;
            }
            else
            {
                i = _tail;
                Unlink(i);
                _index.Remove(_keys[i]);
                Evictions++;
            }
            _keys[i] = ip;
            _tokens[i] = _burst;
            _index[ip] = i;
        }
        _stamp[i] = now;
        LinkFront(i);
        if (_tokens[i] < 1) return false;
        _tokens[i] -= 1;
        return true;
    }

    private void Unlink(int i)
    {
        if (_prev[i] >= 0) _next[_prev[i]] = _next[i];
        else _head = _next[i];
        if (_next[i] >= 0) _prev[_next[i]] = _prev[i];
        else _tail = _prev[i];
    }

    private void LinkFront(int i)
    {
        _prev[i] = -1;
        _next[i] = _head;
        if (_head >= 0) _prev[_head] = i;
        _head = i;
        if (_tail < 0) _tail = i;
    }
}

/// <summary>The UDP packet layer's limiter, keyed by source IP (port 0).</summary>
internal sealed class ConnectRateLimiter : ConnectRateLimiter<EndpointKey>
{
    public ConnectRateLimiter(NetConnectRateLimit limit) : base(limit) { }

    /// <summary>The default rate and burst, tracking <paramref name="capacity"/> addresses.</summary>
    public ConnectRateLimiter(int capacity) : base(NetConnectRateLimit.Default with { MaxAddresses = capacity }) { }
}
