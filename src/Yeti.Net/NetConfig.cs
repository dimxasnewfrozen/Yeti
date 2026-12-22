namespace Yeti.Net;

/// <summary>Settings for <see cref="NetServerPlugin"/>.</summary>
public sealed record NetServerConfig
{
    /// <summary>The UDP port to listen on. 0 picks a free port (read it back from <see cref="NetServer.Port"/>).</summary>
    [Range(0, 65535)]
    public int Port { get; init; } = 7777;

    /// <summary>
    /// The most clients connected at once. Further clients are rejected with "Server is full". In host mode
    /// (<see cref="LocalPlayer"/>) the local player counts as one of them: a host for 4 players sets 4, and 3 remote
    /// clients can join.
    /// </summary>
    [Range(1)]
    public int MaxClients { get; init; } = 16;

    /// <summary>
    /// The per-address limit on connect requests, checked before any parsing or cryptography so a flood of
    /// forged requests stays cheap. Default <see cref="NetConnectRateLimit.Default"/>: 5 a second per address, bursts
    /// of 10, 4096 addresses tracked. A transport that secures sessions itself (<see cref="INetTransport.SecuresSessions"/>,
    /// like the default <see cref="UdpTransport"/>, which applies it per source IP in its packet layer when tokens are
    /// required) gets it through <see cref="NetTransportSettings.ConnectRateLimit"/>; with any other transport the
    /// server applies it itself, per <see cref="NetConnectRequest.RemoteAddress"/>, before reading the request. Null
    /// turns the limit off.
    /// </summary>
    public NetConnectRateLimit? ConnectRateLimit { get; init; } = NetConnectRateLimit.Default;

    /// <summary>
    /// Names the game. A client whose <see cref="NetClientConfig.GameId"/> differs is rejected, so different games
    /// (or a stray scanner) can't connect to this server. 1–64 characters.
    /// </summary>
    public required string GameId { get; init; }

    /// <summary>
    /// The game's network protocol version. Bump it whenever messages or replicated data change incompatibly;
    /// clients with a different version are rejected with a reason that names both versions.
    /// </summary>
    [Range(0)]
    public int ProtocolVersion { get; init; } = 1;

    /// <summary>Seconds without hearing from a client before it is dropped with <see cref="DisconnectCause.Timeout"/>.</summary>
    [Range(0.1), Unit(FieldUnit.Seconds)]
    public double DisconnectTimeout { get; init; } = 5;

    /// <summary>
    /// Snapshots per second sent to each client. Snapshots are taken every <c>round(FixedHz / SnapshotHz)</c>
    /// fixed ticks, so the effective rate is a divisor of <see cref="AppConfig.FixedHz"/> (60 Hz → 20 Hz every 3
    /// ticks). Higher costs bandwidth; lower needs a longer <see cref="NetClientConfig.InterpolationDelay"/>.
    /// </summary>
    [Range(1, SoftMax = 60), Unit(FieldUnit.Hertz)]
    public double SnapshotHz { get; init; } = 20;

    /// <summary>
    /// Seconds a client may stay more than 32 snapshots behind in its acknowledgements before it is disconnected
    /// ("Stopped acknowledging snapshots."). A client that far behind gets a full snapshot every time, so one that
    /// stops acknowledging (stalled, or hostile) costs full-state bandwidth until it is dropped. Must be positive;
    /// <see cref="double.PositiveInfinity"/> never drops. Default 10.
    /// </summary>
    [Range(0.1), Unit(FieldUnit.Seconds)]
    public double AckTimeout { get; init; } = 10;

    /// <summary>
    /// The largest reliable message, in serialized bytes, this side sends or accepts (default 64 KiB, 1 KiB–16 MiB).
    /// It caps what a peer can make the server buffer for one message. Sending a larger reliable message throws;
    /// set the same value on <see cref="NetClientConfig.MaxReliableMessageBytes"/>. Unreliable messages are limited
    /// to one packet (about 1.2 KB) regardless.
    /// </summary>
    [Range(1024, 16777216)]
    public int MaxReliableMessageBytes { get; init; } = NetLimits.DefaultMaxReliableMessageBytes;

