namespace Yeti;

/// <summary>
/// A human-readable entity name, shown by the editor's hierarchy and saved in scenes. Optional; it has no effect
/// on gameplay. Look entities up by name only at setup time (it is a linear scan), not per frame.
/// </summary>
public struct Name : IComponent
{
    /// <summary>The name.</summary>
    public string? Value;

    /// <summary>Creates a name.</summary>
    public Name(string value) => Value = value;

    /// <inheritdoc />
    public override readonly string ToString() => Value ?? "";
}
