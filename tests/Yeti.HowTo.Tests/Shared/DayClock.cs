using Yeti;
using Yeti.Atmosphere;

namespace MyGame;

/// <summary>How fast time passes. A component on the Clock entity, so each level can differ.</summary>
public struct DayClock : IComponent
{
    public float SecondsPerDay;

    public DayClock() => SecondsPerDay = 240f; // a day in four minutes
}

/// <summary>Moves the clock. The engine never does: the game owns time.</summary>
public sealed class DayClockSystem : QuerySystem<TimeOfDay, DayClock>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var time = ref chunk.Span1[i];
                time.Hours = (time.Hours + 24f / MathF.Max(chunk.Span2[i].SecondsPerDay, 1f) * Delta) % 24f;
            }
    }
}

/// <summary>Add it in MyGamePlugin.Build.</summary>
public sealed class DayClockPlugin : IPlugin
{
    public void Build(App app) => app.AddSystem(Phase.FixedUpdate, new DayClockSystem());
}
