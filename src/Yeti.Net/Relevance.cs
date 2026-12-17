namespace Yeti.Net;

/// <summary>
/// Interest management: decides which replicated entities each client is sent. Set it on
/// <see cref="NetServer.Relevance"/>; without one, every replicated entity is relevant to every client.
/// </summary>
/// <remarks>
/// <para>
/// The server asks once per client per snapshot: <see cref="BeginConnection"/>, then <see cref="IsRelevant"/> for each
/// replicated entity (in NetId order). An entity that stops being relevant to a client is despawned on that client; when
/// it becomes relevant again it is spawned with its full state, as for a late joiner. Deltas stay correct across this:
/// the server remembers, per client and snapshot, which entities that client was sent.
/// </para>
/// <para>
/// Keep both methods allocation-free and cheap: they run for every (client, entity) pair at
/// <see cref="NetServerConfig.SnapshotHz"/>. Things to keep relevant together:
/// <list type="bullet">
/// <item>A client's own entities (<see cref="NetOwner"/>): a predicted entity that despawns stops being predicted. The
/// server keeps them relevant on its own while <see cref="NetServer.OwnerAlwaysRelevant"/> is true (the default), without
/// asking the filter.</item>
/// <item>A child with its parent: a child whose parent isn't relevant spawns unparented until the parent arrives.</item>
/// <item>Entities that <c>Entity</c> fields refer to: a reference to an entity the client doesn't have reads as null.</item>
/// </list>
/// The host's own connection (<see cref="NetServer.LocalConnection"/>) isn't asked: it shares the server's world.
/// </para>
/// </remarks>
public interface IRelevanceFilter
{
    /// <summary>Called before the <see cref="IsRelevant"/> calls for <paramref name="connection"/>'s snapshot, to look up per-client data once.</summary>
    void BeginConnection(ConnectionId connection) { }

    /// <summary>Whether <paramref name="entity"/> (a replicated entity with a <see cref="NetId"/>) is sent to <paramref name="connection"/>.</summary>
    bool IsRelevant(ConnectionId connection, Entity entity);
}