    /// <summary>
    /// Who may connect. <see cref="NetSecurity.None"/> (the default, for development and LAN) accepts any
    /// client with a plain address and doesn't encrypt; the server logs a warning. Production servers use
    /// <see cref="NetSecurity.Tokens"/>: only clients with a valid connect token from the game's login service
    /// connect, and every packet of their session is encrypted and authenticated.
    /// </summary>
    public NetSecurity Security { get; init; } = NetSecurity.None;

    /// <summary>
    /// What happens when a user id (from a connect token) connects while already connected. Default
    /// <see cref="DuplicateUserPolicy.KickOld"/>. Also covers the host's local player when it connects with a non-zero
    /// user id (<see cref="NetServer.ConnectLocal"/>). Remote clients without tokens are anonymous (user id 0) and never
    /// count as duplicates.
    /// </summary>
    public DuplicateUserPolicy DuplicateUserPolicy { get; init; } = DuplicateUserPolicy.KickOld;

    /// <summary>
    /// Debugging only: extra milliseconds before each message this side receives becomes visible (0 = off). The delay
    /// adds to the round trip, so it shows up in <see cref="NetClient.Rtt"/> and <see cref="NetServer.GetRtt"/>.
    /// Order is preserved. The connection handshake itself isn't delayed.
    /// </summary>
    [Header("Debugging"), Range(0, SoftMax = 1000), Unit("ms")]
    public int SimulateLatencyMs { get; init; }

    /// <summary>
    /// Debugging only: the chance (0–1) that each UDP packet this side receives is dropped. Reliable messages are
    /// resent by the transport, so they arrive late; unreliable ones are lost.
    /// </summary>
    [Range(0, 1)]
    public double SimulatePacketLoss { get; init; }

    /// <summary>
    /// Creates the packet transport (<see cref="INetTransport"/>). Null (the default) uses <see cref="UdpTransport"/>.
    /// Pass e.g. <c>new LoopbackNetwork().CreateTransport</c> for an in-process server, or a game's own transport
    /// (a relay, WebSockets). Clients must use a matching transport.
    /// </summary>
    public Func<NetTransportSettings, INetTransport>? Transport { get; init; }

    /// <summary>
    /// Host mode (a listen server): this app is the server and also plays. On the first frame the server connects a
    /// local player that has no socket (<see cref="NetServer.LocalConnection"/>): it appears in
    /// <see cref="NetEvents.Connected"/> like any client, owns entities through <see cref="NetOwner"/> (the server tags
    /// them <see cref="LocallyOwned"/>), and its input commands are the app's own <see cref="NetInput{TCommand}"/>
    /// values, so shared gameplay (<see cref="NetEndpoint.TryGetCommand{TCommand}"/>) drives it with no latency.
    /// Remote clients connect as usual. Default false (a dedicated server).
    /// </summary>
    public bool LocalPlayer { get; init; }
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
    [Range(1, 65535)]
    public int Port { get; init; } = 7777;

    /// <summary>Must equal the server's <see cref="NetServerConfig.GameId"/>.</summary>
    public required string GameId { get; init; }

    /// <summary>Must equal the server's <see cref="NetServerConfig.ProtocolVersion"/>.</summary>
    [Range(0)]
    public int ProtocolVersion { get; init; } = 1;

    /// <summary>Seconds without hearing from the server before the client gives up with <see cref="DisconnectCause.Timeout"/>.</summary>
    [Range(0.1), Unit(FieldUnit.Seconds)]
    public double DisconnectTimeout { get; init; } = 5;

    /// <summary>
    /// Seconds a connection attempt may take, from the connect request to the server's welcome, before the client gives
    /// up with <see cref="DisconnectCause.Timeout"/> (default 10; <see cref="double.PositiveInfinity"/> waits forever).
    /// This catches what a transport can't see: a transport that accepts at once (<see cref="LoopbackNetwork"/>, a relay)
    /// while the session never completes, e.g. session keys that don't match the server's, or a server that stalls.
    /// With a token listing several servers, a timeout moves on to the next one, as a failed connect does.
    /// </summary>
    [Range(0.1), Unit(FieldUnit.Seconds)]
    public double ConnectTimeout { get; init; } = 10;

    /// <summary>
    /// Engine-sealed token sessions only (a transport that doesn't secure sessions, such as <see cref="LoopbackNetwork"/>
    /// or a relay): how many sealed messages that arrive before the server's salt is confirmed are kept, to be opened
    /// once it is (a message on another stream can overtake the salt). Past it, early messages are dropped. Default 64;
    /// 0 keeps none.
    /// </summary>
    public int EarlySealedMessages { get; init; } = 64;

