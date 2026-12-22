using System.Numerics;
using Yeti;
using Yeti.Combat;
using Yeti.Input;
using Yeti.Scenes;

namespace MyGame;

/// <summary>Health of anything that can be hurt.</summary>
public struct Health : IComponent
{
    public float Current, Max;
    [Transient] public float HurtFor;  // seconds of "just hit" left; the client flashes the character
    [Transient] public float SwingFor; // seconds of its current attack left

    public Health() => Current = Max = 100f;
}

/// <summary>One landed hit, for the client's effects.</summary>
public readonly record struct Damaged(Vector3 Point, float Amount, bool Killed);

/// <summary>A punch: opens the player's hitbox for a moment when "attack" is pressed.</summary>
public sealed class AttackSystem(InputAction attack, Hitboxes hitboxes) : QuerySystem<Health, Player>
{
    public const float SwingSeconds = 0.35f;

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var health = ref chunk.Span1[i];
                var fist = hitboxes.Find(chunk.Entities[i], "fist"); // the player's Hitbox, by name
                if (!fist.IsAlive) continue;
                if (health.SwingFor > 0f)
                {
                    health.SwingFor -= Delta;
                    if (health.SwingFor <= 0f) hitboxes.Deactivate(fist);
                }
                else if (attack.WasPressedFixed)
                {
                    health.SwingFor = SwingSeconds;
                    hitboxes.Activate(fist); // hits each victim once until it is turned on again
                }
            }
    }
}

/// <summary>Takes health off whoever was hit, and removes the dead.</summary>
public sealed class DamageSystem(Hitboxes hitboxes, HitStop hitStop, Queue<Damaged> effects) : QuerySystem<Health>
{
    public const float PunchDamage = 25f;

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            foreach (ref var h in chunk.Span1) h.HurtFor = MathF.Max(0f, h.HurtFor - Delta);

        foreach (ref readonly var hit in hitboxes.Events)
        {
            if (!hit.Victim.IsAlive || !hit.Victim.Has<Health>()) continue;
            ref var health = ref hit.Victim.Get<Health>();
            health.Current -= PunchDamage;
            health.HurtFor = 0.15f;
            var killed = health.Current <= 0f;
            effects.Enqueue(new Damaged(hit.Point, PunchDamage, killed));
            hitStop.Trigger(killed ? 0.12f : 0.06f); // freeze the game for a moment
            if (killed) DeleteInstance(hit.Victim);
        }
    }

    /// <summary>Deletes the whole placed prefab, not only the entity inside it.</summary>
    private static void DeleteInstance(Entity entity)
    {
        var root = entity.Parent;
        (root.IsAlive && root.Has<SceneLink>() ? root : entity).DeleteTree();
    }
}

/// <summary>Add it in MyGamePlugin.Build, after PlayerPlugin.</summary>
public sealed class HealthPlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddPlugin(new CombatPlugin());
        var hitboxes = app.Resources.Get<Hitboxes>();
        var attack = app.Resources.Get<InputActions>().Button("attack").Bind(MouseButton.Left).Bind(GamepadButton.RightFaceLeft);
        app.AddSystem(Phase.FixedUpdate, new AttackSystem(attack, hitboxes), SystemOrder.BeforePhysics);
        var effects = app.Resources.GetOrInsert(() => new Queue<Damaged>());
        // Hits are tested at SystemOrder.Late: read them after that.
        app.AddSystem(Phase.FixedUpdate, new DamageSystem(hitboxes, app.Resources.Get<HitStop>(), effects), SystemOrder.Late + 10);
    }
}
