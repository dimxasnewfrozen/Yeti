namespace Yeti.Gameplay;

/// <summary>
/// Makes players stand still while something else has their attention: a conversation, a menu, a cutscene. A resource added by
/// <see cref="GameplayPlugin"/>.
/// </summary>
/// <remarks>
/// Whoever holds them names itself, so two reasons at once don't undo each other: each lets go of its own. It leaves
/// <see cref="PlayerControl.Enabled"/> alone, which is yours. While all players are held, the follow camera doesn't turn, gives the
/// mouse back, and HUDs hide.
/// </remarks>
/// <example><code>
/// hold.Hold(this);          // everybody
/// hold.Hold(this, player);  // just one
/// hold.Release(this);
/// </code></example>
public sealed class PlayerHold
{
    private readonly List<(object Reason, Entity Who)> _holds = [];

    /// <summary>Holds every player, or only <paramref name="who"/>, until <paramref name="reason"/> lets go.</summary>
    /// <param name="reason">Who asks: any object of yours. Holding again with it moves its hold.</param>
    /// <param name="who">The player, or a null entity for all of them.</param>
    public void Hold(object reason, Entity who = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        for (var i = 0; i < _holds.Count; i++)
            if (ReferenceEquals(_holds[i].Reason, reason))
            {
                _holds[i] = (reason, who);
                return;
            }
        _holds.Add((reason, who));
    }

    /// <summary>Lets go of what <paramref name="reason"/> holds.</summary>
    public void Release(object reason)
    {
        for (var i = _holds.Count - 1; i >= 0; i--)
            if (ReferenceEquals(_holds[i].Reason, reason)) _holds.RemoveAt(i);
    }

    /// <summary>Whether every player is held: a menu is open, say.</summary>
    public bool HoldsAll
    {
        get
        {
            foreach (var (_, who) in _holds)
                if (who == default) return true;
            return false;
        }
    }

    /// <summary>Whether <paramref name="player"/> is held, alone or with everybody.</summary>
    public bool Holds(Entity player)
    {
        foreach (var (_, who) in _holds)
            if (who == default || who == player) return true;
        return false;
    }
}
