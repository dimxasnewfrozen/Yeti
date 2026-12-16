// Query, chunk and ForEach types for 1 to 4 components. The four arities are identical apart from the
// type parameters: keep them in sync when editing.
using System.Runtime.CompilerServices;
using Friflo.Engine.ECS;
using FChunkEntities = Friflo.Engine.ECS.ChunkEntities;

namespace Yeti;

/// <summary>The callback of <see cref="Query{T1}.ForEach"/>: refs to the entity's components, then the entity.</summary>
public delegate void ForEachEntity<T1>(ref T1 c1, Entity entity)
    where T1 : struct, IComponent;

/// <summary>
/// A cached query over the entities that have a <typeparamref name="T1"/>, optionally filtered by tags
/// and excluded components. Create it once with <see cref="World.Query{T1}()"/> (or use
/// <see cref="QuerySystem{T1}.Query"/>) and iterate it every frame.
/// </summary>
/// <remarks>
/// <para><b>Iterating.</b> The fastest way is per chunk: each chunk is a run of entities with the same archetype,
/// and its components are contiguous spans. This allocates nothing:
/// <code>
/// foreach (var chunk in query.Chunks)
/// {
///     var a = chunk.Span1;
///     for (var i = 0; i &lt; chunk.Length; i++)
///         a[i].Value += 1; // chunk.Entities[i] is the entity
/// }
/// </code>
/// <see cref="ForEach"/> is shorter but calls a delegate per entity. A lambda that captures variables allocates a
/// closure each time it is created, so in hot paths either use chunks or cache the delegate in a field.
/// </para>
/// <para><b>Structural changes</b> (add/remove component or tag, create/delete entity) must not be made to entities
/// while iterating them; record them in a <see cref="CommandBuffer"/> and play it back after the loop.</para>
/// </remarks>
public sealed class Query<T1>
    where T1 : struct, IComponent
{
    internal readonly ArchetypeQuery<T1> Inner;
    private Tags _withTags;
    private Tags _withoutTags;
    private ComponentTypes _without;

    internal Query(ArchetypeQuery<T1> inner) => Inner = inner;

    /// <summary>The number of entities that currently match.</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Inner.Count;
    }

    /// <summary>The matching entities, one chunk (archetype) at a time. Allocation-free.</summary>
    public QueryChunks<T1> Chunks
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(Inner.Chunks);
    }

    /// <summary>Only match entities that also have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1> WithTag<TTag>() where TTag : struct, ITag
    {
        _withTags.Add(Tags.Get<TTag>());
        Inner.AllTags(_withTags);
        return this;
    }

    /// <summary>Skip entities that have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1> WithoutTag<TTag>() where TTag : struct, ITag
    {
        _withoutTags.Add(Tags.Get<TTag>());
        Inner.WithoutAnyTags(_withoutTags);
        return this;
    }

    /// <summary>Skip entities that have a <typeparamref name="TComponent"/> component. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1> Without<TComponent>() where TComponent : struct, IComponent
    {
        _without.Add(ComponentTypes.Get<TComponent>());
        Inner.WithoutAnyComponents(_without);
        return this;
    }

    /// <summary>
    /// Calls <paramref name="action"/> for every matching entity with refs to its components.
    /// </summary>
    /// <remarks>
    /// Convenient for tools, setup and tests. The iteration itself doesn't allocate, but a lambda that captures
    /// variables allocates a closure whenever it is created; prefer <see cref="Chunks"/> on hot paths (or keep the
    /// delegate in a field). Don't make structural changes from the callback.
    /// </remarks>
    public void ForEach(ForEachEntity<T1> action)
    {
        foreach (var chunk in Inner.Chunks)
        {
            var s1 = chunk.Chunk1.Span;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
                action(ref s1[i], new Entity(entities.EntityAt(i)));
        }
    }
}

/// <summary>The chunks of a <see cref="Query{T1}"/>. Use with <c>foreach</c>; allocation-free.</summary>
public readonly struct QueryChunks<T1>
    where T1 : struct, IComponent
{
    private readonly Friflo.Engine.ECS.QueryChunks<T1> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal QueryChunks(Friflo.Engine.ECS.QueryChunks<T1> inner) => _inner = inner;

    /// <summary>Returns an allocation-free enumerator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator() => new(_inner.GetEnumerator());

    /// <summary>Enumerates the chunks of a query.</summary>
    public struct Enumerator : IDisposable
    {
        private Friflo.Engine.ECS.ChunkEnumerator<T1> _inner;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(Friflo.Engine.ECS.ChunkEnumerator<T1> inner) => _inner = inner;

        /// <summary>The current chunk.</summary>
        public Chunk<T1> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_inner.Current);
        }

        /// <summary>Advances to the next chunk.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _inner.MoveNext();

        /// <summary>Ends the iteration. <c>foreach</c> calls it; the storage tracks open query loops to reject structural changes inside them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => _inner.Dispose();
    }
}

