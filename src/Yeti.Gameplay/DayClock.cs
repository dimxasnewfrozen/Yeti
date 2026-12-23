using Yeti.Atmosphere;
using Yeti.Scenes;

namespace Yeti.Gameplay;

/// <summary>
/// Lets time pass: moves the <see cref="TimeOfDay"/> on the same object on, so that the sun goes round and the sky, the light and
/// the fog change with it. Scripts read and set the hour in <see cref="TimeOfDay.Hours"/>.
/// </summary>
/// <remarks>Announces <see cref="HourPassed"/>. It stands still while the game is paused.</remarks>
[SceneName("yeti.gameplay.day-clock")]
public struct DayClock : IComponent
{
    /// <summary>Whether time passes. Off, it stays the hour it is.</summary>
    public bool Enabled;

    /// <summary>How many real minutes a whole day and night take. 12 by default.</summary>
    [Range(0.1, SoftMax = 120), Unit("min")]
    public float DayLength;

    /// <summary>A day in 12 minutes.</summary>
    public DayClock()
    {
        Enabled = true;
        DayLength = 12f;
    }
}

/// <summary>A new hour began on a <see cref="DayClock"/>.</summary>
/// <param name="Subject">The object with the clock.</param>
/// <param name="Hour">Which, 0 to 23.</param>
public readonly record struct HourPassed(Entity Subject, int Hour) : IGameplayEvent
{
    /// <inheritdoc />
    public Entity Other => default;
}

/// <summary>Runs the clocks.</summary>
internal sealed class DayClockSystem(GameplayEvents events) : QuerySystem<DayClock, TimeOfDay>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var clock = ref chunk.Span1[i];
                if (!clock.Enabled || !(clock.DayLength > 0f)) continue;
                ref var hours = ref chunk.Span2[i].Hours;
                var before = (int)MathF.Floor(hours);
                hours += 24f * Delta / (clock.DayLength * 60f);
                var hour = (int)MathF.Floor(hours);
                if (hours >= 24f) hours %= 24f;
                if (hour != before) events.Raise(new HourPassed(chunk.Entities[i], hour % 24));
            }
    }
}
