using System.Numerics;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Atmosphere;

/// <summary>A key of a <see cref="DayCycleGradient"/>: a colour at an hour of the day.</summary>
public struct ColorKey : IHourKey
{
    /// <summary>The hour, 0..24.</summary>
    [Range(0, 24)]
    public float Hour;

    /// <summary>The colour at that hour.</summary>
    public Color Color;

    /// <summary>Creates a key.</summary>
    public ColorKey(float hour, Color color)
    {
        Hour = hour;
        Color = color;
    }

    readonly float IHourKey.Hour => Hour;
}

/// <summary>A key of a <see cref="DayCycleCurve"/>: a value at an hour of the day.</summary>
public struct FloatKey : IHourKey
{
    /// <summary>The hour, 0..24.</summary>
    [Range(0, 24)]
    public float Hour;

    /// <summary>The value at that hour.</summary>
    public float Value;

    /// <summary>Creates a key.</summary>
    public FloatKey(float hour, float value)
    {
        Hour = hour;
        Value = value;
    }

    readonly float IHourKey.Hour => Hour;
}

/// <summary>A curve key placed at an hour of the day (<see cref="ColorKey"/>, <see cref="FloatKey"/>).</summary>
public interface IHourKey
{
    /// <summary>The hour, 0..24.</summary>
    float Hour { get; }
}

/// <summary>
/// Colours over a 24-hour day, linearly interpolated between keys and wrapping around midnight (the last key blends
/// into the first). Plain data, saved in data assets.
/// </summary>
public struct DayCycleGradient
{
    /// <summary>The keys, in any order. None gives <see cref="Color.White"/>; one gives that colour all day.</summary>
    public ColorKey[]? Keys;

    /// <summary>Creates a gradient from keys.</summary>
    public DayCycleGradient(params ColorKey[] keys) => Keys = keys;

    /// <summary>The colour at <paramref name="hour"/> (any value; wrapped into 0..24).</summary>
    public readonly Color Evaluate(float hour)
    {
        if (Keys == null || Keys.Length == 0) return Color.White;
        DayCurve.Bracket<ColorKey>(Keys, hour, out var a, out var b, out var t);
        return Color.Lerp(Keys[a].Color, Keys[b].Color, t);
    }
}

/// <summary>
/// A number over a 24-hour day, linearly interpolated between keys and wrapping around midnight. Plain data, saved in
/// data assets.
/// </summary>
public struct DayCycleCurve
{
    /// <summary>The keys, in any order. None gives 0; one gives that value all day.</summary>
    public FloatKey[]? Keys;

    /// <summary>Creates a curve from keys.</summary>
    public DayCycleCurve(params FloatKey[] keys) => Keys = keys;

    /// <summary>The value at <paramref name="hour"/> (any value; wrapped into 0..24).</summary>
    public readonly float Evaluate(float hour)
    {
        if (Keys == null || Keys.Length == 0) return 0f;
        DayCurve.Bracket<FloatKey>(Keys, hour, out var a, out var b, out var t);
        return Keys[a].Value + (Keys[b].Value - Keys[a].Value) * t;
    }
}

/// <summary>Shared key lookup for <see cref="DayCycleGradient"/> and <see cref="DayCycleCurve"/>.</summary>
internal static class DayCurve
{
    /// <summary>Wraps any hour into [0, 24).</summary>
    public static float Wrap(float hour)
    {
        if (!float.IsFinite(hour)) return 0f;
        var h = hour % 24f;
        if (h < 0) h += 24f;
        return h >= 24f ? 0f : h;
    }

    /// <summary>
    /// The keys before (<paramref name="a"/>) and after (<paramref name="b"/>) <paramref name="hour"/> on the cyclic day,
    /// and how far between them it is. Keys needn't be sorted. Allocates nothing.
    /// </summary>
    public static void Bracket<T>(ReadOnlySpan<T> keys, float hour, out int a, out int b, out float t) where T : struct, IHourKey
    {
        var h = Wrap(hour);
        a = b = 0;
        t = 0f;
        if (keys.Length <= 1) return;
        // a: the latest key at or before h (else the day's last key, yesterday); b: the earliest key after h (else the first, tomorrow).
        float bestBefore = float.NegativeInfinity, bestAfter = float.PositiveInfinity, latestHour = float.NegativeInfinity, earliestHour = float.PositiveInfinity;
        int before = -1, after = -1, latest = 0, earliest = 0;
        for (var i = 0; i < keys.Length; i++)
        {
            var k = Wrap(keys[i].Hour);
            if (k <= h && k > bestBefore) (bestBefore, before) = (k, i);
            if (k > h && k < bestAfter) (bestAfter, after) = (k, i);
            if (k > latestHour) (latestHour, latest) = (k, i);
            if (k < earliestHour) (earliestHour, earliest) = (k, i);
        }
        if (before < 0) (before, bestBefore) = (latest, latestHour - 24f);
        if (after < 0) (after, bestAfter) = (earliest, earliestHour + 24f);
        a = before;
        b = after;
        var span = bestAfter - bestBefore;
        t = span > 1e-6f ? Math.Clamp((h - bestBefore) / span, 0f, 1f) : 0f;
    }
}

