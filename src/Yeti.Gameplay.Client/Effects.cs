using System.Numerics;
using Yeti.Audio;
using Yeti.Combat;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Surfaces;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Gameplay;

/// <summary>Makes the light on the same object flicker, like a fire, a candle or a broken lamp.</summary>
/// <remarks>It varies the intensity of a <see cref="PointLight"/> or <see cref="SpotLight"/> around the one you set.</remarks>
[SceneName("yeti.gameplay.light-flicker")]
public struct LightFlicker : IComponent
{
    /// <summary>Whether it flickers. Off, the light has the intensity you set.</summary>
    public bool Enabled;

    /// <summary>How much darker it gets at most. 25% by default; 100% goes out.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float Amount;

    /// <summary>How fast: 1 is a fire, 0.3 a slow glow, 3 a loose contact.</summary>
    [Range(0, SoftMax = 5)]
    public float Speed;

    /// <summary>A fire: a quarter darker at most.</summary>
    public LightFlicker()
    {
        Enabled = true;
        Amount = 0.25f;
        Speed = 1f;
    }
}

/// <summary>The intensity a <see cref="LightFlicker"/> started from, and what it wrote last. Added by itself.</summary>
[Transient]
internal struct LightFlickerState : IComponent
{
    public float Set, Shown;
}

/// <summary>The sound of a step on one kind of ground.</summary>
public struct SurfaceSound
{
    /// <summary>The ground: the number you gave a terrain layer (<b>Surface</b> in the Terrain panel) or a floor (a <see cref="ColliderSurface"/>).</summary>
    public SurfaceMaterial Surface;

    /// <summary>What a step on it sounds like.</summary>
    public Sound Sound;
}

/// <summary>
/// Plays a character's steps, by what is under its feet: grass, rock, the wooden floor of a hut. Louder when it lands from a jump.
/// </summary>
/// <remarks>
/// A step sounds when an animation of the character says so with an event named <c>footstep</c>. Without such events, it sounds as
/// often as somebody that fast would step.
/// </remarks>
[SceneName("yeti.gameplay.footsteps")]
public struct Footsteps : IComponent
{
    /// <summary>Whether its steps sound.</summary>
    public bool Enabled;

    /// <summary>The sound on ground that isn't in the list.</summary>
    public Sound Sound;

    /// <summary>The sounds on other ground.</summary>
    public SurfaceSound[]? Surfaces;

    /// <summary>How loud. 50% by default.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float Volume;

    /// <summary>How far away it can be heard. 25 by default.</summary>
    [Range(1, SoftMax = 100)]
    public float Distance;

    /// <summary>How far apart steps are at a walk, for a character without footstep events. Faster ones take longer steps.</summary>
    [Range(0.1, SoftMax = 3)]
    public float Stride;

    /// <summary>Half volume, heard to 25 m, 0.8 m apart.</summary>
    public Footsteps()
    {
        Enabled = true;
        Volume = 0.5f;
        Distance = 25f;
        Stride = 0.8f;
    }
}

/// <summary>What <see cref="Footsteps"/> keep. Added by themselves.</summary>
[Transient]
internal struct FootstepsState : IComponent
{
    public float Walked;
    public bool FromAnimation;
}

/// <summary>
/// What you see and hear when a character fights: the swing of its attack, and when it is hit a flash, a sound, sparks and the damage
/// as a number.
/// </summary>
/// <remarks>To freeze the game for a moment on a hit, set <b>Hit stop</b> on the attack.</remarks>
[SceneName("yeti.gameplay.combat-effects")]
public struct CombatEffects : IComponent
{
    /// <summary>Whether they show and sound.</summary>
    public bool Enabled;

    /// <summary>The sound of its attack, whether it hits or not.</summary>
    [Header("Sounds")]
    public Sound AttackSound;

    /// <summary>The sound when it is hurt.</summary>
    public Sound HurtSound;