/// <summary>
/// A run of entities that share an archetype, with their components as spans. Index <c>i</c> in every span and in
/// <see cref="Entities"/> refers to the same entity.
/// </summary>
public readonly struct Chunk<T1>
    where T1 : struct, IComponent
{
    private readonly Chunks<T1> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Chunk(Chunks<T1> inner) => _inner = inner;

    /// <summary>The number of entities in the chunk.</summary>
    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Length;
    }

    /// <summary>The <typeparamref name="T1"/> components of the chunk's entities, writable in place.</summary>
    public Span<T1> Span1
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk1.Span;
    }

    /// <summary>The chunk's entities.</summary>
    public ChunkEntities Entities
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_inner.Entities);
    }

    /// <summary>Deconstructs into the component spans and the entities: <c>var (s1, entities) = chunk;</c></summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Deconstruct(out Span<T1> span1, out ChunkEntities entities)
    {
        span1 = _inner.Chunk1.Span;
        entities = new ChunkEntities(_inner.Entities);
    }
}

/// <summary>The callback of <see cref="Query{T1, T2}.ForEach"/>: refs to the entity's components, then the entity.</summary>
public delegate void ForEachEntity<T1, T2>(ref T1 c1, ref T2 c2, Entity entity)
    where T1 : struct, IComponent
    where T2 : struct, IComponent;

/// <summary>
/// A cached query over the entities that have all of <typeparamref name="T1"/>, <typeparamref name="T2"/>, optionally filtered by tags
/// and excluded components. Create it once with <see cref="World.Query{T1, T2}()"/> (or use
/// <see cref="QuerySystem{T1, T2}.Query"/>) and iterate it every frame.
/// </summary>
/// <remarks>
/// <para><b>Iterating.</b> The fastest way is per chunk: each chunk is a run of entities with the same archetype,
/// and its components are contiguous spans. This allocates nothing:
/// <code>
/// foreach (var chunk in query.Chunks)
/// {
///     var a = chunk.Span1;
///     for (var i = 0; i &lt; chunk.Length; i++)
///         a[i].Value += 1; // chunk.Entities[i] is the entity
/// }
/// </code>
/// <see cref="ForEach"/> is shorter but calls a delegate per entity. A lambda that captures variables allocates a
/// closure each time it is created, so in hot paths either use chunks or cache the delegate in a field.
/// </para>
/// <para><b>Structural changes</b> (add/remove component or tag, create/delete entity) must not be made to entities
/// while iterating them; record them in a <see cref="CommandBuffer"/> and play it back after the loop.</para>
/// </remarks>
public sealed class Query<T1, T2>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
{
    internal readonly ArchetypeQuery<T1, T2> Inner;
    private Tags _withTags;
    private Tags _withoutTags;
    private ComponentTypes _without;

    internal Query(ArchetypeQuery<T1, T2> inner) => Inner = inner;

    /// <summary>The number of entities that currently match.</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Inner.Count;
    }

    /// <summary>The matching entities, one chunk (archetype) at a time. Allocation-free.</summary>
    public QueryChunks<T1, T2> Chunks
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(Inner.Chunks);
    }

    /// <summary>Only match entities that also have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2> WithTag<TTag>() where TTag : struct, ITag
    {
        _withTags.Add(Tags.Get<TTag>());
        Inner.AllTags(_withTags);
        return this;
    }

    /// <summary>Skip entities that have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2> WithoutTag<TTag>() where TTag : struct, ITag
    {
        _withoutTags.Add(Tags.Get<TTag>());
        Inner.WithoutAnyTags(_withoutTags);
        return this;
    }

    /// <summary>Skip entities that have a <typeparamref name="TComponent"/> component. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2> Without<TComponent>() where TComponent : struct, IComponent
    {
        _without.Add(ComponentTypes.Get<TComponent>());
        Inner.WithoutAnyComponents(_without);
        return this;
    }

    /// <summary>
    /// Calls <paramref name="action"/> for every matching entity with refs to its components.
    /// </summary>
    /// <remarks>
    /// Convenient for tools, setup and tests. The iteration itself doesn't allocate, but a lambda that captures
    /// variables allocates a closure whenever it is created; prefer <see cref="Chunks"/> on hot paths (or keep the
    /// delegate in a field). Don't make structural changes from the callback.
    /// </remarks>
    public void ForEach(ForEachEntity<T1, T2> action)
    {
        foreach (var chunk in Inner.Chunks)
        {
            var s1 = chunk.Chunk1.Span;
            var s2 = chunk.Chunk2.Span;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
                action(ref s1[i], ref s2[i], new Entity(entities.EntityAt(i)));
        }
    }
}

