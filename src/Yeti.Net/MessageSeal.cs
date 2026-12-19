using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Yeti.Net;

/// <summary>
/// Message-level session security (D-024) for transports that don't secure sessions themselves
/// (<see cref="INetTransport.SecuresSessions"/> false): the engine seals every message of a connect-token session.
/// </summary>
/// <remarks>
/// <para>
/// <b>Format.</b> <c>[stream: 1][sequence: 8 bytes LE][ciphertext][tag: 16]</c>, <see cref="Overhead"/> = 25 bytes.
/// The stream is the <see cref="Delivery"/> mode: each has its own sequence numbers and replay window, because a
/// transport reorders messages across delivery modes (an unreliable message overtakes a reliable one being resent).
/// The nonce is the direction, the stream and the sequence; the directions also use different keys. The associated
/// data is the stream byte.
/// </para>
/// <para>
/// <b>Replay window.</b> Per stream, the highest sequence seen and a bitmap of the recent ones; older or repeated
/// sequences are dropped, and a sequence is recorded only after its tag verifies. The bitmap covers
/// <see cref="Window"/> sequences (1024) on every stream except <see cref="Delivery.ReliableUnordered"/>, which gets
/// <see cref="UnorderedWindow"/> (65536, 8 KiB): the transport delivers such a message exactly once but in any order, so
/// one being resent can arrive long after later ones, and dropping it would lose a reliable message. The bound: a
/// <c>ReliableUnordered</c> message is still dropped if 65536 or more later messages of that stream arrived before it
/// (the ordered and unreliable streams never need that much: ordered ones arrive in order, unreliable ones may be lost
/// anyway).
/// </para>
/// <para>Allocation-free, except for the exception .NET throws on a tag mismatch.</para>
/// </remarks>
internal sealed class MessageSeal : IDisposable
{
    public const int HeaderSize = 1 + 8;
    public const int TagSize = 16;
    public const int Overhead = HeaderSize + TagSize;
    private const int Streams = 4;
    private const int Window = 1024;
    private const int UnorderedWindow = 65536;

    private readonly ChaCha20Poly1305 _send;
    private readonly ChaCha20Poly1305 _receive;
    private readonly byte _sendDirection;
    private readonly ulong[] _nextSend = new ulong[Streams];
    private readonly ReplayWindow[] _windows = new ReplayWindow[Streams];

    public MessageSeal(NetSessionKeys keys, bool isServer)
    {
        Crypto.EnsureSupported();
        _send = new ChaCha20Poly1305(isServer ? keys.ServerToClient : keys.ClientToServer);
        _receive = new ChaCha20Poly1305(isServer ? keys.ClientToServer : keys.ServerToClient);
        _sendDirection = isServer ? (byte)1 : (byte)0;
        for (var i = 0; i < Streams; i++)
            _windows[i] = new ReplayWindow(i == (int)Delivery.ReliableUnordered ? UnorderedWindow : Window);
    }

    /// <summary>Messages dropped for failing authentication or replay checks.</summary>
    public long Dropped { get; private set; }

    /// <summary>Seals <paramref name="plain"/> into <paramref name="output"/> (reset first).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delivery"/> isn't a <see cref="Delivery"/> value.</exception>
    public void Seal(ReadOnlySpan<byte> plain, Delivery delivery, ByteBuffer output)
    {
        if ((byte)delivery >= Streams) throw new ArgumentOutOfRangeException(nameof(delivery), delivery, "Not a Delivery value.");
        output.Reset();
        var stream = (byte)delivery;
        var seq = _nextSend[stream]++;
        var packet = output.Reserve(Overhead + plain.Length);
        packet[0] = stream;
        BinaryPrimitives.WriteUInt64LittleEndian(packet[1..], seq);
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, _sendDirection, stream, seq);
        _send.Encrypt(nonce, plain, packet.Slice(HeaderSize, plain.Length), packet.Slice(HeaderSize + plain.Length, TagSize), packet[..1]);
    }

    /// <summary>Opens a sealed message into <paramref name="output"/>; false (and counted) if it is forged, tampered with or replayed.</summary>
    public bool TryOpen(ReadOnlySpan<byte> packet, ByteBuffer output)
    {
        if (packet.Length < Overhead || packet[0] >= Streams)
        {
            Dropped++;
            return false;
        }
        var stream = packet[0];
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(packet[1..]);
        var window = _windows[stream];
        if (!window.Fresh(seq))
        {
            Dropped++;
            return false;
        }
        var n = packet.Length - Overhead;
        output.Reset();
        var plain = output.Reserve(n);
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(nonce, (byte)(1 - _sendDirection), stream, seq);
        try
        {
            _receive.Decrypt(nonce, packet.Slice(HeaderSize, n), packet.Slice(HeaderSize + n, TagSize), plain, packet[..1]);
        }
        catch (AuthenticationTagMismatchException)
        {
            Dropped++;
            return false;
        }
        window.Record(seq);
        return true;
    }

    private static void WriteNonce(Span<byte> nonce, byte direction, byte stream, ulong seq)
    {
        nonce[0] = direction;
        nonce[1] = stream;
        nonce[2] = 0;
        nonce[3] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);
    }

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }

    /// <summary>A sliding bitmap of recently accepted sequence numbers, so a replayed message is rejected.</summary>
    /// <param name="size">Sequences covered, a multiple of 64.</param>
    private sealed class ReplayWindow(int size)
    {
        private readonly ulong[] _seen = new ulong[size / 64];
        private readonly ulong _size = (ulong)size;
        private ulong _highest;
        private bool _any;

        public bool Fresh(ulong seq)
        {
            if (!_any || seq > _highest) return true;
            if (_highest - seq >= _size) return false;
            var bit = (int)(seq % _size);
            return (_seen[bit >> 6] & (1UL << (bit & 63))) == 0;
        }

        public void Record(ulong seq)
        {
            if (!_any || seq > _highest)
            {
                if (!_any || seq - _highest >= _size) Array.Clear(_seen);
                else
                    for (var s = _highest + 1; s < seq; s++)
                    {
                        var b = (int)(s % _size);
                        _seen[b >> 6] &= ~(1UL << (b & 63));
                    }
                _highest = seq;
                _any = true;
            }
            var bit = (int)(seq % _size);
            _seen[bit >> 6] |= 1UL << (bit & 63);
        }
    }
}