    /// <summary>The sound when it dies. Without one, the hurt sound, deeper.</summary>
    public Sound DeathSound;

    /// <summary>How loud. 70% by default.</summary>
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float Volume;

    /// <summary>How far away they can be heard. 40 by default.</summary>
    [Range(1, SoftMax = 200)]
    public float Distance;

    /// <summary>The colour its whole body takes for a moment when it is hurt.</summary>
    [Header("When it is hurt")]
    public Color FlashColor;

    /// <summary>How long. 0 for no flash; 0.1 by default.</summary>
    [Range(0, SoftMax = 0.5), Unit(FieldUnit.Seconds)]
    public float FlashTime;

    /// <summary>Whether sparks fly where it is hit. 3D only.</summary>
    public bool Sparks;

    /// <summary>Whether the damage rises from it as a number.</summary>
    public bool Numbers;

    /// <summary>The colour of the numbers.</summary>
    [ShowIf(nameof(Numbers))]
    public Color NumberColor;

    /// <summary>The font of the numbers. Without one, the built-in one.</summary>
    [ShowIf(nameof(Numbers))]
    public Font NumberFont;

    /// <summary>A white flash, sparks and white numbers; no sounds yet.</summary>
    public CombatEffects()
    {
        Enabled = true;
        Volume = 0.7f;
        Distance = 40f;
        FlashColor = Color.White;
        FlashTime = 0.1f;
        Sparks = true;
        Numbers = true;
        NumberColor = Color.White;
    }
}

/// <summary>When a <see cref="HealthBar"/> shows.</summary>
public enum HealthBarShows
{
    /// <summary>While some health is missing.</summary>
    WhenHurt,

    /// <summary>As long as it lives.</summary>
    Always,
}

/// <summary>A bar over a character's head with how much <see cref="Health"/> it has left.</summary>
[SceneName("yeti.gameplay.health-bar")]
public struct HealthBar : IComponent
{
    /// <summary>Whether it shows at all.</summary>
    public bool Enabled;

    /// <summary>When it shows.</summary>
    public HealthBarShows Shows;

    /// <summary>How high over the character's position its middle is. 2.4 by default, over a person's head.</summary>
    [Range(-10, 10)]
    public float Height;

    /// <summary>How wide and how high it is on the screen.</summary>
    [Unit(FieldUnit.Pixels)]
    public Vector2 Size;

    /// <summary>The colour of what is left.</summary>
    public Color Color;

    /// <summary>The colour of what was just lost, which shrinks after it.</summary>
    public Color LostColor;

    /// <summary>The colour behind.</summary>
    public Color BackColor;

    /// <summary>How far from the camera it still shows. 40 by default. 3D only.</summary>
    [Range(1, SoftMax = 200)]
    public float Distance;

    /// <summary>A red bar of 72 x 8 pixels, while some health is missing.</summary>
    public HealthBar()
    {
        Enabled = true;
        Height = 2.4f;
        Size = new Vector2(72, 8);
        Color = new Color(226, 74, 62);
        LostColor = new Color(255, 226, 170);
        BackColor = new Color(16, 16, 20, 190);
        Distance = 40f;
    }
}

/// <summary>The share of health a <see cref="HealthBar"/> still shows as just lost. Added by itself.</summary>
[Transient]
internal struct HealthBarState : IComponent
{
    public float Shown;
}

/// <summary>Runs <see cref="LightFlicker"/>.</summary>
internal sealed class LightFlickerSystem : GameSystem
{
    private readonly List<Entity> _new = [];
    private Query<LightFlicker> _fresh = null!;
    private Query<LightFlicker, LightFlickerState> _query = null!;

    protected override void OnAttach()
    {
        _fresh = World.Query<LightFlicker>().Without<LightFlickerState>();
        _query = World.Query<LightFlicker, LightFlickerState>();
    }