/// <summary>
/// How a day looks: where the sun goes and the colours of the sun, sky, ambient light and fog at each hour. A data asset
/// (<c>.data.json</c>) that <see cref="TimeOfDay"/> refers to; <see cref="DayCycle.Evaluate"/> turns an hour into a
/// <see cref="DaylightState"/>, which the client applies to the sun light, <c>Lighting</c> and <c>Sky</c>.
/// </summary>
/// <remarks>
/// <para><b>The sun's path.</b> The sun rises at <see cref="SunriseHour"/> on the horizon towards
/// <see cref="SunriseAzimuth"/>, peaks at <see cref="NoonElevation"/> halfway to <see cref="SunsetHour"/>, sets
/// opposite where it rose, and goes under the ground at night the same way. That is enough for games; it isn't an
/// astronomical model (no latitude, season or moon).</para>
/// <para><see cref="CreateDefault"/> is a reasonable temperate day to start from.</para>
/// </remarks>
[DataAsset, SceneName("yeti.day-cycle")]
public sealed class DayCycleProfile
{
    /// <summary>The hour the sun crosses the horizon going up. Defaults to 6.</summary>
    [Range(0, 24)]
    public float SunriseHour = 6f;

    /// <summary>The hour the sun crosses the horizon going down. Defaults to 18.</summary>
    [Range(0, 24)]
    public float SunsetHour = 18f;

    /// <summary>The compass direction of sunrise, in degrees around +Y from +X towards -Z (0: the sun rises at +X). Defaults to 0.</summary>
    [Unit(FieldUnit.Degrees)]
    public float SunriseAzimuth;

    /// <summary>The sun's highest elevation above the horizon, in degrees (90: straight overhead). Defaults to 60.</summary>
    [Range(0, 90), Unit(FieldUnit.Degrees)]
    public float NoonElevation = 60f;

    /// <summary>The sun light's colour over the day.</summary>
    public DayCycleGradient SunColor;

    /// <summary>The sun light's intensity over the day (0 at night turns it off). It also fades out near the horizon (<see cref="DayCycle.HorizonFade"/>).</summary>
    public DayCycleCurve SunIntensity;

    /// <summary>The sky's colour straight up, over the day.</summary>
    public DayCycleGradient SkyZenith;

    /// <summary>The sky's colour at the horizon, over the day. Also the fog colour, so distant ground melts into the sky.</summary>
    public DayCycleGradient SkyHorizon;

    /// <summary>The colour below the horizon (the ground seen from above it), over the day.</summary>
    public DayCycleGradient SkyGround;

    /// <summary>The ambient light from above (hemispheric ambient: the sky's contribution), over the day.</summary>
    public DayCycleGradient AmbientSky;

    /// <summary>The ambient light from below (bounced off the ground), over the day.</summary>
    public DayCycleGradient AmbientGround;

    /// <summary>The ambient intensity over the day.</summary>
    public DayCycleCurve AmbientIntensity;

    /// <summary>Whether the fog colour follows <see cref="SkyHorizon"/>. Defaults to true.</summary>
    public bool FogFromHorizon = true;

