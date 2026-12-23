using System.Globalization;
using System.Numerics;
using System.Text;
using ImGuiNET;
using Yeti.Editor;
using Yeti.Graphics;
using Yeti.Input;
using Key = Yeti.Input.Key;

namespace Yeti.EditorApp;

/// <summary>
/// <c>YETI_EDITOR_DRIVE</c> (hidden test setting: a folder): works the editor from a script of clicks, drags and typing, through
/// the same input devices a person's mouse and keyboard fill. It is how the guides are followed step by step. Save a script as
/// <c>in.txt</c> in the folder (write it elsewhere and move it there); each line's result goes to <c>out.txt</c> once all ran. It
/// carries on across the hub, an opened project and Rebuild &amp; Reload.
/// </summary>
/// <remarks>
/// A place is <c>x,y</c> in window pixels or a text on screen in quotes: <c>"Create"</c>, <c>"Size"+120,0</c> to the right of
/// its middle, <c>"Size"@1840</c> in its row at that x, <c>"Add"#2</c> for the second one from the top. Commands: <c>click</c>,
/// <c>rclick</c>, <c>dclick</c> and <c>move</c> (a place), <c>drag</c>, <c>rdrag</c> and <c>mdrag</c> (places, then seconds),
/// <c>wheel n</c>, <c>type text</c>, <c>key ctrl+s</c>, <c>hold w+leftshift seconds</c>, <c>press w</c> and <c>release</c>, <c>wait seconds</c>,
/// <c>waitfor "text" seconds</c>, <c>dump</c> (every text with its place), <c>shot file.png</c>, <c>drop path</c> (a file dropped
/// on the window) and <c>quit</c>.
/// </remarks>
internal sealed class UiDriver : GameSystem
{
    public const string Variable = "YETI_EDITOR_DRIVE";

    private readonly string _in, _running, _out;
    private readonly InputDevices _devices;
    private readonly Window _window;
    private readonly Queue<string> _lines = new();
    private readonly StringBuilder _results = new();
    private readonly Queue<Action> _frames = new();
    private readonly HashSet<Key> _held = [];
    private readonly HashSet<MouseButton> _buttons = [];
    private Vector2 _mouse;
    private double _until;
    private bool _release; // the held keys go up when the wait is over
    private (string Text, double Deadline)? _waiting;

    private UiDriver(string folder, App app)
    {
        (_in, _running, _out) = (Path.Combine(folder, "in.txt"), Path.Combine(folder, "running.txt"), Path.Combine(folder, "out.txt"));
        (_devices, _window) = (app.Resources.Get<InputDevices>(), app.Resources.Get<Window>());
        if (File.Exists(_running)) Queue(_running); // the script that made the previous editor process restart
    }