    protected override void OnUpdate()
    {
        if (App.Time.Paused) return; // an editor's edit mode: the scene keeps the intensity you set
        Characters.AddMissing(_fresh, _new, new LightFlickerState { Shown = float.NaN });
        var time = (float)(App.Time.Elapsed % 3600.0);
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                if (entity.Has<PointLight>()) Flicker(ref entity.Get<PointLight>().Intensity, chunk.Span1[i], ref chunk.Span2[i], time + entity.Id * 1.7f);
                else if (entity.Has<SpotLight>()) Flicker(ref entity.Get<SpotLight>().Intensity, chunk.Span1[i], ref chunk.Span2[i], time + entity.Id * 1.7f);
            }
    }

    private static void Flicker(ref float intensity, in LightFlicker flicker, ref LightFlickerState state, float time)
    {
        if (intensity != state.Shown) state.Set = intensity; // set by hand or by a script since
        intensity = state.Shown = flicker.Enabled ? state.Set * (1f - Math.Clamp(flicker.Amount, 0f, 1f) * Dip(time * flicker.Speed)) : state.Set;
    }

    /// <summary>0 to 1, never the same twice: three waves that don't fit together.</summary>
    internal static float Dip(float t) => 0.5f + 0.25f * MathF.Sin(t * 13f) + 0.15f * MathF.Sin(t * 23f + 1.3f) + 0.1f * MathF.Sin(t * 41f + 0.4f);
}

/// <summary>Runs <see cref="Footsteps"/>.</summary>
internal sealed class FootstepsSystem(GameplayEvents events, GameplaySpace space, AudioPlayer audio, Animators? animators) : GameSystem
{
    private const string StepEvent = "footstep";

    private readonly List<Entity> _new = [];
    private readonly Random _random = new(3);
    private Query<Footsteps> _fresh = null!;
    private Query<Footsteps, FootstepsState> _query = null!;

    protected override void OnAttach()
    {
        _fresh = World.Query<Footsteps>().Without<FootstepsState>();
        _query = World.Query<Footsteps, FootstepsState>();
    }

    protected override void OnUpdate()
    {
        if (App.Time.Paused) return;
        Characters.AddMissing(_fresh, _new, new FootstepsState());
        if (_query.Count == 0) return;
        if (animators != null)
            foreach (ref readonly var e in animators.Events)
            {
                if (e.Name != StepEvent || Characters.Above<Footsteps>(e.Entity) is not { IsAlive: true } walker || !walker.Has<FootstepsState>()) continue;
                walker.Get<FootstepsState>().FromAnimation = true;
                if (!walker.TryGet<CharacterSpeed>(out var speed) || speed.OnGround) Step(walker, walker.Get<Footsteps>(), 1f);
            }
        foreach (ref readonly var landed in events.Frame<Landed>())
            if (landed.Subject.IsAlive && landed.Subject.TryGet<Footsteps>(out var feet) && landed.Speed > 2f) Step(landed.Subject, feet, 1.5f);
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var state = ref chunk.Span2[i];
                if (state.FromAnimation || !chunk.Entities[i].TryGet<CharacterSpeed>(out var speed)) continue;
                if (!speed.OnGround || speed.Value < 0.3f)
                {
                    state.Walked = float.PositiveInfinity; // the next one sounds as it sets off
                    continue;
                }
                var stride = MathF.Max(chunk.Span1[i].Stride, 0.1f) * (0.6f + 0.2f * speed.Value); // as it is at 2 m/s
                if (chunk.Entities[i].Has<Transform2D>()) stride = MathF.Max(chunk.Span1[i].Stride, 0.1f) * 45f; // pixels
                if ((state.Walked += speed.Value * Delta) < stride) continue;
                state.Walked = 0f;
                Step(chunk.Entities[i], chunk.Span1[i], 1f);
            }
    }

    private void Step(Entity walker, in Footsteps feet, float loudness)
    {
        if (!feet.Enabled) return;
        var at = walker.WorldPosition();
        var surface = space.Surface3D is { } under && walker.Has<Transform3D>() ? under(at) : default;
        var sound = feet.Sound;
        foreach (var other in feet.Surfaces ?? [])
            if (other.Surface == surface && other.Sound.IsValid) sound = other.Sound;
        if (sound.IsValid) audio.PlayAt(sound, at, MathF.Min(1f, feet.Volume * loudness * (0.85f + 0.15f * _random.NextSingle())), 0.94f + 0.12f * _random.NextSingle(), 3f, feet.Distance);
    }
}

