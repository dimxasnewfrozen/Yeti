using System.Diagnostics;
using System.Numerics;
using Forest;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.AI;
using Yeti.Dialogue;
using Yeti.Graphics;
using Yeti.Interaction;
using Yeti.Navigation;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>
/// <c>--smoke-flow</c>: the slice's end-to-end check, played by a script through the same <see cref="PlayerInput"/> the
/// keys write and the same dialogue box the player clicks. It walks to R-7 (along navmesh paths), talks and accepts the
/// quest, walks into the forest to the golden gear (fighting any enemy that chases it on the way), picks the gear up,
/// defeats an enemy, walks back, turns the gear in, steps into the hut in the top-down view, saves, and reloads the
/// save. Each step prints PASS or FAIL; the process exits 1 if any failed. Screenshots on the way:
/// <c>forest-flow-*.png</c> in the working directory.
/// </summary>
internal static class SmokeFlow
{
    public static void Add(App app, ClientState state)
    {
        var flow = new FlowState();
        app.AddSystem(Phase.FixedUpdate, new FlowDriveSystem(flow, app.Resources.Get<ForestGame>()), SystemOrder.BeforePhysics - 70);
        app.AddSystem(Phase.Update, new FlowWatchSystem(flow, state, app.Resources.Get<ForestGame>()), SystemOrder.Late + 60);
        // Clicks the dialogue box where a player's clicks land: after the box's own system (Default - 50) and before the
        // game's QuestSystem (Default), which reads the conversation's events this frame. (Called later, the events
        // would be cleared at the next frame's start before the quest saw them.)
        app.AddSystem(Phase.Update, new FlowBoxSystem(flow), SystemOrder.Default - 40);
    }
}

/// <summary>Reads lines (finish the typewriter, then advance) and picks <see cref="FlowState.Choice"/> at choices.</summary>
internal sealed class FlowBoxSystem(FlowState flow) : GameSystem
{
    private double _next;

    protected override void OnUpdate()
    {
        var box = Resources.Get<DialogueBox>();
        if (!box.IsOpen || box.Session is not { } session || App.Time.RealElapsed < _next) return;
        if (flow.Step is Step.Talk) return; // let the first line show for the screenshot
        _next = App.Time.RealElapsed + 0.35;
        if (session.State == DialogueState.Choices && flow.Choice >= 0) box.Choose(flow.Choice);
        else box.Submit();
    }
}

/// <summary>The steps, in order.</summary>
internal enum Step { Ready, WalkToNpc, Talk, AcceptQuest, WalkToGear, PickUp, Inventory, Fight, WalkBack, TurnIn, TopDownHut, Save, Reload, Done }

internal sealed class FlowState
{
    public Step Step = Step.Ready;
    public double StepStarted = -1;
    public int Failures;
    public readonly List<string> Results = [];
    public readonly Stopwatch Clock = Stopwatch.StartNew();
    public string? Screenshot;
    public bool Interact, OpenedInventory;
    public int Choice = -1;
    public double Hours;
    public string? Note;
    public bool ShotCombat, ShotForest;
}

/// <summary>Steers the player each fixed step for the current step: paths, fights, presses.</summary>
internal sealed class FlowDriveSystem(FlowState flow, ForestGame game) : GameSystem
{
    private readonly List<Vector3> _path = [];
    private Vector3 _goal = new(float.NaN);
    private int _corner;
    private double _repathAt;
    private Vector3 _lastPosition;
    private double _progressAt;

    protected override void OnUpdate()
    {
        var player = game.Player;
        if (!player.IsAlive) return;
        ref var input = ref player.Get<PlayerInput>();
        input.Move = Vector2.Zero;
        var at = player.WorldPosition();
        switch (flow.Step)
        {
            case Step.WalkToNpc:
                Walk(ref input, at, NpcFront());
                break;
            case Step.WalkToGear:
                if (!FightChaser(ref input, at)) Walk(ref input, at, GearPoint());
                break;
            case Step.Fight:
                if (Nearest(at, 200f) is { IsAlive: true } enemy) Fight(ref input, at, enemy);
                break;
            case Step.WalkBack:
                if (!FightChaser(ref input, at)) Walk(ref input, at, NpcFront());
                break;
            case Step.TopDownHut:
                Walk(ref input, at, ForestLayout.HutCenter + new Vector3(0.6f, 0, 0.4f), arrive: 0.5f);
                break;
        }
        if (flow.Interact)
        {
            input.Interact = true;
            flow.Interact = false;
        }
    }

    private Vector3 NpcFront()
    {
        var npc = game.Npc.IsAlive ? game.Npc.WorldPosition() : ForestLayout.NpcSpot;
        return npc + new Vector3(0.6f, 0, 1.6f);
    }

