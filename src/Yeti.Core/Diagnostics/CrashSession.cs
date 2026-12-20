using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Yeti.Diagnostics;

/// <summary>
/// The log ring's mirror in a memory-mapped file (<see cref="CrashReportConfig.PersistLogRing"/>). The OS keeps a
/// mapped file's pages after the process dies, so the last lines survive native crashes, kills and driver resets, and
/// the next launch reads them (<see cref="CrashKind.AbnormalExit"/>). Fixed size: a 32-byte header and one slot of
/// <c>lineBytes</c> per line (a 2-byte length and UTF-8 text, cut to fit). Writing a line allocates nothing.
/// </summary>
internal sealed class PersistedLogRing : IDisposable
{
    private const long Magic = 0x474E495249544559; // "YETIRING", little-endian
    private const int Version = 1;
    private const int HeaderBytes = 32;
    private const int WrittenOffset = 24;

    private readonly FileStream _stream;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly int _slots;
    private readonly int _slotBytes;
    private readonly char[] _chars;
    private readonly byte[] _bytes;
    private long _written;

    private PersistedLogRing(FileStream stream, int slots, int slotBytes)
    {
        _stream = stream;
        _slots = slots;
        _slotBytes = slotBytes;
        _map = MemoryMappedFile.CreateFromFile(stream, null, stream.Length, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        _view = _map.CreateViewAccessor();
        _chars = new char[slotBytes];
        _bytes = new byte[slotBytes * 3];
        _view.Write(0, Magic);
        _view.Write(8, Version);
        _view.Write(12, slots);
        _view.Write(16, slotBytes);
        _view.Write(WrittenOffset, 0L);
    }

    /// <summary>Creates (or truncates) the file at <paramref name="path"/> with room for <paramref name="lines"/> lines.</summary>
    public static PersistedLogRing Create(string path, int lines, int lineBytes)
    {
        lineBytes = Math.Clamp(lineBytes, 64, 65535);
        lines = Math.Max(1, lines);
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        try
        {
            stream.SetLength(HeaderBytes + (long)lines * lineBytes);
            return new PersistedLogRing(stream, lines, lineBytes);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Writes one line (call under the log ring's lock): <c>HH:mm:ss.fff lvl category: message [ExceptionType]</c>.</summary>
    public void Write(long utcTicks, LogLevel level, string category, string message, Exception? exception)
    {
        var chars = _chars.AsSpan();
        var n = 0;
        if (new DateTime(utcTicks, DateTimeKind.Utc).TryFormat(chars, out var written, "HH:mm:ss.fff", CultureInfo.InvariantCulture)) n = written;
        n = Append(chars, n, " ");
        n = Append(chars, n, LogRing.LevelName(level));
        n = Append(chars, n, " ");
        n = Append(chars, n, category);
        n = Append(chars, n, ": ");
        n = Append(chars, n, message);
        if (exception != null)
        {
            n = Append(chars, n, " [");
            n = Append(chars, n, exception.GetType().Name);
            n = Append(chars, n, "]");
        }
        var length = Encoding.UTF8.GetBytes(chars[..n], _bytes);
        var max = _slotBytes - 2;
        if (length > max)
        {
            length = max;
            while (length > 0 && (_bytes[length] & 0xC0) == 0x80) length--; // don't split a UTF-8 sequence
        }
        var offset = HeaderBytes + _written % _slots * _slotBytes;
        _view.Write(offset, (ushort)length);
        _view.WriteArray(offset + 2, _bytes, 0, length);
        _written++;
        _view.Write(WrittenOffset, _written);
    }

    private static int Append(Span<char> chars, int n, string text)
    {
        var count = Math.Min(text.Length, chars.Length - n);
        text.AsSpan(0, count).CopyTo(chars[n..]);
        return n + count;
    }

    /// <summary>Reads the lines a (dead) session left, oldest first; empty if the file is missing or not a ring.</summary>
    public static string[] Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            if (stream.Length < HeaderBytes || reader.ReadInt64() != Magic || reader.ReadInt32() != Version) return [];
            var slots = reader.ReadInt32();
            var slotBytes = reader.ReadInt32();
            stream.Position = WrittenOffset;
            var written = reader.ReadInt64();
            if (slots <= 0 || slotBytes < 3 || written < 0 || stream.Length < HeaderBytes + (long)slots * slotBytes) return [];
            var count = (int)Math.Min(written, slots);
            var lines = new string[count];
            for (var i = 0; i < count; i++)
            {
                stream.Position = HeaderBytes + (written - count + i) % slots * slotBytes;
                var length = Math.Min(reader.ReadUInt16(), slotBytes - 2);
                lines[i] = Privacy.Shorten(Encoding.UTF8.GetString(reader.ReadBytes(length)));
            }
            return lines;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        _view.Dispose();
        _map.Dispose();
        _stream.Dispose();
    }
}

/// <summary>
/// The session marker (CR3): <c>session-&lt;pid&gt;-&lt;n&gt;.lock</c> in the crash folder, held open (locked) while the
/// app runs and deleted at a clean exit, next to its <c>.ring</c> (<see cref="PersistedLogRing"/>). A marker nobody holds
/// at the next launch means that session ended without a clean exit and without a report.
/// </summary>
internal sealed class CrashSession : IDisposable
{
    internal const string Prefix = "session-";
    private static int _sequence;

    private readonly FileStream _lock;
    private bool _disposed;

    private CrashSession(FileStream lockFile, string lockPath, PersistedLogRing? ring)
    {
        _lock = lockFile;
        LockPath = lockPath;
        Ring = ring;
    }

    public string LockPath { get; }

    public string RingPath => Path.ChangeExtension(LockPath, ".ring");

    /// <summary>The persisted log ring, or null when <see cref="CrashReportConfig.PersistLogRing"/> is off.</summary>
    public PersistedLogRing? Ring { get; }

    /// <summary>Writes and locks a new marker (and its ring, when <paramref name="ringLines"/> &gt; 0).</summary>
    public static CrashSession Start(string folder, string app, string version, DateTimeOffset started, int ringLines, int lineBytes)
    {
        var name = Prefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-"
            + Interlocked.Increment(ref _sequence).ToString(CultureInfo.InvariantCulture);
        var lockPath = Path.Combine(folder, name + ".lock");
        // Others may read it, nobody may lock it exclusively: that is how the next launch tells a live session from a dead one.
        var lockFile = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        PersistedLogRing? ring = null;
        try
        {
            var text = "pid=" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "\n"
                + "started=" + started.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + "\n"
                + "app=" + app.ReplaceLineEndings(" ") + "\n"
                + "version=" + version.ReplaceLineEndings(" ") + "\n";
            lockFile.Write(Encoding.UTF8.GetBytes(text));
            lockFile.Flush(flushToDisk: true);
            if (ringLines > 0) ring = PersistedLogRing.Create(Path.ChangeExtension(lockPath, ".ring"), ringLines, lineBytes);
            return new CrashSession(lockFile, lockPath, ring);
        }
        catch
        {
            ring?.Dispose();
            lockFile.Dispose();
            TryDelete(lockPath);
            throw;
        }
    }

    /// <summary>A clean exit (or a crash that already wrote its report): closes and deletes the marker and its ring.</summary>
    public void End()
    {
        if (_disposed) return;
        Dispose();
        TryDelete(RingPath);
        TryDelete(LockPath);
    }

    /// <summary>Closes the files but leaves them, as a dead process would.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Ring?.Dispose();
        _lock.Dispose();
    }

    /// <summary>A marker left by a session that ended without a clean exit.</summary>
    internal sealed record Stale(string LockPath, int ProcessId, string Started, string App, string Version)
    {
        public string RingPath => Path.ChangeExtension(LockPath, ".ring");
    }

    /// <summary>The markers in <paramref name="folder"/> that no running process holds.</summary>
    public static List<Stale> FindStale(string folder)
    {
        var found = new List<Stale>();
        string[] locks;
        try
        {
            locks = Directory.Exists(folder) ? Directory.GetFiles(folder, Prefix + "*.lock") : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return found;
        }
        Array.Sort(locks, StringComparer.Ordinal);
        foreach (var path in locks)
        {
            string text;
            try
            {
                // Exclusive: fails while the session's process is alive and holds it.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                text = reader.ReadToEnd();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in text.Split('\n'))
            {
                var equals = line.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0) values[line[..equals]] = line[(equals + 1)..].Trim();
            }
            found.Add(new Stale(path,
                int.TryParse(values.GetValueOrDefault("pid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : 0,
                values.GetValueOrDefault("started") ?? "", values.GetValueOrDefault("app") ?? "", values.GetValueOrDefault("version") ?? ""));
        }
        return found;
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the next launch.
        }
    }
}