/// <summary>Runs <see cref="CombatEffects"/>, on real time so that a flash shows while a hit freezes the game.</summary>
internal sealed class CombatEffectsSystem(GameplayEvents events, AudioPlayer? audio, FloatingText? text, Particles? particles, Models models) : GameSystem
{
    /// <summary>One drawn thing that is showing the flash, with how it looked before.</summary>
    private struct Flash
    {
        public Entity Entity;
        public float Left;
        public MaterialSlot[]? Slots;
        public Material Material;
        public Color Color;
    }

    private readonly List<Flash> _flashes = [];
    private readonly Dictionary<(int Model, Color Color), MaterialSlot[]> _slots = [];
    private readonly Random _random = new(5);
    private Entity _sparks;

    protected override void OnUpdate()
    {
        if (App.Time.Paused) return;
        FadeFlashes((float)App.Time.RealDelta);
        foreach (ref readonly var attack in events.Frame<Attacked>())
            if (attack.Subject.IsAlive && attack.Subject.TryGet<CombatEffects>(out var own) && own.Enabled) Play(own.AttackSound, own, attack.Subject.WorldPosition(), 0.7f, 1f);
        foreach (ref readonly var hit in events.Frame<Damaged>())
        {
            if (!hit.Subject.IsAlive || !hit.Subject.TryGet<CombatEffects>(out var effects) || !effects.Enabled) continue;
            var dies = hit.Left <= 0f;
            var sound = dies && effects.DeathSound.IsValid ? effects.DeathSound : effects.HurtSound;
            Play(sound, effects, hit.Point, 1f, dies && !effects.DeathSound.IsValid ? 0.7f : 1f);
            if (effects.FlashTime > 0f) Start(hit.Subject, effects);
            var is3D = hit.Subject.Has<Transform3D>();
            if (effects.Sparks && is3D && particles != null) particles.Emit(Sparks(), dies ? 40 : 18, hit.Point);
            if (effects.Numbers && text != null && float.IsFinite(hit.Amount))
            {
                var above = hit.Subject.WorldPosition() + (is3D ? new Vector3(0, 2.4f, 0) : new Vector3(0, -40f, 0));
                text.Spawn(above, Math.Max(1, (int)MathF.Round(hit.Amount)), new FloatingTextStyle { Color = effects.NumberColor, Font = effects.NumberFont, Size = 30f, Offset = new Vector2(0, -10) });
            }
        }
    }

    private void Play(Sound sound, in CombatEffects effects, Vector3 at, float volume, float pitch)
    {
        if (audio != null && sound.IsValid) audio.PlayAt(sound, at, effects.Volume * volume, pitch * (0.93f + 0.14f * _random.NextSingle()), 4f, effects.Distance);
    }

    private void Start(Entity entity, in CombatEffects effects)
    {
        var found = false;
        for (var i = 0; i < _flashes.Count; i++)
            if (_flashes[i].Entity == entity)
            {
                _flashes[i] = _flashes[i] with { Left = effects.FlashTime };
                found = true;
            }
        if (!found) Show(entity, effects);
        foreach (var child in entity.Children)
            if (!child.Has<CombatEffects>()) Start(child, effects);
    }

