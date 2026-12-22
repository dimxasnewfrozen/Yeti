using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Yeti.Net;

/// <summary>
/// The 32-byte private key shared by a game's login service and its game servers (D-024). Connect tokens are sealed
/// with it, so anyone holding it can mint tokens: keep it out of source control, logs and client builds.
/// </summary>
/// <remarks>
/// <see cref="ToString"/> never shows the key. Provision it with <see cref="Generate"/> + <see cref="ToBase64"/> once,
/// then load it on every server from an environment variable or a secret file with <see cref="Load"/>.
/// </remarks>
public sealed class NetSecurityKey
{
    /// <summary>Key length in bytes.</summary>
    public const int Size = 32;

    private readonly byte[] _bytes;

    private NetSecurityKey(byte[] bytes) => _bytes = bytes;

    internal ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>A new random key from the OS's cryptographic random number generator.</summary>
    public static NetSecurityKey Generate() => new(RandomNumberGenerator.GetBytes(Size));

    /// <summary>Parses a key written by <see cref="ToBase64"/>.</summary>
    /// <exception cref="FormatException">Not base64, or not 32 bytes.</exception>
    public static NetSecurityKey FromBase64(string base64)
    {
        ArgumentNullException.ThrowIfNull(base64);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException)
        {
            throw new FormatException("The network key isn't valid base64.");
        }
        if (bytes.Length != Size) throw new FormatException($"The network key must be {Size} bytes; this one is {bytes.Length}.");
        return new NetSecurityKey(bytes);
    }

    /// <summary>
    /// Loads a key from <paramref name="source"/>: <c>env:NAME</c> reads the environment variable NAME,
    /// <c>file:PATH</c> reads a file (e.g. a Docker secret at <c>/run/secrets/...</c>), anything else is the base64
    /// key itself. Error messages never contain the key.
    /// </summary>
    /// <exception cref="FormatException">The variable or file is missing or doesn't hold a valid key.</exception>
    public static NetSecurityKey Load(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.StartsWith("env:", StringComparison.Ordinal))
        {
            var name = source[4..];
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) throw new FormatException($"Environment variable {name} isn't set.");
            return FromBase64(value);
        }
        if (source.StartsWith("file:", StringComparison.Ordinal))
        {
            var path = source[5..];
            if (!File.Exists(path)) throw new FormatException($"Key file '{path}' doesn't exist.");
            return FromBase64(File.ReadAllText(path));
        }
        return FromBase64(source);
    }

    /// <summary>The key as base64, for provisioning secrets. Never log it.</summary>
    public string ToBase64() => Convert.ToBase64String(_bytes);

    /// <summary>Always "NetSecurityKey(redacted)": the key never ends up in logs by accident.</summary>
    public override string ToString() => "NetSecurityKey(redacted)";
}

/// <summary>How a <see cref="NetServer"/> admits clients (<see cref="NetServerConfig.Security"/>).</summary>
public sealed class NetSecurity
{
    /// <summary>The default <see cref="MaxTokenLifetime"/>: 5 minutes.</summary>
    public static readonly TimeSpan DefaultMaxTokenLifetime = TimeSpan.FromMinutes(5);

    private NetSecurity(NetSecurityKey? key, string[] addresses, TimeSpan maxTokenLifetime)
    {
        Key = key;
        ServerAddresses = addresses;
        MaxTokenLifetime = maxTokenLifetime;
    }

    /// <summary>
    /// Development only: any client that passes the handshake connects with a plain address; connections are
    /// unauthenticated and traffic is not encrypted. Every user is anonymous (user id 0). The server logs an error
    /// at startup.
    /// </summary>
    public static NetSecurity None { get; } = new(null, [], DefaultMaxTokenLifetime);

