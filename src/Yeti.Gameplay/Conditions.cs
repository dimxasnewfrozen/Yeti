using Microsoft.Extensions.Logging;
using Yeti.Interaction;
using Yeti.Scenes;

namespace Yeti.Gameplay;

/// <summary>
/// Answers the conditions that objects and screens ask, such as <c>quest == 1</c>. A resource. The Dialogue package answers them
/// with the variables of its conversations, and with <c>has("item")</c> and <c>count("item")</c>; put your own test here to use
/// something else.
/// </summary>
public sealed class GameConditions(ILogger? log = null)
{
    private bool _warned;

    /// <summary>Whether a condition holds now. Null: nothing answers, and only empty conditions hold.</summary>
    public Func<string, bool>? Test { get; set; }

    /// <summary>Whether <paramref name="condition"/> holds. An empty one always does.</summary>
    public bool Hold(string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition)) return true;
        if (Test is { } test) return test(condition);
        if (!_warned) log?.LogWarning("Nothing answers the condition \"{Condition}\". Add the Dialogue package, or set GameConditions.Test.", condition);
        _warned = true;
        return false;
    }
}

/// <summary>
/// Lets an object be used only while something is true: a gear that can't be taken before somebody asked for it, a lever that
/// works once the power is on.
/// </summary>
/// <remarks>It turns <b>Enabled</b> of the object's <see cref="Pickup"/>, <see cref="Door"/> and <see cref="Interactable"/> on and off.</remarks>
[SceneName("yeti.gameplay.usable-when")]
public struct UsableWhen : IComponent
{
    /// <summary>The condition, as in a conversation: <c>quest == 1</c>, <c>has("red key")</c>, <c>quest == 1 and not has("golden gear")</c>.</summary>
    public string? Condition;
}

/// <summary>Runs <see cref="UsableWhen"/>.</summary>
internal sealed class UsableWhenSystem(GameConditions conditions) : QuerySystem<UsableWhen>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var entity = chunk.Entities[i];
                var usable = conditions.Hold(chunk.Span1[i].Condition);
                if (entity.Has<Pickup>()) entity.Get<Pickup>().Enabled = usable;
                if (entity.Has<Door>()) entity.Get<Door>().Enabled = usable;
                if (entity.Has<Interactable>()) entity.Get<Interactable>().Enabled = usable && !entity.Has<PickupState>();
            }
    }
}
