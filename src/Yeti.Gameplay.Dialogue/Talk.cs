using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Dialogue;
using Yeti.Interaction;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Gameplay;

/// <summary>
/// Somebody to talk to: a player who presses interact near it starts its conversation, which is made in the Dialogue panel.
/// </summary>
/// <remarks>
/// <para>In the conversation, the speaker <c>npc</c> (or its <see cref="Name"/>) is this character and <c>player</c> is the one
/// talking to it. A line's <b>Animation</b> is a trigger of its speaker's animation graph.</para>
/// <para>The events <c>give</c> and <c>take</c> move items: <c>give "gold bolt", 3</c> puts three into the player's
/// <see cref="Inventory"/>. Conditions can ask <c>has("gold bolt")</c> and <c>count("gold bolt")</c>.</para>
/// <para>Announces <see cref="TalkStarted"/> and <see cref="TalkEnded"/>. Its scripts also get every
/// <see cref="DialogueEvent"/>.</para>
/// </remarks>
[SceneName("yeti.gameplay.talk")]
public struct Talk : IComponent
{
    /// <summary>Whether it talks.</summary>
    public bool Enabled;

    /// <summary>The conversation.</summary>
    public DataAsset<DialogueAsset> Dialogue;

    /// <summary>Its name, as the box shows it. Empty: the object's name.</summary>
    public string? Name;

    /// <summary>How near a player must come.</summary>
    [Range(0, SoftMax = 10)]
    public float Reach;

    /// <summary>Whether it turns to the player when they talk. 3D only.</summary>
    public bool TurnsToPlayer;

    /// <summary>Whether the player stands still meanwhile.</summary>
    public bool HoldsPlayer;

    /// <summary>Within 3, turning to the player, who stands still.</summary>
    public Talk()
    {
        Enabled = true;
        Reach = 3f;
        TurnsToPlayer = true;
        HoldsPlayer = true;
    }
}

