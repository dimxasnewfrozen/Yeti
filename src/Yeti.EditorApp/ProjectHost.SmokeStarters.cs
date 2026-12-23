using System.Globalization;
using System.Numerics;
using Yeti.Editor;
using Yeti.Gameplay;
using Yeti.Input;
using Yeti.Transforms;

namespace Yeti.EditorApp;

/// <summary>
/// <c>--smoke-starters</c>: a small game made only with the Create menu, in a project that has no packages yet, then played with a
/// scripted gamepad. Creating the enemy adds Gameplay, 3D physics, AI and Navigation and reloads; after that come the player,
/// a pickup and a door. In Play the player collects the coin, walks through the door, is found by the enemy and fights it.
/// </summary>
internal sealed partial class ProjectHost
{
    private const string StartersEnemy = "Enemy with a Patrol Route";

    private readonly HashSet<string> _startersSeen = [];
    private int _startersStep;
    private double _startersAt, _startersPlayed;
    private Entity _startersPlayer, _startersEnemy, _startersDoor;
    private Vector2 _startersStick;
    private bool _startersAttack, _startersRun;

    private void SmokeStartersStep()
    {
        var t = _app.Time.RealElapsed;
        if (_startersPlayed > 0)
        {
            PlayStarters(t);
            return;
        }
        if (t < _startersAt) return;
        _startersAt = t + 0.7; // let each view draw before its screenshot
        var ui = _state.Ui!;
        if (!ui.Camera.Is3D)
        {
            SmokeStarters2D(ui);
            return;
        }
        switch (_startersStep++)
        {
            case 0 when _options.SmokeStarters == 1:
                // The template's cube is in the way.
                ui.Context.Delete(Authoring.ById(_app.World).Values.First(static e => e.TryGet<Name>(out var n) && n.Value == "Cube"));
                ui.Create(StartersItem(StartersEnemy));
                break;
            case 1 when _options.SmokeStarters == 1:
                _window.Screenshot("yeti-editor-create-missing.png");
                break;
            case 2 when _options.SmokeStarters == 1:
                var needed = StartersItem(StartersEnemy).Packages!(true);
                if (Missing(needed) is not { } missing) { SmokeDone(false, "the project has the packages already"); return; }
                _log.Add("Smoke: adding " + missing);
                _state.MarkSaved(); // the reload carries the change over; don't stop at the prompt
                AddThenCreate(needed, StartersEnemy);
                break;
            case 0 when _options.SmokeStarters == 2:
                break; // the enemy is created now
            case 1 when _options.SmokeStarters == 2:
                _startersEnemy = Only<PatrolChase>();
                if (!_startersEnemy.IsAlive) { SmokeDone(false, "the enemy wasn't created after the reload"); return; }
                _startersEnemy.TeleportToWorld(new Vector3(4, 0.02f, -7));
                _startersEnemy.Get<PatrolChase>().Route.TeleportToWorld(new Vector3(4, 0, -7));
                var changes = ui.History.Count;
                _startersPlayer = ui.CreateAt(StartersItem("Player"), new Vector3(0, 0, 7));
                if (ui.History.Count != changes + 1) { SmokeDone(false, "creating a player took more than one undo step"); return; }
                ui.CreateAt(StartersItem("Pickup"), new Vector3(0, 0, 4));
                _startersDoor = ui.CreateAt(StartersItem("Door"), new Vector3(0, 0, 0));
                _state.Selected = _startersPlayer;
                break;
            case 2 when _options.SmokeStarters == 2:
                _window.Screenshot("yeti-editor-starters.png");
                break;
            case 3 when _options.SmokeStarters == 2:
                _state.ShowPanel(InputPanel.WindowTitle);
                ui.Controls.CreateFile();
                ui.Controls.Change(ui.Context, static map =>
                {
                    ref var jump = ref map.Actions[Array.FindIndex(map.Actions, static a => a.Name == GameplayActions.Jump)];
                    jump.Bindings = [.. jump.Bindings!, InputMapBinding.From(InputBinding.Single(InputControl.Of(Key.J)))];
                });
                if (_app.Resources.Get<InputActions>().Get(GameplayActions.Jump).BindingCount != 3 || !File.Exists(Path.Combine(_project.AssetsPath, InputMap.DefaultPath)))
                { SmokeDone(false, "the Input panel's change wasn't saved and used"); return; }
                break;
            case 4 when _options.SmokeStarters == 2:
                _window.Screenshot("yeti-editor-input.png");
                break;
            case 5 when _options.SmokeStarters == 2:
                _startersStep = 4; // where the pictures of Play begin
                _state.SaveScene(_state.ScenePath);
                _app.AddSystem(Phase.First, new StartersPad(this, _app.Resources.Get<InputDevices>()), SystemOrder.Engine + 90);
                _state.Play();
                _startersPlayed = _app.Time.RealElapsed;
                break;
        }
    }

