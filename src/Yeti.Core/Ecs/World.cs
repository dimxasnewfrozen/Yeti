using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Friflo.Engine.ECS;

namespace Yeti;

/// <summary>
/// An ECS world: the set of entities and their components. Every <see cref="App"/> owns one
/// (<see cref="App.World"/>); you can also create standalone worlds, e.g. in tests.
/// </summary>
/// <remarks>
/// Components are stored by archetype (the set of component types an entity has), so iterating a
/// <see cref="Query{T1}"/> walks contiguous arrays. Adding or removing a component or tag is a
/// <b>structural change</b> that moves the entity to another archetype; don't make structural changes
/// to entities a query is iterating. Record them in a <see cref="CommandBuffer"/> instead and play it back
/// after the loop.
/// </remarks>
public sealed class World
{
    // Maps the storage back to its World, for Entity.World. Read rarely, never on a hot path.
    private static readonly ConditionalWeakTable<EntityStore, World> Worlds = new();

    private readonly Stack<EntityBuilder.State> _builders = new();

    /// <summary>Creates an empty world.</summary>
    public World()
    {
        Store = new EntityStore();
        Worlds.Add(Store, this);
    }

    /// <summary>The underlying storage. Engine-internal.</summary>
    internal EntityStore Store { get; }

    /// <summary>Finds the <see cref="World"/> that owns <paramref name="store"/>.</summary>
    internal static World Of(EntityStore store) =>
        Worlds.TryGetValue(store, out var world)
            ? world
            : throw new InvalidOperationException("The entity's storage does not belong to a Yeti World.");

