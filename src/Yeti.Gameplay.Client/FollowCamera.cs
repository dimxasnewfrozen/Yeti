using System.Numerics;
using Yeti.Animation;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>Where a <see cref="FollowCamera"/> looks from.</summary>
public enum FollowView
{
    /// <summary>From behind, over the character.</summary>
    ThirdPerson,

    /// <summary>From its eyes. Set its mover's <c>Faces</c> to View, so that it turns with the camera.</summary>
    FirstPerson,

    /// <summary>From high above, at a slant.</summary>
    TopDown,

    /// <summary>From the side, for a side-scroller in 3D.</summary>
    SideView,
}

/// <summary>When the mouse turns a <see cref="FollowCamera"/>.</summary>
public enum MouseLook
{
    /// <summary>While the right button is held.</summary>
    RightButton,

    /// <summary>Always: the cursor is hidden and kept in the window. Escape frees it, and a click takes it again.</summary>
    Always,

    /// <summary>Never.</summary>
    Never,
}

/// <summary>
/// Makes a camera follow the player, or any object: from behind, from its eyes, from above or from the side, in 3D; or straight
/// on, in 2D. The mouse, the right stick and the wheel turn and zoom it.
/// </summary>
/// <remarks>
/// Put it on the object with the camera. In 3D it sets up and drives a <see cref="CameraRig"/>, whose finer settings scripts can
/// change; in 2D it moves the <see cref="Camera2D"/>. It also tells the character which way it looks, so that "up" on the stick is
/// away from the camera.
/// </remarks>
[SceneName("yeti.gameplay.follow-camera")]
public struct FollowCamera : IComponent
{
    /// <summary>Whether it follows. Off, the camera stays where it is and is yours to move.</summary>
    public bool Enabled;

    /// <summary>What it follows. Without one: the player (the first object with a <see cref="PlayerControl"/>).</summary>
    public Entity Target;

    /// <summary>Where it looks from. 3D only.</summary>
    public FollowView View;

    /// <summary>How high above the target's position it looks: a person's shoulders in third person, the eyes in first person.</summary>
    [Range(-5, 10)]
    public float Height;

    /// <summary>How far away it is. Unset: 5.5 from behind, 14 from above, 10 from the side.</summary>
    [ShowIf(nameof(View), FollowView.ThirdPerson, FollowView.TopDown, FollowView.SideView), Range(0, SoftMax = 50), Unit(FieldUnit.Meters)]
    public float? Distance;

    /// <summary>How much it looks down. Unset: 14° from behind, 58° from above, 5° from the side.</summary>
    [Range(-89, 89), Unit(FieldUnit.Degrees)]
    public float? Pitch;

    /// <summary>How long it takes to catch up. 0 sticks to the target. 0.1 by default.</summary>
    [Range(0, SoftMax = 1), Unit(FieldUnit.Seconds)]
    public float Smoothing;

    /// <summary>Whether it stays in front of walls between it and the target. The trees and rocks of a scatter set don't count, nor does what fades when it is in the way (<see cref="CameraOccluder"/>).</summary>
    [ShowIf(nameof(View), FollowView.ThirdPerson, FollowView.TopDown, FollowView.SideView)]
    public bool AvoidsWalls;

    /// <summary>When the mouse turns it. From the side it never turns.</summary>
    [Header("Looking around")]
    public MouseLook Mouse;

    /// <summary>How far the mouse turns it: degrees for each pixel. 0.2 by default.</summary>
    [Range(0, SoftMax = 1), Unit("°/px"), Step(0.01)]
    public float MouseSpeed;

    /// <summary>How fast the stick turns it. 160° a second by default.</summary>
    [Range(0, SoftMax = 400), Unit(FieldUnit.DegreesPerSecond)]
    public float StickSpeed;

    /// <summary>Whether pushing up looks down.</summary>
    public bool InvertUpDown;

    /// <summary>The farthest it can look up, as a pitch (negative is up).</summary>
    [Range(-89, 89), Unit(FieldUnit.Degrees)]
    public float LowestPitch;