    /// <summary>
    /// Only clients with a valid connect token from the game's login service connect, and every packet of their
    /// session is encrypted and authenticated. <paramref name="serverAddresses"/> are this server's public
    /// <c>host:port</c> addresses, compared (case-insensitively) with the addresses in each token.
    /// </summary>
    public static NetSecurity Tokens(NetSecurityKey key, params IReadOnlyList<string> serverAddresses)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(serverAddresses);
        if (serverAddresses.Count == 0) throw new ArgumentException("Give at least one public host:port address of this server.", nameof(serverAddresses));
        foreach (var a in serverAddresses)
            if (!NetAddress.TryParse(a, out _, out _))
                throw new ArgumentException($"'{a}' isn't a host:port address.", nameof(serverAddresses));
        return new NetSecurity(key, serverAddresses.Select(a => a.Trim()).ToArray(), DefaultMaxTokenLifetime);
    }

    /// <summary>
    /// The longest token lifetime (expiry minus creation time) this server accepts; longer-lived tokens are rejected,
    /// since a leaked long-lived token is a long-lived credential. <see cref="DefaultMaxTokenLifetime"/> (5 minutes)
    /// unless set with <see cref="WithMaxTokenLifetime"/>.
    /// </summary>
    public TimeSpan MaxTokenLifetime { get; }

    /// <summary>A copy of these settings with another <see cref="MaxTokenLifetime"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive, or more than <see cref="ConnectTokenIssuer.MaxLifetime"/>.</exception>
    public NetSecurity WithMaxTokenLifetime(TimeSpan maxTokenLifetime)
    {
        if (maxTokenLifetime < TimeSpan.FromSeconds(1) || maxTokenLifetime > ConnectTokenIssuer.MaxLifetime)
            throw new ArgumentOutOfRangeException(nameof(maxTokenLifetime), $"Must be 1 s to {ConnectTokenIssuer.MaxLifetime.TotalMinutes:0} minutes.");
        return new NetSecurity(Key, (string[])ServerAddresses, maxTokenLifetime);
    }

    /// <summary>Whether clients need connect tokens (and sessions are encrypted).</summary>
    public bool RequiresTokens => Key != null;

    /// <summary>The public addresses tokens must name; empty for <see cref="None"/>.</summary>
    public IReadOnlyList<string> ServerAddresses { get; }

    internal NetSecurityKey? Key { get; }

    /// <inheritdoc />
    public override string ToString() => RequiresTokens ? $"Tokens({string.Join(", ", ServerAddresses)})" : "None";
}

/// <summary>What <see cref="NetServer"/> does when a user connects while already connected.</summary>
public enum DuplicateUserPolicy : byte
{
    /// <summary>Accept the new connection and disconnect the old one ("Signed in from another connection.").</summary>
    KickOld,

    /// <summary>Reject the new connection ("This account is already connected.").</summary>
    RejectNew,
}

/// <summary>The authenticated identity of a connection (<see cref="NetServer.GetUser"/>).</summary>
public readonly struct NetUser
{
    /// <summary>Creates a user.</summary>
    public NetUser(ulong userId, ReadOnlyMemory<byte> userData)
    {
        UserId = userId;
        UserData = userData;
    }

    /// <summary>
    /// The id the login service put in the connect token. 0 means anonymous: every connection without tokens
    /// (<see cref="NetSecurity.None"/>) has it, and tokens can't carry it.
    /// </summary>
    public ulong UserId { get; }

    /// <summary>Up to 256 bytes the login service put in the token (e.g. a display name or entitlements); empty without tokens.</summary>
    public ReadOnlyMemory<byte> UserData { get; }
}

/// <summary>
/// A connect token: issued by a login service with <see cref="ConnectTokenIssuer"/>, handed to the client over
/// HTTPS, and passed to <see cref="NetClient.Connect(ConnectToken)"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout</b> (little-endian). Public header: format version (1 byte), game/protocol hash (8), created and expiry
/// times (Unix seconds, 8 + 8), AEAD nonce (12), server address count (1) and addresses (length-prefixed UTF-8).
/// Then the client-to-server and server-to-client session keys (32 + 32), and the private part: ChaCha20-Poly1305
/// under the server key, with the public header as associated data, sealing the token id (8), user id (8), both
/// session keys (64) and the user data (2 + ≤256), followed by the 16-byte tag.
/// </para>
/// <para>
/// <b>Secrecy.</b> <see cref="ToBytes"/> contains the session keys in the clear, so the token is a secret of its
/// client: deliver it only over HTTPS and never log it. The client sends the server only the public header and the
/// sealed part, never the keys.
/// </para>
/// </remarks>
public sealed class ConnectToken
{
    internal const byte FormatVersion = 1;
    internal const int KeySize = 32;
    internal const int NonceSize = 12;
    internal const int TagSize = 16;
    internal const int MaxAddresses = 8;
    internal const int PrivateFixedSize = 8 + 8 + KeySize * 2 + 2;

