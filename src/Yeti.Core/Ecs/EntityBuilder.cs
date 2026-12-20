using System.Runtime.CompilerServices;
using Friflo.Engine.ECS;

namespace Yeti;

/// <summary>
/// Collects the components and tags of a new entity, then creates it in its final archetype in a single structural
/// change, for any number of components (<see cref="World.CreateEntity{T1}(in T1)"/>'s overloads stop at eight). Get one
/// from <see cref="World.Build"/>; it allocates nothing once warm.
/// </summary>
/// <example><code>
/// var e = world.Build()
///     .With(new Transform3D(position)).With(new Health(10)).With(new Speed(3))
///     .WithTag&lt;Enemy&gt;()
///     .Create();
/// </code></example>
/// <remarks>
/// A builder is single-use: <see cref="Create"/> finishes it, and using it (or a copy of it) afterwards throws
/// <see cref="InvalidOperationException"/>. Adding a component type twice keeps the last value. Like any structural
/// change, don't <see cref="Create"/> while iterating a query.
/// </remarks>
public readonly struct EntityBuilder
{
    private readonly State? _state;
    private readonly int _version;

    internal EntityBuilder(State state)
    {
        _state = state;
        _version = state.Version;
    }

    /// <summary>The world the entity will be created in.</summary>
    public World World => Live.World;

    /// <summary>Adds <paramref name="component"/> (or replaces a value of the same type added before).</summary>
    /// <exception cref="InvalidOperationException">The builder was already finished with <see cref="Create"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EntityBuilder With<T>(in T component) where T : struct, IComponent
    {
        Live.Batch.Add(component);
        return this;
    }

    /// <summary>Adds the tag <typeparamref name="T"/>.</summary>
    /// <exception cref="InvalidOperationException">The builder was already finished with <see cref="Create"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EntityBuilder WithTag<T>() where T : struct, ITag
    {
        Live.Batch.AddTag<T>();
        return this;
    }

    /// <summary>Creates the entity with everything added, in one structural change, and finishes the builder.</summary>
    /// <exception cref="InvalidOperationException">The builder was already finished.</exception>
    public Entity Create()
    {
        var state = Live;
        var entity = new Entity(state.Batch.CreateEntity());
        state.Batch.Clear();
        state.Version++;
        state.World.ReturnBuilder(state);
        return entity;
    }

    private State Live
    {
        get
        {
            if (_state == null) throw new InvalidOperationException("This EntityBuilder is empty; get one from World.Build().");
            if (_state.Version != _version) throw new InvalidOperationException("This EntityBuilder was already finished with Create().");
            return _state;
        }
    }

    /// <summary>A pooled builder's buffers; the version tells a live builder from a finished copy.</summary>
    internal sealed class State(World world)
    {
        public readonly World World = world;
        public readonly CreateEntityBatch Batch = new(world.Store);
        public int Version;
    }
}
