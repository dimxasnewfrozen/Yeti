using System.Numerics;
using Yeti;
using Yeti.Atmosphere;
using Yeti.Input;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Forest;

/// <summary>Lets the time fly while the player stands by the fire and holds the interact button.</summary>
public sealed class RestByTheFire : Script
{
    /// <summary>Who can rest here.</summary>
    public Entity Player;

    /// <summary>The object with the time of day.</summary>
    public Entity Clock;

    /// <summary>How near the player must be, in meters.</summary>
    public float Reach = 3f;

    /// <summary>How many hours go by each second.</summary>
    public float HoursPerSecond = 3f;

    /// <summary>Runs 60 times a second. Delta is the time in between.</summary>
    public override void OnFixedUpdate()
    {
        var distance = Vector3.Distance(Player.WorldPosition(), Entity.WorldPosition());
        var button = GetResource<InputActions>().Get("interact");
        if (distance > Reach || !button.IsDown) return;

        ref var time = ref Clock.Get<TimeOfDay>();
        time.Hours = (time.Hours + HoursPerSecond * Delta) % 24f;
    }
}
