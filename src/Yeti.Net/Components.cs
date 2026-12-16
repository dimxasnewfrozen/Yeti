using Yeti.Scenes;

namespace Yeti.Net;

/// <summary>
/// Marks a server entity for replication (D-023). On the next snapshot the server gives it a <see cref="NetId"/>
/// and clients create a mirror entity with its replicated components (those opted in with
/// <see cref="NetEndpoint.Replicate{T}"/>, plus <see cref="NetOwner"/> and the parent link). Remove the tag or
/// delete the entity to despawn it on clients. Only meaningful on the server.
/// </summary>
public struct Replicated : ITag;

/// <summary>
/// The network identity of a replicated entity: assigned by the server, never reused, identical on server and
/// clients. Look a mirror up on the client with <see cref="NetClient.TryGetEntity"/>. Don't add or change it yourself.
/// </summary>
[Transient]
public struct NetId : IComponent
{
    /// <summary>The id; never 0 for an assigned entity.</summary>
    public uint Value;

    /// <inheritdoc />
    public override readonly string ToString() => $"NetId({Value})";
}

/// <summary>
/// The client that controls a replicated entity, e.g. its player character. Always replicated. The server routes
/// that client's input commands to it (<see cref="ServerInputs{TCommand}.TryGet(Entity, out TCommand)"/>); on that
/// client the mirror gets <see cref="LocallyOwned"/>.
/// </summary>
[Transient]
public struct NetOwner : IComponent
{
    /// <summary>The owning client.</summary>
    public ConnectionId Owner;

    /// <summary>Creates an owner component.</summary>
    public NetOwner(ConnectionId owner) => Owner = owner;
}

/// <summary>
/// Added by the client to mirror entities whose <see cref="NetOwner"/> is this client (removed if ownership moves
/// away). Use it to pick out the local player: <c>world.Query&lt;Transform2D&gt;().WithTag&lt;LocallyOwned&gt;()</c>.
/// </summary>
[Transient]
public struct LocallyOwned : ITag;

/// <summary>Traffic statistics of a <see cref="NetServer"/> or <see cref="NetClient"/>, updated once per second.</summary>
/// <remarks>Byte counts are UDP payloads as LiteNetLib sends them (headers, acks and resends included).</remarks>
public sealed class NetStats
{
    internal NetStats() { }

    /// <summary>Bytes received per second, averaged over the last second.</summary>
    public double BytesInPerSecond { get; internal set; }

    /// <summary>Bytes sent per second, averaged over the last second.</summary>
    public double BytesOutPerSecond { get; internal set; }

    /// <summary>Packets received per second, averaged over the last second.</summary>
    public double PacketsInPerSecond { get; internal set; }

    /// <summary>Packets sent per second, averaged over the last second.</summary>
    public double PacketsOutPerSecond { get; internal set; }

    /// <summary>
    /// Size in bytes of the latest snapshot: on the server, the largest one sent to any client in the latest round;
    /// on the client, the latest one received (all its parts).
    /// </summary>
    public int LastSnapshotBytes { get; internal set; }

    /// <summary>Average snapshot size in bytes over the last second (per client on the server).</summary>
    public double AverageSnapshotBytes { get; internal set; }

    /// <summary>Snapshots sent (server, summed over clients) or completed (client) per second.</summary>
    public double SnapshotsPerSecond { get; internal set; }

    /// <summary>Replicated entities: in the latest snapshot on the server, mirrored on the client.</summary>
    public int ReplicatedEntities { get; internal set; }

    /// <summary>
    /// Server: fixed ticks on which a client had no new input command and its last one was repeated, per second,
    /// summed over clients. Client: 0.
    /// </summary>
    public double InputRepeatsPerSecond { get; internal set; }

    /// <summary>
    /// Server: input commands skipped per second to keep a client's command buffer short (it ran ahead), summed over
    /// clients. Client: 0.
    /// </summary>
    public double InputSkipsPerSecond { get; internal set; }

    /// <summary>Client only: frames per second rendered by extrapolating past the newest snapshot (snapshots late).</summary>
    public double ExtrapolatedFramesPerSecond { get; internal set; }
}
