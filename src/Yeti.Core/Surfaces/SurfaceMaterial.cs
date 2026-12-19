namespace Yeti.Surfaces;

/// <summary>
/// What a surface is made of, as a small number the game gives meaning to (grass, dirt, rock, wood, metal...): set it on
/// colliders (<see cref="ColliderSurface"/>) and on terrain splat layers (<c>TerrainLayer.Surface</c>), and ask physics
/// which one is under a point (<c>PhysicsWorld3D.SurfaceAt</c>) for footsteps, impact effects, tyre grip or AI
/// costs. Headless: servers and shared code use it too.
/// </summary>
/// <remarks>
/// <para>Yeti defines no materials (rule 10): <see cref="None"/> (0) means "not set", every other id is the game's.
/// Declare them once, e.g. <c>static readonly SurfaceMaterial Grass = new(1), Rock = new(2);</c>, and map them to
/// sounds or effects with <see cref="SurfaceMap{T}"/>.</para>
/// <para>A struct with one public field, so scenes save it as a number.</para>
/// </remarks>
public struct SurfaceMaterial : IEquatable<SurfaceMaterial>
{
    /// <summary>The id; 0 is <see cref="None"/>. 1..65535 are the game's.</summary>
    public ushort Id;

    /// <summary>A material with the given id.</summary>
    public SurfaceMaterial(ushort id) => Id = id;

    /// <summary>No material set (id 0).</summary>
    public static SurfaceMaterial None => default;

    /// <summary>Whether a material is set (id isn't 0).</summary>
    public readonly bool IsSet => Id != 0;

    /// <inheritdoc />
    public readonly bool Equals(SurfaceMaterial other) => Id == other.Id;

    /// <inheritdoc />
    public override readonly bool Equals(object? obj) => obj is SurfaceMaterial other && Equals(other);

    /// <inheritdoc />
    public override readonly int GetHashCode() => Id;

    /// <summary>Whether two materials have the same id.</summary>
    public static bool operator ==(SurfaceMaterial left, SurfaceMaterial right) => left.Id == right.Id;

    /// <summary>Whether two materials have different ids.</summary>
    public static bool operator !=(SurfaceMaterial left, SurfaceMaterial right) => left.Id != right.Id;

    /// <inheritdoc />
    public override readonly string ToString() => IsSet ? $"Surface({Id})" : "Surface(none)";
}

/// <summary>
/// The <see cref="SurfaceMaterial"/> of an entity's collider (a <c>Collider3D</c>, a 2D collider, or anything a game
/// raycasts against). Physics reports it through <c>PhysicsWorld3D.SurfaceAt</c> and <c>SurfaceOf</c>; terrains use
/// their layers' materials instead. Saved in scenes.
/// </summary>
public struct ColliderSurface : IComponent
{
    /// <summary>The material the collider is made of.</summary>
    public SurfaceMaterial Material;

    /// <summary>A collider surface of <paramref name="material"/>.</summary>
    public ColliderSurface(SurfaceMaterial material) => Material = material;
}

/// <summary>
/// An optional lookup from <see cref="SurfaceMaterial"/> to anything (a footstep sound set, an impact effect, a speed
/// factor), with a fallback for materials that have no entry. Lookups allocate nothing.
/// </summary>
/// <typeparam name="T">What a material maps to.</typeparam>
/// <remarks>
/// <code>
/// var steps = new SurfaceMap&lt;Sound[]&gt;(fallback: dirtSteps) { [Grass] = grassSteps, [Wood] = woodSteps };
/// var set = steps[physics.SurfaceAt(foot)];
/// audio.Play(set[rng.Next(set.Length)]);
/// </code>
/// Which sound plays, how loud, and when stays game code.
/// </remarks>
public sealed class SurfaceMap<T>
{
    private T[] _values = [];
    private bool[] _set = [];

    /// <summary>A map whose unmapped materials (and <see cref="SurfaceMaterial.None"/>) give <paramref name="fallback"/>.</summary>
    public SurfaceMap(T fallback = default!) => Fallback = fallback;

    /// <summary>What unmapped materials give.</summary>
    public T Fallback { get; set; }

    /// <summary>The value for <paramref name="material"/>, or <see cref="Fallback"/>. Setting it maps the material.</summary>
    public T this[SurfaceMaterial material]
    {
        get => TryGet(material, out var value) ? value : Fallback;
        set
        {
            var id = material.Id;
            if (id >= _values.Length)
            {
                var size = Math.Max(id + 1, _values.Length * 2);
                Array.Resize(ref _values, size);
                Array.Resize(ref _set, size);
            }
            _values[id] = value;
            _set[id] = true;
        }
    }

    /// <summary>The value mapped to <paramref name="material"/>, if any.</summary>
    public bool TryGet(SurfaceMaterial material, out T value)
    {
        var id = material.Id;
        if (id < _set.Length && _set[id])
        {
            value = _values[id];
            return true;
        }
        value = Fallback;
        return false;
    }

    /// <summary>Removes <paramref name="material"/>'s entry.</summary>
    public bool Remove(SurfaceMaterial material)
    {
        var id = material.Id;
        if (id >= _set.Length || !_set[id]) return false;
        _set[id] = false;
        _values[id] = default!;
        return true;
    }
}