    private Vector3 GearPoint()
    {
        var gear = game.Gear.IsAlive ? game.Gear.WorldPosition() : new Vector3(ForestLayout.GearSpot.X, 0, ForestLayout.GearSpot.Y);
        return gear + new Vector3(-1.2f, 0, 1.2f);
    }

    /// <summary>Follows a navmesh path to <paramref name="goal"/> (re-planned every 2 s, or when stuck), then faces it.</summary>
    private void Walk(ref PlayerInput input, Vector3 at, Vector3 goal, float arrive = 0.8f)
    {
        var mesh = Resources.Get<NavMesh3D>();
        var now = App.Time.FixedElapsed;
        if (Vector3.DistanceSquared(goal, _goal) > 1f || now >= _repathAt)
        {
            _goal = goal;
            _path.Clear();
            if (!mesh.IsReady || mesh.FindPath(at, goal, _path) == NavPathStatus.Failed) _path.Add(goal);
            _corner = _path.Count > 1 ? 1 : 0;
            _repathAt = now + 2.0;
        }
        if (Vector3.DistanceSquared(at, _lastPosition) > 0.25f) (_lastPosition, _progressAt) = (at, now);
        else if (now - _progressAt > 1.5)
        {
            // Stuck on something: hop and re-plan.
            input.Jump = true;
            _repathAt = now;
            _progressAt = now;
        }
        while (_corner < _path.Count - 1 && Flat(_path[_corner] - at).Length() < 0.7f) _corner++;
        var to = Flat((_corner < _path.Count ? _path[_corner] : goal) - at);
        if (Flat(goal - at).Length() < arrive) return;
        input.Move = Vector2.Normalize(new Vector2(to.X, to.Z) + new Vector2(1e-5f, 0));
    }

    /// <summary>Fights an enemy that is chasing the player nearby; true while it does.</summary>
    private bool FightChaser(ref PlayerInput input, Vector3 at)
    {
        var agents = Resources.Get<AIAgents>();
        foreach (var chunk in World.Query<Transform3D, Forest.Enemy>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var enemy = chunk.Entities[i];
                if (enemy.HasTag<Defeated>() || Vector3.Distance(enemy.WorldPosition(), at) > 9f) continue;
                if (!agents.TryGetBlackboard(enemy, out var bb) || bb.Find("mode") is not (var m and >= 0) || bb.GetString(m) != "chase") continue;
                flow.Note = "fighting a chaser";
                Fight(ref input, at, enemy);
                return true;
            }
        return false;
    }

    /// <summary>Closes in and punches.</summary>
    private void Fight(ref PlayerInput input, Vector3 at, Entity enemy)
    {
        var to = Flat(enemy.WorldPosition() - at);
        var distance = to.Length();
        var direction = distance > 1e-3f ? new Vector2(to.X, to.Z) / distance : Vector2.UnitY;
        if (distance > 1.45f)
        {
            input.Move = direction;
            return;
        }
        input.Move = direction * 0.05f; // face it, barely moving
        if (game.Player.Get<Forest.Player>().AttackLeft <= 0f) input.Attack = true;
    }

    private Entity Nearest(Vector3 at, float range)
    {
        var best = default(Entity);
        var bestDistance = range;
        foreach (var chunk in World.Query<Transform3D, Forest.Enemy>().Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                if (chunk.Entities[i].HasTag<Defeated>()) continue;
                var d = Vector3.Distance(chunk.Entities[i].WorldPosition(), at);
                if (d < bestDistance) (best, bestDistance) = (chunk.Entities[i], d);
            }
        return best;
    }

    private static Vector3 Flat(Vector3 v) => v with { Y = 0 };
}

/// <summary>Checks each step's goal, drives the dialogue box, takes screenshots, logs PASS/FAIL and ends the run.</summary>
internal sealed class FlowWatchSystem(FlowState flow, ClientState state, ForestGame game) : GameSystem
{
    private int _enemiesAtSave;
    private Vector3 _playerAtSave;
    private int _shot;
    private double _lastHitTime = -1;
    private long _seenHits;