    /// <summary>The number of live entities.</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Store.Count;
    }

    /// <summary>Creates an entity with no components.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity() => new(Store.CreateEntity());

    /// <summary>Creates an entity with one component, in a single structural change.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1>(in T1 c1)
        where T1 : struct, IComponent
        => new(Store.CreateEntity(c1));

    /// <summary>Creates an entity with two components, in a single structural change.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1, T2>(in T1 c1, in T2 c2)
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        => new(Store.CreateEntity(c1, c2));

    /// <summary>Creates an entity with three components, in a single structural change.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1, T2, T3>(in T1 c1, in T2 c2, in T3 c3)
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        => new(Store.CreateEntity(c1, c2, c3));

    /// <summary>Creates an entity with four components, in a single structural change.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1, T2, T3, T4>(in T1 c1, in T2 c2, in T3 c3, in T4 c4)
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        where T4 : struct, IComponent
        => new(Store.CreateEntity(c1, c2, c3, c4));

    /// <summary>Creates an entity with five components, in a single structural change.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1, T2, T3, T4, T5>(in T1 c1, in T2 c2, in T3 c3, in T4 c4, in T5 c5)
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        where T4 : struct, IComponent
        where T5 : struct, IComponent
        => new(Store.CreateEntity(c1, c2, c3, c4, c5));

    /// <summary>Creates an entity with six components, in a single structural change.</summary>
    /// <remarks>Overloads go up to eight components; for more, use <see cref="Build"/>, which takes any number in one structural change.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1, T2, T3, T4, T5, T6>(in T1 c1, in T2 c2, in T3 c3, in T4 c4, in T5 c5, in T6 c6)
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        where T4 : struct, IComponent
        where T5 : struct, IComponent
        where T6 : struct, IComponent
        => new(Store.CreateEntity(c1, c2, c3, c4, c5, c6));

    /// <summary>Creates an entity with seven components, in a single structural change.</summary>
    /// <remarks>Overloads go up to eight components; add more with <c>Add</c> afterwards (one structural change each).</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1, T2, T3, T4, T5, T6, T7>(in T1 c1, in T2 c2, in T3 c3, in T4 c4, in T5 c5, in T6 c6, in T7 c7)
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        where T4 : struct, IComponent
        where T5 : struct, IComponent
        where T6 : struct, IComponent
        where T7 : struct, IComponent
        => new(Store.CreateEntity(c1, c2, c3, c4, c5, c6, c7));

    /// <summary>Creates an entity with eight components, in a single structural change.</summary>
    /// <remarks>Overloads go up to eight components; add more with <c>Add</c> afterwards (one structural change each).</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity CreateEntity<T1, T2, T3, T4, T5, T6, T7, T8>(in T1 c1, in T2 c2, in T3 c3, in T4 c4, in T5 c5, in T6 c6, in T7 c7, in T8 c8)
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        where T4 : struct, IComponent
        where T5 : struct, IComponent
        where T6 : struct, IComponent
        where T7 : struct, IComponent
        where T8 : struct, IComponent
        => new(Store.CreateEntity(c1, c2, c3, c4, c5, c6, c7, c8));

    /// <summary>
    /// Starts an entity with any number of components and tags, created in a single structural change by
    /// <see cref="EntityBuilder.Create"/>: <c>world.Build().With(a).With(b).WithTag&lt;T&gt;().Create()</c>.
    /// </summary>
    /// <remarks>
    /// The builder's buffers are pooled by the world, so building allocates nothing once warm. Finish every builder
    /// with <see cref="EntityBuilder.Create"/>, which returns it to the pool; one that is dropped unfinished is only
    /// garbage-collected, and the pool makes a new one next time.
    /// </remarks>
    public EntityBuilder Build() => new(_builders.Count > 0 ? _builders.Pop() : new EntityBuilder.State(this));

    /// <summary>Takes back a finished builder's buffers.</summary>
    internal void ReturnBuilder(EntityBuilder.State state) => _builders.Push(state);

    /// <summary>Gets the live entity with <paramref name="id"/>.</summary>
    /// <exception cref="ArgumentException">No live entity has that id.</exception>
    public Entity GetEntity(int id) =>
        TryGetEntity(id, out var entity)
            ? entity
            : throw new ArgumentException($"No live entity with id {id}.", nameof(id));

    /// <summary>Gets the live entity with <paramref name="id"/>, if there is one.</summary>
    /// <returns>False if the id was never used or its entity was deleted.</returns>
    public bool TryGetEntity(int id, out Entity entity)
    {
        if (id > 0 && id < Store.Capacity && Store.TryGetEntityById(id, out var handle) && !handle.IsNull)
        {
            entity = new Entity(handle);
            return true;
        }
        entity = default;
        return false;
    }

    /// <summary>
    /// Creates a query over entities that have <typeparamref name="T1"/>. Create queries once (e.g. in a
    /// system's constructor) and keep them: a query caches its matching archetypes and updates itself
    /// as entities change.
    /// </summary>
    public Query<T1> Query<T1>()
        where T1 : struct, IComponent
        => new(Store.Query<T1>());

    /// <summary>Creates a query over entities that have all of the given components. See <see cref="Query{T1}()"/>.</summary>
    public Query<T1, T2> Query<T1, T2>()
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        => new(Store.Query<T1, T2>());

    /// <summary>Creates a query over entities that have all of the given components. See <see cref="Query{T1}()"/>.</summary>
    public Query<T1, T2, T3> Query<T1, T2, T3>()
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        => new(Store.Query<T1, T2, T3>());

    /// <summary>Creates a query over entities that have all of the given components. See <see cref="Query{T1}()"/>.</summary>
    public Query<T1, T2, T3, T4> Query<T1, T2, T3, T4>()
        where T1 : struct, IComponent
        where T2 : struct, IComponent
        where T3 : struct, IComponent
        where T4 : struct, IComponent
        => new(Store.Query<T1, T2, T3, T4>());

    /// <summary>
    /// Creates a reusable command buffer that records structural changes and applies them on
    /// <see cref="CommandBuffer.Playback"/>. Keep one per system rather than creating one per frame.
    /// </summary>
    public CommandBuffer CreateCommandBuffer() => new(Store.GetCommandBuffer());

    /// <inheritdoc />
    public override string ToString() => $"World(Count: {Count})";
}

/// <summary>Helpers shared by the facade types.</summary>
internal static class EcsThrow
{
    [DoesNotReturn]
    public static void MissingComponent<T>(int id) =>
        throw new InvalidOperationException($"Entity {id} has no {typeof(T).Name} component.");
}