    private void Show(Entity entity, in CombatEffects effects)
    {
        var flash = new Flash { Entity = entity, Left = effects.FlashTime };
        var glow = new Material { Albedo = effects.FlashColor, Unlit = true };
        if (entity.Has<ModelRenderer>())
        {
            ref var model = ref entity.Get<ModelRenderer>();
            (flash.Slots, flash.Color) = (model.Materials, model.Tint);
            if (!_slots.TryGetValue((model.Model.Id, effects.FlashColor), out var slots))
            {
                slots = new MaterialSlot[models.MaterialCount(model.Model)];
                for (var i = 0; i < slots.Length; i++) slots[i] = new MaterialSlot(i, glow);
                _slots[(model.Model.Id, effects.FlashColor)] = slots;
            }
            (model.Materials, model.Tint) = (slots, Color.White);
        }
        else if (entity.Has<MeshRenderer>())
        {
            ref var mesh = ref entity.Get<MeshRenderer>();
            flash.Material = mesh.Material;
            mesh.Material = glow;
        }
        else if (entity.Has<Sprite>()) (flash.Color, entity.Get<Sprite>().Tint) = (entity.Get<Sprite>().Tint, effects.FlashColor);
        else if (entity.Has<RectShape>()) (flash.Color, entity.Get<RectShape>().Color) = (entity.Get<RectShape>().Color, effects.FlashColor);
        else if (entity.Has<CircleShape>()) (flash.Color, entity.Get<CircleShape>().Color) = (entity.Get<CircleShape>().Color, effects.FlashColor);
        else return;
        _flashes.Add(flash);
    }

    private void FadeFlashes(float seconds)
    {
        for (var i = _flashes.Count - 1; i >= 0; i--)
        {
            var flash = _flashes[i];
            flash.Left -= seconds;
            _flashes[i] = flash;
            if (flash.Left > 0f && flash.Entity.IsAlive) continue;
            _flashes.RemoveAt(i);
            var entity = flash.Entity;
            if (!entity.IsAlive) continue;
            if (entity.Has<ModelRenderer>()) (entity.Get<ModelRenderer>().Materials, entity.Get<ModelRenderer>().Tint) = (flash.Slots, flash.Color);
            else if (entity.Has<MeshRenderer>()) entity.Get<MeshRenderer>().Material = flash.Material;
            else if (entity.Has<Sprite>()) entity.Get<Sprite>().Tint = flash.Color;
            else if (entity.Has<RectShape>()) entity.Get<RectShape>().Color = flash.Color;
            else if (entity.Has<CircleShape>()) entity.Get<CircleShape>().Color = flash.Color;
        }
    }

    /// <summary>One emitter for every hit, made with the first.</summary>
    private Entity Sparks()
    {
        if (_sparks.IsAlive) return _sparks;
        _sparks = World.CreateEntity(new Transform3D(), new ParticleEmitter
        {
            PlayOnStart = false, Loop = false, Rate = 0, MaxParticles = 300, Shape = ParticleShape.Sphere, Radius = 0.08f,
            Speed = new ParticleRange(2f, 5f), Lifetime = new ParticleRange(0.2f, 0.45f), Size = new ParticleRange(0.05f, 0.12f),
            Gravity = new Vector3(0, -9f, 0), Drag = 1f,
            ColorOverLifetime = ColorGradient.Three(new Color(255, 250, 210), new Color(255, 170, 60), 0.4f, new Color(220, 60, 20, 0)),
            Look = ParticleLook.Soft, Blend = ParticleBlend.Additive, Seed = 104,
        });
        _sparks.AddTag<Persistent>();
        return _sparks;
    }
}

/// <summary>Draws <see cref="HealthBar"/>s, once the cameras are where they are this frame.</summary>
internal sealed class HealthBarSystem(Draw draw, Cameras cameras, Window window) : GameSystem
{
    private readonly List<Entity> _new = [];
    private Query<HealthBar> _fresh = null!;
    private Query<HealthBar, HealthBarState, Health> _query = null!;

    protected override void OnAttach()
    {
        _fresh = World.Query<HealthBar>().Without<HealthBarState>();
        _query = World.Query<HealthBar, HealthBarState, Health>();
    }