    protected override void OnUpdate()
    {
        var window = Resources.Get<Window>();
        if (flow.Screenshot is { } shot)
        {
            window.Screenshot(shot);
            App.Log.LogInformation("smoke-flow: saved {Shot}", shot);
            flow.Screenshot = null;
        }
        if (flow.Step == Step.Done)
        {
            if (_finishing) App.RequestExit(); // the frame after the last screenshot
            return;
        }
        var now = App.Time.FixedElapsed;
        if (flow.StepStarted < 0) flow.StepStarted = now;
        // The camera swings in behind the player while it runs, as a player steering it would.
        if (!state.TopDown && state.Camera.IsAlive && state.Camera.Has<CameraRig>() && game.Player.IsAlive
            && game.Player.Get<Forest.Player>().Velocity is var v && v.X * v.X + v.Z * v.Z > 1f)
        {
            ref var rig = ref state.Camera.Get<CameraRig>();
            var behind = MathF.Atan2(v.X, v.Z) * (180f / MathF.PI) + 180f;
            rig.Yaw += CameraRigMath.DeltaAngle(rig.Yaw, behind) * (1f - MathF.Exp(-2.5f * (float)App.Time.RealDelta));
        }
        var elapsed = now - flow.StepStarted;
        var vars = Resources.Get<DialogueRunner>().Variables;
        var finder = Resources.Get<InteractionFinder>();
        var box = Resources.Get<DialogueBox>();
        var feed = Resources.Get<CombatFeed>();
        for (; _seenHits < feed.Count; _seenHits++)
            if (feed.TryGet(_seenHits, out var hit) && hit.Attacker == game.Player) _lastHitTime = App.Time.RealElapsed;

        switch (flow.Step)
        {
            case Step.Ready:
                if (game.Player.IsAlive && Resources.Get<NavMesh3D>().IsReady && game.Npc.IsAlive && elapsed > 1.0)
                    Pass($"world ready: navmesh {Resources.Get<NavMesh3D>().Data!.PolygonCount} polygons, {World.Query<Forest.Enemy>().Count} enemies", "forest-flow-1-start.png");
                else Timeout(elapsed, 60, "world never got ready (player, NPC, navmesh)");
                break;
            case Step.WalkToNpc:
                if (finder.TryFind(game.Player, out var target) && target == game.Npc) Pass($"walked to R-7 ({Where()})");
                else Timeout(elapsed, 40, "never got in reach of R-7");
                break;
            case Step.Talk:
                if (elapsed < 0.1) flow.Interact = true;
                if (game.Talk is { IsActive: true } && box.IsOpen && elapsed > 1.2) Pass("talking to R-7 (dialogue box open)", "forest-flow-2-dialogue.png");
                else Timeout(elapsed, 10, "the conversation didn't start");
                break;
            case Step.AcceptQuest:
                flow.Choice = 0;
                if (game.Talk == null && Quest.Stage(vars) == 1) Pass("accepted the quest (gear_quest = true)");
                else Timeout(elapsed, 30, $"quest stage {Quest.Stage(vars)}, talk {(game.Talk == null ? "over" : game.Talk.State.ToString())}");
                break;
            case Step.WalkToGear:
                if (!flow.ShotForest && game.Player.WorldPosition().Length() > 32f)
                {
                    flow.ShotForest = true;
                    flow.Screenshot = "forest-flow-3-forest.png";
                }
                ShootCombat();
                if (game.Gear.IsAlive && finder.TryFind(game.Player, out var near) && near == game.Gear) Pass($"walked to the golden gear ({Where()})");
                else Timeout(elapsed, 120, $"never got in reach of the gear ({Where()})");
                break;
            case Step.PickUp:
                if (elapsed < 0.1) flow.Interact = true;
                if (Quest.Stage(vars) == 2 && game.Inventory.Contains(Quest.GearItem) && !game.Gear.IsAlive) Pass("picked up the golden gear (in the inventory)");
                else Timeout(elapsed, 5, "the gear wasn't picked up");
                break;
            case Step.Inventory:
                state.InventoryOpen = elapsed < 1.2;
                if (elapsed > 0.6 && !flow.OpenedInventory)
                {
                    flow.OpenedInventory = true;
                    flow.Screenshot = "forest-flow-4-inventory.png";
                }
                if (elapsed > 1.5) Pass("inventory shown (I)");
                break;
            case Step.Fight:
                ShootCombat();
                if (game.Defeats >= 1 && elapsed > 1.5) Pass($"defeated an enemy ({game.Defeats} so far; player health {game.Player.Get<Health>().Current:0})");
                else Timeout(elapsed, 90, $"no enemy defeated ({Where()})");
                break;
            case Step.WalkBack:
                ShootCombat();
                if (finder.TryFind(game.Player, out var npc) && npc == game.Npc) Pass($"walked back to R-7 ({Where()})");
                else Timeout(elapsed, 150, $"never got back to R-7 ({Where()})");
                break;
            case Step.TurnIn:
                flow.Choice = 0;
                if (elapsed < 0.1) flow.Interact = true;
                if (game.Talk == null && elapsed > 0.5 && Quest.Stage(vars) == 3 && game.Inventory.Contains(Quest.RewardItem) && !game.Inventory.Contains(Quest.GearItem))
                    Pass("turned the gear in (gear_returned = true, bolts in the inventory)");
                else Timeout(elapsed, 30, $"quest stage {Quest.Stage(vars)}");
                break;
            case Step.TopDownHut:
                state.TopDown = true;
                var inside = Vector3.Distance(game.Player.WorldPosition() with { Y = 0 }, ForestLayout.HutCenter with { Y = 0 }) < 1.5f;
                var cut = Resources.Get<CameraOccluders>().IsGroupHidden(1);
                if (inside && cut && _shot == 0) _shot = 1;
                if (_shot is > 0 and < 60 && ++_shot == 60) flow.Screenshot = "forest-flow-5-topdown-hut.png";
                if (_shot >= 60 && flow.Screenshot == null)
                {
                    state.TopDown = false;
                    Pass("inside the hut, top-down, roof cut away");
                }
                else Timeout(elapsed, 30, $"inside {inside}, roof cut away {cut}, {Where()}");
                break;
            case Step.Save:
                flow.Hours = Hours();
                _enemiesAtSave = World.Query<Forest.Enemy>().WithoutTag<Defeated>().Count;
                _playerAtSave = game.Player.WorldPosition();
                if (ForestSaves.Save(App, "smoke-flow") && ForestSaves.Exists(App, "smoke-flow")) Pass($"saved (slot smoke-flow, {flow.Hours:0.00} h)");
                else Fail("save failed");
                break;
            case Step.Reload:
                if (elapsed < 0.05 && !ForestSaves.Load(App, "smoke-flow")) Fail("the save didn't load");
                if (elapsed > 1.0)
                {
                    var enemies = World.Query<Forest.Enemy>().Count;
                    var moved = Vector3.Distance(game.Player.WorldPosition(), _playerAtSave);
                    var ok = Quest.Stage(vars) == 3 && enemies == _enemiesAtSave && moved < 0.5f && game.Inventory.Contains(Quest.RewardItem)
                        && Math.Abs(Hours() - flow.Hours) < 0.2 && game.Player.IsAlive;
                    var what = $"quest stage {Quest.Stage(vars)}, {enemies} enemies (saved {_enemiesAtSave}), player {moved:0.00} m from the save, {Hours():0.00} h, items [{string.Join(", ", game.Inventory)}]";
                    if (ok) Pass("reloaded the save: " + what, "forest-flow-6-reloaded.png");
                    else Fail("reloaded state differs: " + what);
                }
                break;
        }
        if (flow.Step == Step.Done) Finish();
    }

