using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Yeti.Scenes;

/// <summary>
/// The <see cref="SceneSettings"/> in effect this frame. A resource added by <see cref="ScenesPlugin"/> and updated in
/// <see cref="Phase.First"/>, right after <see cref="SceneManager"/> switches scenes, so every later system sees the
/// settings of the scene that is now active.
/// </summary>
/// <remarks>
/// <para>
/// <b>Which entity.</b> When <see cref="SceneManager.Active"/> is set, it is the <see cref="SceneSettings"/> entity that
/// belongs to that instance (its root carries the instance's <see cref="SceneMember"/>); if the active scene has none,
/// <see cref="HasValue"/> is false. With no active managed scene (a world built in code, or an editor session), it is
/// the only <see cref="SceneSettings"/> entity in the world; if there are several, the one with the lowest id is used
/// and a warning is logged once.
/// </para>
/// <para>
/// <b>Applying.</b> <see cref="Version"/> changes only when <see cref="HasValue"/> or the values change (compared field by
/// field, so edits made in place, e.g. by the editor, are picked up live). Consumers remember the last version they
/// applied and do work only when it differs. Physics plugins apply the gravity; the client applies the clear color,
/// ambient light and fog and treats <see cref="SceneSettings.DefaultCamera"/> as the main camera. When a value goes
/// back to <c>null</c>, or the active scene has no settings, each consumer restores what it had before.
/// </para>
/// </remarks>
public sealed class ActiveSceneSettings
{
    private readonly SceneManager _manager;
    private readonly Query<SceneSettings> _query;
    private readonly ILogger _log;
    private bool _warnedSeveral;

    internal ActiveSceneSettings(World world, SceneManager manager, ILogger? log)
    {
        _manager = manager;
        _query = world.Query<SceneSettings>();
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>Whether a <see cref="SceneSettings"/> is in effect.</summary>
    public bool HasValue { get; private set; }

    /// <summary>The settings in effect; <c>default</c> (everything unset) when <see cref="HasValue"/> is false.</summary>
    public SceneSettings Value => _value;

    private SceneSettings _value;

    /// <summary>The entity the settings were read from, or the null entity.</summary>
    public Entity Source { get; private set; }

    /// <summary>
    /// Starts at 0 (no settings) and increases whenever <see cref="HasValue"/> or <see cref="Value"/> changes. Compare it
    /// with the last version you applied.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>Finds the effective settings and bumps <see cref="Version"/> if they changed. Run in First.</summary>
    internal void Update()
    {
        var found = Find(_query, out var best, out var bestValue, out var several);

        if (several && !_manager.Active.IsValid && !_warnedSeveral)
        {
            _warnedSeveral = true;
            _log.LogWarning("Several entities have SceneSettings and no scene is active; using the one with the lowest id ({Id})", best.Id);
        }

        Source = best;
        if (found == HasValue && (!found || Same(in bestValue, in _value))) return;
        HasValue = found;
        _value = bestValue;
        Version++;
    }

    /// <summary>
    /// The one <typeparamref name="T"/> in effect among scene-wide components, by the rule in the remarks (also the
    /// client's <c>SceneLook</c>): the active scene's, else the lowest id. False if there is none.
    /// </summary>
    internal bool Find<T>(Query<T> query, out Entity best, out T value, out bool several) where T : struct, IComponent
    {
        var active = _manager.Active;
        var found = false;
        several = false;
        best = default;
        value = default;
        foreach (var chunk in query.Chunks)
        {
            var span = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < span.Length; i++)
            {
                var entity = entities[i];
                if (active.IsValid && InstanceOf(entity) != active.Id) continue;
                if (found)
                {
                    several = true;
                    if (entity.Id > best.Id) continue;
                }
                best = entity;
                value = span[i];
                found = true;
            }
        }
        return found;
    }

    /// <summary>The <see cref="SceneMember.Instance"/> of the entity's root, or 0.</summary>
    private static int InstanceOf(Entity entity)
    {
        var root = entity;
        for (var parent = entity.Parent; parent.IsAlive; parent = parent.Parent) root = parent;
        return root.TryGet<SceneMember>(out var member) ? member.Instance : 0;
    }

    private static bool Same(in SceneSettings a, in SceneSettings b) =>
        a.Gravity2D == b.Gravity2D
        && a.Gravity3D == b.Gravity3D
        && a.ClearColor == b.ClearColor
        && a.AmbientColor == b.AmbientColor
        && Nullable.Equals(a.AmbientIntensity, b.AmbientIntensity)
        && a.FogColor == b.FogColor
        && Nullable.Equals(a.FogStart, b.FogStart)
        && Nullable.Equals(a.FogEnd, b.FogEnd)
        && Nullable.Equals(a.ShadowDistance, b.ShadowDistance)
        && Nullable.Equals(a.ShadowStrength, b.ShadowStrength)
        && a.DefaultCamera == b.DefaultCamera;
}
