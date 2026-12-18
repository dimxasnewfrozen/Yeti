using System.Numerics;
using Yeti;
using Yeti.AI;
using Yeti.Animation;
using Yeti.Combat;
using Yeti.Physics3D;
using Yeti.Transforms;

namespace Forest;

/// <summary>
/// The player robot, one fixed step at a time: runs or walks where <see cref="PlayerInput"/> points, turns to face the
/// way it goes, jumps (coyote time and buffering from <see cref="JumpAssist3D"/>), falls, and punches. A punch stops
/// it for <see cref="PunchSeconds"/> and sets the <c>attack</c> trigger; the fist's hitbox window comes from the
/// punch clip's animation events on a client (<c>hitbox_on:fist</c>/<c>hitbox_off:fist</c>), or from its timing on a
/// server (<see cref="AttackTimingSystem"/>). Running and punching make noise the enemies can hear. Writes the
/// animation graph's parameters. Runs after the physics step.
/// </summary>
public sealed class PlayerSystem(ForestGame game, PhysicsWorld3D physics, AIPerception perception, Hitboxes hitboxes)
    : QuerySystem<Transform3D, Player, PlayerInput>
{
    /// <summary>Movement tuning, m/s and m/s².</summary>
    public const float RunSpeed = 4.6f, WalkSpeed = 1.6f, GroundAccel = 32f, AirAccel = 8f, Gravity = 20f, JumpSpeed = 7f, MaxFall = 30f, TurnRate = 12f;

    /// <summary>How long a punch holds the player (the punch clip's length at speed 1, give or take).</summary>
    public const float PunchSeconds = 0.8f;

    /// <summary>Seconds a defeated player lies before getting up at the spawn point.</summary>
    public const float RespawnSeconds = 3f;

    /// <summary>The fist hitbox's name, which the animation events use.</summary>
    public const string Fist = "fist";

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
                Step(chunk.Entities[i], ref chunk.Span1[i], ref chunk.Span2[i], ref chunk.Span3[i]);
    }

    private void Step(Entity entity, ref Transform3D transform, ref Player player, ref PlayerInput input)
    {
        entity.TryGet<CharacterControllerState3D>(out var before);
        ref var health = ref entity.Get<Health>();
        var down = health.Current <= 0f;
        var talking = game.Talk is { IsActive: true };
        if (down)
        {
            player.RespawnIn -= Delta;
            if (player.RespawnIn <= 0f) Respawn(entity, ref player, ref health);
        }

        var wasAttacking = player.AttackLeft > 0f;
        player.AttackLeft = MathF.Max(0f, player.AttackLeft - Delta);
        if (wasAttacking && player.AttackLeft <= 0f) hitboxes.Deactivate(hitboxes.Find(entity, Fist)); // in case the clip was cut short

        var move = down || talking || player.AttackLeft > 0f ? Vector2.Zero : input.Move;
        if (move.LengthSquared() > 1f) move = Vector2.Normalize(move);
        var jumped = false;
        if (input.Attack && !down && !talking && player.AttackLeft <= 0f && before.IsGrounded)
        {
            player.AttackLeft = PunchSeconds;
            entity.SetAnimationTrigger("attack");
            if (input.Move.LengthSquared() > 0.01f) // punch the way the stick points, at once
                transform.Rotation = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(input.Move.X, input.Move.Y), 0, 0);
            if (Resources.TryGet<AttackTiming>(out var timing)) timing.Start(entity); // a server's windows
            perception.EmitNoise(transform.Position, 1.5f, entity, ForestPlugin.PlayerTeam);
            move = Vector2.Zero;
        }

        var want = new Vector3(move.X, 0, move.Y) * (input.Walk ? WalkSpeed : RunSpeed);
        var ground = player.Velocity with { Y = 0 };
        var change = want - ground;
        var maxChange = (before.IsGrounded ? GroundAccel : AirAccel) * Delta;
        if (change.Length() > maxChange) change *= maxChange / change.Length();
        ground += change;

        var vy = player.Velocity.Y;
        ref var assist = ref entity.Get<JumpAssist3D>();
        if (assist.Update(before.IsGrounded, input.Jump && !down && !talking && player.AttackLeft <= 0f, Delta))
        {
            vy = JumpSpeed;
            jumped = true;
        }
        else if (before.IsGrounded) vy = 0f;
        else vy = MathF.Max(vy - Gravity * Delta, -MaxFall);

        var flags = physics.Move(entity, new Vector3(ground.X, vy, ground.Z) * Delta);
        entity.TryGet<CharacterControllerState3D>(out var after);
        if ((flags & CollisionFlags3D.Above) != 0 && vy > 0) vy = 0f;
        player.Velocity = new Vector3(ground.X, vy, ground.Z);

        if (want.LengthSquared() > 0.01f)
        {
            var facing = Quaternion.CreateFromYawPitchRoll(MathF.Atan2(want.X, want.Z), 0, 0);
            transform.Rotation = Quaternion.Slerp(transform.Rotation, facing, 1f - MathF.Exp(-TurnRate * Delta));
        }

        // Running is loud enough for nearby enemies to hear (twice a second); walking is quiet.
        var speed = ((after.Velocity - after.PlatformVelocity) with { Y = 0 }).Length();
        player.NoiseIn -= Delta;
        if (after.IsGrounded && speed > 3f && player.NoiseIn <= 0f)
        {
            perception.EmitNoise(transform.Position, 1f, entity, ForestPlugin.PlayerTeam);
            player.NoiseIn = 0.5f;
        }

        ref var anim = ref entity.Get<AnimationParameters>();
        anim.SetFloat("speed", speed);
        anim.SetBool("grounded", after.IsGrounded);
        anim.SetBool("down", down);
        if (jumped) anim.SetTrigger("jump");

        input.Jump = input.Attack = false; // presses are consumed; Move is held until the next write
        if (transform.Position.Y < -60f) Respawn(entity, ref player, ref health);
    }

    /// <summary>Back at the spawn point, at full health.</summary>
    public static void Respawn(Entity entity, ref Player player, ref Health health)
    {
        entity.Teleport(entity.Get<Transform3D>() with { Position = ForestLayout.PlayerSpawn, Rotation = Quaternion.CreateFromYawPitchRoll(MathF.PI, 0, 0) });
        player = default;
        health.Current = health.Max;
    }
}