    /// <summary>Adds the driver when the setting names a folder.</summary>
    public static void Install(App app)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } folder || !Directory.Exists(folder)) return;
        app.AddSystem(Phase.First, new UiDriver(folder, app), SystemOrder.Engine + 90); // after the devices are read, before the actions
        // Nobody may be watching: a covered window or a sleeping monitor would hold every frame back.
        app.OnStartup(static a => (a.Resources.Get<Window>().VSync, a.Resources.Get<Window>().TargetFps) = (false, 60));
    }

    protected override void OnUpdate()
    {
        var before = _mouse;
        if (_frames.Count > 0) _frames.Dequeue()();
        else Next();
        // The person's own mouse and keyboard don't count while a script works the editor.
        _devices.SetMousePosition(_mouse);
        _devices.SetMouseDelta(_mouse - before);
        foreach (var button in (ReadOnlySpan<MouseButton>)[MouseButton.Left, MouseButton.Right, MouseButton.Middle]) _devices.SetMouseButton(button, _buttons.Contains(button));
        foreach (var key in _held) _devices.SetKey(key, true);
    }

    private void Next()
    {
        var now = App.Time.RealElapsed;
        if (now < _until) return;
        if (_release)
        {
            foreach (var key in _held.ToArray()) Release(key);
            _release = false;
        }
        if (_waiting is { } wait)
        {
            if (!ScreenTexts.Read().Exists(t => t.Text.Contains(wait.Text, StringComparison.Ordinal)))
            {
                if (now > wait.Deadline) End($"FAILED: no \"{wait.Text}\" on screen");
                return;
            }
            _waiting = null;
        }
        if (_lines.Count == 0)
        {
            if (File.Exists(_running)) Finish();
            if (!File.Exists(_in)) return;
            File.Move(_in, _running, overwrite: true);
            File.Delete(_out);
            Queue(_running);
        }
        if (!_lines.TryDequeue(out var line)) return;
        File.WriteAllLines(_running, _lines); // what a restarted editor goes on with
        try
        {
            Run(line.Trim());
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or IOException)
        {
            End($"FAILED: {line}: {e.Message}");
        }
    }

    private void Queue(string file)
    {
        foreach (var line in File.ReadAllLines(file))
            if (!string.IsNullOrWhiteSpace(line)) _lines.Enqueue(line);
    }

    /// <summary>Stops the script at a step that can't be done.</summary>
    private void End(string why)
    {
        _results.AppendLine(why);
        _waiting = null;
        _lines.Clear();
        Finish();
    }

    private void Finish()
    {
        File.Delete(_running);
        File.WriteAllText(_out + ".tmp", _results.Append("done\n").ToString());
        File.Move(_out + ".tmp", _out, overwrite: true);
        _results.Clear();
    }

    private void Run(string line)
    {
        var space = line.IndexOf(' ');
        var (command, rest) = space < 0 ? (line, "") : (line[..space], line[(space + 1)..].Trim());
        switch (command)
        {
            case "move": MoveTo(Place(ref rest)); break;
            case "click": Click(Place(ref rest), MouseButton.Left, 1); break;
            case "rclick": Click(Place(ref rest), MouseButton.Right, 1); break;
            case "dclick": Click(Place(ref rest), MouseButton.Left, 2); break;
            case "drag": Drag(MouseButton.Left, rest); break;
            case "rdrag": Drag(MouseButton.Right, rest); break;
            case "mdrag": Drag(MouseButton.Middle, rest); break;
            case "wheel":
                var turns = float.Parse(rest, CultureInfo.InvariantCulture);
                for (var i = 0; i < MathF.Abs(turns); i++) _frames.Enqueue(() => _devices.SetMouseWheel(MathF.Sign(turns)));
                break;
            case "type":
                foreach (var c in rest) _frames.Enqueue(() => _devices.AddText(c));
                break;
            case "key": Press(Keys(rest)); break;
            case "hold":
                var at = rest.LastIndexOf(' ');
                foreach (var key in Keys(rest[..at])) _held.Add(key);
                _until = App.Time.RealElapsed + double.Parse(rest[at..], CultureInfo.InvariantCulture);
                _release = true;
                break;
            case "press": // stays down until release
                foreach (var key in Keys(rest)) _held.Add(key);
                break;
            case "release":
                foreach (var key in _held.ToArray()) Release(key);
                break;
            case "wait": _until = App.Time.RealElapsed + double.Parse(rest, CultureInfo.InvariantCulture); break;
            case "waitfor":
                var end = rest.IndexOf('"', 1);
                _waiting = (rest[1..end], App.Time.RealElapsed + (end + 1 < rest.Length ? double.Parse(rest[(end + 1)..], CultureInfo.InvariantCulture) : 30));
                break;
            case "dump":
                foreach (var t in ScreenTexts.Read()) _results.AppendLine(CultureInfo.InvariantCulture, $"{t.Min.X:0},{t.Min.Y:0} {t.Text}");
                break;
            case "shot":
                _frames.Enqueue(() => _window.Screenshot(rest));
                for (var i = 0; i < 3; i++) _frames.Enqueue(static () => { });
                break;
            case "drop": App.Resources.Get<EditorState>().Ui?.AssetBrowser.Import([rest]); break;
            case "quit":
                App.ExitRequested = null; // the editor, not a game that plays in it
                App.RequestExit();
                break;
            default: throw new ArgumentException("not a command");
        }
        _frames.Enqueue(static () => { });
        _frames.Enqueue(static () => { });
    }

    private void MoveTo(Vector2 to)
    {
        _frames.Enqueue(() => _mouse = to);
        _frames.Enqueue(static () => { }); // the editor sees what is under it now
    }

    private void Click(Vector2 at, MouseButton button, int times)
    {
        MoveTo(at);
        for (var i = 0; i < times; i++)
        {
            _frames.Enqueue(() => _buttons.Add(button));
            _frames.Enqueue(() => _buttons.Remove(button));
        }
    }

    private void Drag(MouseButton button, string rest)
    {
        var points = new List<Vector2>();
        while (rest.Length > 0 && (rest[0] == '"' || rest.Split(' ')[0].Contains(','))) points.Add(Place(ref rest));
        var seconds = rest.Length > 0 ? double.Parse(rest, CultureInfo.InvariantCulture) : 0.4;
        MoveTo(points[0]);
        _frames.Enqueue(() => _buttons.Add(button));
        var steps = Math.Max(4, (int)(seconds * 60 / Math.Max(1, points.Count - 1)));
        if (points.Count == 1)
            for (var i = 0; i < steps; i++) _frames.Enqueue(static () => { });
        for (var p = 1; p < points.Count; p++)
            for (var i = 1; i <= steps; i++)
            {
                var to = Vector2.Lerp(points[p - 1], points[p], (float)i / steps);
                _frames.Enqueue(() => _mouse = to);
            }
        for (var i = 0; i < 4; i++) _frames.Enqueue(static () => { });
        _frames.Enqueue(() => _buttons.Remove(button));
    }

    private static Key[] Keys(string names) => Array.ConvertAll(names.Split('+'), static n => n.ToLowerInvariant() switch
    {
        "ctrl" => Key.LeftControl,
        "shift" => Key.LeftShift,
        "alt" => Key.LeftAlt,
        _ => Enum.Parse<Key>(n, ignoreCase: true),
    });

    private void Press(Key[] keys)
    {
        _frames.Enqueue(() => { foreach (var key in keys[..^1]) _held.Add(key); });
        _frames.Enqueue(() => _held.Add(keys[^1]));
        _frames.Enqueue(static () => { });
        _frames.Enqueue(static () => { });
        _frames.Enqueue(() => { foreach (var key in keys) Release(key); });
    }

    private void Release(Key key)
    {
        _held.Remove(key);
        _devices.SetKey(key, false);
    }

    /// <summary>Reads one place off the front of <paramref name="rest"/>.</summary>
    private static Vector2 Place(ref string rest)
    {
        if (!rest.StartsWith('"'))
        {
            var end = rest.IndexOf(' ');
            var part = end < 0 ? rest : rest[..end];
            rest = end < 0 ? "" : rest[(end + 1)..].TrimStart();
            return Point(part);
        }
        var close = rest.IndexOf('"', 1);
        var text = rest[1..close];
        var tail = rest[(close + 1)..];
        var stop = tail.IndexOf(' ');
        var suffix = stop < 0 ? tail : tail[..stop];
        rest = stop < 0 ? "" : tail[(stop + 1)..].TrimStart();
        var offset = Vector2.Zero;
        var number = 0;
        float? column = null;
        if (suffix.IndexOf('@') is >= 0 and var across)
        {
            column = float.Parse(suffix[(across + 1)..], CultureInfo.InvariantCulture);
            suffix = suffix[..across];
        }
        if (suffix.IndexOf('+') is >= 0 and var plus)
        {
            offset = Point(suffix[(plus + 1)..]);
            suffix = suffix[..plus];
        }
        if (suffix.StartsWith('#')) number = int.Parse(suffix[1..], CultureInfo.InvariantCulture);
        var all = ScreenTexts.Read();
        var found = all.FindAll(t => WithoutIcon(t.Text) == text);
        if (found.Count == 0) found = all.FindAll(t => WithoutIcon(t.Text).StartsWith(text, StringComparison.Ordinal));
        if (found.Count == 0) found = all.FindAll(t => t.Text.Contains(text, StringComparison.Ordinal));
        if (found.Count == 0) throw new InvalidOperationException($"no \"{text}\" on screen");
        if (number > 0) found.Sort(static (a, b) => a.Min.Y != b.Min.Y ? a.Min.Y.CompareTo(b.Min.Y) : a.Min.X.CompareTo(b.Min.X));
        if (number > found.Count) throw new InvalidOperationException($"only {found.Count} \"{text}\" on screen");
        var at = number > 0 ? found[number - 1] : found[^1]; // the last drawn is on top: a menu over a panel
        // A part of a longer text: about where it is in it.
        var share = (at.Text.IndexOf(text, StringComparison.Ordinal) + text.Length * 0.5f) / at.Text.Length;
        return new Vector2(column ?? at.Min.X + (at.Max.X - at.Min.X) * share, (at.Min.Y + at.Max.Y) * 0.5f) + offset;
    }

    /// <summary>A label without the icon in front of it (icons are in Unicode's private area).</summary>
    private static string WithoutIcon(string text) =>
        text.TrimStart() is { Length: > 1 } label && char.GetUnicodeCategory(label[0]) == UnicodeCategory.PrivateUse ? label[1..].TrimStart() : text;

    private static Vector2 Point(string text)
    {
        var parts = text.Split(',');
        return new Vector2(float.Parse(parts[0], CultureInfo.InvariantCulture), float.Parse(parts[1], CultureInfo.InvariantCulture));
    }
}