    /// <summary>A temperate day: dark blue night, orange sunrise and sunset, bright noon.</summary>
    public static DayCycleProfile CreateDefault() => new()
    {
        SunColor = new DayCycleGradient(new(5f, new Color(255, 120, 60)), new(7f, new Color(255, 200, 150)),
            new(12f, new Color(255, 246, 230)), new(17f, new Color(255, 200, 150)), new(19f, new Color(255, 110, 60))),
        SunIntensity = new DayCycleCurve(new(5.5f, 0f), new(7f, 0.7f), new(12f, 1.05f), new(17f, 0.7f), new(18.5f, 0f)),
        SkyZenith = new DayCycleGradient(new(0f, new Color(8, 12, 28)), new(5f, new Color(20, 30, 60)), new(7f, new Color(90, 140, 200)),
            new(12f, new Color(70, 130, 220)), new(17f, new Color(90, 130, 200)), new(19f, new Color(40, 40, 80)), new(21f, new Color(10, 14, 32))),
        SkyHorizon = new DayCycleGradient(new(0f, new Color(16, 22, 40)), new(5f, new Color(60, 50, 70)), new(6f, new Color(250, 150, 90)),
            new(8f, new Color(200, 215, 230)), new(12f, new Color(185, 210, 235)), new(17f, new Color(210, 200, 190)),
            new(18f, new Color(250, 130, 70)), new(19.5f, new Color(60, 40, 70)), new(21f, new Color(18, 24, 44))),
        SkyGround = new DayCycleGradient(new(0f, new Color(10, 10, 14)), new(7f, new Color(70, 66, 60)), new(12f, new Color(96, 92, 84)),
            new(18f, new Color(70, 60, 54)), new(20f, new Color(12, 12, 16))),
        AmbientSky = new DayCycleGradient(new(0f, new Color(40, 50, 90)), new(6f, new Color(200, 160, 150)), new(9f, new Color(190, 210, 240)),
            new(16f, new Color(190, 210, 240)), new(18f, new Color(220, 150, 130)), new(20f, new Color(40, 50, 90))),
        AmbientGround = new DayCycleGradient(new(0f, new Color(20, 20, 30)), new(8f, new Color(110, 100, 90)), new(17f, new Color(110, 100, 90)),
            new(20f, new Color(20, 20, 30))),
        AmbientIntensity = new DayCycleCurve(new(0f, 0.18f), new(6f, 0.3f), new(12f, 0.45f), new(18f, 0.3f), new(21f, 0.18f)),
    };
}

/// <summary>Everything a <see cref="DayCycleProfile"/> gives at one hour (<see cref="DayCycle.Evaluate"/>).</summary>
public struct DaylightState
{
    /// <summary>The direction the sunlight travels (from the sun to the ground), normalized. A <c>DirectionalLight</c> shines down its local -Z, so point that axis here.</summary>
    public Vector3 SunDirection;

    /// <summary>The sun's elevation above the horizon in degrees: negative at night.</summary>
    public float SunElevation;

    /// <summary>The sun light's colour.</summary>
    public Color SunColor;

    /// <summary>The sun light's intensity.</summary>
    public float SunIntensity;

    /// <summary>The sky colour straight up.</summary>
    public Color SkyZenith;

    /// <summary>The sky colour at the horizon.</summary>
    public Color SkyHorizon;

    /// <summary>The colour below the horizon.</summary>
    public Color SkyGround;

    /// <summary>The ambient light from above.</summary>
    public Color AmbientSky;

    /// <summary>The ambient light from below.</summary>
    public Color AmbientGround;

    /// <summary>The multiplier on the ambient light (<see cref="AmbientSky"/> and <see cref="AmbientGround"/>).</summary>
    public float AmbientIntensity;

    /// <summary>The fog colour (the horizon colour when the profile's <see cref="DayCycleProfile.FogFromHorizon"/>).</summary>
    public Color? FogColor;
}

/// <summary>
/// The current time of day, on an entity in the scene (one per world; the first one found is used). Holds one value,
/// <see cref="Hours"/>; the client maps it through <see cref="Profile"/> to the sun light, the ambient light, the fog and
/// every <c>Sky</c>. Headless plain data, so servers can own and replicate it and gameplay can read it.
/// </summary>
/// <remarks>
/// <b>The day cycle is the game's.</b> Nothing in the engine advances <see cref="Hours"/>: a game sets it from its own
/// clock, at its own speed, and pauses, skips or fixes it as it likes. The engine only shows what the value means.
/// </remarks>
public struct TimeOfDay : IComponent
{
    /// <summary>The hour of the day, 0..24 (values outside wrap; 13.5 is half past one in the afternoon).</summary>
    [Range(0, 24)]
    public float Hours;

    /// <summary>How the day looks. An invalid handle uses <see cref="DayCycleProfile.CreateDefault"/>.</summary>
    public DataAsset<DayCycleProfile> Profile;

    /// <summary>The directional light to drive (its rotation, colour and intensity). Not alive: the first <c>DirectionalLight</c> found.</summary>
    public Entity Sun;

    /// <summary>Creates a time of day at <paramref name="hours"/> with the default profile.</summary>
    public TimeOfDay(float hours) => Hours = hours;
}

