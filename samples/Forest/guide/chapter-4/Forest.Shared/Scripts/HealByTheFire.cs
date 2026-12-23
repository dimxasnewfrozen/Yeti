using System.Numerics;
using Yeti;
using Yeti.Gameplay;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Forest;

/// <summary>Gives the player health back while they are by the fire.</summary>
public sealed class HealByTheFire : Script
{
    /// <summary>Who is healed here.</summary>
    public Entity Player;

    /// <summary>How near the player must be, in meters.</summary>
    public float Reach = 4f;

    /// <summary>How much health comes back each second.</summary>
    public float HealthPerSecond = 10f;

    /// <summary>Runs 60 times a second.</summary>
    public override void OnFixedUpdate()
    {
        if (Vector3.Distance(Player.WorldPosition(), Entity.WorldPosition()) > Reach) return;

        ref var health = ref Player.Get<Health>();
        if (!health.IsDead) health.Current = MathF.Min(health.Max, health.Current + HealthPerSecond * Delta);
    }
}
