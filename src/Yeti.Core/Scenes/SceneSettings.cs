using System.Numerics;

namespace Yeti.Scenes;

/// <summary>
/// Scene-level settings, stored on one entity in a scene (usually its root) and saved with it. While its scene is the
/// active one, the engine applies the values that are set: physics plugins use the gravity, the client uses the clear
/// color, ambient light, fog, shadow distance and strength, and default camera. Unset (<c>null</c>) values leave the engine's own settings alone.
/// </summary>
/// <remarks>
/// <para>
/// <b>Which entity.</b> The settings in effect are published each frame as the <see cref="ActiveSceneSettings"/>
/// resource: the entity in the <see cref="SceneManager.Active"/> (Single) scene wins and additive scenes don't override
/// it. With no active managed scene (a world built in code, an editor session), the only entity carrying it is used,
/// or the lowest id if there are several.
/// </para>
/// <para>
/// <b>Applying and restoring.</b> Values are applied when they change, including edits made in place. When a field goes
/// back to <c>null</c>, or the active scene has no settings, the engine restores what it had before: the physics
/// plugin's configured gravity, the <c>WindowConfig</c> clear color, and the <c>Lighting</c> values that were set before
/// the scene overrode them.
/// </para>
/// <para>Plain data only: lighting values are colors and numbers, not client types.</para>
/// </remarks>
public struct SceneSettings : IComponent
{
    /// <summary>2D gravity in px/s², y-down (Yeti.Physics2D).</summary>
    [Unit("px/s²")]
    public Vector2? Gravity2D;

    /// <summary>3D gravity in m/s², y-up (Yeti.Physics3D).</summary>
    [Unit("m/s²")]
    public Vector3? Gravity3D;

    /// <summary>
    /// Background clear color, behind cameras that don't set their own <c>ClearColor</c>. Replaces the
    /// <c>WindowConfig.ClearColor</c> while set.
    /// </summary>
    public Color? ClearColor;

    /// <summary>3D ambient light color (<c>Lighting.Ambient</c>); the intensity is kept unless <see cref="AmbientIntensity"/> is set.</summary>
    public Color? AmbientColor;

    /// <summary>3D ambient light intensity (<c>Lighting.Ambient</c>); the color is kept unless <see cref="AmbientColor"/> is set.</summary>
    [Range(0), Step(0.01)]
    public float? AmbientIntensity;

    /// <summary>
    /// Distance fog color (<c>Lighting.Fog</c>). Setting any fog field overrides the fog: it is on when the end
    /// (<see cref="FogEnd"/>, else the previous fog's) is greater than the start (<see cref="FogStart"/>, else the
    /// previous fog's, else 0), and off otherwise. Unset fields take the previous fog's values; the color falls back to
    /// <see cref="ClearColor"/>, then the window's clear color.
    /// </summary>
    public Color? FogColor;

    /// <summary>Distance where fog begins.</summary>
    [Unit(FieldUnit.Meters)]
    public float? FogStart;

    /// <summary>Distance where surfaces are fully fogged.</summary>
    [Unit(FieldUnit.Meters)]
    public float? FogEnd;

    /// <summary>How far from the camera directional shadows reach, in meters (<c>Lighting.Shadows.Distance</c>).</summary>
    [Range(0), Unit(FieldUnit.Meters), Step(1)]
    public float? ShadowDistance;

    /// <summary>How dark directional shadows are, 0..1 (<c>Lighting.Shadows.Strength</c>).</summary>
    [Range(0, 1)]
    public float? ShadowStrength;

    /// <summary>
    /// The camera entity to treat as main while this scene is active: the client's <c>Cameras</c> conversions use it (a
    /// <c>Camera2D</c> for the 2D ones, a <c>Camera3D</c> for the 3D ones), and it is the audio listener when no entity
    /// is tagged <c>AudioListener</c>. Ignored while it isn't alive or has no camera of the needed kind; the camera with
    /// the lowest order is used then. Render order is unchanged.
    /// </summary>
    public Entity DefaultCamera;
}