/// <summary>Pure time-of-day maths: where the sun is and what a <see cref="DayCycleProfile"/> gives at an hour.</summary>
public static class DayCycle
{
    /// <summary>
    /// The sun's angle along its daily circle, in degrees: 0 at sunrise, 90 at noon (halfway to sunset), 180 at sunset,
    /// 270 at midnight (halfway through the night). Day and night may differ in length.
    /// </summary>
    public static float SunAngle(float hour, float sunrise, float sunset)
    {
        var h = DayCurve.Wrap(hour);
        var rise = DayCurve.Wrap(sunrise);
        var day = DayCurve.Wrap(sunset) - rise;
        if (day <= 0) day += 24f;
        if (day >= 24f) day = 23.999f;
        var since = h - rise;
        if (since < 0) since += 24f;
        return since <= day ? 180f * since / day : 180f + 180f * (since - day) / (24f - day);
    }

    /// <summary>
    /// The direction from the ground towards the sun at <paramref name="hour"/>, normalized: on the horizon towards the
    /// sunrise azimuth at sunrise, at <see cref="DayCycleProfile.NoonElevation"/> at noon, below the horizon at night.
    /// </summary>
    public static Vector3 TowardsSun(float hour, DayCycleProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var angle = SunAngle(hour, profile.SunriseHour, profile.SunsetHour) * (MathF.PI / 180f);
        var azimuth = profile.SunriseAzimuth * (MathF.PI / 180f);
        var noon = Math.Clamp(profile.NoonElevation, 0.1f, 90f) * (MathF.PI / 180f);
        // East: where the sun rises (on the horizon). Across: the horizontal direction the noon sun leans towards.
        var east = new Vector3(MathF.Cos(azimuth), 0f, -MathF.Sin(azimuth));
        var across = Vector3.Cross(Vector3.UnitY, east); // 90° from east, horizontal
        var arc = MathF.Sin(noon) * Vector3.UnitY + MathF.Cos(noon) * across; // where the noon sun is
        return Vector3.Normalize(MathF.Cos(angle) * east + MathF.Sin(angle) * arc);
    }

    /// <summary>Everything <paramref name="profile"/> gives at <paramref name="hour"/>.</summary>
    public static DaylightState Evaluate(DayCycleProfile profile, float hour)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var towards = TowardsSun(hour, profile);
        var horizon = profile.SkyHorizon.Evaluate(hour);
        var elevation = MathF.Asin(Math.Clamp(towards.Y, -1f, 1f)) * (180f / MathF.PI);
        return new DaylightState
        {
            SunDirection = -towards,
            SunElevation = elevation,
            SunColor = profile.SunColor.Evaluate(hour),
            // Whatever the curve says, sunlight fades out over the last degrees above the horizon: never from below.
            SunIntensity = MathF.Max(0f, profile.SunIntensity.Evaluate(hour)) * HorizonFade(elevation),
            SkyZenith = profile.SkyZenith.Evaluate(hour),
            SkyHorizon = horizon,
            SkyGround = profile.SkyGround.Evaluate(hour),
            AmbientSky = profile.AmbientSky.Evaluate(hour),
            AmbientGround = profile.AmbientGround.Evaluate(hour),
            AmbientIntensity = MathF.Max(0f, profile.AmbientIntensity.Evaluate(hour)),
            FogColor = profile.FogFromHorizon ? horizon : null,
        };
    }

    /// <summary>How much sunlight is left at <paramref name="elevation"/> degrees: 0 below -1°, 1 above 3°, smooth between.</summary>
    public static float HorizonFade(float elevation)
    {
        var t = Math.Clamp((elevation + 1f) / 4f, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// A rotation whose local -Z points along <paramref name="direction"/> (how a <c>DirectionalLight</c> is aimed),
    /// keeping +Y as close to world up as it can.
    /// </summary>
    public static Quaternion LookRotation(Vector3 direction)
    {
        if (direction.LengthSquared() < 1e-12f) return Quaternion.Identity;
        var forward = Vector3.Normalize(direction);
        var up = MathF.Abs(forward.Y) > 0.999f ? Vector3.UnitZ : Vector3.UnitY;
        var right = Vector3.Normalize(Vector3.Cross(up, -forward)); // local +X
        var localUp = Vector3.Cross(-forward, right);
        var m = default(Matrix4x4);
        m.M11 = right.X; m.M12 = right.Y; m.M13 = right.Z;
        m.M21 = localUp.X; m.M22 = localUp.Y; m.M23 = localUp.Z;
        m.M31 = -forward.X; m.M32 = -forward.Y; m.M33 = -forward.Z; // local +Z = -forward
        m.M44 = 1f;
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
    }
}
