using System.Numerics;
using Yeti.Input;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>What "up" on the stick means for a <see cref="PlayerControl"/>.</summary>
public enum MoveRelativeTo
{
    /// <summary>Away from the camera.</summary>
    Camera,

    /// <summary>Always the same way in the world: towards −Z in 3D, up the screen in 2D.</summary>
    World,
}

/// <summary>Which directions a <see cref="PlayerControl"/> can move in.</summary>
public enum MoveDirections
{
    /// <summary>All of them.</summary>
    All,

    /// <summary>Only left and right, for a side-scroller.</summary>
    LeftRight,
}

/// <summary>
/// Makes a character the player's: keys, mouse and gamepad move it, through named actions set up in the Input panel. With
/// a Character Mover on the same object it walks, runs and jumps; with an attack it fights.
/// </summary>
/// <remarks>
/// Each fixed step it writes the character's <see cref="CharacterInput"/>. Remove this component to steer a character from
/// a script or the network instead.
/// </remarks>
[SceneName("yeti.gameplay.player-control")]
public struct PlayerControl : IComponent
{
    /// <summary>Whether the player controls it now. Off, it stands still: during a conversation or a menu, say.</summary>
    public bool Enabled;

    /// <summary>What "up" on the stick means: away from the camera, or always the same way in the world.</summary>
    public MoveRelativeTo RelativeTo;

    /// <summary>Which directions it can move in: all, or only left and right.</summary>
    public MoveDirections Directions;

    /// <summary>The action that moves it. A second player on the same machine uses another set of names: "p2.move" and so on.</summary>
    [Header("Actions")]
    public string? MoveAction;

    /// <summary>The action that jumps.</summary>
    public string? JumpAction;

    /// <summary>The action that is held to run (or to walk, when the mover always runs).</summary>
    public string? RunAction;

    /// <summary>The action that attacks.</summary>
    public string? AttackAction;

    /// <summary>The action of the second attack.</summary>
    public string? Attack2Action;

    /// <summary>The action that uses what is in reach: opens a door, takes a pickup, talks.</summary>
    public string? InteractAction;

    /// <summary>On, relative to the camera, with the standard action names (<see cref="GameplayActions"/>).</summary>
    public PlayerControl()
    {
        Enabled = true;
        MoveAction = GameplayActions.Move;
        JumpAction = GameplayActions.Jump;
        RunAction = GameplayActions.Run;
        AttackAction = GameplayActions.Attack;
        Attack2Action = GameplayActions.Attack2;
        InteractAction = GameplayActions.Interact;
    }

    /// <summary>The first player in <paramref name="world"/>, or a null entity: the one, in a game for one.</summary>
    public static Entity First(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        foreach (var chunk in world.Query<PlayerControl>().Chunks)
            if (chunk.Length > 0) return chunk.Entities[0];
        return default;
    }
}

/// <summary>
/// The input actions the behaviours use. A game that doesn't define them, in code or in the Input panel, gets these
/// controls: WASD, arrows or the left stick to move, Space or the bottom button to jump, Shift or the left bumper to run,
/// the left mouse button or the left button to attack, the right mouse button or the right bumper for the second attack, E
/// or the top button to interact, and the right stick to look.
/// </summary>
public static class GameplayActions
{
    /// <summary>Vector2: where to go.</summary>
    public const string Move = "move";

    /// <summary>Vector2: turns the camera (the mouse does too, without an action).</summary>
    public const string Look = "look";

    /// <summary>Axis: moves the camera nearer (−) and farther (+). The mouse wheel does too, without an action.</summary>
    public const string Zoom = "zoom";

    /// <summary>Button: jumps.</summary>
    public const string Jump = "jump";

    /// <summary>Button, held: runs.</summary>
    public const string Run = "run";

    /// <summary>Button: attacks.</summary>
    public const string Attack = "attack";

    /// <summary>Button: the second attack.</summary>
    public const string Attack2 = "attack2";

    /// <summary>Button: uses what is in reach.</summary>
    public const string Interact = "interact";

