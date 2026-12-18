namespace Yeti;

/// <summary>
/// The base class of all systems: logic that runs once per update of the <see cref="Phase"/> it was added to
/// with <see cref="App.AddSystem"/>. Systems in a phase run sorted by their <see cref="SystemOrder"/>, then in the
/// order they were added.
/// </summary>
/// <remarks>
/// <para>
/// Take dependencies (resources, input actions, config) through the constructor. <see cref="World"/>,
/// <see cref="App"/> and <see cref="Resources"/> become available once the system is added to an app; use
/// <see cref="OnAttach"/> for setup that needs them.
/// </para>
/// <para>
/// <see cref="OnUpdate"/> runs every frame (or every fixed step), so it must not allocate: no LINQ, no
/// capturing lambdas, no <c>new</c> of reference types. Iterate entities with <see cref="Query{T1}.Chunks"/>.
/// </para>
/// <code>
/// sealed class GravitySystem(float g) : QuerySystem&lt;Velocity2D&gt;
/// {
///     protected override void OnUpdate()
///     {
///         foreach (var chunk in Query.Chunks)
///             foreach (ref var v in chunk.Span1) v.Value.Y += g * Delta;
///     }
/// }
/// </code>
/// </remarks>
public abstract class GameSystem
{
    private App? _app;
    private World? _world;

    /// <summary>The order the system was added with (see <see cref="SystemOrder"/>).</summary>
    public int Order { get; private set; }

    /// <summary>Whether the system runs. Disabled systems are skipped but keep their place in the phase.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The system's <see cref="Diagnostics.FrameProfiler"/> marker, registered the first time it runs profiled; -1 before.</summary>
    internal int ProfilerMarker = -1;

    /// <summary>
    /// Seconds covered by the current update, as a float: <see cref="Time.FixedDelta"/> in
    /// <see cref="Phase.FixedUpdate"/>, otherwise the frame's scaled <see cref="Time.Delta"/> (0 while paused).
    /// </summary>
    protected float Delta { get; private set; }

    /// <summary>The app this system was added to.</summary>
    /// <exception cref="InvalidOperationException">The system hasn't been added to an app yet.</exception>
    protected App App => _app ?? throw NotAttached();

    /// <summary>The app's world.</summary>
    /// <exception cref="InvalidOperationException">The system hasn't been added to an app yet.</exception>
    protected World World => _world ?? throw NotAttached();

    /// <summary>The app's resources.</summary>
    /// <exception cref="InvalidOperationException">The system hasn't been added to an app yet.</exception>
    protected Resources Resources => App.Resources;

    /// <summary>
    /// Called once when the system is added to an app, after <see cref="World"/>, <see cref="App"/> and
    /// <see cref="Resources"/> become available (and, for a <see cref="QuerySystem{T1}"/>, after its query is
    /// created, so this is the place to add query filters).
    /// </summary>
    protected virtual void OnAttach() { }

    /// <summary>The system's logic, run once per update of its phase while <see cref="Enabled"/>.</summary>
    protected abstract void OnUpdate();

    /// <summary>Binds the system to an app. Called by <see cref="App.AddSystem"/>.</summary>
    internal void Attach(App app, int order)
    {
        if (_app != null)
            throw new InvalidOperationException($"{GetType().Name} was already added to an app; a system instance can only be added once.");
        _app = app;
        _world = app.World;
        Order = order;
        CreateQuery(app.World);
        OnAttach();
    }

    /// <summary>Creates the query of a <see cref="QuerySystem{T1}"/>; nothing for other systems.</summary>
    internal virtual void CreateQuery(World world) { }

    /// <summary>
    /// Restricts a <see cref="QuerySystem{T1}"/>'s query to entities tagged <typeparamref name="TTag"/>; returns
    /// false (doing nothing) for other systems. Engine-internal: client prediction uses it.
    /// </summary>
    internal virtual bool RequireTag<TTag>() where TTag : struct, ITag => false;

    /// <summary>Runs <see cref="OnUpdate"/> with <paramref name="delta"/> as <see cref="Delta"/>.</summary>
    internal void Run(float delta)
    {
        Delta = delta;
        OnUpdate();
    }

    private InvalidOperationException NotAttached() =>
        new($"{GetType().Name} hasn't been added to an app yet. Use OnAttach() for setup that needs the app or world.");
}

/// <summary>A system that iterates the entities with a <typeparamref name="T1"/> component through <see cref="Query"/>.</summary>
public abstract class QuerySystem<T1> : GameSystem
    where T1 : struct, IComponent
{
    /// <summary>The system's query, created when the system is added to an app. Add filters in <see cref="GameSystem.OnAttach"/>.</summary>
    protected Query<T1> Query { get; private set; } = null!;

    internal sealed override void CreateQuery(World world) => Query = world.Query<T1>();

    internal sealed override bool RequireTag<TTag>()
    {
        Query.WithTag<TTag>();
        return true;
    }
}

/// <summary>A system that iterates the entities with all of the given components through <see cref="Query"/>.</summary>
public abstract class QuerySystem<T1, T2> : GameSystem
    where T1 : struct, IComponent
    where T2 : struct, IComponent
{
    /// <summary>The system's query, created when the system is added to an app. Add filters in <see cref="GameSystem.OnAttach"/>.</summary>
    protected Query<T1, T2> Query { get; private set; } = null!;

    internal sealed override void CreateQuery(World world) => Query = world.Query<T1, T2>();

    internal sealed override bool RequireTag<TTag>()
    {
        Query.WithTag<TTag>();
        return true;
    }
}

/// <summary>A system that iterates the entities with all of the given components through <see cref="Query"/>.</summary>
public abstract class QuerySystem<T1, T2, T3> : GameSystem
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
{
    /// <summary>The system's query, created when the system is added to an app. Add filters in <see cref="GameSystem.OnAttach"/>.</summary>
    protected Query<T1, T2, T3> Query { get; private set; } = null!;

    internal sealed override void CreateQuery(World world) => Query = world.Query<T1, T2, T3>();

    internal sealed override bool RequireTag<TTag>()
    {
        Query.WithTag<TTag>();
        return true;
    }
}

/// <summary>A system that iterates the entities with all of the given components through <see cref="Query"/>.</summary>
public abstract class QuerySystem<T1, T2, T3, T4> : GameSystem
    where T1 : struct, IComponent
    where T2 : struct, IComponent
    where T3 : struct, IComponent
    where T4 : struct, IComponent
{
    /// <summary>The system's query, created when the system is added to an app. Add filters in <see cref="GameSystem.OnAttach"/>.</summary>
    protected Query<T1, T2, T3, T4> Query { get; private set; } = null!;

    internal sealed override void CreateQuery(World world) => Query = world.Query<T1, T2, T3, T4>();

    internal sealed override bool RequireTag<TTag>()
    {
        Query.WithTag<TTag>();
        return true;
    }
}