    /// <summary>The farthest it can look down.</summary>
    [Range(-89, 89), Unit(FieldUnit.Degrees)]
    public float HighestPitch;

    /// <summary>The action that turns it, besides the mouse.</summary>
    public string? LookAction;

    /// <summary>Whether the wheel and the zoom action change the distance.</summary>
    [Header("Zoom")]
    public bool Zooms;

    /// <summary>The nearest it zooms.</summary>
    [ShowIf(nameof(Zooms)), Range(0, SoftMax = 50), Unit(FieldUnit.Meters)]
    public float Nearest;

    /// <summary>The farthest it zooms.</summary>
    [ShowIf(nameof(Zooms)), Range(0, SoftMax = 100), Unit(FieldUnit.Meters)]
    public float Farthest;

    /// <summary>The action that zooms, besides the wheel.</summary>
    [ShowIf(nameof(Zooms))]
    public string? ZoomAction;

    /// <summary>How hard it shakes when the target is hurt. 0 for not at all, 40% by default.</summary>
    [Header("Feel")]
    [Range(0, 100), Unit(FieldUnit.Percent)]
    public float ShakesWhenHurt;

    /// <summary>Follows the player in third person, turned with the right mouse button or the right stick, and zooms from 2 to 20.</summary>
    public FollowCamera()
    {
        Enabled = true;
        Height = 1.5f;
        Smoothing = 0.1f;
        AvoidsWalls = true;
        MouseSpeed = 0.2f;
        StickSpeed = 160f;
        LowestPitch = -20f;
        HighestPitch = 70f;
        LookAction = GameplayActions.Look;
        Zooms = true;
        Nearest = 2f;
        Farthest = 20f;
        ZoomAction = GameplayActions.Zoom;
        ShakesWhenHurt = 0.4f;
    }

    /// <summary>The distance in use: the one set, or the view's usual.</summary>
    public readonly float DistanceNow => View == FollowView.FirstPerson ? 0f : Distance ?? View switch { FollowView.TopDown => 14f, FollowView.SideView => 10f, _ => 5.5f };

    /// <summary>The pitch in use: the one set, or the view's usual.</summary>
    public readonly float PitchNow => Pitch ?? View switch { FollowView.TopDown => 58f, FollowView.SideView => 5f, FollowView.FirstPerson => 0f, _ => 14f };
}

/// <summary>What a <see cref="FollowCamera"/> is set up for, so that a change sets it up again. Added by itself.</summary>
[Transient]
public struct FollowCameraState : IComponent
{
    /// <summary>What it follows.</summary>
    public Entity Target;

    /// <summary>The view it was set up for.</summary>
    public FollowView View;

    /// <summary>The distance and pitch it was set up with; the player's turning and zooming start from there.</summary>
    public float Distance, Pitch;

    /// <summary>In 2D, the camera's speed.</summary>
    public Vector3 Velocity;

    /// <summary>Whether the target's body is hidden, in first person.</summary>
    public bool Hides;
}

/// <summary>Sets up and turns the follow cameras, after input and before the camera rigs move.</summary>
internal sealed class FollowCameraSystem(InputActions actions, InputDevices devices, Window window, GameplayEvents events, PlayerHold hold) : GameSystem
{
    private const int HiddenLayer = 31;

    private readonly List<Entity> _cameras = [];
    private Query<FollowCamera> _query = null!;
    private Query<PlayerControl> _players = null!;
    private Query<PlayerControl, CharacterInput> _controlled = null!;
    private Query<Camera3D, RenderMatrix> _anyCamera = null!;
    private bool _freed; // Escape let the mouse go
    private bool _captured; // by this system

    protected override void OnAttach()
    {
        _query = World.Query<FollowCamera>();
        _players = World.Query<PlayerControl>();
        _controlled = World.Query<PlayerControl, CharacterInput>();
        _anyCamera = World.Query<Camera3D, RenderMatrix>();
    }