    protected override void OnUpdate()
    {
        if (!App.Time.Paused) Characters.AddMissing(_fresh, _new, new HealthBarState { Shown = 1f });
        foreach (var chunk in _query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var bar = ref chunk.Span1[i];
                ref var state = ref chunk.Span2[i];
                var health = chunk.Span3[i];
                var left = health.Max > 0f ? Math.Clamp(health.Current / health.Max, 0f, 1f) : 0f;
                state.Shown = left >= state.Shown ? left : MathF.Max(left, state.Shown - 0.6f * Delta);
                if (!bar.Enabled || health.IsDead || (bar.Shows == HealthBarShows.WhenHurt && left >= 1f)) continue;
                if (TryPlace(chunk.Entities[i], bar, out var at)) Show(bar, at, left, state.Shown);
            }
    }

    private bool TryPlace(Entity entity, in HealthBar bar, out Vector2 at)
    {
        at = default;
        if (!entity.TryGet<RenderMatrix>(out var matrix)) return false;
        var position = matrix.Value.Translation;
        if (entity.Has<Transform2D>())
        {
            at = cameras.WorldToScreen(new Vector2(position.X, position.Y - bar.Height));
            return true;
        }
        position.Y += bar.Height;
        return cameras.TryWorldToScreen(position, out at) && Vector3.Distance(cameras.ScreenRay(at).Origin, position) <= bar.Distance;
    }

    private void Show(in HealthBar bar, Vector2 middle, float left, float shown)
    {
        var scale = window.ContentScale;
        var size = Vector2.Max(bar.Size * scale, Vector2.One);
        var corner = new Vector2(MathF.Round(middle.X - size.X * 0.5f), MathF.Round(middle.Y - size.Y * 0.5f));
        var edge = new Vector2(MathF.Max(1f, MathF.Round(1.5f * scale)));
        draw.Screen.Rect(corner - edge, size + edge * 2f, bar.BackColor);
        if (shown > left) draw.Screen.Rect(corner, size with { X = size.X * shown }, bar.LostColor);
        if (left > 0f) draw.Screen.Rect(corner, size with { X = size.X * left }, bar.Color);
    }
}

/// <summary>
/// Passes <c>hitbox_on:</c> and <c>hitbox_off:</c> events of a character's model on to the character it is under, for attacks that go
/// by their animation.
/// </summary>
internal sealed class AttackEventsSystem(Animators animators, Hitboxes hitboxes) : GameSystem
{
    protected override void OnUpdate()
    {
        foreach (ref readonly var e in animators.Events)
        {
            if (!e.Name.StartsWith("hitbox_", StringComparison.Ordinal) || Characters.Above<MeleeAttack>(e.Entity) is not { IsAlive: true } attacker || attacker == e.Entity) continue;
            if (attacker.Get<MeleeAttack>().Timing == AttackTiming.AnimationEvents && attacker.TryGet<AttackState>(out var state) && state.IsAttacking)
                hitboxes.HandleAnimationEvent(attacker, e.Name);
        }
    }
}

/// <summary>Finds the character a model belongs to.</summary>
internal static class Characters
{
    /// <summary>The nearest entity from <paramref name="entity"/> up that has a <typeparamref name="T"/>, or a null entity.</summary>
    public static Entity Above<T>(Entity entity) where T : struct, IComponent
    {
        for (; entity.IsAlive; entity = entity.Parent)
            if (entity.Has<T>()) return entity;
        return default;
    }

    /// <summary>Adds <paramref name="value"/> to every entity of <paramref name="without"/>, a query for those that lack it.</summary>
    public static void AddMissing<T, TState>(Query<T> without, List<Entity> scratch, in TState value)
        where T : struct, IComponent where TState : struct, IComponent
    {
        if (without.Count == 0) return;
        foreach (var chunk in without.Chunks)
            foreach (var entity in chunk.Entities) scratch.Add(entity);
        foreach (var entity in scratch) entity.Add(in value);
        scratch.Clear();
    }
}
