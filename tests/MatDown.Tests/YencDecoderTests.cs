using System.Globalization;
using System.Text;
using MatDown.Services.Downloads.Usenet;

namespace MatDown.Tests;

/// <summary>The yEnc decoder against a small encoder of the test: every byte value, escapes, parts and their offsets, the checksums.</summary>
public sealed class YencDecoderTests
{
    [Fact]
    public void Crc32_is_the_standard_one() => Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));

    [Fact]
    public void Every_byte_value_survives_a_round_trip()
    {
        var data = Enumerable.Range(0, 4096).Select(i => (byte)(i % 256)).ToArray();
        var body = YencTestEncoder.Encode(data, 0, data.Length, "all.bin", data.Length, part: 0);
        var output = new byte[body.Length];

        var part = YencDecoder.Decode(body, output);
        Assert.Equal("all.bin", part.Name);
        Assert.Equal(data.Length, part.FileSize);
        Assert.Equal(0, part.Offset);
        Assert.Equal(data, output[..part.Length]);
        Assert.True(part.CrcOk);
        Assert.True(part.SizeOk);
    }

    [Fact]
    public void A_part_knows_where_it_belongs()
    {
        var data = new byte[3000];
        new Random(7).NextBytes(data);
        var body = YencTestEncoder.Encode(data, 1000, 1000, "file name with spaces.mkv", data.Length, part: 2);
        var output = new byte[body.Length];

        var part = YencDecoder.Decode(body, output);
        Assert.Equal("file name with spaces.mkv", part.Name);
        Assert.Equal(2, part.Part);
        Assert.Equal(1000, part.Offset);
        Assert.Equal(2000, part.End);
        Assert.Equal(data[1000..2000], output[..part.Length]);
        Assert.True(part.CrcOk);
    }

    [Fact]
    public void A_damaged_part_fails_its_checksum()
    {
        var data = Encoding.ASCII.GetBytes("hello yEnc world, some data to encode");
        var body = YencTestEncoder.Encode(data, 0, data.Length, "a.txt", data.Length, part: 1);
        var text = Encoding.Latin1.GetString(body);
        var damaged = Encoding.Latin1.GetBytes(text.Replace((char)('h' + 42), (char)('j' + 42)));
        Assert.False(YencDecoder.Decode(damaged, new byte[damaged.Length]).CrcOk);

        // cut before =yend: never correct
        var cut = Encoding.Latin1.GetBytes(text[..text.IndexOf("=yend", StringComparison.Ordinal)]);
        Assert.False(YencDecoder.Decode(cut, new byte[cut.Length]).CrcOk);
    }

    [Fact]
    public void A_body_that_is_no_yenc_is_refused()
        => Assert.Throws<YencException>(() => YencDecoder.Decode("begin 644 file.txt\n#86)C\n`\nend\n"u8, new byte[64]));
}

/// <summary>A small yEnc encoder for the tests (lines of 128, escapes of NUL, LF, CR and =, a tab or space at the end of a line).</summary>
internal static class YencTestEncoder
{
    /// <summary>The body of an article with <paramref name="length"/> bytes of <paramref name="data"/> from <paramref name="offset"/>; part 0 = a single-part post.</summary>
    public static byte[] Encode(byte[] data, int offset, int length, string name, long fileSize, int part)
    {
        var slice = data.AsSpan(offset, length);
        var output = new MemoryStream();
        void Line(string text) => output.Write(Encoding.Latin1.GetBytes(text + "\r\n"));

        Line(part > 0 ? $"=ybegin part={part} line=128 size={fileSize} name={name}" : $"=ybegin line=128 size={fileSize} name={name}");
        if (part > 0)
        {
            Line($"=ypart begin={offset + 1} end={offset + length}");
        }

        var column = 0;
        for (var i = 0; i < slice.Length; i++)
        {
            var c = (byte)((slice[i] + 42) & 0xFF);
            var last = column >= 127 || i == slice.Length - 1;
            if (c is 0 or 10 or 13 or 61 || ((c is 9 or 32) && (column == 0 || last)))
            {
                output.WriteByte((byte)'=');
                output.WriteByte((byte)((c + 64) & 0xFF));
                column += 2;
            }
            else
            {
                output.WriteByte(c);
                column++;
            }

            if (column >= 128 && i < slice.Length - 1)
            {
                output.Write("\r\n"u8);
                column = 0;
            }
        }

        output.Write("\r\n"u8);
        var crc = Crc32.Compute(slice).ToString("x8", CultureInfo.InvariantCulture);
        Line(part > 0 ? $"=yend size={length} part={part} pcrc32={crc}" : $"=yend size={length} crc32={crc}");
        return output.ToArray();
    }
}