    protected override void OnUpdate()
    {
        var wantsMouse = false;
        if (!App.Time.Paused) // paused: an editor's edit mode, or a menu
        {
            AnyView();
            foreach (var chunk in _query.Chunks)
                foreach (var entity in chunk.Entities) _cameras.Add(entity);
            foreach (var camera in _cameras)
            {
                var follow = camera.Get<FollowCamera>();
                if (!follow.Enabled || !camera.Has<Transform3D>()) continue; // 2D: FollowCamera2DSystem
                var target = follow.Target.IsAlive ? follow.Target : FirstPlayer();
                if (!target.IsAlive) continue;
                Drive(camera, follow, target);
                wantsMouse |= follow.Mouse == MouseLook.Always && follow.View != FollowView.SideView && !hold.Holds(target);
            }
            _cameras.Clear();
        }
        CaptureMouse(wantsMouse);
    }

    /// <summary>Characters without a follow camera of their own go by the main camera, whatever moves it.</summary>
    private void AnyView()
    {
        if (_controlled.Count == 0) return;
        foreach (var cameras in _anyCamera.Chunks)
            for (var c = 0; c < cameras.Length; c++)
            {
                var forward = Vector3.TransformNormal(-Vector3.UnitZ, cameras.Span2[c].Value);
                if (forward.X * forward.X + forward.Z * forward.Z < 1e-6f) continue;
                var yaw = MathF.Atan2(-forward.X, -forward.Z) * (180f / MathF.PI);
                foreach (var chunk in _controlled.Chunks)
                    foreach (ref var input in chunk.Span2) input.ViewYaw = yaw;
                return;
            }
    }

    private Entity FirstPlayer()
    {
        foreach (var chunk in _players.Chunks)
            if (chunk.Length > 0) return chunk.Entities[0];
        return default;
    }

    private void Drive(Entity camera, in FollowCamera follow, Entity target)
    {
        var (distance, pitch) = (follow.DistanceNow, follow.PitchNow);
        if (!camera.TryGet<FollowCameraState>(out var state) || !camera.Has<CameraRig>() || state.Target != target || state.View != follow.View
            || state.Distance != distance || state.Pitch != pitch)
        {
            if (state.Hides) Show(state.Target, true);
            var sameTarget = state.Target == target && camera.Has<CameraRig>() && state.View == follow.View;
            var facing = Facing.Of(target);
            var rig = follow.View == FollowView.TopDown ? CameraRig.TopDown(target) : CameraRig.ThirdPerson(target);
            rig.Yaw = follow.View is FollowView.TopDown or FollowView.SideView ? 0f
                : sameTarget ? camera.Get<CameraRig>().Yaw
                : MathF.Atan2(-facing.X, -facing.Z) * (180f / MathF.PI); // behind it
            rig.Distance = distance;
            rig.Pitch = pitch;
            camera.Add(rig);
            state = new FollowCameraState { Target = target, View = follow.View, Distance = distance, Pitch = pitch, Hides = follow.View == FollowView.FirstPerson };
            camera.Add(state);
            if (state.Hides)
            {
                Show(target, false);
                camera.Get<Camera3D>().LayerMask &= ~(1u << HiddenLayer);
            }
        }

        ref var r = ref camera.Get<CameraRig>();
        var first = follow.View == FollowView.FirstPerson;
        r.TargetOffset = new Vector3(0, follow.Height, 0);
        r.PositionSmoothing = first ? 0f : follow.Smoothing;
        r.RotationSmoothing = first ? 0f : 0.05f;
        r.Collision = follow.AvoidsWalls && !first;
        if (!hold.HoldsAll) // a menu has the mouse
        {
            if (follow.View != FollowView.SideView) Look(follow, ref r);
            if (follow.Zooms && !first) Zoom(follow, ref r);
        }
        if (target.Has<CharacterInput>()) target.Get<CharacterInput>().ViewYaw = r.Yaw;
        Shake(camera, follow, target);
    }

