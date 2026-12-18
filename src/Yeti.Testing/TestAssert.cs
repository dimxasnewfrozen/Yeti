namespace Yeti.Testing;

/// <summary>
/// Thrown by Yeti.Testing's assertion helpers. A plain exception, so any test framework (xUnit, NUnit, MSTest, a
/// console runner) reports it as a failure.
/// </summary>
public sealed class TestAssertionException : Exception
{
    /// <summary>Creates the exception with a message describing what was expected.</summary>
    public TestAssertionException(string message) : base(message) { }
}

/// <summary>
/// Small framework-agnostic assertions over a <see cref="World"/>. <see cref="TestApp"/> has instance versions that use
/// its world.
/// </summary>
public static class WorldAssert
{
    /// <summary>The number of live entities with component <typeparamref name="T"/>.</summary>
    public static int Count<T>(World world) where T : struct, IComponent
    {
        ArgumentNullException.ThrowIfNull(world);
        return world.Query<T>().Count;
    }

    /// <summary>The live entities with component <typeparamref name="T"/>, ordered by id.</summary>
    public static IReadOnlyList<Entity> All<T>(World world) where T : struct, IComponent
    {
        ArgumentNullException.ThrowIfNull(world);
        var result = new List<Entity>();
        foreach (var chunk in world.Query<T>().Chunks)
            foreach (var entity in chunk.Entities)
                result.Add(entity);
        result.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return result;
    }

    /// <summary>The live entities whose <see cref="Name"/> is <paramref name="name"/> (ordinal), ordered by id.</summary>
    public static IReadOnlyList<Entity> Named(World world, string name)
    {
        ArgumentNullException.ThrowIfNull(world);
        var result = new List<Entity>();
        foreach (var chunk in world.Query<Name>().Chunks)
        {
            var names = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < names.Length; i++)
                if (string.Equals(names[i].Value, name, StringComparison.Ordinal)) result.Add(entities[i]);
        }
        result.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return result;
    }

    /// <summary>Asserts at least one entity has <typeparamref name="T"/> and returns the first (lowest id).</summary>
    /// <exception cref="TestAssertionException">None has.</exception>
    public static Entity AssertExists<T>(World world) where T : struct, IComponent
    {
        var all = All<T>(world);
        return all.Count > 0 ? all[0] : throw new TestAssertionException($"Expected an entity with {typeof(T).Name}, but there is none.");
    }

    /// <summary>Asserts no entity has <typeparamref name="T"/>.</summary>
    /// <exception cref="TestAssertionException">Some have.</exception>
    public static void AssertNone<T>(World world) where T : struct, IComponent
    {
        var n = Count<T>(world);
        if (n != 0) throw new TestAssertionException($"Expected no entity with {typeof(T).Name}, but there are {n}.");
    }

    /// <summary>Asserts exactly <paramref name="expected"/> entities have <typeparamref name="T"/>.</summary>
    /// <exception cref="TestAssertionException">The count differs.</exception>
    public static void AssertCount<T>(World world, int expected) where T : struct, IComponent
    {
        var n = Count<T>(world);
        if (n != expected) throw new TestAssertionException($"Expected {expected} entities with {typeof(T).Name}, but there are {n}.");
    }

    /// <summary>Asserts exactly one live entity is named <paramref name="name"/> and returns it.</summary>
    /// <exception cref="TestAssertionException">There is none, or more than one.</exception>
    public static Entity AssertNamed(World world, string name)
    {
        var found = Named(world, name);
        return found.Count switch
        {
            1 => found[0],
            0 => throw new TestAssertionException($"Expected an entity named '{name}', but there is none."),
            _ => throw new TestAssertionException($"Expected one entity named '{name}', but there are {found.Count}."),
        };
    }
}
