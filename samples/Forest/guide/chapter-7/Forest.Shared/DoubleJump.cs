using Yeti.Gameplay;

namespace Forest;

/// <summary>Everybody can jump once more in the air.</summary>
public sealed class DoubleJump : MoveRules3D
{
    /// <summary>Whether somebody jumps now.</summary>
    public override bool Jumps(in MoveStep3D step, ref CharacterMotion3D motion)
    {
        if (base.Jumps(step, ref motion)) return true;
        return step.Input.Jump && !step.Ground.IsGrounded && motion.Jumps < 2;
    }
}
