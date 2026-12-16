using System.Numerics;
using Yeti.Testing;

namespace Yeti.Tests;

/// <summary>
/// Yeti is an SDK (D-012, D-013): no public or protected Yeti.Core signature may mention a Friflo or raylib type,
/// except the storage marker interfaces behind <see cref="IComponent"/> and <see cref="ITag"/>.
/// </summary>
public class SdkBoundaryTests
{
    [Fact]
    public void Core_public_api_exposes_no_third_party_types()
    {
        var violations = SdkBoundary.FindViolations(typeof(App).Assembly);
        Assert.True(violations.Count == 0, "Third-party types in Yeti.Core's public API:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Checker_flags_every_kind_of_leak()
    {
        var violations = SdkBoundary.FindViolations([typeof(Leaky), typeof(LeakyBase<>), typeof(DirectComponent)]);
        string[] expected =
        [
            "Leaky base type", "Leaky.Field", "Leaky.Property", "Leaky.Item[index]", "Leaky.Event", "Leaky.Method return",
            "Leaky.Method(parameter)", "Leaky.Generic constraint on T", "Leaky.Protected return", "Leaky..ctor(store)",
            "Leaky.Array", "Leaky.Nested", "Leaky.op_Equality(b)", "Leaky.op_Inequality(b)", "LeakyBase`1 constraint on T", "DirectComponent interface",
        ];
        foreach (var where in expected)
            Assert.Contains(violations, v => v.Contains(where + ":"));
        Assert.Equal(expected.Length, violations.Count);
    }

    [Fact]
    public void Checker_allows_components_tags_and_private_members()
    {
        Assert.Empty(SdkBoundary.FindViolations([typeof(CleanComponent), typeof(CleanTag), typeof(Clean)]));
    }

    public struct CleanComponent : IComponent { public Vector2 Value; }
    public struct CleanTag : ITag { }
    public sealed class Clean
    {
        private Friflo.Engine.ECS.EntityStore? _store;
        internal Friflo.Engine.ECS.Entity Internal => default;
        public object? Store => _store;
        public void Use<T>(T value) where T : struct, IComponent => _store = null;
    }

    public class LeakyBase<T> where T : Friflo.Engine.ECS.IComponent { }

    public struct DirectComponent : Friflo.Engine.ECS.IComponent { }

    public class Leaky : LeakyBase<Friflo.Engine.ECS.Position>
    {
        public Leaky(Friflo.Engine.ECS.EntityStore store) { }
        public Friflo.Engine.ECS.Entity Field;
        public Friflo.Engine.ECS.EntityStore? Property => null;
        public int this[Friflo.Engine.ECS.Entity index] => 0;
        public event Action<Friflo.Engine.ECS.EntityCreate>? Event { add { } remove { } }
        public Friflo.Engine.ECS.Entity Method() => default;
        public void Method(ref Friflo.Engine.ECS.Entity parameter) { }
        public void Generic<T>() where T : Friflo.Engine.ECS.IComponent { }
        protected Friflo.Engine.ECS.EntityStore? Protected() => null;
        public Friflo.Engine.ECS.Entity[]? Array;
        public List<Dictionary<int, Friflo.Engine.ECS.Entity>>? Nested;
        public static bool operator ==(Leaky a, Friflo.Engine.ECS.Entity b) => false;
        public static bool operator !=(Leaky a, Friflo.Engine.ECS.Entity b) => true;
        public override bool Equals(object? obj) => false;
        public override int GetHashCode() => 0;
    }
}