    private void ShootCombat()
    {
        if (flow.ShotCombat || _lastHitTime < 0 || App.Time.RealElapsed - _lastHitTime > 0.15) return;
        flow.ShotCombat = true;
        flow.Screenshot = "forest-flow-combat.png";
    }

    private double Hours()
    {
        foreach (var chunk in World.Query<Yeti.Atmosphere.TimeOfDay>().Chunks)
            if (chunk.Length > 0) return chunk.Span1[0].Hours;
        return -1;
    }

    private string Where()
    {
        var p = game.Player.WorldPosition();
        return $"player at ({p.X:0.0}, {p.Y:0.0}, {p.Z:0.0}), health {game.Player.Get<Health>().Current:0}, game time {App.Time.FixedElapsed:0}s";
    }

    private void Pass(string what, string? screenshot = null)
    {
        Report("PASS", what);
        if (screenshot != null) flow.Screenshot = screenshot;
        Next();
    }

    private void Fail(string what)
    {
        flow.Failures++;
        Report("FAIL", what);
        flow.Screenshot = "forest-flow-fail.png";
        // A failed step makes the rest meaningless when they depend on it; stop at the first failure.
        flow.Step = Step.Done;
    }

    private void Timeout(double elapsed, double limit, string what)
    {
        if (elapsed > limit) Fail($"{flow.Step}: {what} (after {limit:0} s)");
    }

    private void Report(string verdict, string what)
    {
        var line = $"smoke-flow {verdict} {(int)flow.Step + 1:00} {flow.Step}: {what}";
        flow.Results.Add(line);
        App.Log.LogInformation("{Line}", line);
        Console.WriteLine(line);
    }

    private void Next()
    {
        flow.Step++;
        flow.StepStarted = App.Time.FixedElapsed;
        flow.Choice = -1;
        flow.Note = null;
        _shot = 0;
    }

    private bool _finishing;

    private void Finish()
    {
        if (_finishing) return;
        _finishing = true;
        var verdict = flow.Failures == 0 ? "PASS" : "FAIL";
        var line = $"smoke-flow {verdict}: {flow.Results.Count(r => r.Contains(" PASS "))} steps passed, {flow.Failures} failed, {flow.Clock.Elapsed.TotalSeconds:0.0} s real time, {App.Time.FixedElapsed:0.0} s game time";
        App.Log.LogInformation("{Line}", line);
        Console.WriteLine(line);
        Environment.ExitCode = flow.Failures == 0 ? 0 : 1;
    }
}
