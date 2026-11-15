using System.Text;
using MatDown.Services.Downloads.Usenet;

namespace MatDown.Tests;

/// <summary>The NZB parser: meta values, files and segments, the names from the subjects, broken and hostile files.</summary>
public sealed class NzbParserTests
{
    private const string Sample = """
        <?xml version="1.0" encoding="utf-8"?>
        <!DOCTYPE nzb PUBLIC "-//newzBin//DTD NZB 1.1//EN" "http://www.newzbin.com/DTD/nzb/nzb-1.1.dtd">
        <nzb xmlns="http://www.newzbin.com/DTD/2003/nzb">
          <head>
            <meta type="title">Some Example 2024</meta>
            <meta type="password">secret</meta>
            <meta type="category">Movies</meta>
          </head>
          <file poster="poster@example.com" date="1700000000" subject="[1/3] - &quot;example.part01.rar&quot; yEnc (1/2)">
            <groups><group>alt.binaries.test</group></groups>
            <segments>
              <segment bytes="750000" number="2">part2@example</segment>
              <segment bytes="760000" number="1">&lt;part1@example&gt;</segment>
              <segment bytes="760000" number="1">part1@example</segment>
            </segments>
          </file>
          <file poster="poster@example.com" date="1700000000" subject="example.vol03+04.par2 yEnc (1/1)">
            <groups><group>alt.binaries.test</group></groups>
            <segments><segment bytes="1000" number="1">par@example</segment></segments>
          </file>
          <file poster="poster@example.com" date="1700000000" subject="no name here">
            <groups><group>alt.binaries.test</group></groups>
            <segments />
          </file>
        </nzb>
        """;

    private static NzbDocument Parse(string xml) => NzbParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)));

    [Fact]
    public void Meta_files_and_segments_are_read()
    {
        var nzb = Parse(Sample);
        Assert.Equal("Some Example 2024", nzb.Meta["title"]);
        Assert.Equal("secret", nzb.Meta["password"]);

        // the file without segments is left out
        Assert.Equal(2, nzb.Files.Count);
        var rar = nzb.Files[0];
        Assert.Equal("example.part01.rar", rar.FileName);
        Assert.Equal(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc), rar.Date);
        Assert.Equal(["alt.binaries.test"], rar.Groups);

        // sorted by number, a doubled segment once, angle brackets gone
        Assert.Equal([1, 2], rar.Segments.Select(s => s.Number));
        Assert.Equal("part1@example", rar.Segments[0].MessageId);
        Assert.Equal(1_510_000, rar.Bytes);

        var par = nzb.Files[1];
        Assert.Equal("example.vol03+04.par2", par.FileName);
        Assert.True(par.IsPar2);
        Assert.True(par.IsRecoveryVolume);
        Assert.False(rar.IsRecoveryVolume);
        Assert.Equal(1_511_000, nzb.TotalBytes);
    }

    [Fact]
    public void An_nzb_without_namespace_works_too()
    {
        var nzb = Parse("""<nzb><file subject="a.mkv yEnc (1/1)"><segments><segment bytes="5" number="1">x@y</segment></segments></file></nzb>""");
        Assert.Equal("a.mkv", Assert.Single(nzb.Files).FileName);
        Assert.Empty(nzb.Meta);
    }

    [Theory]
    [InlineData("[01/10] - \"movie.mkv\" yEnc (1/99)", "movie.mkv")]
    [InlineData("Re: some post - movie.part02.rar yEnc (3/50)", "movie.part02.rar")]
    [InlineData("archive.7z.001 (1/5) yEnc", "archive.7z.001")]
    [InlineData("just some words", "just some words")]
    [InlineData("\"bad/name?.txt\"", "badname.txt")]
    [InlineData("???", "file007")]
    public void The_name_comes_from_the_subject(string subject, string expected) => Assert.Equal(expected, NzbParser.FileNameOf(subject, 7));

    [Fact]
    public void Two_files_with_the_same_name_get_a_number()
    {
        var nzb = Parse("""
            <nzb><file subject="&quot;a.bin&quot;"><segments><segment bytes="1" number="1">1@x</segment></segments></file>
            <file subject="&quot;a.bin&quot;"><segments><segment bytes="1" number="1">2@x</segment></segments></file></nzb>
            """);
        Assert.Equal(["a.bin", "a (2).bin"], nzb.Files.Select(f => f.FileName));
    }

    [Theory]
    [InlineData("not xml at all")]
    [InlineData("<html><body>Sign in</body></html>")]
    [InlineData("<nzb><file>")]
    public void Something_else_than_an_nzb_is_refused(string text) => Assert.Throws<FormatException>(() => Parse(text));

    [Fact]
    public void External_entities_are_never_resolved()
    {
        var file = Path.GetTempFileName();
        File.WriteAllText(file, "TOP-SECRET");
        try
        {
            var xml = $"""<?xml version="1.0"?><!DOCTYPE nzb [<!ENTITY x SYSTEM "file:///{file.Replace('\\', '/')}">]><nzb><head><meta type="title">&x;</meta></head></nzb>""";
            var outcome = Record.Exception(() => Parse(xml));
            Assert.True(outcome is FormatException || outcome is null);
            if (outcome is null)
            {
                Assert.DoesNotContain("TOP-SECRET", string.Join(" ", Parse(xml).Meta.Values), StringComparison.Ordinal);
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("x.vol00+01.par2", 1)]
    [InlineData("x.vol07+08.PAR2", 8)]
    [InlineData("x.par2", null)]
    [InlineData("x.rar", null)]
    public void Recovery_blocks_come_from_the_name(string name, int? blocks) => Assert.Equal(blocks, NzbParser.RecoveryBlocks(name));
}