/// <summary>The chunks of a <see cref="Query{T1, T2}"/>. Use with <c>foreach</c>; allocation-free.</summary>
public readonly struct QueryChunks<T1, T2>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
{
    private readonly Friflo.Engine.ECS.QueryChunks<T1, T2> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal QueryChunks(Friflo.Engine.ECS.QueryChunks<T1, T2> inner) => _inner = inner;

    /// <summary>Returns an allocation-free enumerator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator() => new(_inner.GetEnumerator());

    /// <summary>Enumerates the chunks of a query.</summary>
    public struct Enumerator : IDisposable
    {
        private Friflo.Engine.ECS.ChunkEnumerator<T1, T2> _inner;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(Friflo.Engine.ECS.ChunkEnumerator<T1, T2> inner) => _inner = inner;

        /// <summary>The current chunk.</summary>
        public Chunk<T1, T2> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_inner.Current);
        }

        /// <summary>Advances to the next chunk.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _inner.MoveNext();

        /// <summary>Ends the iteration. <c>foreach</c> calls it; the storage tracks open query loops to reject structural changes inside them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => _inner.Dispose();
    }
}

/// <summary>
/// A run of entities that share an archetype, with their components as spans. Index <c>i</c> in every span and in
/// <see cref="Entities"/> refers to the same entity.
/// </summary>
public readonly struct Chunk<T1, T2>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
{
    private readonly Chunks<T1, T2> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Chunk(Chunks<T1, T2> inner) => _inner = inner;

    /// <summary>The number of entities in the chunk.</summary>
    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Length;
    }

    /// <summary>The <typeparamref name="T1"/> components of the chunk's entities, writable in place.</summary>
    public Span<T1> Span1
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk1.Span;
    }

    /// <summary>The <typeparamref name="T2"/> components of the chunk's entities, writable in place.</summary>
    public Span<T2> Span2
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk2.Span;
    }

    /// <summary>The chunk's entities.</summary>
    public ChunkEntities Entities
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_inner.Entities);
    }

    /// <summary>Deconstructs into the component spans and the entities: <c>var (s1, s2, entities) = chunk;</c></summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Deconstruct(out Span<T1> span1, out Span<T2> span2, out ChunkEntities entities)
    {
        span1 = _inner.Chunk1.Span;
        span2 = _inner.Chunk2.Span;
        entities = new ChunkEntities(_inner.Entities);
    }
}

/// <summary>The callback of <see cref="Query{T1, T2, T3}.ForEach"/>: refs to the entity's components, then the entity.</summary>
public delegate void ForEachEntity<T1, T2, T3>(ref T1 c1, ref T2 c2, ref T3 c3, Entity entity)
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent;

/// <summary>
/// A cached query over the entities that have all of <typeparamref name="T1"/>, <typeparamref name="T2"/>, <typeparamref name="T3"/>, optionally filtered by tags
/// and excluded components. Create it once with <see cref="World.Query{T1, T2, T3}()"/> (or use
/// <see cref="QuerySystem{T1, T2, T3}.Query"/>) and iterate it every frame.
/// </summary>
/// <remarks>
/// <para><b>Iterating.</b> The fastest way is per chunk: each chunk is a run of entities with the same archetype,
/// and its components are contiguous spans. This allocates nothing:
/// <code>
/// foreach (var chunk in query.Chunks)
/// {
///     var a = chunk.Span1;
///     for (var i = 0; i &lt; chunk.Length; i++)
///         a[i].Value += 1; // chunk.Entities[i] is the entity
/// }
/// </code>
/// <see cref="ForEach"/> is shorter but calls a delegate per entity. A lambda that captures variables allocates a
/// closure each time it is created, so in hot paths either use chunks or cache the delegate in a field.
/// </para>
/// <para><b>Structural changes</b> (add/remove component or tag, create/delete entity) must not be made to entities
/// while iterating them; record them in a <see cref="CommandBuffer"/> and play it back after the loop.</para>
/// </remarks>
public sealed class Query<T1, T2, T3>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
{
    internal readonly ArchetypeQuery<T1, T2, T3> Inner;
    private Tags _withTags;
    private Tags _withoutTags;
    private ComponentTypes _without;

