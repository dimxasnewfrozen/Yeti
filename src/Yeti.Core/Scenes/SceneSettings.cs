using System.Numerics;

namespace Yeti.Scenes;

/// <summary>
/// Scene-level settings, stored on one entity in a scene (usually its root) and saved with it. When a scene becomes
/// active (<see cref="SceneManager.Active"/>, or the only scene in an editor session), the engine applies the values
/// that are set: physics plugins use the gravity, the client uses the clear color, ambient light and fog. Unset
/// (<c>null</c>) values leave the engine's current settings alone.
/// </summary>
/// <remarks>
/// If several entities carry it, the one in the active Single scene wins; additive scenes don't override it. Plain data
/// only (D-012): lighting values are colors and numbers, not client types.
/// </remarks>
public struct SceneSettings : IComponent
{
    /// <summary>2D gravity in px/s², y-down (Yeti.Physics2D).</summary>
    public Vector2? Gravity2D;

    /// <summary>3D gravity in m/s², y-up (Yeti.Physics3D).</summary>
    public Vector3? Gravity3D;

    /// <summary>Background clear color for cameras that don't set their own.</summary>
    public Color? ClearColor;

    /// <summary>3D ambient light color.</summary>
    public Color? AmbientColor;

    /// <summary>3D ambient light intensity.</summary>
    public float? AmbientIntensity;

    /// <summary>Distance fog color; fog is on when <see cref="FogEnd"/> is set and greater than <see cref="FogStart"/>.</summary>
    public Color? FogColor;

    /// <summary>Distance where fog begins.</summary>
    public float? FogStart;

    /// <summary>Distance where surfaces are fully fogged.</summary>
    public float? FogEnd;

    /// <summary>The camera entity to treat as main while this scene is active (lowest order is used otherwise).</summary>
    public Entity DefaultCamera;
}
