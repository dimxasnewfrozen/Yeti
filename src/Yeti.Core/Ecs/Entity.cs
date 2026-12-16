using System.Collections;
using System.Runtime.CompilerServices;
using FEntity = Friflo.Engine.ECS.Entity;
using FChildEntities = Friflo.Engine.ECS.ChildEntities;
using FChildEnumerator = Friflo.Engine.ECS.ChildEnumerator;

namespace Yeti;

/// <summary>
/// A handle to an entity in a <see cref="World"/>: a lightweight value (16 bytes) you can copy, store and
/// compare. Components are read and written through it; they live in the world, not in the handle.
/// </summary>
/// <remarks>
/// <para>
/// <c>default(Entity)</c> is the null entity (<see cref="IsAlive"/> is false). A handle to a deleted
/// entity is also not alive, even if its id is later reused: handles compare equal only if they refer to
/// the same incarnation of an id.
/// </para>
/// <para>
/// Calling component or hierarchy methods on an entity that isn't alive throws (typically a
/// <see cref="NullReferenceException"/>); check <see cref="IsAlive"/> when you're unsure.
/// </para>
/// </remarks>
public readonly struct Entity : IEquatable<Entity>
{
    /// <summary>The underlying handle. Engine-internal.</summary>
    internal readonly FEntity Handle;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Entity(FEntity handle) => Handle = handle;

    /// <summary>The entity id, unique among live entities of its world. Ids of deleted entities are reused.</summary>
    public int Id
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Handle.Id;
    }

    /// <summary>True if this handle refers to an entity that exists (not null, not deleted).</summary>
    public bool IsAlive
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Handle.Store != null && !Handle.IsNull;
    }

    /// <summary>The world this entity belongs to.</summary>
    /// <exception cref="InvalidOperationException">The entity is null or was deleted.</exception>
    public World World => Handle.Store != null
        ? World.Of(Handle.Store)
        : throw new InvalidOperationException("A null or deleted entity has no world.");

    // ---- components ----

    /// <summary>Whether the entity has a <typeparamref name="T"/> component.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has<T>() where T : struct, IComponent => Handle.HasComponent<T>();

    /// <summary>
    /// A reference to the entity's <typeparamref name="T"/> component, to read or modify in place:
    /// <c>entity.Get&lt;Transform2D&gt;().Position += delta;</c>
    /// </summary>
    /// <remarks>
    /// Throws if the component is missing (unchecked, for speed: the exception is a
    /// <see cref="NullReferenceException"/>). Use <see cref="Has{T}"/> or <see cref="TryGet{T}"/> when unsure.
    /// The reference is invalidated by any structural change to the entity.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T Get<T>() where T : struct, IComponent => ref Handle.GetComponent<T>();

    /// <summary>Copies the entity's <typeparamref name="T"/> component out, if it has one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGet<T>(out T component) where T : struct, IComponent => Handle.TryGetComponent(out component);

    /// <summary>
    /// Adds a <typeparamref name="T"/> component, or overwrites it if the entity already has one.
    /// Adding is a structural change; overwriting is not.
    /// </summary>
    /// <returns>True if the component was added, false if an existing one was overwritten.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Add<T>(in T component) where T : struct, IComponent => Handle.AddComponent(in component);

    /// <summary>Overwrites the entity's existing <typeparamref name="T"/> component. Never a structural change.</summary>
    /// <exception cref="InvalidOperationException">The entity has no <typeparamref name="T"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set<T>(in T component) where T : struct, IComponent
    {
        if (!Handle.HasComponent<T>()) EcsThrow.MissingComponent<T>(Handle.Id);
        Handle.GetComponent<T>() = component;
    }

    /// <summary>Removes the entity's <typeparamref name="T"/> component (a structural change).</summary>
    /// <returns>True if it was removed, false if the entity didn't have it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove<T>() where T : struct, IComponent => Handle.RemoveComponent<T>();

    // ---- tags ----

    /// <summary>Whether the entity has the tag <typeparamref name="T"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasTag<T>() where T : struct, ITag => Handle.Tags.Has<T>();

    /// <summary>Adds the tag <typeparamref name="T"/> (a structural change).</summary>
    /// <returns>True if it was added, false if the entity already had it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool AddTag<T>() where T : struct, ITag => Handle.AddTag<T>();

    /// <summary>Removes the tag <typeparamref name="T"/> (a structural change).</summary>
    /// <returns>True if it was removed, false if the entity didn't have it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool RemoveTag<T>() where T : struct, ITag => Handle.RemoveTag<T>();

    // ---- lifetime ----

    /// <summary>
    /// Deletes the entity and its components. Its children are not deleted: they are detached and become
    /// root entities. Afterwards this handle (and every copy of it) is no longer <see cref="IsAlive"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Delete() => Handle.DeleteEntity();

    /// <summary>
    /// Deletes the entity and all its descendants: the descendants first (deepest first), then the entity itself.
    /// Allocation-free once warmed up. Like <see cref="Delete"/>, it's a structural change.
    /// </summary>
    public void DeleteTree() => EntityTree.Delete(Handle);

    // ---- hierarchy ----

    /// <summary>The parent entity, or the null entity (not <see cref="IsAlive"/>) for a root.</summary>
    public Entity Parent
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(Handle.Parent);
    }

    /// <summary>The number of direct children.</summary>
    public int ChildCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Handle.ChildCount;
    }

    /// <summary>The direct children, in order. Iterating with <c>foreach</c> doesn't allocate.</summary>
    public ChildEntities Children
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(Handle.ChildEntities);
    }

    /// <summary>
    /// Makes <paramref name="child"/> the last child of this entity, detaching it from its previous parent.
    /// Its own children move with it. Both entities must be in the same world.
    /// </summary>
    /// <remarks>Reparenting is not a structural change; it is safe while iterating a query.</remarks>
    /// <exception cref="InvalidOperationException">The child is an ancestor of this entity (a cycle).</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddChild(Entity child) => Handle.AddChild(child.Handle);

    /// <summary>Detaches <paramref name="child"/> from this entity, making it a root. Its own children stay with it.</summary>
    /// <returns>True if it was a child of this entity.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool RemoveChild(Entity child) => Handle.RemoveChild(child.Handle);

    // ---- equality ----

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(Entity other) => Handle == other.Handle;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Entity other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Handle.Id;

    /// <summary>Whether two handles refer to the same entity (or are both null).</summary>
    public static bool operator ==(Entity left, Entity right) => left.Handle == right.Handle;

    /// <summary>Whether two handles refer to different entities.</summary>
    public static bool operator !=(Entity left, Entity right) => left.Handle != right.Handle;

    /// <summary>The id and component types, for debugging, e.g. <c>id: 3  [Transform2D, WorldMatrix]</c>.</summary>
    public override string ToString()
    {
        if (Handle.Id == 0) return "Entity(null)";
        if (!IsAlive) return $"Entity({Handle.Id}, deleted)";
        return Handle.ToString();
    }
}

/// <summary>
/// The direct children of an <see cref="Entity"/> (see <see cref="Entity.Children"/>).
/// <c>foreach</c> over it doesn't allocate; LINQ over it does.
/// </summary>
public readonly struct ChildEntities : IEnumerable<Entity>
{
    private readonly FChildEntities _children;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ChildEntities(FChildEntities children) => _children = children;

    /// <summary>The number of children.</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _children.Count;
    }

    /// <summary>The child at <paramref name="index"/>.</summary>
    public Entity this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(_children[index]);
    }

    /// <summary>Returns an allocation-free enumerator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator() => new(_children.GetEnumerator());

    IEnumerator<Entity> IEnumerable<Entity>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Enumerates the children of an entity.</summary>
    public struct Enumerator : IEnumerator<Entity>
    {
        private FChildEnumerator _inner;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(FChildEnumerator inner) => _inner = inner;

        /// <inheritdoc />
        public Entity Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_inner.Current);
        }

        object IEnumerator.Current => Current;

        /// <inheritdoc />
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _inner.MoveNext();

        /// <inheritdoc />
        public void Reset() => _inner.Reset();

        /// <inheritdoc />
        public void Dispose() => _inner.Dispose();
    }
}
