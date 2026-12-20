namespace Yeti.Assets;

/// <summary>
/// A data asset class (or any shared data object) that caches derived state or counts revisions, so in-place changes
/// to its fields must be announced. Code that changes the fields calls <see cref="MarkChanged"/>; the editor's
/// Inspector does after each edit it makes to a data asset, so for example a <see cref="Tilemaps.TileSet"/> edited there
/// bumps its revision and tile collision rebuilds at once.
/// </summary>
/// <remarks>Optional: a data asset without it is simply edited in place, and readers see the new values next time they look.</remarks>
public interface IChangeTracked
{
    /// <summary>Records that fields were changed in place: drop caches, bump a revision.</summary>
    void MarkChanged();
}
