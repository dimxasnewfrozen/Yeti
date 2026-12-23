# A day and night cycle

**You'll have:** a sun that rises, crosses the sky and sets, with the sky, ambient light and shadows following, and lamps that come on when it gets dark.

You need a 3D project with a camera and a sun, such as the template's.

## 1. The clock

Yeti turns an hour into light. Your game moves the hour, so you can pause it, skip it or save it. Create `MyGame.Shared/DayClock.cs`:

```csharp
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
```

In `MyGamePlugin.Build`:

```csharp
app.AddPlugin<DayClockPlugin>();
```

Press **Ctrl+R**, then in the level:

1. Add an entity named `Clock` with `TimeOfDay` (Hours 9) and `DayClock`.
2. Add a `Sky` to the camera. Its `FollowTimeOfDay` is on by default.
3. Tick `CastShadows` on **Sun**. The cycle turns and colours the first directional light it finds.

Press **Play**: the sun moves. Set `SecondsPerDay` to 30 to see a whole day.

## 2. Lamps

Create `MyGame.Client/NightLights.cs`:

```csharp
using Yeti;
using Yeti.Atmosphere;
using Yeti.Graphics;

namespace MyGame;

/// <summary>Lamps that come on when it gets dark. Add it in Program.cs.</summary>
public sealed class NightLightPlugin : IPlugin
{
    public void Build(App app)
    {
        // With no sun at night, the engine's default light would come on. Turn it off.
        app.Resources.Get<Lighting>().UseDefaultLight = false;
        app.AddSystem(Phase.Update, new NightLightSystem());
    }
}

/// <summary>Dims every point light by day and brings it back at night.</summary>
public sealed class NightLightSystem : QuerySystem<PointLight>
{
    public const float LampIntensity = 3f;

    private Query<TimeOfDay> _clocks = null!;

    protected override void OnAttach() => _clocks = World.Query<TimeOfDay>();

    protected override void OnUpdate()
    {
        if (_clocks.Count == 0) return;
        var hours = 12f;
        foreach (var chunk in _clocks.Chunks)
            foreach (ref readonly var clock in chunk.Span1) hours = clock.Hours;
        // 0 by day, 1 at night, changing over the hours around 6:30 and 18:30.
        var dark = Math.Clamp(MathF.Abs(hours - 12.5f) - 5.5f, 0f, 1f);
        foreach (var chunk in Query.Chunks)
            foreach (ref var lamp in chunk.Span1) lamp.Intensity = LampIntensity * dark;
    }
}
```

In `Program.cs`:

```csharp
.AddPlugin<NightLightPlugin>()
```

The first line of the plugin turns the default light off in every level. For one level, set `UseDefaultLight` to **Off** in **Window > Lighting** instead.

Add an entity with a `PointLight` (a warm colour, Range 12) a few meters above the ground, start the clock at 18, and **Build & Run**.

## 3. Your own colours

The built-in day is a temperate one. To change it, make a `.data.json` from `DayCycleProfile` (**+** in Assets), and set it as the clock's `Profile`. It holds sunrise and sunset, how high the sun climbs, and the colour of the sun, sky and ambient light by the hour. [The profile](../sky-and-atmosphere.md#the-profile) has an example file.

## Common mistakes

- **Night is as bright as day.** With no light left, the engine's default light comes on. Turn off `UseDefaultLight`, as the plugin or the Lighting panel does.
- **The sun doesn't move.** Something else sets its rotation, or there are two directional lights. Set `TimeOfDay.Sun` to the right one.
- **The sky stays blue.** Only the procedural sky follows the clock. A panorama image doesn't change.
- **Time runs in the pause menu.** It doesn't here, because `FixedUpdate` stops while the game is paused. A clock in `Update` should use `Delta`, which is 0 then.

## Next

- Save the hour with [the rest of the progress](save-and-load.md): it's one more field.
- `TimeOfDay` is headless, so [a server](../multiplayer.md) can own the clock, and gameplay can ask it "is it night?".
- Reference: [Time of day](../sky-and-atmosphere.md#time-of-day).
