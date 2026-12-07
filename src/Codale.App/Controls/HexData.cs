using System.Text;

using Microsoft.Win32.SafeHandles;

namespace Codale.App.Controls;

/// <summary>
/// Random-access, read-only view of a file for the hex viewer. Reads go straight to the
/// handle (no buffering of the whole file), so a multi-GB file opens instantly, and the
/// handle shares read/write/delete so an agent can keep rewriting the file underneath.
/// </summary>
public sealed class HexSource : IDisposable
{
    private readonly SafeFileHandle _handle;

    public HexSource(string path)
    {
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_handle);
    }

    public long Length { get; }

    /// <summary>Reads up to <paramref name="count"/> bytes at <paramref name="offset"/>; fewer at the end of the file.</summary>
    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var size = (int)Math.Min(count, Length - offset);
        var buffer = new byte[size];
        var total = 0;

        while (total < size)
        {
            var read = RandomAccess.Read(_handle, buffer.AsSpan(total), offset + total);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total == size ? buffer : buffer[..total];
    }

    public void Dispose() => _handle.Dispose();
}

/// <summary>Layout shared by the header, the rows and the hit-testing, so they never drift apart.</summary>
public static class HexLayout
{
    /// <summary>Bytes per visual group; groups are separated by one extra space.</summary>
    public const int GroupSize = 8;

    /// <summary>Width of one monospace character in device-independent pixels; measured once by the view.</summary>
    public static double CharWidth { get; set; } = 8;

    /// <summary>Character column of byte <paramref name="i"/> in the hex text.</summary>
    public static int HexColumn(int i) => i * 3 + i / GroupSize;

    /// <summary>The byte index a hex-text character column falls on, clamped into the row.</summary>
    public static int ByteAtHexColumn(int column, int perRow)
    {
        var group = column / (GroupSize * 3 + 1);
        var within = Math.Min(column % (GroupSize * 3 + 1) / 3, GroupSize - 1);
        return Math.Clamp(group * GroupSize + within, 0, perRow - 1);
    }
}

/// <summary>How a byte is coloured in the dump: structure (zeros, text, control, high bytes) shows at a glance.</summary>
public enum HexByteClass
{
    Zero,
    Printable,
    Control,
    High,
}

public static class HexBytes
{
    public static HexByteClass Classify(byte b) => b switch
    {
        0 => HexByteClass.Zero,
        >= 0x20 and < 0x7F => HexByteClass.Printable,
        >= 0x80 => HexByteClass.High,
        _ => HexByteClass.Control,
    };
}

/// <summary>A run of readable text found in a binary file, for the strings panel.</summary>
public sealed class HexString(long offset, int byteLength, string text, bool wide)
{
    public long Offset { get; } = offset;

    public int ByteLength { get; } = byteLength;

    public string Text { get; } = text;

    public bool Wide { get; } = wide;

    public string Caption => Wide ? $"0x{Offset:X}  ·  UTF-16" : $"0x{Offset:X}";
}

/// <summary>
/// Finds runs of printable ASCII and UTF-16LE text, the way the classic <c>strings</c> tool
/// does. Reads in chunks and reports batches, so the panel fills while a large file is scanned.
/// </summary>
public static class HexStrings
{
    private const int Chunk = 1024 * 1024;
    private const int MaxText = 240;

    private static bool IsText(byte b) => b is >= 0x20 and < 0x7F || b == (byte)'	';