/// <summary>The texts of the last frame's ImGui output and where they are, read back from the letters it drew.</summary>
internal static class ScreenTexts
{
    /// <summary>A piece of text on one line, in window pixels.</summary>
    public readonly record struct Found(string Text, Vector2 Min, Vector2 Max);

    private readonly record struct Letter(char Code, float X0, float Y0, float Width, float Advance, float Size);

    /// <summary>ImFontGlyph as it is natively: one word of flags (2 bits) and code, then nine floats. ImGui.NET lays it out wrong.</summary>
    private readonly record struct Glyph(uint Code, float AdvanceX, float X0, float Y0, float X1, float Y1, float U0, float V0, float U1, float V1);

    public static List<Found> Read()
    {
        var found = new List<Found>();
        if (ImGui.GetCurrentContext() == IntPtr.Zero) return found;
        var data = ImGui.GetDrawData();
        var letters = Letters();
        var text = new StringBuilder();
        for (var l = 0; l < data.CmdListsCount; l++)
        {
            var list = data.CmdLists[l];
            Vector2 min = default, max = default;
            float next = 0, line = 0;
            for (var c = 0; c < list.CmdBuffer.Size; c++)
            {
                var command = list.CmdBuffer[c];
                for (var i = 0; i + 5 < command.ElemCount; i += 6)
                {
                    // A letter is two triangles that share two corners; other shapes have any number of them.
                    var at = (int)command.IdxOffset + i;
                    if (list.IdxBuffer[at] != list.IdxBuffer[at + 3] || list.IdxBuffer[at + 2] != list.IdxBuffer[at + 4] || list.IdxBuffer[at + 5] != list.IdxBuffer[at] + 3)
                    {
                        i -= 3;
                        continue;
                    }
                    var a = list.VtxBuffer[(int)command.VtxOffset + list.IdxBuffer[at]];
                    var b = list.VtxBuffer[(int)command.VtxOffset + list.IdxBuffer[at + 2]];
                    var middle = (a.pos + b.pos) * 0.5f;
                    if (!letters.TryGetValue((a.uv.X, a.uv.Y), out var letter) || letter.Width <= 0
                        || middle.X < command.ClipRect.X || middle.X > command.ClipRect.Z || middle.Y < command.ClipRect.Y || middle.Y > command.ClipRect.W)
                    {
                        End();
                        continue;
                    }
                    var scale = (b.pos.X - a.pos.X) / letter.Width;
                    var (x, y) = (a.pos.X - letter.X0 * scale, a.pos.Y - letter.Y0 * scale);
                    if (text.Length > 0 && (MathF.Abs(y - line) > letter.Size * scale * 0.4f || x < next - 3f || x > next + letter.Size * scale * 0.45f)) End();
                    if (text.Length == 0) (min, max, line) = (a.pos, b.pos, y);
                    else if (x > next + letter.Size * scale * 0.12f) text.Append(' ');
                    text.Append(letter.Code);
                    (min, max, next) = (Vector2.Min(min, a.pos), Vector2.Max(max, b.pos), x + letter.Advance * scale);
                }
            }
            End();

            void End()
            {
                if (text.Length > 0) found.Add(new Found(text.ToString(), min, max));
                text.Clear();
            }
        }
        return found;
    }

    private static unsafe Dictionary<(float, float), Letter> Letters()
    {
        var letters = new Dictionary<(float, float), Letter>();
        var fonts = ImGui.GetIO().Fonts;
        for (var f = 0; f < fonts.Fonts.Size; f++)
        {
            var font = fonts.Fonts[f];
            foreach (ref readonly var glyph in new ReadOnlySpan<Glyph>((void*)font.Glyphs.Data, font.Glyphs.Size))
                letters[(glyph.U0, glyph.V0)] = new Letter((char)(glyph.Code >> 2), glyph.X0, glyph.Y0, glyph.X1 - glyph.X0, glyph.AdvanceX, font.FontSize);
        }
        return letters;
    }
}