    /// <summary>
    /// The total bytes of the early sealed messages kept (see <see cref="EarlySealedMessages"/>). Default 262,144
    /// (256 KiB); 0 keeps none.
    /// </summary>
    public int EarlySealedBytes { get; init; } = 256 * 1024;

    /// <summary>
    /// Seconds that replicated transforms are shown behind the newest server state the client can have, so there
    /// are usually two snapshots to interpolate between (<see cref="NetClient.RenderTick"/>). It counts from arrival:
    /// network latency is added on top automatically. Keep it at least one snapshot interval plus jitter, two to
    /// ride out a lost snapshot: 0.1 s suits 20 Hz snapshots.
    /// </summary>
    [Header("Smoothing"), Range(0, SoftMax = 1), Unit(FieldUnit.Seconds)]
    public double InterpolationDelay { get; init; } = 0.1;

    /// <summary>
    /// Seconds a transform may be extrapolated past the newest snapshot when snapshots are late; after that it
    /// holds still until the next one arrives.
    /// </summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public double MaxExtrapolation { get; init; } = 0.1;

    /// <summary>
    /// When two consecutive transform samples are farther apart than this (world units), the transform snaps instead
    /// of sliding: respawns and teleports. 0 turns snapping off.
    /// </summary>
    [Range(0)]
    public float SnapDistance { get; init; }

    /// <summary>
    /// Tags every mirror this client owns (<see cref="LocallyOwned"/>) with <see cref="Predicted"/>, so it is
    /// simulated locally instead of shown a round trip late. Default false.
    /// </summary>
    [Header("Prediction")]
    public bool PredictOwned { get; init; }

    /// <summary>
    /// How far (in each float field, world units for positions) the server's state may differ from the client's
    /// prediction of the same tick before the client rewinds and replays. Quantized fields add their own step on top.
    /// Default 0.01; 0 corrects any difference. A component or field can set its own with
    /// <see cref="NetPrecision.Tolerance"/>; this is the fallback.
    /// </summary>
    [Range(0), Step(0.01)]
    public float PredictionTolerance { get; init; } = 0.01f;

    /// <summary>
    /// Fixed ticks of input commands and predicted state the client keeps for replaying (16–4096, default 128: about
    /// two seconds at 60 Hz). A correction from further back than this can't be replayed: the predicted entities
    /// then jump to the server's state. Raise it for high latency or a high tick rate.
    /// </summary>
    [Range(16, 4096)]
    public int PredictionHistory { get; init; } = 128;

    /// <summary>
    /// Seconds over which the visual jump of a prediction correction fades (the time constant of an exponential
    /// decay; about three of them hide it fully). 0 snaps. Corrections longer than <see cref="SnapDistance"/> (when
    /// set) always snap. Default 0.1.
    /// </summary>
    [Range(0), Unit(FieldUnit.Seconds)]
    public double PredictionSmoothing { get; init; } = 0.1;

    /// <summary>How many recent input commands each input packet repeats, so a lost packet is covered. 1–16.</summary>
    [Range(1, 16)]
    public int InputRedundancy { get; init; } = 4;

    /// <summary>
    /// The largest reliable message, in serialized bytes, this side sends or accepts; see
    /// <see cref="NetServerConfig.MaxReliableMessageBytes"/>. Set it to the same value as the server.
    /// </summary>
    [Range(1024, 16777216)]
    public int MaxReliableMessageBytes { get; init; } = NetLimits.DefaultMaxReliableMessageBytes;

    /// <summary>Debugging only; see <see cref="NetServerConfig.SimulateLatencyMs"/>.</summary>
    [Header("Debugging"), Range(0, SoftMax = 1000), Unit("ms")]
    public int SimulateLatencyMs { get; init; }

    /// <summary>Debugging only; see <see cref="NetServerConfig.SimulatePacketLoss"/>.</summary>
    [Range(0, 1)]
    public double SimulatePacketLoss { get; init; }

    /// <summary>
    /// Creates the packet transport (<see cref="INetTransport"/>); it must match the server's. Null (the default) uses
    /// <see cref="UdpTransport"/>. See <see cref="NetServerConfig.Transport"/>.
    /// </summary>
    public Func<NetTransportSettings, INetTransport>? Transport { get; init; }
}

