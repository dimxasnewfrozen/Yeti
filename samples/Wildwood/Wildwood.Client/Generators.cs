using System.IO.Compression;
using System.Text;

namespace Wildwood.Client;

/// <summary>A minimal PNG writer (8-bit RGBA, no filtering) for the textures the build-world tool generates.</summary>
internal static class Png
{
    private static readonly uint[] Table = MakeTable();

    public static void Write(string path, int width, int height, byte[] rgba)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0);
                z.Write(rgba, y * width * 4, width * 4);
            }
        using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BigEndian(header, 0, (uint)width);
        BigEndian(header, 4, (uint)height);
        (header[8], header[9]) = (8, 6);
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", raw.ToArray());
        Chunk(file, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var head = new byte[8];
        BigEndian(head, 0, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, 0, 4, head, 4);
        s.Write(head);
        s.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var b in head.AsSpan(4)) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        var tail = new byte[4];
        BigEndian(tail, 0, crc ^ 0xFFFFFFFFu);
        s.Write(tail);
    }

    private static void BigEndian(byte[] b, int at, uint v) => (b[at], b[at + 1], b[at + 2], b[at + 3]) = ((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);

    private static uint[] MakeTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}

/// <summary>The sounds, synthesized by the build-world tool (CC0): the forest's wind and birds, the bow, the arrows, the stag.</summary>
internal static class GeneratedSounds
{
    public const int Rate = 22050;

    public static IEnumerable<(string Name, short[] Samples)> All()
    {
        yield return ("forest-wind.wav", Wind());
        yield return ("bird-a.wav", Bird(1, 2600f, 3800f, 3, 0.09f));
        yield return ("bird-b.wav", Bird(2, 3400f, 2500f, 2, 0.14f));
        yield return ("bird-c.wav", Bird(3, 4200f, 4800f, 5, 0.05f));
        yield return ("bow-release.wav", BowRelease());
        yield return ("arrow-thunk.wav", Thud(4, 0.3f, 95f, 0.55f));
        yield return ("arrow-hit.wav", Thud(5, 0.4f, 60f, 0.8f));
        yield return ("stag-call.wav", StagCall());
        yield return ("stag-snort.wav", Snort());
    }

    /// <summary>A soft, gusting wind: low-passed noise, its ends crossfaded so it loops.</summary>
    private static float[] WindRaw(Random random, int length)
    {
        var s = new float[length];
        float lp1 = 0, lp2 = 0;
        for (var i = 0; i < length; i++)
        {
            var t = (float)i / Rate;
            lp1 += 0.02f * (random.NextSingle() * 2 - 1 - lp1);
            lp2 += 0.05f * (lp1 - lp2);
            s[i] = lp2 * (0.6f + 0.4f * MathF.Sin(t * 0.9f) * MathF.Sin(t * 0.37f + 1f)) * 6f;
        }
        return s;
    }

    private static short[] Wind()
    {
        var random = new Random(1);
        var length = Rate * 8;
        var fade = Rate;
        var raw = WindRaw(random, length + fade);
        var s = new float[length];
        for (var i = 0; i < length; i++) s[i] = raw[i];
        for (var i = 0; i < fade; i++)
        {
            var k = (float)i / fade;
            s[i] = raw[i] * k + raw[length + i] * (1 - k);
        }
        return Pcm(s, 0.5f);
    }

    private static short[] Bird(int seed, float from, float to, int chirps, float chirp)
    {
        var random = new Random(seed);
        var s = new float[(int)(Rate * (chirps * (chirp + 0.06f) + 0.1f))];
        for (var c = 0; c < chirps; c++)
        {
            var start = (int)(c * (chirp + 0.06f) * Rate);
            var n = (int)(chirp * Rate);
            var phase = 0f;
            var jitter = 1f + (random.NextSingle() - 0.5f) * 0.1f;
            for (var i = 0; i < n && start + i < s.Length; i++)
            {
                var t = (float)i / n;
                var f = (from + (to - from) * t) * jitter;
                phase += MathF.Tau * f / Rate;
                s[start + i] += MathF.Sin(phase) * MathF.Sin(MathF.PI * t) * (0.8f + 0.2f * MathF.Sin(phase * 0.5f));
            }
        }
        return Pcm(s, 0.35f);
    }

    private static short[] BowRelease()
    {
        var random = new Random(6);
        var s = new float[(int)(Rate * 0.6f)];
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            var twang = (MathF.Sin(MathF.Tau * 98f * t) + 0.5f * MathF.Sin(MathF.Tau * 196f * t) + 0.25f * MathF.Sin(MathF.Tau * 294f * t)) * MathF.Exp(-t * 9f);
            var click = (random.NextSingle() * 2 - 1) * MathF.Exp(-t * 90f);
            s[i] = twang * 0.6f + click * 0.5f;
        }
        return Pcm(s, 0.8f);
    }

    private static short[] Thud(int seed, float seconds, float pitch, float noise)
    {
        var random = new Random(seed);
        var s = new float[(int)(Rate * seconds)];
        float lp = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            lp += 0.15f * (random.NextSingle() * 2 - 1 - lp);
            s[i] = MathF.Sin(MathF.Tau * pitch * t * (1f - t)) * MathF.Exp(-t * 18f) + lp * noise * 3f * MathF.Exp(-t * 30f);
        }
        return Pcm(s, 0.9f);
    }

    /// <summary>A deep, rising and falling bellow: a buzzy low voice with vibrato and breath.</summary>
    private static short[] StagCall()
    {
        var random = new Random(7);
        var seconds = 2.6f;
        var s = new float[(int)(Rate * seconds)];
        var phase = 0f;
        float lp = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            var u = t / seconds;
            var f = 78f + 46f * MathF.Sin(MathF.PI * MathF.Pow(u, 0.7f)) + 3f * MathF.Sin(MathF.Tau * 5.5f * t);
            phase += MathF.Tau * f / Rate;
            var voice = 0f;
            for (var k = 1; k <= 8; k++) voice += MathF.Sin(phase * k) / k * (k == 3 ? 1.6f : 1f);
            lp += 0.08f * (random.NextSingle() * 2 - 1 - lp);
            var envelope = MathF.Min(1f, t / 0.35f) * MathF.Min(1f, (seconds - t) / 0.6f);
            s[i] = (voice * 0.6f + lp * 1.5f) * envelope;
        }
        return Pcm(s, 0.8f);
    }

    private static short[] Snort()
    {
        var random = new Random(8);
        var s = new float[(int)(Rate * 0.55f)];
        float a = 0, b = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            var x = random.NextSingle() * 2 - 1;
            a += 0.35f * (x - a);
            b += 0.05f * (x - b);
            s[i] = (a - b) * MathF.Min(1f, t / 0.02f) * MathF.Exp(-t * 7f) * 2.5f;
        }
        return Pcm(s, 0.8f);
    }

    /// <summary>Normalizes to <paramref name="peak"/> of full scale, as 16-bit samples.</summary>
    private static short[] Pcm(float[] s, float peak)
    {
        var max = 1e-6f;
        foreach (var v in s) max = MathF.Max(max, MathF.Abs(v));
        var pcm = new short[s.Length];
        for (var i = 0; i < s.Length; i++) pcm[i] = (short)(s[i] / max * peak * short.MaxValue);
        return pcm;
    }

    public static void Write(string path, short[] samples)
    {
        using var file = File.Create(path);
        using var w = new BinaryWriter(file);
        w.Write("RIFF"u8);
        w.Write(36 + samples.Length * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(Rate);
        w.Write(Rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples.Length * 2);
        foreach (var v in samples) w.Write(v);
    }
}
