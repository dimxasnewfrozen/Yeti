using Yeti;
using Yeti.Dialogue;
using Yeti.Gameplay;
using Yeti.Scripting;

namespace Forest;

/// <summary>Makes the player's punch stronger once R-7 has the gear back.</summary>
public sealed class StrongerWithBolts : Script
{
    /// <summary>How much a punch takes with R-7's bolts.</summary>
    public float Damage = 40f;

    /// <summary>Runs 60 times a second.</summary>
    public override void OnFixedUpdate()
    {
        var quest = GetResource<DialogueVariables>().GetGlobal("quest").AsInt;
        if (quest == 2) Entity.Get<MeleeAttack>().Damage = Damage;
    }
}
