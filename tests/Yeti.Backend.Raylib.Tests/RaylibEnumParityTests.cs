using System.Globalization;
namespace Yeti.Backend.Raylib.Tests;

/// <summary>
/// Core's input enums promise numeric parity with raylib so the backend can cast directly.
/// These tests catch binding drift on a Raylib-cs upgrade.
/// </summary>
public class RaylibEnumParityTests
{
    [Fact]
    public void Key_matches_KeyboardKey() =>
        AssertParity<Yeti.Input.Key, Raylib_cs.KeyboardKey>(
            coreName => coreName switch
            {
                "None" => "Null",
                "Menu" => "KeyboardMenu",    // raylib KEY_KB_MENU (348); raylib's Menu (5) is Android's
                _ when coreName.StartsWith("Keypad", StringComparison.Ordinal) => "Kp" + coreName["Keypad".Length..],
                _ => coreName,
            },
            // Android-only buttons raylib reports as keys; Core deliberately has no equivalent.
            "Back", "Menu", "VolumeUp", "VolumeDown");

    [Fact]
    public void MouseButton_matches() =>
        AssertParity<Yeti.Input.MouseButton, Raylib_cs.MouseButton>();

    [Fact]
    public void GamepadButton_matches() =>
        AssertParity<Yeti.Input.GamepadButton, Raylib_cs.GamepadButton>();

    [Fact]
    public void GamepadAxis_matches() =>
        AssertParity<Yeti.Input.GamepadAxis, Raylib_cs.GamepadAxis>();

    /// <summary>
    /// Every Core value must exist in raylib under the same name (or a listed alias) with the same
    /// number, and every raylib value (except <paramref name="raylibOnly"/>) must exist in Core, so
    /// neither side has silently drifted. <paramref name="raylibName"/> maps a Core name to raylib's
    /// where the bindings name the same key differently.
    /// </summary>
    private static void AssertParity<TCore, TRaylib>(
        Func<string, string>? raylibName = null, params string[] raylibOnly)
        where TCore : struct, Enum
        where TRaylib : struct, Enum
    {
        var failures = new List<string>();
        foreach (var name in Enum.GetNames<TCore>())
        {
            var coreValue = Convert.ToInt32(Enum.Parse<TCore>(name), CultureInfo.InvariantCulture);
            var rlName = raylibName?.Invoke(name) ?? name;
            if (!Enum.TryParse<TRaylib>(rlName, ignoreCase: false, out var rlValue) || !Enum.IsDefined(rlValue))
                failures.Add($"{typeof(TCore).Name}.{name} has no {typeof(TRaylib).Name}.{rlName}");
            else if (Convert.ToInt32(rlValue, CultureInfo.InvariantCulture) != coreValue)
                failures.Add($"{typeof(TCore).Name}.{name}={coreValue} but {typeof(TRaylib).Name}.{rlName}={Convert.ToInt32(rlValue, CultureInfo.InvariantCulture)}");
        }

        var coreValues = Enum.GetValues<TCore>().Select(v => Convert.ToInt32(v, CultureInfo.InvariantCulture)).ToHashSet();
        foreach (var rl in Enum.GetValues<TRaylib>())
            if (!raylibOnly.Contains(rl.ToString()) && !coreValues.Contains(Convert.ToInt32(rl, CultureInfo.InvariantCulture)))
                failures.Add($"{typeof(TRaylib).Name}.{rl}={Convert.ToInt32(rl, CultureInfo.InvariantCulture)} has no {typeof(TCore).Name} value");

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