/// <summary>A player began to talk to somebody.</summary>
/// <param name="Subject">Who they talk to.</param>
/// <param name="Other">The player.</param>
public readonly record struct TalkStarted(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>They are done.</summary>
/// <param name="Subject">Who they talked to.</param>
/// <param name="Other">The player.</param>
public readonly record struct TalkEnded(Entity Subject, Entity Other) : IGameplayEvent;

/// <summary>A conversation that began with a <see cref="Talk"/>.</summary>
internal sealed class RunningTalk(Entity npc, Entity player, DialogueSession session)
{
    public readonly Entity Npc = npc, Player = player;
    public readonly DialogueSession Session = session;
    public float Over; // seconds since it ended
}

/// <summary>Starts conversations and turns those who talk to each other.</summary>
internal sealed class TalkSystem(DialogueRunner runner, InteractionFinder finder, GameplayEvents events, PlayerHold hold) : GameSystem
{
    private const float TurnSpeed = 360f;
    private const float HoldAfter = 0.15f; // the press that ended the conversation isn't a jump or a punch

    private readonly List<Entity> _new = [];
    private readonly List<RunningTalk> _running = [];
    private Query<Talk> _fresh = null!;

    protected override void OnAttach() => _fresh = World.Query<Talk>().Without<CharacterSpeed>();

    protected override void OnUpdate()
    {
        foreach (var chunk in _fresh.Chunks)
            foreach (var entity in chunk.Entities) _new.Add(entity);
        foreach (var entity in _new)
        {
            entity.Add(new CharacterSpeed { OnGround = true }); // its animation graph gets the characters' parameters
            if (!entity.Has<Interactable>())
                entity.Add(new Interactable("prompt.talk", entity.Get<Talk>().Reach) { Offset = entity.Has<Transform3D>() ? new Vector3(0, 1f, 0) : default });
        }
        _new.Clear();
        foreach (ref readonly var use in finder.Events)
            if (use.Target.IsAlive && use.Interactor.IsAlive && use.Target.TryGet<Talk>(out var talk)) Begin(use.Target, use.Interactor, talk);
        for (var i = _running.Count - 1; i >= 0; i--)
            if (!Continue(_running[i])) _running.RemoveAt(i);
    }

    private void Begin(Entity npc, Entity player, in Talk talk)
    {
        if (!talk.Enabled || _running.Exists(r => r.Npc == npc || r.Player == player)) return;
        if (!talk.Dialogue.IsValid)
        {
            App.Log.LogWarning("{Name} has nothing to say: choose a dialogue in its Talk component.", NameOf(npc, talk));
            return;
        }
        var name = NameOf(npc, talk);
        var session = runner.Start(talk.Dialogue, participants: new DialogueParticipants().Add("npc", name, npc).Add("player", "player", player), seed: (int)App.Time.FixedTick);
        var running = new RunningTalk(npc, player, session);
        _running.Add(running);
        if (talk.HoldsPlayer) hold.Hold(running, player);
        events.Raise(new TalkStarted(npc, player));
        runner.Present(session);
    }

    private bool Continue(RunningTalk talk)
    {
        if (!talk.Npc.IsAlive || !talk.Player.IsAlive)
        {
            talk.Session.Stop();
            hold.Release(talk);
            return false;
        }
        if (!talk.Session.IsActive)
        {
            if (talk.Over == 0f) events.Raise(new TalkEnded(talk.Npc, talk.Player));
            if ((talk.Over += Delta) < HoldAfter) return true;
            hold.Release(talk);
            return false;
        }
        var way = talk.Player.WorldPosition() - talk.Npc.WorldPosition();
        if (!talk.Npc.TryGet<Talk>(out var setting) || !setting.TurnsToPlayer) return true;
        Facing.Turn(talk.Npc, way, TurnSpeed * Delta);
        if (setting.HoldsPlayer) Facing.Turn(talk.Player, -way, TurnSpeed * Delta);
        return true;
    }

    private static string NameOf(Entity npc, in Talk talk) =>
        !string.IsNullOrWhiteSpace(talk.Name) ? talk.Name : npc.TryGet<Name>(out var name) && !string.IsNullOrWhiteSpace(name.Value) ? name.Value : "npc";
}

/// <summary>Does what conversations say: animations, and giving and taking items. Conversations advance once a frame, so it runs then.</summary>
internal sealed class TalkEventsSystem(DialogueRunner runner, GameplayEvents events) : GameSystem
{
    private DialogueEventCursor _cursor;
    private bool _ran;

    protected override void OnUpdate()
    {
        // The editor's Stop puts the world back as it was: conversations begin anew, too.
        var runs = !Resources.TryGet<ScriptRunner>(out var scripts) || scripts.Running;
        if (_ran && !runs)
        {
            runner.StopAll();
            runner.Variables.Clear();
        }
        _ran = runs;
        foreach (ref readonly var e in runner.ReadEvents(ref _cursor))
        {
            if (e.Kind == DialogueEventKind.LineShown)
            {
                ref readonly var line = ref e.Session.Line;
                if (!string.IsNullOrEmpty(line.Animation) && line.Entity.IsAlive && CharacterAnimation.Find(line.Entity) is { IsAlive: true } model)
                    model.Get<AnimationParameters>().SetTrigger(line.Animation);
            }
            else if (e.Kind == DialogueEventKind.Event && e.Name is "give" or "take") Move(e);
        }
    }

    /// <summary><c>give "coin", 3</c> or <c>take "coin"</c>.</summary>
    private void Move(in DialogueEvent e)
    {
        var item = e.Parameters.Length > 0 ? e.Parameters[0].AsString : null;
        var count = e.Parameters.Length > 1 ? e.Parameters[1].AsInt : 1;
        var player = GameTalk.PlayerIn(e.Session, World);
        if (string.IsNullOrEmpty(item) || count <= 0)
        {
            App.Log.LogWarning("The dialogue event \"{Event}\" needs an item's name in quotes, and perhaps how many: {Event} \"coin\", 3", e.Name, e.Name);
            return;
        }
        if (!player.IsAlive || !player.Has<Inventory>())
        {
            App.Log.LogWarning("The dialogue event \"{Event}\" needs a player with an Inventory.", e.Name);
            return;
        }
        if (e.Name == "take") player.Get<Inventory>().Remove(item, count);
        else
        {
            var npc = e.Session.Participants.TryFind("npc", out var found) ? found.Entity : default;
            events.Raise(new PickedUp(player, npc, item, count, player.Get<Inventory>().Add(item, count)));
        }
    }
}

/// <summary>What expressions can ask about the game.</summary>
internal static class GameTalk
{
    /// <summary>The player a conversation is with, else the first one there is.</summary>
    public static Entity PlayerIn(DialogueSession? session, World world)
    {
        if (session != null && session.Participants.TryFind("player", out var talking) && talking.Entity.IsAlive) return talking.Entity;
        return PlayerControl.First(world);
    }

    public static int Count(ReadOnlySpan<DialogueValue> args, DialogueSession? session, World world)
    {
        if (args[0].AsString is not { } item) throw new ArgumentException("takes an item's name in quotes.");
        return PlayerIn(session, world) is { IsAlive: true } player && player.TryGet<Inventory>(out var bag) ? bag.Count(item) : 0;
    }
}

/// <summary>
/// The dialogue part of <see cref="GameplayPlugin"/>: <see cref="Talk"/>, and the variables of conversations as
/// <see cref="GameConditions"/> and in <see cref="GameSaves"/>. Add it after <see cref="GameplayPlugin"/> and
/// <see cref="DialoguePlugin"/>. Headless.
/// </summary>
public sealed class GameplayDialoguePlugin : IPlugin
{
    /// <inheritdoc />
    public void Build(App app)
    {
        var events = app.Resources.Require<GameplayEvents>(nameof(GameplayDialoguePlugin), "Add GameplayPlugin before it.");
        var runner = app.Resources.Require<DialogueRunner>(nameof(GameplayDialoguePlugin), "Add DialoguePlugin before it.");
        var world = app.World;
        if (!runner.Functions.Contains("has")) runner.Functions.Register("has", (args, session) => GameTalk.Count(args, session, world) > 0, 1, 1);
        if (!runner.Functions.Contains("count")) runner.Functions.Register("count", (args, session) => GameTalk.Count(args, session, world), 1, 1);
        app.Resources.Get<GameConditions>().Test ??= runner.Holds;
        if (app.Resources.TryGet<GameSaves>(out var saves))
            saves.AddPart("variables", runner.Variables.Capture, data =>
            {
                runner.StopAll();
                if (data != null) runner.Variables.Restore(data);
                else runner.Variables.Clear();
            });
        app.AddSystem(Phase.FixedUpdate, new TalkSystem(runner, app.Resources.Get<InteractionFinder>(), events, app.Resources.Get<PlayerHold>()), GameplayOrder.Use + 5);
        app.AddSystem(Phase.Update, new TalkEventsSystem(runner, events), SystemOrder.Late);
    }
}