    /// <summary>The same in a 2D project (<c>yeti-2d</c>): a floor, a player and a coin, and the player runs, jumps and collects it.</summary>
    private void SmokeStarters2D(EditorUi ui)
    {
        switch (_startersStep - 1 + (_options.SmokeStarters == 2 ? 100 : 0))
        {
            case -1 or 99: // let it draw, and let the reload create the player
                _startersStep++;
                break;
            case 0:
                _startersStep++;
                _state.MarkSaved();
                AddThenCreate(StartersItem("Player").Packages!(false), "Player");
                break;
            case 100:
                _startersPlayer = Only<PlayerControl>();
                if (!_startersPlayer.IsAlive || !_startersPlayer.Has<CharacterMover2D>()) { SmokeDone(false, "the 2D player wasn't created after the reload"); return; }
                _startersStep++;
                // Far from the template's own level.
                _startersPlayer.TeleportToWorld(new Vector2(5000, -33));
                ui.CreateAt(StartersItem("Solid/Floor"), new Vector3(5000, 0, 0));
                ui.CreateAt(StartersItem("Pickup"), new Vector3(5150, -40, 0));
                ui.CreateAt(StartersItem("Door"), new Vector3(5400, 0, 0));
                ui.CreateAt(StartersItem("Hazard"), new Vector3(4800, -8, 0));
                ui.CreateAt(StartersItem("Lift"), new Vector3(4600, 0, 0));
                _state.Selected = _startersPlayer;
                ui.Camera.Frame(_startersPlayer);
                break;
            case 101:
                _startersStep++;
                _window.Screenshot("yeti-editor-starters-2d.png");
                break;
            case 102:
                _startersStep++;
                _app.AddSystem(Phase.First, new StartersPad(this, _app.Resources.Get<InputDevices>()), SystemOrder.Engine + 90);
                _state.Play();
                _startersStick = Vector2.UnitX;
                break;
            case 103:
                _startersStep++; // 0.7 s of running
                break;
            case 104:
                _startersStep++;
                _window.Screenshot("yeti-editor-starters-2d-play.png");
                var player = Only<PlayerControl>();
                var at = player.WorldPosition2D();
                var ok = player.Get<Inventory>().Count("coin") == 1 && at.X > 5150 && MathF.Abs(at.Y + 32f) < 3f;
                _state.Stop();
                SmokeDone(ok, $"in 2D the player ran to {at.X:0}, {at.Y:0} and has {(ok ? "the" : "no")} coin");
                break;
        }
    }

    private EditorExtensions.CreateEntry StartersItem(string name) => _app.Resources.Get<EditorExtensions>().CreateItems.First(c => c.Name == name);

    private Entity Only<T>() where T : struct, IComponent
    {
        foreach (var chunk in _app.World.Query<T>().Chunks)
            if (chunk.Length > 0) return chunk.Entities[0];
        return default;
    }