    internal Query(ArchetypeQuery<T1, T2, T3> inner) => Inner = inner;

    /// <summary>The number of entities that currently match.</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Inner.Count;
    }

    /// <summary>The matching entities, one chunk (archetype) at a time. Allocation-free.</summary>
    public QueryChunks<T1, T2, T3> Chunks
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(Inner.Chunks);
    }

    /// <summary>Only match entities that also have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2, T3> WithTag<TTag>() where TTag : struct, ITag
    {
        _withTags.Add(Tags.Get<TTag>());
        Inner.AllTags(_withTags);
        return this;
    }

    /// <summary>Skip entities that have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2, T3> WithoutTag<TTag>() where TTag : struct, ITag
    {
        _withoutTags.Add(Tags.Get<TTag>());
        Inner.WithoutAnyTags(_withoutTags);
        return this;
    }

    /// <summary>Skip entities that have a <typeparamref name="TComponent"/> component. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2, T3> Without<TComponent>() where TComponent : struct, IComponent
    {
        _without.Add(ComponentTypes.Get<TComponent>());
        Inner.WithoutAnyComponents(_without);
        return this;
    }

    /// <summary>
    /// Calls <paramref name="action"/> for every matching entity with refs to its components.
    /// </summary>
    /// <remarks>
    /// Convenient for tools, setup and tests. The iteration itself doesn't allocate, but a lambda that captures
    /// variables allocates a closure whenever it is created; prefer <see cref="Chunks"/> on hot paths (or keep the
    /// delegate in a field). Don't make structural changes from the callback.
    /// </remarks>
    public void ForEach(ForEachEntity<T1, T2, T3> action)
    {
        foreach (var chunk in Inner.Chunks)
        {
            var s1 = chunk.Chunk1.Span;
            var s2 = chunk.Chunk2.Span;
            var s3 = chunk.Chunk3.Span;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
                action(ref s1[i], ref s2[i], ref s3[i], new Entity(entities.EntityAt(i)));
        }
    }
}

/// <summary>The chunks of a <see cref="Query{T1, T2, T3}"/>. Use with <c>foreach</c>; allocation-free.</summary>
public readonly struct QueryChunks<T1, T2, T3>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
{
    private readonly Friflo.Engine.ECS.QueryChunks<T1, T2, T3> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal QueryChunks(Friflo.Engine.ECS.QueryChunks<T1, T2, T3> inner) => _inner = inner;

    /// <summary>Returns an allocation-free enumerator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator() => new(_inner.GetEnumerator());

    /// <summary>Enumerates the chunks of a query.</summary>
    public struct Enumerator : IDisposable
    {
        private Friflo.Engine.ECS.ChunkEnumerator<T1, T2, T3> _inner;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(Friflo.Engine.ECS.ChunkEnumerator<T1, T2, T3> inner) => _inner = inner;

        /// <summary>The current chunk.</summary>
        public Chunk<T1, T2, T3> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_inner.Current);
        }

        /// <summary>Advances to the next chunk.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _inner.MoveNext();

        /// <summary>Ends the iteration. <c>foreach</c> calls it; the storage tracks open query loops to reject structural changes inside them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => _inner.Dispose();
    }
}

/// <summary>
/// A run of entities that share an archetype, with their components as spans. Index <c>i</c> in every span and in
/// <see cref="Entities"/> refers to the same entity.
/// </summary>
public readonly struct Chunk<T1, T2, T3>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
{
    private readonly Chunks<T1, T2, T3> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Chunk(Chunks<T1, T2, T3> inner) => _inner = inner;

    /// <summary>The number of entities in the chunk.</summary>
    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Length;
    }

    /// <summary>The <typeparamref name="T1"/> components of the chunk's entities, writable in place.</summary>
    public Span<T1> Span1
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk1.Span;
    }

    /// <summary>The <typeparamref name="T2"/> components of the chunk's entities, writable in place.</summary>
    public Span<T2> Span2
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk2.Span;
    }

    /// <summary>The <typeparamref name="T3"/> components of the chunk's entities, writable in place.</summary>
    public Span<T3> Span3
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk3.Span;
    }

    /// <summary>The chunk's entities.</summary>
    public ChunkEntities Entities
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_inner.Entities);
    }

    /// <summary>Deconstructs into the component spans and the entities: <c>var (s1, s2, s3, entities) = chunk;</c></summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Deconstruct(out Span<T1> span1, out Span<T2> span2, out Span<T3> span3, out ChunkEntities entities)
    {
        span1 = _inner.Chunk1.Span;
        span2 = _inner.Chunk2.Span;
        span3 = _inner.Chunk3.Span;
        entities = new ChunkEntities(_inner.Entities);
    }
}