/// <summary>
/// In the fixed step, before the player moves: E (or the smoke flow) uses the best interactable in reach
/// (<see cref="Yeti.Interaction.InteractionFinder"/>). Talking to the NPC starts its conversation; using the gear
/// picks it up. The gear can only be used while the quest is on. What using something does is game code.
/// </summary>
public sealed class InteractSystem(ForestGame game, Yeti.Interaction.InteractionFinder finder) : QuerySystem<PlayerInput, Health>
{
    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var runner = Resources.Get<Yeti.Dialogue.DialogueRunner>();
        if (game.Talk is { IsActive: false }) game.Talk = null;
        if (game.Gear.IsAlive) game.Gear.Get<Yeti.Interaction.Interactable>().Enabled = Quest.Stage(runner.Variables) == 1;

        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var input = ref chunk.Span1[i];
                if (input.Interact && game.Talk == null && chunk.Span2[i].Current > 0f) finder.Interact(chunk.Entities[i]);
                input.Interact = false;
            }

        foreach (var e in finder.Events)
        {
            if (e.Target.IsAlive && e.Target.TryGet<Npc>(out var npc) && game.Talk == null) Talk(runner, e.Interactor, e.Target, npc);
            else if (e.Target.IsAlive && e.Target.TryGet<GearPickup>(out var gear)) PickUp(runner, e.Target, gear);
        }
    }

    private void Talk(Yeti.Dialogue.DialogueRunner runner, Entity player, Entity npc, Npc info)
    {
        if (!game.Dialogue.IsValid)
            game.Dialogue = Resources.Get<Yeti.Assets.DataAssets>().LoadNow<Yeti.Dialogue.DialogueAsset>(info.Dialogue ?? "npc.dialogue.data.json");
        var people = new Yeti.Dialogue.DialogueParticipants().Add("player", "player", player).Add("npc", "r7", npc);
        game.Talk = runner.Start(game.Dialogue, participants: people);
        player.Get<Player>().Velocity = Vector3.Zero;
    }

    private void PickUp(Yeti.Dialogue.DialogueRunner runner, Entity target, GearPickup gear)
    {
        runner.Variables.SetGlobal(Quest.Found, true);
        game.Give(gear.Item ?? Quest.GearItem);
        var root = target.Parent;
        (root.IsAlive && root.Has<Yeti.Scenes.SceneLink>() ? root : target).DeleteTree();
        game.Gear = default;
    }
}

/// <summary>
/// The quest's reactions to the conversation, in Update (dialogue events last one frame): turning the gear in takes it
/// from the inventory and gives the reward; lines marked <c>wave</c> make the NPC wave (an upper-body layer whose
/// weight fades in and out here).
/// </summary>
public sealed class QuestSystem(ForestGame game) : GameSystem
{
    private const float WaveSeconds = 1.8f, WaveFade = 0.25f;
    private float _waveLeft;

    /// <inheritdoc />
    protected override void OnUpdate()
    {
        var runner = Resources.Get<Yeti.Dialogue.DialogueRunner>();
        foreach (var e in runner.Events)
        {
            if (e.Kind == Yeti.Dialogue.DialogueEventKind.LineShown && e.Session.Line.Animation == "wave" && game.Npc.IsAlive)
            {
                game.Npc.SetAnimationTrigger("wave");
                _waveLeft = WaveSeconds;
            }
            if (e.Kind != Yeti.Dialogue.DialogueEventKind.Event) continue;
            if (e.Name == "quest_completed" && game.Take(Quest.GearItem)) game.Give(Quest.RewardItem);
        }
        if (!game.Npc.IsAlive) return;
        _waveLeft = MathF.Max(0f, _waveLeft - Delta);
        var waved = WaveSeconds - _waveLeft;
        game.Npc.SetAnimationFloat("waveWeight", _waveLeft > 0 ? MathF.Min(Math.Clamp(waved / WaveFade, 0f, 1f), Math.Clamp(_waveLeft / WaveFade, 0f, 1f)) : 0f);
    }
}