/// <summary>
/// A token-bucket limit on connect requests per address: each address may send <see cref="Burst"/> requests at once,
/// refilled at <see cref="PerSecond"/>. Requests over the limit are dropped (UDP) or rejected with "Too many connection
/// attempts" before the request is read (other transports). See
/// <see cref="NetServerConfig.ConnectRateLimit"/>.
/// </summary>
public sealed record NetConnectRateLimit
{
    /// <summary>5 requests a second per address, bursts of 10, 4096 addresses tracked.</summary>
    public static NetConnectRateLimit Default { get; } = new();

    /// <summary>Requests per second an address regains (default 5). Must be positive and finite.</summary>
    public double PerSecond { get; init; } = 5;

    /// <summary>Requests an address may send at once (default 10). At least 1.</summary>
    public double Burst { get; init; } = 10;

    /// <summary>
    /// Addresses tracked at once (default 4096); when full, the least recently seen one is forgotten, so memory stays
    /// bounded under a flood from many addresses. At least 1.
    /// </summary>
    public int MaxAddresses { get; init; } = 4096;

    internal void Validate(string paramName)
    {
        if (!(PerSecond > 0) || !double.IsFinite(PerSecond)) throw new ArgumentOutOfRangeException(paramName, PerSecond, "ConnectRateLimit.PerSecond must be positive and finite.");
        if (!(Burst >= 1) || !double.IsFinite(Burst)) throw new ArgumentOutOfRangeException(paramName, Burst, "ConnectRateLimit.Burst must be at least 1.");
        if (MaxAddresses < 1) throw new ArgumentOutOfRangeException(paramName, MaxAddresses, "ConnectRateLimit.MaxAddresses must be at least 1.");
    }
}

/// <summary>The allowed range of <c>MaxReliableMessageBytes</c>, shared by both configs.</summary>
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

/// <summary>
/// How precisely a replicated component's floating-point fields travel, given to
/// <see cref="NetEndpoint.Replicate{T}(NetPrecision)"/>. Quantized values are smaller on the wire, and a changed
/// value is sent as the difference from what the client already has, so slow-moving values cost a byte or two.
/// The default, <see cref="Exact"/>, sends floats unchanged.
/// </summary>
/// <remarks>
/// <para>
/// <b>Transform2D and Transform3D</b> use <see cref="Step"/> for the position, <see cref="ScaleStep"/> for the scale,
/// <see cref="AngleBits"/> for the 2D rotation (radians, wrapped to [−π, π)) and <see cref="QuaternionBits"/> for
/// the 3D rotation. <b>Other components</b> use <see cref="Step"/> for every <c>float</c>, <c>double</c> and
/// vector field (velocities, speeds, nested structs included) and <see cref="QuaternionBits"/> for quaternions.
/// Integers, bools, enums, strings, colors and references are always exact. <see cref="Fields"/> overrides any
/// top-level field by name.
/// </para>
/// <para>
/// Fixed-point values are <c>round(value / step)</c>, clamped to ±2^52; NaN becomes 0. Quaternions are normalized
/// and sent as "smallest three": the index of the largest component in 2 bits plus the other three in
/// <see cref="QuaternionBits"/> bits each. Both sides must use the same precision; it is part of the handshake.
/// </para>
/// </remarks>
public sealed record NetPrecision
{
    /// <summary>Floats are sent as they are: 4 bytes each, bit-exact.</summary>
    public static NetPrecision Exact { get; } = new();

    /// <summary>
    /// A starting point for transforms in world units around a pixel or a centimetre: positions to 0.01, scales
    /// to 0.001, 2D rotations in 14 bits (0.02°), quaternions in 12 bits per component.
    /// </summary>
    public static NetPrecision Transform { get; } = new() { Step = 0.01f, ScaleStep = 0.001f, AngleBits = 14, QuaternionBits = 12 };

    /// <summary>
    /// The fixed-point step for float, double and vector fields (positions, velocities): values are rounded to a
    /// multiple of it. 0 (the default) sends them exactly.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative, NaN or infinite.</exception>
    public float Step
    {
        get => _step;
        init => _step = ValidStep(value, nameof(Step));
    }

    /// <summary>The fixed-point step for transform scales; 0 (the default) uses <see cref="Step"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative, NaN or infinite.</exception>
    public float ScaleStep
    {
        get => _scaleStep;
        init => _scaleStep = ValidStep(value, nameof(ScaleStep));
    }