/// <summary>The callback of <see cref="Query{T1, T2, T3, T4}.ForEach"/>: refs to the entity's components, then the entity.</summary>
public delegate void ForEachEntity<T1, T2, T3, T4>(ref T1 c1, ref T2 c2, ref T3 c3, ref T4 c4, Entity entity)
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
    where T4 : struct, IComponent;

/// <summary>
/// A cached query over the entities that have all of <typeparamref name="T1"/>, <typeparamref name="T2"/>, <typeparamref name="T3"/>, <typeparamref name="T4"/>, optionally filtered by tags
/// and excluded components. Create it once with <see cref="World.Query{T1, T2, T3, T4}()"/> (or use
/// <see cref="QuerySystem{T1, T2, T3, T4}.Query"/>) and iterate it every frame.
/// </summary>
/// <remarks>
/// <para><b>Iterating.</b> The fastest way is per chunk: each chunk is a run of entities with the same archetype,
/// and its components are contiguous spans. This allocates nothing:
/// <code>
/// foreach (var chunk in query.Chunks)
/// {
///     var a = chunk.Span1;
///     for (var i = 0; i &lt; chunk.Length; i++)
///         a[i].Value += 1; // chunk.Entities[i] is the entity
/// }
/// </code>
/// <see cref="ForEach"/> is shorter but calls a delegate per entity. A lambda that captures variables allocates a
/// closure each time it is created, so in hot paths either use chunks or cache the delegate in a field.
/// </para>
/// <para><b>Structural changes</b> (add/remove component or tag, create/delete entity) must not be made to entities
/// while iterating them; record them in a <see cref="CommandBuffer"/> and play it back after the loop.</para>
/// </remarks>
public sealed class Query<T1, T2, T3, T4>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
    where T4 : struct, IComponent
{
    internal readonly ArchetypeQuery<T1, T2, T3, T4> Inner;
    private Tags _withTags;
    private Tags _withoutTags;
    private ComponentTypes _without;

    internal Query(ArchetypeQuery<T1, T2, T3, T4> inner) => Inner = inner;

    /// <summary>The number of entities that currently match.</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Inner.Count;
    }

    /// <summary>The matching entities, one chunk (archetype) at a time. Allocation-free.</summary>
    public QueryChunks<T1, T2, T3, T4> Chunks
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(Inner.Chunks);
    }

    /// <summary>Only match entities that also have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2, T3, T4> WithTag<TTag>() where TTag : struct, ITag
    {
        _withTags.Add(Tags.Get<TTag>());
        Inner.AllTags(_withTags);
        return this;
    }

    /// <summary>Skip entities that have the tag <typeparamref name="TTag"/>. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2, T3, T4> WithoutTag<TTag>() where TTag : struct, ITag
    {
        _withoutTags.Add(Tags.Get<TTag>());
        Inner.WithoutAnyTags(_withoutTags);
        return this;
    }

    /// <summary>Skip entities that have a <typeparamref name="TComponent"/> component. Filters accumulate.</summary>
    /// <returns>This query, for chaining.</returns>
    public Query<T1, T2, T3, T4> Without<TComponent>() where TComponent : struct, IComponent
    {
        _without.Add(ComponentTypes.Get<TComponent>());
        Inner.WithoutAnyComponents(_without);
        return this;
    }

    /// <summary>
    /// Calls <paramref name="action"/> for every matching entity with refs to its components.
    /// </summary>
    /// <remarks>
    /// Convenient for tools, setup and tests. The iteration itself doesn't allocate, but a lambda that captures
    /// variables allocates a closure whenever it is created; prefer <see cref="Chunks"/> on hot paths (or keep the
    /// delegate in a field). Don't make structural changes from the callback.
    /// </remarks>
    public void ForEach(ForEachEntity<T1, T2, T3, T4> action)
    {
        foreach (var chunk in Inner.Chunks)
        {
            var s1 = chunk.Chunk1.Span;
            var s2 = chunk.Chunk2.Span;
            var s3 = chunk.Chunk3.Span;
            var s4 = chunk.Chunk4.Span;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
                action(ref s1[i], ref s2[i], ref s3[i], ref s4[i], new Entity(entities.EntityAt(i)));
        }
    }
}