    internal readonly byte[] Header;
    internal readonly byte[] ClientToServerKey;
    internal readonly byte[] ServerToClientKey;
    internal readonly byte[] Sealed;

    /// <summary>The header's AEAD nonce: random per token, so it identifies the token on the client.</summary>
    internal readonly byte[] Nonce;

    // DateTimeOffset's range (years 1–9999) in Unix seconds.
    private const long MinUnixSeconds = -62135596800;
    private const long MaxUnixSeconds = 253402300799;

    internal ConnectToken(byte[] header, byte[] c2s, byte[] s2c, byte[] sealedPart)
    {
        Header = header;
        ClientToServerKey = c2s;
        ServerToClientKey = s2c;
        Sealed = sealedPart;
        var h = TokenHeader.Parse(header);
        GameHash = h.GameHash;
        if (h.Created is < MinUnixSeconds or > MaxUnixSeconds || h.Expires is < MinUnixSeconds or > MaxUnixSeconds)
            throw new InvalidDataException("Creation or expiry time out of range.");
        CreatedAt = DateTimeOffset.FromUnixTimeSeconds(h.Created);
        ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(h.Expires);
        Nonce = header.AsSpan(h.NonceOffset, NonceSize).ToArray();
        ServerAddresses = h.Addresses;
    }

    /// <summary>When the login service issued the token.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>When servers stop accepting the token.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>The servers the token is valid for, as <c>host:port</c>, in the order the client tries them.</summary>
    public IReadOnlyList<string> ServerAddresses { get; }

    internal ulong GameHash { get; }

    /// <summary>Serializes the whole token, session keys included: a secret of the client.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[Header.Length + KeySize * 2 + 2 + Sealed.Length];
        var span = bytes.AsSpan();
        Header.CopyTo(span);
        span = span[Header.Length..];
        ClientToServerKey.CopyTo(span);
        ServerToClientKey.CopyTo(span[KeySize..]);
        span = span[(KeySize * 2)..];
        BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)Sealed.Length);
        Sealed.CopyTo(span[2..]);
        return bytes;
    }

    /// <summary><see cref="ToBytes"/> as base64, e.g. for a JSON response.</summary>
    public string ToBase64() => Convert.ToBase64String(ToBytes());

    /// <summary>Parses a token written by <see cref="ToBytes"/>. Doesn't check the seal (only servers can).</summary>
    /// <exception cref="FormatException">Not a connect token.</exception>
    public static ConnectToken FromBytes(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var headerLength = TokenHeader.Measure(bytes);
            var r = new NetReader(bytes[headerLength..]);
            var c2s = r.ReadBytes(KeySize).ToArray();
            var s2c = r.ReadBytes(KeySize).ToArray();
            var sealedLength = r.ReadUInt16();
            if (sealedLength < PrivateFixedSize + TagSize || sealedLength > PrivateFixedSize + ConnectTokenIssuer.MaxUserDataBytes + TagSize)
                throw new InvalidDataException("Bad sealed length.");
            var sealedPart = r.ReadBytes(sealedLength).ToArray();
            if (r.Remaining != 0) throw new InvalidDataException("Trailing bytes.");
            return new ConnectToken(bytes[..headerLength].ToArray(), c2s, s2c, sealedPart);
        }
        catch (InvalidDataException e)
        {
            throw new FormatException("Not a valid connect token: " + e.Message);
        }
    }

    /// <summary>Parses <see cref="ToBase64"/>.</summary>
    /// <exception cref="FormatException">Not base64, or not a connect token.</exception>
    public static ConnectToken FromBase64(string base64)
    {
        ArgumentNullException.ThrowIfNull(base64);
        return FromBytes(Convert.FromBase64String(base64.Trim()));
    }

    /// <summary>
    /// What the client sends in its connect request: the public header, the sealed part, and the index of the
    /// token address it is connecting to (the session keys are derived from that address); no keys.
    /// </summary>
    internal void WriteRequest(ref NetWriter w, int addressIndex)
    {
        w.Write((ushort)(Header.Length + 2 + Sealed.Length + 1));
        w.Write(Header);
        w.Write((ushort)Sealed.Length);
        w.Write(Sealed);
        w.Write((byte)addressIndex);
    }

    /// <summary>Shows the expiry and servers only; never the keys.</summary>
    public override string ToString() => $"ConnectToken(expires {ExpiresAt:u}, servers {string.Join(", ", ServerAddresses)})";
}