    /// <summary>One frame of play: notes what is announced, and steers.</summary>
    private void PlayStarters(double now)
    {
        var played = now - _startersPlayed;
        var player = Only<PlayerControl>();
        var enemy = Only<PatrolChase>();
        var events = _app.Resources.Get<GameplayEvents>();
        foreach (ref readonly var e in events.Frame<PickedUp>()) See($"picked up {e.Total} {e.Item}");
        if (events.Frame<DoorOpened>().Length > 0) See("the door opened");
        if (events.Frame<TargetSpotted>().Length > 0) See("the enemy saw the player");
        foreach (ref readonly var e in events.Frame<Damaged>()) See(e.Subject == player ? "the enemy hit the player" : "the player hit the enemy");
        foreach (ref readonly var e in events.Frame<Died>()) See(e.Subject == player ? "the player died" : "the enemy died");

        _startersStick = Vector2.Zero;
        _startersAttack = _startersRun = false;
        if (player.IsAlive && player.Has<CharacterInput>() && !player.HasTag<Dead>())
        {
            var at = player.WorldPosition();
            var fight = enemy.IsAlive && !enemy.HasTag<Dead>() && (at.Z <= -2f || Vector3.Distance(enemy.WorldPosition(), at) < 2.5f);
            var goal = fight ? enemy.WorldPosition() : at.Z > -2f ? new Vector3(0, 0, -3) : at;
            var way = (goal - at) with { Y = 0 };
            if (way.Length() > (fight ? 1.3f : 0.2f))
            {
                // The stick is relative to the camera.
                var (sin, cos) = MathF.SinCos(player.Get<CharacterInput>().ViewYaw * (MathF.PI / 180f));
                way = Vector3.Normalize(way);
                _startersStick = new Vector2(cos * way.X - sin * way.Z, cos * way.Z + sin * way.X);
                _startersRun = at.Z < 1f;
            }
            else if (fight) _startersAttack = (int)(played * 4) % 2 == 0;
        }

        if (_startersSeen.Contains("the door opened") && _startersStep == 4 && player.IsAlive && player.WorldPosition().Z < 1.8f) Shot("yeti-editor-starters-door.png");
        else if (_startersSeen.Contains("the player hit the enemy") && _startersStep == 5) Shot("yeti-editor-starters-fight.png");
        else if (_startersSeen.Contains("the enemy died") && _startersStep >= 6)
        {
            string[] expected = ["picked up 1 coin", "the door opened", "the enemy saw the player", "the player hit the enemy", "the enemy died"];
            var missing = expected.Where(e => !_startersSeen.Contains(e)).ToArray();
            _state.Stop();
            SmokeDone(missing.Length == 0, missing.Length == 0 ? "a game made in the Create menu plays: " + string.Join(", ", _startersSeen) : "didn't happen in Play: " + string.Join(", ", missing));
        }
        else if (played > 40)
        {
            _window.Screenshot("yeti-editor-starters-stuck.png");
            SmokeDone(false, $"after 40 s of play only: {string.Join(", ", _startersSeen)}; the player is at {(player.IsAlive ? player.WorldPosition().ToString("0.0", CultureInfo.InvariantCulture) : "-")}, the enemy at {(enemy.IsAlive ? enemy.WorldPosition().ToString("0.0", CultureInfo.InvariantCulture) : "-")}");
        }

        void See(string what)
        {
            if (_startersSeen.Add(what)) _log.Add($"Smoke: {played:0.0} s: {what}");
        }

        void Shot(string file)
        {
            _window.Screenshot(file);
            _startersStep++;
        }
    }

    /// <summary>The scripted gamepad, written after the real devices are read.</summary>
    private sealed class StartersPad(ProjectHost host, InputDevices devices) : GameSystem
    {
        protected override void OnUpdate()
        {
            if (!host._state.IsPlaying) return;
            devices.SetGamepadConnected(0, true);
            devices.SetGamepadAxis(0, GamepadAxis.LeftX, host._startersStick.X);
            devices.SetGamepadAxis(0, GamepadAxis.LeftY, host._startersStick.Y);
            devices.SetGamepadButton(0, GamepadButton.RightFaceLeft, host._startersAttack);
            devices.SetGamepadButton(0, GamepadButton.LeftTrigger1, host._startersRun);
        }
    }
}