    public static int Scan(HexSource source, int minLength, int limit, Action<IReadOnlyList<HexString>> report, CancellationToken token)
    {
        var found = 0;
        var batch = new List<HexString>();

        // ASCII run state, and one UTF-16LE run per byte parity (code units text, 0, text, 0...).
        var asciiStart = -1L;
        var ascii = new StringBuilder();
        var wideStart = new long[] { -1, -1 };
        var wide = new[] { new StringBuilder(), new StringBuilder() };

        void Emit(long start, StringBuilder text, long end, bool isWide)
        {
            if (text.Length >= minLength && found < limit)
            {
                var value = text.Length > MaxText ? text.ToString(0, MaxText) + "…" : text.ToString();
                batch.Add(new HexString(start, (int)Math.Min(int.MaxValue, end - start), value, isWide));
                found++;
            }
        }

        void CloseWide(int parity, long end)
        {
            if (wideStart[parity] >= 0)
            {
                Emit(wideStart[parity], wide[parity], end, true);
            }

            wideStart[parity] = -1;
            wide[parity].Clear();
        }

        for (long pos = 0; pos < source.Length && found < limit; pos += Chunk)
        {
            token.ThrowIfCancellationRequested();

            // One byte past the chunk, so a UTF-16 code unit that straddles the boundary is whole.
            var data = source.Read(pos, Chunk + 1);
            var count = (int)Math.Min(Chunk, data.Length);

            for (var i = 0; i < count; i++)
            {
                var offset = pos + i;
                var b = data[i];

                if (IsText(b))
                {
                    if (asciiStart < 0)
                    {
                        asciiStart = offset;
                    }

                    if (ascii.Length <= MaxText)
                    {
                        ascii.Append((char)b);
                    }
                }
                else if (asciiStart >= 0)
                {
                    Emit(asciiStart, ascii, offset, false);
                    asciiStart = -1;
                    ascii.Clear();
                }

                var parity = (int)(offset & 1);
                if (IsText(b) && i + 1 < data.Length && data[i + 1] == 0)
                {
                    if (wideStart[parity] < 0)
                    {
                        wideStart[parity] = offset;
                    }

                    if (wide[parity].Length <= MaxText)
                    {
                        wide[parity].Append((char)b);
                    }
                }
                else
                {
                    CloseWide(parity, offset);
                }
            }

            if (batch.Count > 0)
            {
                report([.. batch]);
                batch.Clear();
            }
        }

        if (asciiStart >= 0)
        {
            Emit(asciiStart, ascii, source.Length, false);
        }

        CloseWide(0, source.Length);
        CloseWide(1, source.Length);
        if (batch.Count > 0)
        {
            report([.. batch]);
        }

        return found;
    }
}

/// <summary>Byte-pattern search over a <see cref="HexSource"/>, chunked so it never holds the file in memory.</summary>
public static class HexSearch
{
    private const int Chunk = 1024 * 1024;

    /// <summary>
    /// Finds the next (or previous) occurrence of <paramref name="pattern"/> strictly after
    /// (or before) <paramref name="from"/>, wrapping around once. Returns -1 when absent.
    /// </summary>
    public static long Find(HexSource source, byte[] pattern, long from, bool forward, bool ignoreCase, CancellationToken token)
    {
        if (pattern.Length == 0 || source.Length < pattern.Length)
        {
            return -1;
        }

        var needle = ignoreCase ? Fold(pattern) : pattern;
        var last = source.Length - pattern.Length; // highest valid match start

        if (forward)
        {
            var start = from + 1;
            var hit = start <= last ? Scan(source, needle, start, last, true, ignoreCase, token) : -1;
            return hit >= 0 || from < 0 ? hit : Scan(source, needle, 0, Math.Min(from, last), true, ignoreCase, token);
        }

        var begin = Math.Min(from - 1, last);
        var found = begin >= 0 ? Scan(source, needle, 0, begin, false, ignoreCase, token) : -1;
        return found >= 0 || from > last ? found : Scan(source, needle, from, last, false, ignoreCase, token);
    }

    /// <summary>Searches match starts in [<paramref name="lo"/>, <paramref name="hi"/>] in the given direction.</summary>
    private static long Scan(HexSource source, byte[] needle, long lo, long hi, bool forward, bool ignoreCase, CancellationToken token)
    {
        var overlap = needle.Length - 1;

        if (forward)
        {
            for (var pos = lo; pos <= hi; pos += Chunk)
            {
                token.ThrowIfCancellationRequested();
                var span = (int)Math.Min(Chunk, hi - pos + 1);
                var data = source.Read(pos, span + overlap);
                var index = IndexOf(data, needle, span, ignoreCase, false);
                if (index >= 0)
                {
                    return pos + index;
                }
            }

            return -1;
        }

        for (var end = hi; end >= lo; end -= Chunk)
        {
            token.ThrowIfCancellationRequested();
            var start = Math.Max(lo, end - Chunk + 1);
            var span = (int)(end - start + 1);
            var data = source.Read(start, span + overlap);
            var index = IndexOf(data, needle, span, ignoreCase, true);
            if (index >= 0)
            {
                return start + index;
            }
        }

        return -1;
    }

