using Yeti;
using Yeti.Gameplay;
using Yeti.Scripting;

namespace Forest;

/// <summary>Runs faster while badly hurt.</summary>
public sealed class Adrenaline : Script
{
    /// <summary>Health below this counts as badly hurt.</summary>
    public float Below = 30f;

    /// <summary>How many times as fast.</summary>
    public float Boost = 1.5f;

    private float _usual;

    /// <summary>Runs once, when the game starts.</summary>
    public override void OnStart() => _usual = Entity.Get<CharacterMover3D>().RunSpeed;

    /// <summary>Runs 60 times a second.</summary>
    public override void OnFixedUpdate()
    {
        var hurt = Entity.Get<Health>().Current < Below;
        Entity.Get<CharacterMover3D>().RunSpeed = hurt ? _usual * Boost : _usual;
    }
}
