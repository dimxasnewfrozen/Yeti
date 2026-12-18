using System.Diagnostics.CodeAnalysis;
using System.Text;
using Yeti.Persistence;

namespace Yeti.Testing;

/// <summary>
/// An <see cref="ISaveStorage"/> that keeps saves and settings in memory, so tests never touch the player's data folder.
/// Writes are atomic by nature. <see cref="FailWrites"/> simulates a full disk or an unavailable cloud backend.
/// </summary>
public sealed class MemorySaveStorage : ISaveStorage
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (byte[] Data, DateTimeOffset Time)> _values = new(StringComparer.Ordinal);
    private long _writes;

    /// <summary>
    /// The time recorded for each write (<see cref="GetLastWriteTime"/>). Defaults to a fixed date plus one second per
    /// write, so listings sort the same way on every run; set it to control the clock.
    /// </summary>
    public Func<DateTimeOffset> Clock { get; set; }

    /// <summary>When true, <see cref="Write"/> throws <see cref="IOException"/> and keeps the old value.</summary>
    public bool FailWrites { get; set; }

    /// <summary>Creates empty storage.</summary>
    public MemorySaveStorage()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Clock = () => start.AddSeconds(Interlocked.Read(ref _writes));
    }

    /// <summary>Every stored key, sorted.</summary>
    public IReadOnlyList<string> Keys
    {
        get
        {
            lock (_lock) return _values.Keys.Order(StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>The stored value as UTF-8 text, or null.</summary>
    public string? GetText(string key) => TryRead(key, out var data) ? Encoding.UTF8.GetString(data) : null;

    /// <summary>Stores UTF-8 text under <paramref name="key"/> (e.g. a hand-made old save to test migration).</summary>
    public void SetText(string key, string text) => Write(key, Encoding.UTF8.GetBytes(text));

    /// <inheritdoc />
    public bool Exists(string key)
    {
        Check(key);
        lock (_lock) return _values.ContainsKey(key);
    }

    /// <inheritdoc />
    public bool TryRead(string key, [NotNullWhen(true)] out byte[]? data)
    {
        Check(key);
        lock (_lock)
        {
            if (_values.TryGetValue(key, out var value))
            {
                data = (byte[])value.Data.Clone();
                return true;
            }
        }
        data = null;
        return false;
    }

    /// <inheritdoc />
    public void Write(string key, ReadOnlySpan<byte> data)
    {
        Check(key);
        if (FailWrites) throw new IOException($"Writing '{key}' failed (MemorySaveStorage.FailWrites).");
        var bytes = data.ToArray();
        Interlocked.Increment(ref _writes);
        var time = Clock();
        lock (_lock) _values[key] = (bytes, time);
    }

    /// <inheritdoc />
    public bool Delete(string key)
    {
        Check(key);
        lock (_lock) return _values.Remove(key);
    }

    /// <inheritdoc />
    public IEnumerable<string> List(string folder)
    {
        var prefix = string.IsNullOrEmpty(folder) ? "" : folder.TrimEnd('/') + "/";
        lock (_lock)
        {
            return _values.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && k.IndexOf('/', prefix.Length) < 0)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <inheritdoc />
    public DateTimeOffset? GetLastWriteTime(string key)
    {
        Check(key);
        lock (_lock) return _values.TryGetValue(key, out var value) ? value.Time : null;
    }

    private static void Check(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (key.StartsWith('/') || key.Contains('\\') || key.Split('/').Any(s => s is "" or "." or ".."))
            throw new ArgumentException($"Save key '{key}' must be a relative, '/'-separated name.", nameof(key));
    }
}
