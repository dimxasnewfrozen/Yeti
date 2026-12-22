using Yeti;
using Yeti.Animation;
using Yeti.Physics3D;

namespace MyGame;

/// <summary>
/// Feeds a character's animation graph. The model is a child of the character, with the AnimationParameters on it; the
/// numbers come from the parent's character controller, so it works for the player and the enemies alike.
/// </summary>
public sealed class CharacterAnimationSystem : QuerySystem<AnimationParameters>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var character = chunk.Entities[i].Parent;
                if (!character.IsAlive || !character.TryGet<CharacterControllerState3D>(out var state)) continue;
                ref var animation = ref chunk.Span1[i];
                animation.SetFloat("speed", ((state.Velocity - state.PlatformVelocity) with { Y = 0 }).Length());
                animation.SetBool("grounded", state.IsGrounded);
                if (state.JustLeftGround && state.Velocity.Y > 1f) animation.SetTrigger("jump");
            }
    }
}

/// <summary>Add it in MyGamePlugin.Build, after PlayerPlugin.</summary>
public sealed class CharacterAnimationPlugin : IPlugin
{
    public void Build(App app) => app.AddSystem(Phase.FixedUpdate, new CharacterAnimationSystem(), SystemOrder.Late);
}
