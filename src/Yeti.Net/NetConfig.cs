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
    /// <see cref="NetClient.Connect"/> is called.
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

    /// <summary>Debugging only; see <see cref="NetServerConfig.SimulateLatencyMs"/>.</summary>
    public int SimulateLatencyMs { get; init; }

    /// <summary>Debugging only; see <see cref="NetServerConfig.SimulatePacketLoss"/>.</summary>
    public double SimulatePacketLoss { get; init; }
}
