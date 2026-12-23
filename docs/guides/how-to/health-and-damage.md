# Health, damage and a hit reaction

**You'll have:** a punch on the left mouse button that takes health off an enemy. Each hit freezes the game for a moment, flashes the victim and shows a floating number. At zero, the enemy is gone.

## Without code

The player and enemy from the **Create** menu ([player](third-person-character.md#without-code), [enemy](patrolling-enemy.md#without-code)) have health and a melee attack already. Press **Play** and fight.

- **Health** says how much something can take, and what happens when it dies: it stays, disappears or respawns. Add it to anything, such as a crate.
- **Melee Attack** has the damage, the push and the timing. Set its **Hit stop** to 0.07 s to freeze the game for a moment on each hit.
- **Create > Hazard** hurts by touch, and **Create > Checkpoint** is where players come back.
- **Projectile Attack** shoots instead. Set its **Button** to Second to have both.
- The camera shakes when the player is hurt: **Shakes when hurt** on the **Follow Camera**.

Effects of your own, such as a floating number, start from the `Damaged` event ([What they announce](../gameplay.md#what-they-announce)). For armour and critical hits, [replace the damage rule](../gameplay.md#replace-one-rule).

## With your own code

The rest of this guide writes health, damage and the reactions itself, on Yeti's hitboxes. Yeti finds the hits; the rules are your code. You need [the third-person character](third-person-character.md#with-your-own-code) made with code and something to hit, such as [the enemy](patrolling-enemy.md#with-your-own-code).

## 1. The rules

Create `MyGame.Shared/Health.cs`:

```csharp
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
```

In `MyGamePlugin.Build`, after `PlayerPlugin`:

```csharp
app.AddPlugin<HealthPlugin>();
```

## 2. The reaction

The effects are for the client only. Create `MyGame.Client/HitReactions.cs`:

```csharp
using Yeti;
using Yeti.Graphics;
using Yeti.UI;

namespace MyGame;

/// <summary>Floating damage numbers, and a flash on whoever was hit. Add it in Program.cs.</summary>
public sealed class HitReactionPlugin : IPlugin
{
    public void Build(App app) =>
        app.AddSystem(Phase.Update, new HitReactionSystem(app.Resources.Get<Queue<Damaged>>(), app.Resources.Get<FloatingText>()));
}

public sealed class HitReactionSystem(Queue<Damaged> effects, FloatingText floating) : QuerySystem<Health>
{
    private readonly FloatingTextStyle _normal = new() { Color = new Color(255, 230, 120), Size = 28 };
    private readonly FloatingTextStyle _final = new() { Color = new Color(255, 90, 60), Size = 42, PopScale = 1.8f };

    protected override void OnUpdate()
    {
        while (effects.TryDequeue(out var hit)) floating.Spawn(hit.Point, (int)hit.Amount, hit.Killed ? _final : _normal);

        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var hurt = chunk.Span1[i].HurtFor > 0f;
                foreach (var child in chunk.Entities[i].Children)
                    if (child.Has<MeshRenderer>()) child.Get<MeshRenderer>().Material.EmissiveColor = hurt ? Color.White : Color.Black;
            }
    }
}
```

In `Program.cs`:

```csharp
.AddPlugin<HitReactionPlugin>()
```

## 3. The volumes

A **hitbox** hits, a **hurtbox** can be hit. Add these to the root entity's components in `player.prefab.json`. The fist is a sphere in front of the chest:

```json
"MyGame.Health": { "Current": 100, "Max": 100 },
"yeti.hitbox": { "Shape": { "Kind": "Sphere", "Center": [0, 1.1, 0.9], "Radius": 0.6 }, "Name": "fist", "Team": 1 },
"yeti.hurtbox": { "Shape": { "Kind": "Capsule", "Center": [0, 0.9, 0], "Radius": 0.4, "Height": 1.8 }, "Team": 1 }
```

And in `enemy.prefab.json`:

```json
"MyGame.Health": { "Current": 100, "Max": 100 },
"yeti.hurtbox": { "Shape": { "Kind": "Capsule", "Center": [0, 0.9, 0], "Radius": 0.4, "Height": 1.8 }, "Team": 2 }
```

**Build & Run**, walk up to the enemy and click. Four punches remove it.

## Common mistakes

- **Nothing is hit.** The hitbox and the hurtbox must be on different teams (or on team 0), and the hitbox has to be in front: +Z is forward.
- **One click hits many times.** Call `Activate` once per swing, not every step. Each activation hits each victim once.
- **Hits come a step late.** Read `Hitboxes.Events` after `SystemOrder.Late`, where they are found.
- **Changing a copy.** `Get<Health>()` returns a reference. Without `ref`, you change a copy.

## Next

- With [an animated model](animated-model.md), open the hitbox from the clip instead of a timer (`hitbox_on:fist`, [attack windows](../combat-and-interaction.md#attack-windows-from-animation-events)), and play a [flinch](../animation.md#hit-reactions).
- Let the enemy hit back: give it a hitbox, and a tree action that activates it. Forest's `Punch` in `Forest.Shared/Enemies.cs` is one.
- Health bars over heads: [World-space UI](../ui.md#world-space-ui-nameplates-and-health-bars).
- Reference: [Combat and interaction](../combat-and-interaction.md).
