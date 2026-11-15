using System.Globalization;
using System.Text;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>
/// What one yEnc article holds: the name and the size of the whole file (from <c>=ybegin</c>), the part and where it belongs (<c>=ypart begin= end=</c>, here
/// 0-based), the number of decoded bytes written to the output, and whether the checksum of the part (<c>pcrc32</c>, or <c>crc32</c> of a single part) matched.
/// </summary>
public sealed record YencPart(string? Name, long FileSize, int Part, long Offset, long End, int Length, uint? ExpectedCrc, uint ActualCrc)
{
    /// <summary>No checksum given, or it matched.</summary>
    public bool CrcOk => ExpectedCrc is null || ExpectedCrc == ActualCrc;

    /// <summary>The size of the part from its header (<c>end - begin + 1</c>) matches what was decoded.</summary>
    public bool SizeOk => End <= Offset || End - Offset == Length;
}

/// <summary>A body that is not yEnc (no <c>=ybegin</c> line) or is cut short.</summary>
public sealed class YencException(string message) : Exception(message);

/// <summary>
/// Decodes yEnc articles (yenc.org, version 1.3): the lines between <c>=ybegin</c> (and <c>=ypart</c>) and <c>=yend</c> carry every byte plus 42, a critical
/// byte escaped as <c>=</c> followed by the byte plus 64; line breaks are not data.
/// </summary>
public static class YencDecoder
{
    /// <summary>
    /// Decodes the body of an article (dot-unstuffed, with its line breaks) into <paramref name="output"/>, which must be at least as long as the body.
    /// Throws <see cref="YencException"/> when the body is no yEnc.
    /// </summary>
    public static YencPart Decode(ReadOnlySpan<byte> body, Span<byte> output)
    {
        string? name = null;
        long size = 0, begin = 0, end = 0;
        int part = 0, written = 0;
        uint? partCrc = null, fileCrc = null;
        var seenBegin = false;
        var seenEnd = false;
        var crc = Crc32.Start;

        while (body.Length > 0)
        {
            var newline = body.IndexOf((byte)'\n');
            var line = newline < 0 ? body : body[..newline];
            body = newline < 0 ? [] : body[(newline + 1)..];
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            if (line.StartsWith("=ybegin "u8))
            {
                var header = Encoding.Latin1.GetString(line);
                size = Long(header, "size") ?? 0;
                part = (int)(Long(header, "part") ?? 0);
                name = Name(header);
                seenBegin = true;
                continue;
            }

            if (!seenBegin)
            {
                continue; // text before the article (some posters add a line)
            }

            if (line.StartsWith("=ypart "u8))
            {
                var header = Encoding.Latin1.GetString(line);
                begin = Math.Max(0, (Long(header, "begin") ?? 1) - 1);
                end = Long(header, "end") ?? 0;
                continue;
            }

            if (line.StartsWith("=yend"u8))
            {
                var trailer = Encoding.Latin1.GetString(line);
                partCrc = Hex(trailer, "pcrc32");
                fileCrc = Hex(trailer, "crc32");
                seenEnd = true;
                break;
            }

            var start = written;
            for (var i = 0; i < line.Length; i++)
            {
                var b = line[i];
                if (b == (byte)'=')
                {
                    if (++i >= line.Length)
                    {
                        break; // an escape at the end of a line is broken: the byte is lost (par2 repairs it)
                    }

                    output[written++] = unchecked((byte)(line[i] - 106));
                }
                else
                {
                    output[written++] = unchecked((byte)(b - 42));
                }
            }

            crc = Crc32.Update(crc, output[start..written]);
        }

        if (!seenBegin)
        {
            throw new YencException("The article is not yEnc.");
        }

        // a single-part file has no =ypart: it starts at 0 and its crc32 is the checksum of the part
        if (end == 0)
        {
            end = written;
        }

        var expected = partCrc ?? (part <= 1 && begin == 0 ? fileCrc : null);
        if (!seenEnd)
        {
            expected = ~Crc32.Finish(crc); // an article cut before =yend never passes the check
        }

        return new YencPart(name, size, part, begin, end, written, expected, Crc32.Finish(crc));
    }

    private static long? Long(string header, string key)
    {
        var value = Value(header, key);
        return value is not null && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static uint? Hex(string header, string key)
    {
        var value = Value(header, key);
        return value is not null && uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>The value of <c>key=</c> up to the next space (the keys of the header are separated by spaces).</summary>
    private static string? Value(string header, string key)
    {
        var index = 0;
        while ((index = header.IndexOf(key + "=", index, StringComparison.Ordinal)) >= 0)
        {
            // a whole key: at the start or after a space (pcrc32 contains crc32)
            if (index == 0 || header[index - 1] == ' ')
            {
                var start = index + key.Length + 1;
                var stop = header.IndexOf(' ', start);
                return (stop < 0 ? header[start..] : header[start..stop]).Trim();
            }

            index += key.Length;
        }

        return null;
    }

    /// <summary>The name is the last key of <c>=ybegin</c> and may contain spaces: everything after <c>name=</c>.</summary>
    private static string? Name(string header)
    {
        var index = header.IndexOf(" name=", StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        var name = header[(index + 6)..].Trim();
        return name.Length == 0 ? null : name;
    }
}

/// <summary>CRC-32 (IEEE 802.3, the checksum of yEnc and of zip), table driven.</summary>
public static class Crc32
{
    public const uint Start = 0xFFFFFFFF;

    private static readonly uint[] Table = CreateTable();

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    public static uint Finish(uint crc) => crc ^ 0xFFFFFFFF;

    public static uint Compute(ReadOnlySpan<byte> data) => Finish(Update(Start, data));

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