    private void Look(in FollowCamera follow, ref CameraRig rig)
    {
        var turn = Vector2.Zero;
        var mouse = follow.Mouse == MouseLook.Always ? window.MouseCaptured : follow.Mouse == MouseLook.RightButton && !devices.MouseCapturedByUI && devices.IsMouseDown(MouseButton.Right);
        if (mouse) turn = devices.Mouse.Delta * follow.MouseSpeed;
        if (!string.IsNullOrEmpty(follow.LookAction) && actions.TryGet(follow.LookAction, out var look)) turn += look.Vector * follow.StickSpeed * (float)App.Time.RealDelta;
        if (turn == Vector2.Zero) return;
        rig.Yaw = CameraRigMath.DeltaAngle(0f, rig.Yaw - turn.X);
        rig.Pitch = Math.Clamp(rig.Pitch + (follow.InvertUpDown ? -turn.Y : turn.Y), MathF.Min(follow.LowestPitch, follow.HighestPitch), MathF.Max(follow.LowestPitch, follow.HighestPitch));
    }

    private void Zoom(in FollowCamera follow, ref CameraRig rig)
    {
        var zoom = devices.MouseCapturedByUI ? 0f : -devices.Mouse.Wheel;
        if (!string.IsNullOrEmpty(follow.ZoomAction) && actions.TryGet(follow.ZoomAction, out var action)) zoom += action.Value * 6f * (float)App.Time.RealDelta;
        if (zoom != 0f) rig.Distance = Math.Clamp(rig.Distance * MathF.Pow(1.1f, zoom), MathF.Min(follow.Nearest, follow.Farthest), MathF.Max(follow.Nearest, follow.Farthest));
    }

    private void Shake(Entity camera, in FollowCamera follow, Entity target)
    {
        if (!(follow.ShakesWhenHurt > 0f)) return;
        foreach (ref readonly var hurt in events.Frame<Damaged>())
        {
            if (hurt.Subject != target) continue;
            if (!camera.Has<CameraShake>()) camera.Add(new CameraShake());
            camera.Get<CameraShake>().AddTrauma(follow.ShakesWhenHurt);
        }
    }

    /// <summary>Puts a character's body on a layer this camera doesn't draw, or back.</summary>
    private static void Show(Entity entity, bool show)
    {
        if (!entity.IsAlive) return;
        if (entity.Has<MeshRenderer>() || entity.Has<ModelRenderer>())
        {
            if (!show && !entity.Has<DrawOrder>()) entity.Add(new DrawOrder(HiddenLayer));
            else if (show && entity.TryGet<DrawOrder>(out var order) && order.Layer == HiddenLayer) entity.Remove<DrawOrder>();
        }
        var children = entity.Children;
        for (var i = 0; i < children.Count; i++) Show(children[i], show);
    }

    private void CaptureMouse(bool wanted)
    {
        if (!wanted)
        {
            _freed = false;
            if (_captured) window.MouseCaptured = _captured = false;
            return;
        }
        if (devices.IsKeyDown(Key.Escape)) _freed = true;
        else if (_freed && devices.WasMousePressed(MouseButton.Left) && !devices.MouseCapturedByUI) _freed = false;
        if (_captured == !_freed) return;
        window.MouseCaptured = _captured = !_freed;
    }
}

/// <summary>Moves 2D cameras with a <see cref="FollowCamera"/>, right after transforms propagate.</summary>
internal sealed class FollowCamera2DSystem(GameplayEvents events) : GameSystem
{
    private readonly List<Entity> _cameras = [];
    private Query<FollowCamera, Transform2D> _query = null!;
    private Query<PlayerControl> _players = null!;

    protected override void OnAttach()
    {
        _query = World.Query<FollowCamera, Transform2D>();
        _players = World.Query<PlayerControl>();
    }

    protected override void OnUpdate()
    {
        if (App.Time.Paused) return;
        foreach (var chunk in _query.Chunks)
            foreach (var entity in chunk.Entities) _cameras.Add(entity);
        foreach (var camera in _cameras)
        {
            var follow = camera.Get<FollowCamera>();
            var target = follow.Target;
            if (!target.IsAlive)
                foreach (var chunk in _players.Chunks)
                    if (chunk.Length > 0) { target = chunk.Entities[0]; break; }
            if (follow.Enabled && target.IsAlive && target.TryGet<RenderMatrix>(out var at)) Follow(camera, follow, target, at.Value.Translation);
        }
        _cameras.Clear();
    }