/// <summary>The parsed public header of a connect token.</summary>
internal readonly record struct TokenHeader(byte Version, ulong GameHash, long Created, long Expires, int NonceOffset, string[] Addresses)
{
    public static int Measure(ReadOnlySpan<byte> bytes)
    {
        var r = new NetReader(bytes);
        r.ReadBytes(1 + 8 + 8 + 8 + ConnectToken.NonceSize);
        var count = r.ReadByte();
        if (count is 0 or > ConnectToken.MaxAddresses) throw new InvalidDataException("Bad server address count.");
        for (var i = 0; i < count; i++) r.ReadBytes(r.ReadByte());
        return bytes.Length - r.Remaining;
    }

    public static TokenHeader Parse(ReadOnlySpan<byte> header)
    {
        var r = new NetReader(header);
        var version = r.ReadByte();
        var hash = r.ReadUInt64();
        var created = r.ReadInt64();
        var expires = r.ReadInt64();
        var nonceOffset = header.Length - r.Remaining;
        r.ReadBytes(ConnectToken.NonceSize);
        var count = r.ReadByte();
        if (count is 0 or > ConnectToken.MaxAddresses) throw new InvalidDataException("Bad server address count.");
        var addresses = new string[count];
        for (var i = 0; i < count; i++)
            addresses[i] = Encoding.UTF8.GetString(r.ReadBytes(r.ReadByte()));
        return new TokenHeader(version, hash, created, expires, nonceOffset, addresses);
    }
}

/// <summary>
/// Issues connect tokens. For login services: it uses only the BCL (ChaCha20-Poly1305 from
/// System.Security.Cryptography), no transport, and is safe to call from concurrent requests.
/// </summary>
public sealed class ConnectTokenIssuer
{
    /// <summary>The most user data a token carries.</summary>
    public const int MaxUserDataBytes = 256;

    /// <summary>
    /// The longest lifetime <see cref="Create"/> issues: 10 minutes. Tokens only need to live long enough to connect
    /// (about 30–60 s), and servers reject tokens that live longer than their <see cref="NetSecurity.MaxTokenLifetime"/>
    /// (5 minutes by default).
    /// </summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The longest a token request may be on the wire (it must fit the unfragmented connect packet).</summary>
    internal const int MaxRequestBytes = 800;

    private readonly NetSecurityKey _key;
    private readonly TimeProvider _time;