/// <summary>
/// The client side of an engine-sealed session until the server's salt is confirmed (D-053). The salt travels in the
/// clear, so anyone able to inject packets can send a forged one, and messages on other streams can overtake it. So
/// every distinct salt that arrives becomes a <i>candidate</i> (its keys derived once), and a candidate is committed
/// only when a sealed message opens under it, which a forged salt can't achieve. Sealed messages that arrive before
/// that are kept (bounded) and tried against each new candidate, in arrival order.
/// </summary>
/// <remarks>
/// <para>
/// A repeated salt (retransmitted, or replayed by an attacker) costs nothing: its candidate is reused. At most
/// <see cref="MaxCandidates"/> candidates are kept; a further new salt replaces the least recently seen one, so forged
/// salts can't grow memory. Each new salt costs two HKDF-SHA256 derivations, once.
/// </para>
/// <para>
/// Early messages are capped by count and bytes (<see cref="NetClientConfig.EarlySealedMessages"/>,
/// <see cref="NetClientConfig.EarlySealedBytes"/>); past either cap, new early messages are dropped. A message that
/// arrives after the real salt never needs the buffer: it opens under its candidate at once.
/// </para>
/// </remarks>
internal sealed class SaltHandshake(NetSessionKeys unsalted, int maxMessages, int maxBytes) : IDisposable
{
    /// <summary>The most salt candidates kept at once.</summary>
    public const int MaxCandidates = 4;

    private readonly List<(byte[] Salt, MessageSeal Seal)> _candidates = new(MaxCandidates); // least recently seen first
    private readonly List<byte[]> _early = new();
    private int _earlyBytes;

    /// <summary>Key derivations so far: one per distinct salt (diagnostics and tests).</summary>
    public int Derivations { get; private set; }

    /// <summary>Early sealed messages dropped because the buffer was full.</summary>
    public int DroppedEarly { get; private set; }

    /// <summary>Early sealed messages waiting for their salt.</summary>
    public int EarlyCount => _early.Count;

    /// <summary>
    /// A salt arrived. Returns the committed seal when one of the early messages opens under it: that message's
    /// plaintext is in <paramref name="open"/>, and <paramref name="later"/> holds the early messages that arrived after
    /// it, still sealed (earlier ones didn't open under the real keys, so they are dropped). Otherwise null.
    /// </summary>
    public MessageSeal? AddSalt(ReadOnlySpan<byte> salt, ByteBuffer open, List<byte[]> later)
    {
        for (var i = 0; i < _candidates.Count; i++)
        {
            if (!salt.SequenceEqual(_candidates[i].Salt)) continue;
            var seen = _candidates[i];
            _candidates.RemoveAt(i);
            _candidates.Add(seen); // a repeat: already tried against everything buffered
            return null;
        }
        var seal = new MessageSeal(unsalted.WithServerSalt(salt), isServer: false);
        Derivations++;
        if (_candidates.Count == MaxCandidates)
        {
            _candidates[0].Seal.Dispose();
            _candidates.RemoveAt(0);
        }
        _candidates.Add((salt.ToArray(), seal));
        for (var i = 0; i < _early.Count; i++)
        {
            if (!seal.TryOpen(_early[i], open)) continue;
            for (var j = i + 1; j < _early.Count; j++) later.Add(_early[j]);
            return Commit(seal);
        }
        return null;
    }

    /// <summary>
    /// A sealed message arrived. Returns the committed seal if it opens under a candidate (the plaintext is in
    /// <paramref name="open"/>); otherwise keeps it for later salts, within the caps, and returns null.
    /// </summary>
    public MessageSeal? AddSealed(ReadOnlySpan<byte> packet, ByteBuffer open)
    {
        for (var i = _candidates.Count - 1; i >= 0; i--)
            if (_candidates[i].Seal.TryOpen(packet, open)) return Commit(_candidates[i].Seal);
        if (_early.Count >= maxMessages || _earlyBytes + packet.Length > maxBytes)
        {
            DroppedEarly++;
            return null;
        }
        _early.Add(packet.ToArray());
        _earlyBytes += packet.Length;
        return null;
    }

    private MessageSeal Commit(MessageSeal chosen)
    {
        foreach (var (_, seal) in _candidates)
            if (seal != chosen) seal.Dispose();
        _candidates.Clear();
        _early.Clear();
        _earlyBytes = 0;
        return chosen;
    }

    public void Dispose()
    {
        foreach (var (_, seal) in _candidates) seal.Dispose();
        _candidates.Clear();
        _early.Clear();
    }
}