    /// <summary>
    /// Bits for <c>Transform2D.Rotation</c>, a full turn split into 2^bits steps (4–24; 0, the default, treats it
    /// like any float, with <see cref="Step"/>).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not 0 or 4–24.</exception>
    public int AngleBits
    {
        get => _angleBits;
        init => _angleBits = value is 0 or (>= 4 and <= 24) ? value
            : throw new ArgumentOutOfRangeException(nameof(AngleBits), value, "AngleBits must be 0 or 4–24.");
    }

    /// <summary>
    /// Bits per component for quaternions, sent smallest-three (6–20; 0, the default, sends all four floats exactly).
    /// 12 bits (5 bytes in all) is about 0.03° of error.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not 0 or 6–20.</exception>
    public int QuaternionBits
    {
        get => _quaternionBits;
        init => _quaternionBits = value is 0 or (>= 6 and <= 20) ? value
            : throw new ArgumentOutOfRangeException(nameof(QuaternionBits), value, "QuaternionBits must be 0 or 6–20.");
    }

    /// <summary>
    /// Per-field overrides, by top-level field name: that field uses the given precision's <see cref="Step"/>,
    /// <see cref="AngleBits"/> (any float field can be an angle) and <see cref="QuaternionBits"/> instead of the rules
    /// above; <see cref="Exact"/> keeps it full precision. Null (the default) has none. Unknown names are rejected by
    /// <see cref="NetEndpoint.Replicate{T}(NetPrecision)"/>.
    /// </summary>
    /// <example><c>new NetPrecision { Step = 0.01f, Fields = new Dictionary&lt;string, NetPrecision&gt; { ["Heading"] = new() { AngleBits = 10 }, ["Seed"] = NetPrecision.Exact } }</c></example>
    public IReadOnlyDictionary<string, NetPrecision>? Fields { get; init; }

    /// <summary>
    /// Client prediction: how far this component's float fields (or, inside <see cref="Fields"/>, that one field) may
    /// differ from the server's before the client corrects, instead of <see cref="NetClientConfig.PredictionTolerance"/>.
    /// The field's quantization step is added on top, as for the global tolerance. A field in <see cref="Fields"/>
    /// without its own tolerance uses the component's. Null (the default) uses the client's
    /// <see cref="NetClientConfig.PredictionTolerance"/>. Only the client reads it, so it isn't part of the handshake.
    /// </summary>
    /// <example><c>new NetPrecision { Step = 0.01f, Fields = new Dictionary&lt;string, NetPrecision&gt; { ["Heat"] = new() { Tolerance = 0.5f } } }</c></example>
    /// <exception cref="ArgumentOutOfRangeException">Negative, NaN or infinite.</exception>
    public float? Tolerance
    {
        get => _tolerance;
        init => _tolerance = value is not { } v || (v >= 0 && float.IsFinite(v)) ? value
            : throw new ArgumentOutOfRangeException(nameof(Tolerance), value, "Must be null, 0 or a positive finite number.");
    }

    private readonly float? _tolerance;
    private readonly float _step;
    private readonly float _scaleStep;
    private readonly int _angleBits;
    private readonly int _quaternionBits;

    /// <summary>A stable text form for the handshake hash.</summary>
    internal string Key
    {
        get
        {
            var key = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{_step:R}/{_scaleStep:R}/{_angleBits}/{_quaternionBits}");
            if (Fields is not { Count: > 0 }) return key;
            var names = new List<string>(Fields.Keys);
            names.Sort(StringComparer.Ordinal);
            foreach (var name in names) key += $";{name}={Fields[name].Key}";
            return key;
        }
    }

    /// <summary>The wire precision plus the tolerances: what a compiled codec depends on.</summary>
    internal string CacheKey
    {
        get
        {
            var key = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Key}|{_tolerance:R}");
            if (Fields is not { Count: > 0 }) return key;
            var names = new List<string>(Fields.Keys);
            names.Sort(StringComparer.Ordinal);
            foreach (var name in names) key += string.Create(System.Globalization.CultureInfo.InvariantCulture, $";{name}~{Fields[name]._tolerance:R}");
            return key;
        }
    }

    private static float ValidStep(float value, string name) =>
        value >= 0 && float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(name, value, "Must be 0 or a positive finite number.");
}
