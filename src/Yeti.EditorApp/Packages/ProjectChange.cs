using System.Text;

namespace Yeti.EditorApp;

/// <summary>Edits to a project's text files, made together, that can be taken back.</summary>
internal sealed class ProjectChange
{
    /// <summary>A file before and after; null is no file.</summary>
    private sealed record Edit(string Path, byte[]? Before, byte[]? After);

    private readonly Dictionary<string, (string? Text, bool Bom)> _texts = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> _edited = [];
    private readonly List<Edit> _done = [];

    /// <summary>The files written by <see cref="Apply"/>.</summary>
    public IEnumerable<string> Files => _done.Select(static e => e.Path);

    /// <summary>A file's text with the edits so far, or null when it doesn't exist.</summary>
    public string? Read(string path)
    {
        if (_texts.TryGetValue(path, out var known)) return known.Text;
        if (!File.Exists(path)) return null;
        ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
        var bom = bytes.StartsWith(Encoding.UTF8.Preamble);
        var text = Encoding.UTF8.GetString(bom ? bytes[Encoding.UTF8.Preamble.Length..] : bytes);
        _texts[path] = (text, bom);
        return text;
    }

    /// <summary>Sets a file's text; null deletes the file. Nothing is written before <see cref="Apply"/>.</summary>
    public void Write(string path, string? text)
    {
        // Line endings alone aren't a change: Git may have converted them.
        if (Read(path)?.ReplaceLineEndings("\n") == text?.ReplaceLineEndings("\n")) return;
        _texts[path] = (text, _texts.TryGetValue(path, out var known) && known.Bom);
        _edited.Add(path);
    }

    /// <summary>Writes the edited files; false when there are none. If one can't be written, the others are put back and the error is thrown on.</summary>
    public bool Apply()
    {
        foreach (var path in _edited)
        {
            var (text, bom) = _texts[path];
            var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var after = text == null ? null : bom ? [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)] : Encoding.UTF8.GetBytes(text);
            try
            {
                Put(path, after);
                _done.Add(new Edit(path, before, after));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Undo();
                throw;
            }
        }
        _edited.Clear();
        return _done.Count > 0;
    }

    /// <summary>Puts every file back as it was. One that was changed again since is left alone and returned.</summary>
    public List<string> Undo()
    {
        var kept = new List<string>();
        foreach (var edit in _done)
        {
            var now = File.Exists(edit.Path) ? File.ReadAllBytes(edit.Path) : null;
            if (Same(now, edit.After)) Put(edit.Path, edit.Before);
            else kept.Add(edit.Path);
        }
        _done.Clear();
        return kept;
    }

    private static bool Same(byte[]? a, byte[]? b) => a == null || b == null ? a == b : a.AsSpan().SequenceEqual(b);

    private static void Put(string path, byte[]? bytes)
    {
        if (bytes == null) File.Delete(path);
        else File.WriteAllBytes(path, bytes);
    }
}
