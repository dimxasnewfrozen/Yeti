using Yeti.Scenes;

namespace Yeti.Stress;

// Component types registered for the first time while the Apps race (see MultiAppScenario.RunOne).
#pragma warning disable CS1591
[SceneName("stress.c0")] public struct StressC0 : IComponent { public int V; }
[SceneName("stress.c1")] public struct StressC1 : IComponent { public int V; }
[SceneName("stress.c2")] public struct StressC2 : IComponent { public int V; }
[SceneName("stress.c3")] public struct StressC3 : IComponent { public int V; }
[SceneName("stress.c4")] public struct StressC4 : IComponent { public int V; }
[SceneName("stress.c5")] public struct StressC5 : IComponent { public int V; }
[SceneName("stress.c6")] public struct StressC6 : IComponent { public int V; }
[SceneName("stress.c7")] public struct StressC7 : IComponent { public int V; }
[SceneName("stress.c8")] public struct StressC8 : IComponent { public int V; }
[SceneName("stress.c9")] public struct StressC9 : IComponent { public int V; }
[SceneName("stress.c10")] public struct StressC10 : IComponent { public int V; }
[SceneName("stress.c11")] public struct StressC11 : IComponent { public int V; }
[SceneName("stress.c12")] public struct StressC12 : IComponent { public int V; }
[SceneName("stress.c13")] public struct StressC13 : IComponent { public int V; }
[SceneName("stress.c14")] public struct StressC14 : IComponent { public int V; }
[SceneName("stress.c15")] public struct StressC15 : IComponent { public int V; }
[SceneName("stress.c16")] public struct StressC16 : IComponent { public int V; }
[SceneName("stress.c17")] public struct StressC17 : IComponent { public int V; }
[SceneName("stress.c18")] public struct StressC18 : IComponent { public int V; }
[SceneName("stress.c19")] public struct StressC19 : IComponent { public int V; }
[SceneName("stress.c20")] public struct StressC20 : IComponent { public int V; }
[SceneName("stress.c21")] public struct StressC21 : IComponent { public int V; }
[SceneName("stress.c22")] public struct StressC22 : IComponent { public int V; }
[SceneName("stress.c23")] public struct StressC23 : IComponent { public int V; }
#pragma warning restore CS1591

public static class StressComponents
{
    public const int Count = 24;

    /// <summary>Adds every StressC* component to <paramref name="e"/>, each with V = its index + <paramref name="offset"/>.</summary>
    public static void AddAll(Entity e, int offset)
    {
        e.Add(new StressC0 { V = 0 + offset });
        e.Add(new StressC1 { V = 1 + offset });
        e.Add(new StressC2 { V = 2 + offset });
        e.Add(new StressC3 { V = 3 + offset });
        e.Add(new StressC4 { V = 4 + offset });
        e.Add(new StressC5 { V = 5 + offset });
        e.Add(new StressC6 { V = 6 + offset });
        e.Add(new StressC7 { V = 7 + offset });
        e.Add(new StressC8 { V = 8 + offset });
        e.Add(new StressC9 { V = 9 + offset });
        e.Add(new StressC10 { V = 10 + offset });
        e.Add(new StressC11 { V = 11 + offset });
        e.Add(new StressC12 { V = 12 + offset });
        e.Add(new StressC13 { V = 13 + offset });
        e.Add(new StressC14 { V = 14 + offset });
        e.Add(new StressC15 { V = 15 + offset });
        e.Add(new StressC16 { V = 16 + offset });
        e.Add(new StressC17 { V = 17 + offset });
        e.Add(new StressC18 { V = 18 + offset });
        e.Add(new StressC19 { V = 19 + offset });
        e.Add(new StressC20 { V = 20 + offset });
        e.Add(new StressC21 { V = 21 + offset });
        e.Add(new StressC22 { V = 22 + offset });
        e.Add(new StressC23 { V = 23 + offset });
    }

    /// <summary>Whether <paramref name="e"/> has every StressC* component with the values <see cref="AddAll"/> gives.</summary>
    public static bool HasAll(Entity e, int offset) =>
        e.TryGet<StressC0>(out var c0) && c0.V == 0 + offset
        && e.TryGet<StressC1>(out var c1) && c1.V == 1 + offset
        && e.TryGet<StressC2>(out var c2) && c2.V == 2 + offset
        && e.TryGet<StressC3>(out var c3) && c3.V == 3 + offset
        && e.TryGet<StressC4>(out var c4) && c4.V == 4 + offset
        && e.TryGet<StressC5>(out var c5) && c5.V == 5 + offset
        && e.TryGet<StressC6>(out var c6) && c6.V == 6 + offset
        && e.TryGet<StressC7>(out var c7) && c7.V == 7 + offset
        && e.TryGet<StressC8>(out var c8) && c8.V == 8 + offset
        && e.TryGet<StressC9>(out var c9) && c9.V == 9 + offset
        && e.TryGet<StressC10>(out var c10) && c10.V == 10 + offset
        && e.TryGet<StressC11>(out var c11) && c11.V == 11 + offset
        && e.TryGet<StressC12>(out var c12) && c12.V == 12 + offset
        && e.TryGet<StressC13>(out var c13) && c13.V == 13 + offset
        && e.TryGet<StressC14>(out var c14) && c14.V == 14 + offset
        && e.TryGet<StressC15>(out var c15) && c15.V == 15 + offset
        && e.TryGet<StressC16>(out var c16) && c16.V == 16 + offset
        && e.TryGet<StressC17>(out var c17) && c17.V == 17 + offset
        && e.TryGet<StressC18>(out var c18) && c18.V == 18 + offset
        && e.TryGet<StressC19>(out var c19) && c19.V == 19 + offset
        && e.TryGet<StressC20>(out var c20) && c20.V == 20 + offset
        && e.TryGet<StressC21>(out var c21) && c21.V == 21 + offset
        && e.TryGet<StressC22>(out var c22) && c22.V == 22 + offset
        && e.TryGet<StressC23>(out var c23) && c23.V == 23 + offset;
}