    private void Follow(Entity camera, in FollowCamera follow, Entity target, Vector3 at)
    {
        at = new Vector3(at.X, at.Y - follow.Height, 0);
        var first = !camera.TryGet<FollowCameraState>(out var state) || state.Target != target;
        if (first) state = new FollowCameraState { Target = target };
        ref var transform = ref camera.Get<Transform2D>();
        var now = first ? at : CameraRigMath.Damp(new Vector3(transform.Position, 0), at, ref state.Velocity, follow.Smoothing, Delta);
        transform.Position = new Vector2(now.X, now.Y);
        // Propagation already ran this frame: write the matrices too, so this frame draws from here.
        var world = transform.ToMatrix();
        if (camera.Has<WorldMatrix>()) camera.Get<WorldMatrix>().Value = world;
        if (camera.Has<RenderMatrix>()) camera.Get<RenderMatrix>().Value = world;
        camera.Add(state);
        if (!(follow.ShakesWhenHurt > 0f)) return;
        foreach (ref readonly var hurt in events.Frame<Damaged>())
        {
            if (hurt.Subject != target) continue;
            if (!camera.Has<CameraShake>()) camera.Add(new CameraShake());
            camera.Get<CameraShake>().AddTrauma(follow.ShakesWhenHurt);
        }
    }
}

/// <summary>Gives projectiles without a look of their own a small glowing ball.</summary>
internal sealed class ProjectileLookSystem(Meshes meshes) : GameSystem
{
    private readonly List<Entity> _new = [];
    private Query<Projectile, Transform3D> _solid = null!;
    private Query<Projectile, Transform2D> _flat = null!;

    protected override void OnAttach()
    {
        _solid = World.Query<Projectile, Transform3D>().Without<MeshRenderer>().Without<ModelRenderer>().Without<OwnLook>();
        _flat = World.Query<Projectile, Transform2D>().Without<Sprite>().Without<CircleShape>().Without<RectShape>().Without<OwnLook>();
    }

    protected override void OnUpdate()
    {
        if (_solid.Count > 0)
        {
            foreach (var chunk in _solid.Chunks)
                foreach (var entity in chunk.Entities) _new.Add(entity);
            foreach (var entity in _new)
                if (entity.ChildCount > 0) entity.Add(new OwnLook());
                else entity.Add(new MeshRenderer(meshes.Sphere(MathF.Max(entity.Get<Projectile>().Radius, 0.05f)), new Material { Albedo = Glow, EmissiveColor = Glow, EmissiveIntensity = 2f }) { CastShadows = false });
            _new.Clear();
        }
        if (_flat.Count == 0) return;
        foreach (var chunk in _flat.Chunks)
            foreach (var entity in chunk.Entities) _new.Add(entity);
        foreach (var entity in _new)
            if (entity.ChildCount > 0) entity.Add(new OwnLook());
            else entity.Add(new CircleShape(MathF.Max(entity.Get<Projectile>().Radius, 3f), Glow));
        _new.Clear();
    }

    private static readonly Color Glow = new(255, 190, 90);
}

/// <summary>
/// Gives an animation graph on a character, or on a model under one, the parameters the behaviours set: without them it would
/// stay in its first state. A graph that belongs to nothing with a mover is left alone.
/// </summary>
internal sealed class CharacterGraphSystem : GameSystem
{
    private readonly List<Entity> _new = [];
    private Query<AnimationGraphPlayer> _without = null!;

    protected override void OnAttach() => _without = World.Query<AnimationGraphPlayer>().Without<AnimationParameters>();

    protected override void OnUpdate()
    {
        if (_without.Count == 0) return;
        foreach (var chunk in _without.Chunks)
            foreach (var entity in chunk.Entities)
                if (IsCharacter(entity)) _new.Add(entity);
        foreach (var entity in _new) entity.Add(new AnimationParameters());
        _new.Clear();
    }

    private static bool IsCharacter(Entity entity)
    {
        for (; entity.IsAlive; entity = entity.Parent)
            if (entity.Has<CharacterSpeed>()) return true; // every mover has one
        return false;
    }
}

/// <summary>Marks a projectile whose children are its look.</summary>
[Transient]
internal struct OwnLook : IComponent;