/// <summary>The chunks of a <see cref="Query{T1, T2, T3, T4}"/>. Use with <c>foreach</c>; allocation-free.</summary>
public readonly struct QueryChunks<T1, T2, T3, T4>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
    where T4 : struct, IComponent
{
    private readonly Friflo.Engine.ECS.QueryChunks<T1, T2, T3, T4> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal QueryChunks(Friflo.Engine.ECS.QueryChunks<T1, T2, T3, T4> inner) => _inner = inner;

    /// <summary>Returns an allocation-free enumerator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator() => new(_inner.GetEnumerator());

    /// <summary>Enumerates the chunks of a query.</summary>
    public struct Enumerator : IDisposable
    {
        private Friflo.Engine.ECS.ChunkEnumerator<T1, T2, T3, T4> _inner;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(Friflo.Engine.ECS.ChunkEnumerator<T1, T2, T3, T4> inner) => _inner = inner;

        /// <summary>The current chunk.</summary>
        public Chunk<T1, T2, T3, T4> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_inner.Current);
        }

        /// <summary>Advances to the next chunk.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _inner.MoveNext();

        /// <summary>Ends the iteration. <c>foreach</c> calls it; the storage tracks open query loops to reject structural changes inside them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => _inner.Dispose();
    }
}

/// <summary>
/// A run of entities that share an archetype, with their components as spans. Index <c>i</c> in every span and in
/// <see cref="Entities"/> refers to the same entity.
/// </summary>
public readonly struct Chunk<T1, T2, T3, T4>
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
    where T4 : struct, IComponent
{
    private readonly Chunks<T1, T2, T3, T4> _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Chunk(Chunks<T1, T2, T3, T4> inner) => _inner = inner;

    /// <summary>The number of entities in the chunk.</summary>
    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Length;
    }

    /// <summary>The <typeparamref name="T1"/> components of the chunk's entities, writable in place.</summary>
    public Span<T1> Span1
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk1.Span;
    }

    /// <summary>The <typeparamref name="T2"/> components of the chunk's entities, writable in place.</summary>
    public Span<T2> Span2
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk2.Span;
    }

    /// <summary>The <typeparamref name="T3"/> components of the chunk's entities, writable in place.</summary>
    public Span<T3> Span3
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk3.Span;
    }

    /// <summary>The <typeparamref name="T4"/> components of the chunk's entities, writable in place.</summary>
    public Span<T4> Span4
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Chunk4.Span;
    }

    /// <summary>The chunk's entities.</summary>
    public ChunkEntities Entities
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_inner.Entities);
    }

    /// <summary>Deconstructs into the component spans and the entities: <c>var (s1, s2, s3, s4, entities) = chunk;</c></summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Deconstruct(out Span<T1> span1, out Span<T2> span2, out Span<T3> span3, out Span<T4> span4, out ChunkEntities entities)
    {
        span1 = _inner.Chunk1.Span;
        span2 = _inner.Chunk2.Span;
        span3 = _inner.Chunk3.Span;
        span4 = _inner.Chunk4.Span;
        entities = new ChunkEntities(_inner.Entities);
    }
}

/// <summary>The entities of a query chunk. Index <c>i</c> matches index <c>i</c> of the chunk's spans.</summary>
public readonly struct ChunkEntities
{
    private readonly FChunkEntities _inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ChunkEntities(FChunkEntities inner) => _inner = inner;

    /// <summary>The number of entities.</summary>
    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Ids.Length;
    }

    /// <summary>The entity ids, contiguous.</summary>
    public ReadOnlySpan<int> Ids
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _inner.Ids;
    }

    /// <summary>The entity at <paramref name="index"/>.</summary>
    public Entity this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_inner.EntityAt(index));
    }

    /// <summary>Returns an allocation-free enumerator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator() => new(_inner);

    /// <summary>Enumerates the entities of a chunk.</summary>
    public struct Enumerator
    {
        private readonly FChunkEntities _inner;
        private readonly int _length;
        private int _index;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(FChunkEntities inner)
        {
            _inner = inner;
            _length = inner.Ids.Length;
            _index = -1;
        }

        /// <summary>The current entity.</summary>
        public readonly Entity Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_inner.EntityAt(_index));
        }

        /// <summary>Advances to the next entity.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => ++_index < _length;
    }
}