    /// <summary>First (or last) match whose start is below <paramref name="starts"/>.</summary>
    private static int IndexOf(byte[] data, byte[] needle, int starts, bool ignoreCase, bool last)
    {
        if (!ignoreCase)
        {
            var window = data.AsSpan(0, Math.Min(data.Length, starts + needle.Length - 1));
            return last ? window.LastIndexOf(needle) : window.IndexOf(needle);
        }

        // The needle is already folded to lower case; jump between candidates of its first byte
        // (vectorized) instead of testing every position.
        var limit = Math.Min(starts, data.Length - needle.Length + 1);
        if (limit <= 0)
        {
            return -1;
        }

        var lower = needle[0];
        var upper = lower is >= (byte)'a' and <= (byte)'z' ? (byte)(lower - 32) : lower;
        var haystack = data.AsSpan(0, limit);
        var offset = last ? limit : 0;

        while (true)
        {
            int rel;
            if (last)
            {
                rel = haystack[..offset].LastIndexOfAny(lower, upper);
                if (rel < 0)
                {
                    return -1;
                }
            }
            else
            {
                rel = haystack[offset..].IndexOfAny(lower, upper);
                if (rel < 0)
                {
                    return -1;
                }

                rel += offset;
            }

            var ok = true;
            for (var j = 1; j < needle.Length; j++)
            {
                if (Fold(data[rel + j]) != needle[j])
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                return rel;
            }

            offset = last ? rel : rel + 1;
            if (!last && offset >= limit)
            {
                return -1;
            }
        }
    }

    private static byte Fold(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;

    private static byte[] Fold(byte[] bytes) => [.. bytes.Select(Fold)];

    /// <summary>Parses "DE AD be-ef", "0xDEADBEEF" or "de,ad" into bytes; null when it is not whole hex bytes.</summary>
    public static byte[]? ParseHex(string text)
    {
        var digits = new StringBuilder();
        foreach (var token in text.Split([' ', ',', '-', ':', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            digits.Append(token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token);
        }

        if (digits.Length == 0 || digits.Length % 2 != 0)
        {
            return null;
        }

        try
        {
            return Convert.FromHexString(digits.ToString());
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>Recognises common formats by their leading bytes, for the viewer's header.</summary>
public static class HexSignatures
{
    private static readonly (byte[] Magic, string Name)[] Known =
    [
        ([0x4D, 0x5A], "Windows executable (PE / MZ)"),
        ([0x7F, 0x45, 0x4C, 0x46], "ELF executable"),
        ([0xCF, 0xFA, 0xED, 0xFE], "Mach-O executable"),
        ([0x50, 0x4B, 0x03, 0x04], "ZIP archive (also docx, xlsx, pptx, nupkg, msix, jar)"),
        ([0x52, 0x61, 0x72, 0x21], "RAR archive"),
        ([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C], "7-Zip archive"),
        ([0x1F, 0x8B], "gzip archive"),
        ([0x25, 0x50, 0x44, 0x46], "PDF document"),
        ([0x89, 0x50, 0x4E, 0x47], "PNG image"),
        ([0xFF, 0xD8, 0xFF], "JPEG image"),
        ([0x47, 0x49, 0x46, 0x38], "GIF image"),
        ([0x42, 0x4D], "BMP image"),
        ([0x49, 0x44, 0x33], "MP3 audio (ID3)"),
        ([0x66, 0x4C, 0x61, 0x43], "FLAC audio"),
        ([0x4F, 0x67, 0x67, 0x53], "Ogg container"),
        ([0x1A, 0x45, 0xDF, 0xA3], "Matroska / WebM video"),
        ([0x77, 0x4F, 0x46, 0x46], "WOFF font"),
        ([0x77, 0x4F, 0x46, 0x32], "WOFF2 font"),
        ([0x00, 0x01, 0x00, 0x00], "TrueType font"),
        ([0x4F, 0x54, 0x54, 0x4F], "OpenType font"),
        ([0x53, 0x51, 0x4C, 0x69, 0x74, 0x65, 0x20, 0x66], "SQLite database"),
        ([0x4D, 0x53, 0x43, 0x46], "Cabinet archive"),
        ([0xD0, 0xCF, 0x11, 0xE0], "OLE compound file (legacy Office, MSI)"),
        ([0x00, 0x61, 0x73, 0x6D], "WebAssembly module"),
        ([0xCA, 0xFE, 0xBA, 0xBE], "Java class / Mach-O universal"),
    ];

    public static string? Detect(byte[] head)
    {
        foreach (var (magic, name) in Known)
        {
            if (head.AsSpan().StartsWith(magic))
            {
                return name;
            }
        }

        // RIFF and ISO-BMFF carry their real type a few bytes in.
        return head.Length >= 12 && head.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            ? Encoding.ASCII.GetString(head, 8, 4) switch
            {
                "WAVE" => "WAV audio",
                "AVI " => "AVI video",
                "WEBP" => "WebP image",
                var other => $"RIFF container ({other.Trim()})",
            }
            : head.Length >= 12 && head.AsSpan(4, 4).SequenceEqual("ftyp"u8) ? "MP4 / QuickTime media" : null;
    }
}