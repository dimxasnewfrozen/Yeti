using System.Numerics;
using Yeti;
using Yeti.Gameplay;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Forest;

/// <summary>Runs away from somebody who comes near.</summary>
public sealed class RunAway : Script
{
    /// <summary>Whom it is afraid of.</summary>
    public Entity From;

    /// <summary>How near they may come, in meters.</summary>
    public float Distance = 10f;

    /// <summary>Runs 60 times a second.</summary>
    public override void OnFixedUpdate()
    {
        var away = Entity.WorldPosition() - From.WorldPosition();
        ref var input = ref Entity.Get<CharacterInput>();
        input.Move = away.Length() < Distance ? Vector2.Normalize(new Vector2(away.X, away.Z)) : Vector2.Zero;
        input.Run = true;
    }
}
