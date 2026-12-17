using Yeti;
using Yeti.Assets;
using Yeti.Scripting;
using Yeti.Transforms;

namespace YetiGame;

/// <summary>
/// An example script: bobs the entity up and down. In the editor, select an entity with a transform, then Add Script
/// &gt; Bob; its public fields show in the inspector and are saved with the scene.
/// </summary>
public sealed class Bob : Script
{
    /// <summary>How far up and down it moves, in world units.</summary>
    public float Height = 0.25f;

    /// <summary>Bobs per second.</summary>
    public float Speed = 0.5f;

    private float _baseY, _time;

    /// <inheritdoc />
    public override void OnStart() => _baseY = Entity.TryGet<Transform3D>(out var t) ? t.Position.Y : 0f;

    /// <inheritdoc />
    public override void OnFixedUpdate()
    {
        if (!Entity.TryGet<Transform3D>(out var t)) return;
        _time += Delta;
        t.Position.Y = _baseY + Height * MathF.Sin(_time * Speed * MathF.Tau);
        Entity.Set(t);
    }
}

/// <summary>
/// An example data asset type: shared settings in their own <c>.data.json</c> file. In the editor's Assets panel,
/// Create Data Asset... &gt; GameSettings makes one; select it to edit it in the inspector. Reference it from a
/// component with a <c>DataAsset&lt;GameSettings&gt;</c> field.
/// </summary>
[DataAsset]
public sealed class GameSettings
{
    /// <summary>A multiplier for every <see cref="Spin"/>'s speed.</summary>
    public float SpinScale = 1f;

    /// <summary>A display name, e.g. for a title screen.</summary>
    public string Title = "YetiGame";
}