    /// <summary>Creates an issuer that seals tokens with <paramref name="key"/>.</summary>
    /// <param name="key">The key the game servers are configured with.</param>
    /// <param name="time">The clock for creation and expiry times; the system clock by default.</param>
    /// <exception cref="PlatformNotSupportedException">This OS has no ChaCha20-Poly1305.</exception>
    public ConnectTokenIssuer(NetSecurityKey key, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        Crypto.EnsureSupported();
        _key = key;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Issues a token for <paramref name="userId"/>, valid for <paramref name="lifetime"/> (about 30–60 s: just long
    /// enough to connect) on the servers <paramref name="serverAddresses"/> (public <c>host:port</c>, tried in order).
    /// <paramref name="gameId"/> and <paramref name="protocolVersion"/> must match the servers' config.
    /// </summary>
    /// <param name="userId">The authenticated user; not 0, which means "anonymous" (<see cref="NetSecurity.None"/>).</param>
    /// <param name="userData">Up to 256 bytes for <see cref="NetUser.UserData"/>.</param>
    /// <param name="serverAddresses">1–8 public <c>host:port</c> addresses of the servers the token is valid for.</param>
    /// <param name="lifetime">How long the token is valid: positive and at most <see cref="MaxLifetime"/>.</param>
    /// <param name="gameId">The servers' <see cref="NetServerConfig.GameId"/>.</param>
    /// <param name="protocolVersion">The servers' <see cref="NetServerConfig.ProtocolVersion"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">User id 0, or a lifetime that isn't positive or exceeds
    /// <see cref="MaxLifetime"/>.</exception>
    /// <exception cref="ArgumentException">User data over 256 bytes, no or bad addresses (at most 8), a bad game id,
    /// or a token too large for the connect packet.</exception>
    public ConnectToken Create(ulong userId, ReadOnlySpan<byte> userData, IReadOnlyList<string> serverAddresses, TimeSpan lifetime,
        string gameId, int protocolVersion)
    {
        if (userId == 0) throw new ArgumentOutOfRangeException(nameof(userId), "User id 0 is reserved for anonymous connections (NetSecurity.None).");
        if (lifetime <= TimeSpan.Zero || lifetime > MaxLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime), $"The lifetime must be positive and at most {MaxLifetime.TotalMinutes:0} minutes.");
        return Issue(userId, userData, serverAddresses, lifetime, gameId, protocolVersion);
    }

    /// <summary><see cref="Create"/> without the user id and lifetime checks (tests use it to forge such tokens).</summary>
    internal ConnectToken Issue(ulong userId, ReadOnlySpan<byte> userData, IReadOnlyList<string> serverAddresses, TimeSpan lifetime,
        string gameId, int protocolVersion)
    {
        ArgumentNullException.ThrowIfNull(serverAddresses);
        if (userData.Length > MaxUserDataBytes) throw new ArgumentException($"User data is {userData.Length} bytes; the most is {MaxUserDataBytes}.", nameof(userData));
        if (serverAddresses.Count is 0 or > ConnectToken.MaxAddresses) throw new ArgumentException($"Give 1–{ConnectToken.MaxAddresses} server addresses.", nameof(serverAddresses));
        Wire.ValidateGameId(gameId, nameof(gameId));

        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var header = new ByteBuffer();
        var w = new NetWriter(header);
        w.Write(ConnectToken.FormatVersion);
        w.Write(TokenCrypto.GameHash(gameId, protocolVersion));
        w.Write(now);
        w.Write(now + (long)Math.Ceiling(lifetime.TotalSeconds));
        RandomNumberGenerator.Fill(header.Reserve(ConnectToken.NonceSize));
        w.Write((byte)serverAddresses.Count);
        foreach (var address in serverAddresses)
        {
            if (!NetAddress.TryParse(address, out _, out _)) throw new ArgumentException($"'{address}' isn't a host:port address.", nameof(serverAddresses));
            var bytes = Encoding.UTF8.GetBytes(address.Trim());
            if (bytes.Length > 255) throw new ArgumentException($"'{address}' is too long.", nameof(serverAddresses));
            w.Write((byte)bytes.Length);
            w.Write(bytes);
        }
        var headerBytes = header.Span.ToArray();

        var c2s = RandomNumberGenerator.GetBytes(ConnectToken.KeySize);
        var s2c = RandomNumberGenerator.GetBytes(ConnectToken.KeySize);
        var plain = new byte[ConnectToken.PrivateFixedSize + userData.Length];
        var p = plain.AsSpan();
        BinaryPrimitives.WriteUInt64LittleEndian(p, BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8))); // token id
        BinaryPrimitives.WriteUInt64LittleEndian(p[8..], userId);
        c2s.CopyTo(p[16..]);
        s2c.CopyTo(p[(16 + ConnectToken.KeySize)..]);
        BinaryPrimitives.WriteUInt16LittleEndian(p[(16 + ConnectToken.KeySize * 2)..], (ushort)userData.Length);
        userData.CopyTo(p[ConnectToken.PrivateFixedSize..]);

        var sealedPart = new byte[plain.Length + ConnectToken.TagSize];
        var nonce = headerBytes.AsSpan(1 + 8 + 8 + 8, ConnectToken.NonceSize);
        using (var aead = new ChaCha20Poly1305(_key.Bytes))
            aead.Encrypt(nonce, plain, sealedPart.AsSpan(0, plain.Length), sealedPart.AsSpan(plain.Length), headerBytes);
        CryptographicOperations.ZeroMemory(plain);

        var token = new ConnectToken(headerBytes, c2s, s2c, sealedPart);
        if (2 + headerBytes.Length + 2 + sealedPart.Length + 1 > MaxRequestBytes)
            throw new ArgumentException("The token is too large for a connect packet; use fewer or shorter server addresses or less user data.");
        return token;
    }
}

/// <summary>What a valid token grants a connection. The keys are this server's per-server session keys (<see cref="SessionKeys"/>).</summary>
internal sealed record TokenGrant(ulong TokenId, ulong UserId, byte[] UserData, byte[] ClientToServerKey, byte[] ServerToClientKey, long Expires);