/// <summary>
/// The client part of <see cref="GameplayPlugin"/>: <see cref="FollowCamera"/>, characters that move relative to the camera,
/// parameters for their animation graphs, a look for projectiles without one, and the effects: <see cref="CombatEffects"/>,
/// <see cref="HealthBar"/>, <see cref="Footsteps"/> and <see cref="LightFlicker"/>, and what a HUD is made of: <see cref="Hud"/>,
/// <see cref="HealthGauge"/>, <see cref="ItemSlots"/>, <see cref="ConditionalText"/> and <see cref="InteractPrompt"/>. Add it after <see cref="GameplayPlugin"/> and <see cref="Client.ClientPlugin"/>.
/// </summary>
public sealed class GameplayClientPlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var events = app.Resources.Require<GameplayEvents>(nameof(GameplayClientPlugin), "Add GameplayPlugin before it.");
        var window = app.Resources.Require<Window>(nameof(GameplayClientPlugin), "Add ClientPlugin before it.");
        var rigs = app.Resources.Get<CameraRigs>();
        var hold = app.Resources.Get<PlayerHold>();
        app.AddSystem(Phase.Update, new FollowCameraSystem(app.Resources.Get<InputActions>(), app.Resources.Get<InputDevices>(), window, events, hold), SystemOrder.Late);
        app.AddSystem(Phase.PostUpdate, new FollowCamera2DSystem(events), SystemOrder.Engine + 51);
        app.AddSystem(Phase.FixedUpdate, new CharacterGraphSystem(), GameplayOrder.Setup + 2);
        app.AddSystem(Phase.Update, new ProjectileLookSystem(app.Resources.Get<Meshes>()), SystemOrder.Late);
        app.AddSystem(Phase.Update, new LightFlickerSystem(), SystemOrder.Late);
        app.Resources.TryGet<AudioPlayer>(out var audio);
        app.Resources.TryGet<Animators>(out var animators);
        app.Resources.TryGet<UI.FloatingText>(out var text);
        app.Resources.TryGet<Particles>(out var particles);
        // After the animators fired this frame's events.
        if (audio != null) app.AddSystem(Phase.Update, new FootstepsSystem(events, app.Resources.Get<GameplaySpace>(), audio, animators), SystemOrder.Late + 100);
        app.AddSystem(Phase.Update, new CombatEffectsSystem(events, audio, text, particles, app.Resources.Get<Models>()), SystemOrder.Late + 100);
        if (animators != null) app.AddSystem(Phase.Update, new AttackEventsSystem(animators, app.Resources.Get<Combat.Hitboxes>()), SystemOrder.Late + 100);
        app.AddSystem(Phase.PostUpdate, new HealthBarSystem(app.Resources.Get<Draw>(), app.Resources.Get<Cameras>(), window), SystemOrder.Engine + 80);
        app.Resources.TryGet<InputNames>(out var names);
        app.AddSystem(Phase.PostUpdate, new InteractPromptSystem(app.Resources.Get<Interaction.InteractionFinder>(), hold, app.Resources.Get<InputActions>(), app.Resources.Get<InputDevices>(), names,
            app.Resources.Get<Draw>(), app.Resources.Get<Cameras>(), window), SystemOrder.Engine + 81);
        app.AddSystem(Phase.Update, new ItemEffectsSystem(events, audio, text), SystemOrder.Late + 100);
        if (app.Resources.TryGet<UI.UiSlotGrids>(out var grids)) app.AddSystem(Phase.Update, new HudSystem(hold, app.Resources.Get<GameConditions>(), grids, app.Resources.Get<UI.UiEvents>(), events), SystemOrder.Late + 110);
        // A wall that fades when it hides the character needn't push the camera, too.
        app.Resources.Get<GameplaySpace>().CameraSeesThrough ??= static e => e.Has<CameraOccluder>();
        // At startup: the 3D part of the package may be added after this.
        app.OnStartup(a =>
        {
            if (a.Resources.Get<GameplaySpace>().Sweep3D is { } sweep) rigs.Cast ??= new CameraCast(sweep);
        });
    }
}
