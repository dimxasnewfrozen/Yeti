namespace Yeti.Net;

/// <summary>Settings for <see cref="NetServerPlugin"/>.</summary>
public sealed record NetServerConfig
{
    /// <summary>The UDP port to listen on. 0 picks a free port (read it back from <see cref="NetServer.Port"/>).</summary>
    public int Port { get; init; } = 7777;

    /// <summary>The most clients connected at once. Further clients are rejected with "Server is full".</summary>
    public int MaxClients { get; init; } = 16;

    /// <summary>
    /// Names the game. A client whose <see cref="NetClientConfig.GameId"/> differs is rejected, so different games
    /// (or a stray scanner) can't connect to this server. 1–64 characters.
    /// </summary>
    public required string GameId { get; init; }

    /// <summary>
    /// The game's network protocol version. Bump it whenever messages or replicated data change incompatibly;
    /// clients with a different version are rejected with a reason that names both versions.
    /// </summary>
    public int ProtocolVersion { get; init; } = 1;

    /// <summary>Seconds without hearing from a client before it is dropped with <see cref="DisconnectCause.Timeout"/>.</summary>
    public double DisconnectTimeout { get; init; } = 5;

    /// <summary>
    /// Snapshots per second sent to each client. Snapshots are taken every <c>round(FixedHz / SnapshotHz)</c>
    /// fixed ticks, so the effective rate is a divisor of <see cref="AppConfig.FixedHz"/> (60 Hz → 20 Hz every 3
    /// ticks). Higher costs bandwidth; lower needs a longer <see cref="NetClientConfig.InterpolationDelay"/>.
    /// </summary>
    public double SnapshotHz { get; init; } = 20;

    /// <summary>
    /// Seconds a client may stay more than 32 snapshots behind in its acknowledgements before it is disconnected
    /// ("Stopped acknowledging snapshots."). A client that far behind gets a full snapshot every time, so one that
    /// stops acknowledging (stalled, or hostile) costs full-state bandwidth until it is dropped. Must be positive;
    /// <see cref="double.PositiveInfinity"/> never drops. Default 10.
    /// </summary>
    public double AckTimeout { get; init; } = 10;

    /// <summary>
    /// The largest reliable message, in serialized bytes, this side sends or accepts (default 64 KiB, 1 KiB–16 MiB).
    /// It caps what a peer can make the server buffer for one message. Sending a larger reliable message throws;
    /// set the same value on <see cref="NetClientConfig.MaxReliableMessageBytes"/>. Unreliable messages are limited
    /// to one packet (about 1.2 KB) regardless.
    /// </summary>
    public int MaxReliableMessageBytes { get; init; } = NetLimits.DefaultMaxReliableMessageBytes;

    /// <summary>
    /// Who may connect (D-024). <see cref="NetSecurity.None"/> (the default, for development and LAN) accepts any
    /// client with a plain address and doesn't encrypt; the server logs a warning. Production servers use
    /// <see cref="NetSecurity.Tokens"/>: only clients with a valid connect token from the game's login service
    /// connect, and every packet of their session is encrypted and authenticated.
    /// </summary>
    public NetSecurity Security { get; init; } = NetSecurity.None;

    /// <summary>
    /// What happens when a user id (from a connect token) connects while already connected. Default
    /// <see cref="DuplicateUserPolicy.KickOld"/>. Ignored without tokens, where every user id is 0.
    /// </summary>
    public DuplicateUserPolicy DuplicateUserPolicy { get; init; } = DuplicateUserPolicy.KickOld;

    /// <summary>
    /// Debugging only: extra milliseconds before each message this side receives becomes visible (0 = off). The delay
    /// adds to the round trip, so it shows up in <see cref="NetClient.Rtt"/> and <see cref="NetServer.GetRtt"/>.
    /// Order is preserved. The connection handshake itself isn't delayed.
    /// </summary>
    public int SimulateLatencyMs { get; init; }

    /// <summary>
    /// Debugging only: the chance (0–1) that each UDP packet this side receives is dropped. Reliable messages are
    /// resent by the transport, so they arrive late; unreliable ones are lost.
    /// </summary>
    public double SimulatePacketLoss { get; init; }
}

/// <summary>Settings for <see cref="NetClientPlugin"/>.</summary>
public sealed record NetClientConfig
{
    /// <summary>
    /// The server to connect to on the first frame (a host name or IP address), or null to stay disconnected until
    /// <see cref="NetClient.Connect(string, int)"/> is called.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>The server's UDP port, used with <see cref="Address"/>.</summary>
    public int Port { get; init; } = 7777;

    /// <summary>Must equal the server's <see cref="NetServerConfig.GameId"/>.</summary>
    public required string GameId { get; init; }

    /// <summary>Must equal the server's <see cref="NetServerConfig.ProtocolVersion"/>.</summary>
    public int ProtocolVersion { get; init; } = 1;

    /// <summary>Seconds without hearing from the server before the client gives up with <see cref="DisconnectCause.Timeout"/>.</summary>
    public double DisconnectTimeout { get; init; } = 5;

    /// <summary>
    /// Seconds that replicated transforms are shown behind the newest server state the client can have, so there
    /// are usually two snapshots to interpolate between (<see cref="NetClient.RenderTick"/>). It counts from arrival:
    /// network latency is added on top automatically. Keep it at least one snapshot interval plus jitter, two to
    /// ride out a lost snapshot: 0.1 s suits 20 Hz snapshots.
    /// </summary>
    public double InterpolationDelay { get; init; } = 0.1;

    /// <summary>
    /// Seconds a transform may be extrapolated past the newest snapshot when snapshots are late; after that it
    /// holds still until the next one arrives.
    /// </summary>
    public double MaxExtrapolation { get; init; } = 0.1;

    /// <summary>
    /// When two consecutive transform samples are farther apart than this (world units), the transform snaps instead
    /// of sliding: respawns and teleports. 0 turns snapping off.
    /// </summary>
    public float SnapDistance { get; init; }

    /// <summary>How many recent input commands each input packet repeats, so a lost packet is covered. 1–16.</summary>
    public int InputRedundancy { get; init; } = 4;

    /// <summary>
    /// The largest reliable message, in serialized bytes, this side sends or accepts; see
    /// <see cref="NetServerConfig.MaxReliableMessageBytes"/>. Set it to the same value as the server.
    /// </summary>
    public int MaxReliableMessageBytes { get; init; } = NetLimits.DefaultMaxReliableMessageBytes;

    /// <summary>Debugging only; see <see cref="NetServerConfig.SimulateLatencyMs"/>.</summary>
    public int SimulateLatencyMs { get; init; }

    /// <summary>Debugging only; see <see cref="NetServerConfig.SimulatePacketLoss"/>.</summary>
    public double SimulatePacketLoss { get; init; }
}

internal static class NetLimits
{
    public const int DefaultMaxReliableMessageBytes = 64 * 1024;
    public const int MinReliableMessageBytes = 1024;
    public const int MaxReliableMessageBytes = 16 * 1024 * 1024;

    public static void ValidateReliableBytes(int value, string paramName)
    {
        if (value is < MinReliableMessageBytes or > MaxReliableMessageBytes)
            throw new ArgumentOutOfRangeException(paramName, value, "MaxReliableMessageBytes must be 1 KiB to 16 MiB.");
    }
}