/// <summary>
/// Per-server session keys. A token's keys are never used directly: each side derives the keys of one
/// session with HKDF-SHA256, the token key as input and <c>"yeti-net v1" + direction + server address</c> as info,
/// the address being the token address the client connects to, canonicalized (trimmed, ASCII lower case). A token
/// accepted by two servers (whose replay caches are separate) therefore never seals two sessions under one key, so
/// sequence numbers restarting at 0 never reuse a nonce. At accept time the server then mixes in a random salt of
/// its own (<see cref="Salt"/>), sent to the client in the clear, so a restarted server never reuses a session's keys
/// either.
/// </summary>
internal static class SessionKeys
{
    public const byte ClientToServer = 0;
    public const byte ServerToClient = 1;

    private static ReadOnlySpan<byte> Label => "yeti-net v1"u8;

    /// <summary>The canonical form of a <c>host:port</c> address: trimmed UTF-8, ASCII letters in lower case.</summary>
    public static byte[] Canonical(string address)
    {
        var bytes = Encoding.UTF8.GetBytes(address.Trim());
        for (var i = 0; i < bytes.Length; i++)
            if (bytes[i] is >= (byte)'A' and <= (byte)'Z') bytes[i] |= 0x20;
        return bytes;
    }

    /// <summary>Bytes of the random salt a server mixes into each session's keys at accept time.</summary>
    public const int SaltSize = 16;

    private static ReadOnlySpan<byte> SaltLabel => "yeti-net v1 salt"u8;

    /// <summary>
    /// Mixes the server's per-session <paramref name="salt"/> into a per-server key (HKDF-SHA256 with the salt as HKDF
    /// salt). A server that restarted and lost its replay cache picks a new salt, so a replayed connect request never
    /// makes it reuse a session's keys and sequence numbers, and the original client's captured packets don't open in
    /// the new session.
    /// </summary>
    public static byte[] Salt(ReadOnlySpan<byte> key, byte direction, ReadOnlySpan<byte> salt)
    {
        if (salt.Length != SaltSize) throw new ArgumentException($"The salt must be {SaltSize} bytes.", nameof(salt));
        Span<byte> info = stackalloc byte[SaltLabel.Length + 1];
        SaltLabel.CopyTo(info);
        info[^1] = direction;
        var output = new byte[ConnectToken.KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, output, salt, info);
        return output;
    }

    /// <summary>A new random salt.</summary>
    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    /// <summary>The key for one direction of the session with the server at <paramref name="canonicalAddress"/>.</summary>
    public static byte[] Derive(ReadOnlySpan<byte> tokenKey, byte direction, ReadOnlySpan<byte> canonicalAddress)
    {
        if (canonicalAddress.Length > 255) throw new ArgumentException("Server address too long.", nameof(canonicalAddress));
        Span<byte> info = stackalloc byte[Label.Length + 1 + canonicalAddress.Length];
        Label.CopyTo(info);
        info[Label.Length] = direction;
        canonicalAddress.CopyTo(info[(Label.Length + 1)..]);
        var key = new byte[ConnectToken.KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, tokenKey, key, ReadOnlySpan<byte>.Empty, info);
        return key;
    }
}

/// <summary>Validates connect tokens on a server: allocation-light, before any per-connection state exists.</summary>
/// <remarks>
/// The request is <c>[header][sealed length: 2][sealed part][address index: 1]</c>. Every format check runs on the
/// raw span without exceptions; the only exception on the rejection path is the AEAD tag mismatch, which the BCL
/// API throws (the server rate-limits connect requests per IP before they get here).
/// </remarks>
internal sealed class TokenValidator : IDisposable
{
    /// <summary>How far a token's creation time may be in the future (clock skew between login service and server).</summary>
    public const long MaxSkewSeconds = 10;

    /// <summary>Token ids remembered against replay. Each entry is kept until its token expires.</summary>
    public const int ReplayCapacity = 16384;

    private const int FixedHeader = 1 + 8 + 8 + 8 + ConnectToken.NonceSize;

    private readonly ChaCha20Poly1305 _aead;
    private readonly ulong _gameHash;
    private readonly byte[][] _addresses; // canonical
    private readonly long _maxLifetime;
    private readonly ReplayCache _replay = new(ReplayCapacity);

    public TokenValidator(NetSecurity security, string gameId, int protocolVersion)
    {
        Crypto.EnsureSupported();
        _aead = new ChaCha20Poly1305(security.Key!.Bytes);
        _gameHash = TokenCrypto.GameHash(gameId, protocolVersion);
        _addresses = security.ServerAddresses.Select(SessionKeys.Canonical).ToArray();
        _maxLifetime = (long)Math.Ceiling(security.MaxTokenLifetime.TotalSeconds);
    }