    /// <summary>Defines the ones <paramref name="actions"/> doesn't have, with their standard controls. The plugin calls it at startup.</summary>
    public static void AddMissing(InputActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        if (!actions.TryGet(Move, out _))
            actions.Vector2(Move).BindKeys(Key.A, Key.D, Key.W, Key.S).BindStick(GamepadStick.Left).BindKeys(Key.Left, Key.Right, Key.Up, Key.Down);
        if (!actions.TryGet(Look, out _)) actions.Vector2(Look).BindStick(GamepadStick.Right);
        if (!actions.TryGet(Zoom, out _)) actions.Axis(Zoom).BindKeys(Key.PageUp, Key.PageDown);
        if (!actions.TryGet(Jump, out _)) actions.Button(Jump).Bind(Key.Space).Bind(GamepadButton.RightFaceDown);
        if (!actions.TryGet(Run, out _)) actions.Button(Run).Bind(Key.LeftShift).Bind(GamepadButton.LeftTrigger1);
        if (!actions.TryGet(Attack, out _)) actions.Button(Attack).Bind(MouseButton.Left).Bind(GamepadButton.RightFaceLeft);
        if (!actions.TryGet(Attack2, out _)) actions.Button(Attack2).Bind(MouseButton.Right).Bind(GamepadButton.RightTrigger1).DisplayName = "Attack 2";
        if (!actions.TryGet(Interact, out _)) actions.Button(Interact).Bind(Key.E).Bind(GamepadButton.RightFaceUp);
    }
}

/// <summary>Writes the players' <see cref="CharacterInput"/> from their actions.</summary>
internal sealed class PlayerInputSystem(InputActions actions, PlayerHold hold) : QuerySystem<PlayerControl, CharacterInput>
{
    private readonly List<Entity> _new = [];
    private Query<PlayerControl> _fresh = null!;

    protected override void OnAttach() => _fresh = World.Query<PlayerControl>().Without<CharacterInput>();

    protected override void OnUpdate()
    {
        Fresh.AddMissing(_fresh, _new, new CharacterInput());
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var control = ref chunk.Span1[i];
                ref var input = ref chunk.Span2[i];
                if (!control.Enabled || hold.Holds(chunk.Entities[i]))
                {
                    input = new CharacterInput { ViewYaw = input.ViewYaw, Push = input.Push };
                    continue;
                }
                var stick = Find(control.MoveAction) is { } move ? move.Kind == InputActionKind.Vector2 ? move.Vector : new Vector2(move.Value, 0) : Vector2.Zero;
                if (control.Directions == MoveDirections.LeftRight) stick.Y = 0f;
                if (control.RelativeTo == MoveRelativeTo.Camera && !chunk.Entities[i].Has<Transform2D>())
                {
                    var (sin, cos) = MathF.SinCos(input.ViewYaw * (MathF.PI / 180f));
                    stick = new Vector2(cos * stick.X + sin * stick.Y, cos * stick.Y - sin * stick.X);
                }
                input.Move = stick;
                input.Run = Find(control.RunAction)?.IsDown ?? false;
                input.Jump |= Pressed(control.JumpAction);
                input.Attack |= Pressed(control.AttackAction);
                input.Attack2 |= Pressed(control.Attack2Action);
                input.Interact |= Pressed(control.InteractAction);
            }
    }

    private InputAction? Find(string? name) => !string.IsNullOrEmpty(name) && actions.TryGet(name, out var action) ? action : null;

    private bool Pressed(string? name) => Find(name)?.WasPressedFixed ?? false;
}

/// <summary>Gives new objects the state component their behaviour needs.</summary>
internal static class Fresh
{
    /// <summary>Adds <paramref name="value"/> to every entity of <paramref name="without"/>, a query for those that lack it.</summary>
    public static void AddMissing<T, TState>(Query<T> without, List<Entity> scratch, in TState value)
        where T : struct, IComponent where TState : struct, IComponent
    {
        if (without.Count == 0) return;
        scratch.Clear();
        foreach (var chunk in without.Chunks)
            foreach (var entity in chunk.Entities) scratch.Add(entity);
        foreach (var entity in scratch) entity.Add(in value);
        scratch.Clear();
    }
}