    /// <summary>Evictions of unexpired token ids because the replay cache was full (each one weakens replay protection).</summary>
    public long ReplayEvictions => _replay.Evictions;

    /// <summary>
    /// Checks a token request. Returns null and the grant if valid; otherwise the precise reason, for the server
    /// log only. Doesn't record the token: call <see cref="Consume"/> once the connection is accepted.
    /// </summary>
    public string? Validate(ReadOnlySpan<byte> request, long now, out TokenGrant? grant)
    {
        grant = null;
        if (request.Length < FixedHeader + 1) return "malformed token";
        var count = request[FixedHeader];
        if (count is 0 or > ConnectToken.MaxAddresses) return "malformed token (address count)";
        var pos = FixedHeader + 1;
        for (var i = 0; i < count; i++)
        {
            if (pos >= request.Length) return "malformed token";
            pos += 1 + request[pos];
        }
        if (pos + 2 > request.Length) return "malformed token";
        var header = request[..pos];
        var sealedLength = BinaryPrimitives.ReadUInt16LittleEndian(request[pos..]);
        pos += 2;
        var rest = request.Length - pos;
        if (rest < sealedLength + 1) return "malformed token";
        if (rest > sealedLength + 1) return "malformed token (trailing bytes)";
        var sealedPart = request.Slice(pos, sealedLength);
        var index = request[^1];

        if (header[0] != ConnectToken.FormatVersion) return $"unknown token format {header[0]}";
        if (BinaryPrimitives.ReadUInt64LittleEndian(header[1..]) != _gameHash) return "token is for another game id or protocol version";
        var created = BinaryPrimitives.ReadInt64LittleEndian(header[9..]);
        var expires = BinaryPrimitives.ReadInt64LittleEndian(header[17..]);
        if (expires <= now) return $"token expired {now - expires} s ago";
        if (created > now + MaxSkewSeconds) return $"token created {created - now} s in the future (clock skew?)";
        if (expires <= created) return "malformed token (expires before it was created)";
        if (expires - created > _maxLifetime) return $"token lifetime {expires - created} s exceeds MaxTokenLifetime ({_maxLifetime} s)";
        if (index >= count) return "malformed token (address index)";
        var own = OwnAddress(AddressAt(header, index));
        if (own < 0) return "token isn't issued for this server's addresses";
        var plainLength = sealedPart.Length - ConnectToken.TagSize;
        if (plainLength < ConnectToken.PrivateFixedSize || plainLength > ConnectToken.PrivateFixedSize + ConnectTokenIssuer.MaxUserDataBytes)
            return "malformed token (sealed length)";

        Span<byte> plain = stackalloc byte[ConnectToken.PrivateFixedSize + ConnectTokenIssuer.MaxUserDataBytes];
        plain = plain[..plainLength];
        try
        {
            _aead.Decrypt(header.Slice(25, ConnectToken.NonceSize), sealedPart[..plainLength], sealedPart[plainLength..], plain, header);
        }
        catch (AuthenticationTagMismatchException)
        {
            return "token failed authentication (forged, tampered with, or sealed with another key)";
        }

        try
        {
            var tokenId = BinaryPrimitives.ReadUInt64LittleEndian(plain);
            if (_replay.Contains(tokenId, now)) return "token already used (replay)";
            var userId = BinaryPrimitives.ReadUInt64LittleEndian(plain[8..]);
            if (userId == 0) return "token has user id 0 (reserved for anonymous connections)";
            var userDataLength = BinaryPrimitives.ReadUInt16LittleEndian(plain[(16 + ConnectToken.KeySize * 2)..]);
            if (ConnectToken.PrivateFixedSize + userDataLength != plainLength) return "malformed token (user data length)";
            var address = _addresses[own];
            grant = new TokenGrant(
                tokenId,
                userId,
                plain[ConnectToken.PrivateFixedSize..].ToArray(),
                SessionKeys.Derive(plain.Slice(16, ConnectToken.KeySize), SessionKeys.ClientToServer, address),
                SessionKeys.Derive(plain.Slice(16 + ConnectToken.KeySize, ConnectToken.KeySize), SessionKeys.ServerToClient, address),
                expires);
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Marks the token as used, so it can't connect again before it expires.</summary>
    public void Consume(TokenGrant grant, long now) => _replay.Add(grant.TokenId, grant.Expires, now);

    public void Dispose() => _aead.Dispose();

    /// <summary>The <paramref name="index"/>th address of an already length-checked header.</summary>
    private static ReadOnlySpan<byte> AddressAt(ReadOnlySpan<byte> header, int index)
    {
        var pos = FixedHeader + 1;
        for (var i = 0; i < index; i++) pos += 1 + header[pos];
        return header.Slice(pos + 1, header[pos]);
    }

    /// <summary>Which of this server's addresses <paramref name="address"/> is (ASCII case-insensitively), or -1.</summary>
    private int OwnAddress(ReadOnlySpan<byte> address)
    {
        for (var i = 0; i < _addresses.Length; i++)
            if (Ascii.EqualsIgnoreCase(address, _addresses[i])) return i;
        return -1;
    }
}

/// <summary>
/// Token ids seen recently, each kept until its token expires. Fixed capacity: when full, the oldest entry is
/// evicted (and counted), so memory never grows however many tokens arrive.
/// </summary>
internal sealed class ReplayCache(int capacity)
{
    private readonly Dictionary<ulong, long> _expiry = new(capacity);
    private readonly ulong[] _order = new ulong[capacity]; // insertion order, a ring
    private int _head;
    private int _count;

    public long Evictions { get; private set; }

    public int Count => _count;

    public bool Contains(ulong tokenId, long now)
    {
        Purge(now);
        return _expiry.ContainsKey(tokenId);
    }

    public void Add(ulong tokenId, long expires, long now)
    {
        Purge(now);
        if (_expiry.ContainsKey(tokenId)) return;
        if (_count == capacity)
        {
            _expiry.Remove(_order[_head]);
            _head = (_head + 1) % capacity;
            _count--;
            Evictions++;
        }
        _order[(_head + _count) % capacity] = tokenId;
        _count++;
        _expiry[tokenId] = expires;
    }

    /// <summary>Drops expired entries from the oldest end (tokens expire roughly in insertion order).</summary>
    private void Purge(long now)
    {
        while (_count > 0 && (!_expiry.TryGetValue(_order[_head], out var expires) || expires <= now))
        {
            _expiry.Remove(_order[_head]);
            _head = (_head + 1) % capacity;
            _count--;
        }
    }
}

/// <summary>The hash that ties a token to one game and protocol version.</summary>
internal static class TokenCrypto
{
    /// <summary>FNV-1a 64 over the UTF-8 game id, a zero byte and the protocol version: binds a token to one game build.</summary>
    public static ulong GameHash(string gameId, int protocolVersion)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(gameId)) hash = (hash ^ b) * 1099511628211UL;
        hash = (hash ^ 0) * 1099511628211UL;
        for (var i = 0; i < 4; i++) hash = (hash ^ (byte)(protocolVersion >> (8 * i))) * 1099511628211UL;
        return hash;
    }
}

/// <summary>Checks that the OS has the cipher secure sessions need.</summary>
internal static class Crypto
{
    public static void EnsureSupported()
    {
        if (!ChaCha20Poly1305.IsSupported)
            throw new PlatformNotSupportedException("Secure connections need ChaCha20-Poly1305, which this OS's crypto library doesn't provide (Windows 10+, or OpenSSL 1.1+ on Linux).");
    }
}

/// <summary><c>host:port</c> parsing (<c>[v6]:port</c> for IPv6 literals).</summary>
internal static class NetAddress
{
    public static bool TryParse(string? text, out string host, out int port)
    {
        host = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            return false;
        host = text[..colon];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        else if (host.Contains(':')) return false; // an IPv6 literal needs brackets
        return host.Length > 0;
    }
}

/// <summary>An endpoint as a value: IPv4 is mapped into IPv6 form, so both families compare equal.</summary>
internal readonly record struct EndpointKey(ulong Hi, ulong Lo, int Port)
{
    public static EndpointKey From(IPEndPoint endPoint)
    {
        Span<byte> b = stackalloc byte[16];
        b.Clear();
        var address = endPoint.Address;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            b[10] = 0xFF;
            b[11] = 0xFF;
            address.TryWriteBytes(b[12..], out _);
        }
        else
        {
            address.TryWriteBytes(b, out _);
        }
        return new EndpointKey(BinaryPrimitives.ReadUInt64BigEndian(b), BinaryPrimitives.ReadUInt64BigEndian(b[8..]), endPoint.Port);
    }
}
