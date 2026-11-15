using MatDown.Data;
using MatDown.Services.Ranking;

namespace MatDown.Tests;

/// <summary>The parser of release titles: movies, series, German releases, books, audiobooks, music, groups and suspicious words.</summary>
public sealed class ReleaseParserTests
{
    [Fact]
    public void A_movie_release_says_everything()
    {
        var p = ReleaseParser.Parse("Some.Movie.2024.2160p.UHD.BluRay.x265.HDR.DTS-HD.MA.7.1-GROUP");
        Assert.Equal("Some Movie", p.Title);
        Assert.Equal(2024, p.Year);
        Assert.Equal("2160p", p.Quality);
        Assert.Equal("BluRay", p.Source);
        Assert.Equal("x265", p.Codec);
        Assert.Equal("HDR", p.Hdr);
        Assert.Equal("DTS-HD MA", p.Audio);
        Assert.Equal("GROUP", p.Group);
        Assert.Equal(MediaType.Movie, p.GuessedType);
        Assert.Empty(p.Suspicious);
    }

    [Theory]
    [InlineData("Film.2019.1080p.WEB-DL.DDP5.1.H.264-ABC", "1080p", "WEB-DL", "x264", "DD+", "ABC")]
    [InlineData("Film.2019.720p.WEBRip.x264.AAC-XYZ", "720p", "WEBRip", "x264", "AAC", "XYZ")]
    [InlineData("Film.2019.1080p.BluRay.REMUX.AVC.TrueHD.Atmos-FOO", "1080p", "Remux", "x264", "TrueHD Atmos", "FOO")]
    [InlineData("Film 2019 2160p WEB DV HDR10 HEVC EAC3-BAR", "2160p", "WEB-DL", "x265", "DD+", "BAR")]
    [InlineData("Film.2019.DVDRip.XviD.AC3-OLD", "sd", "DVD", "XviD", "DD", "OLD")]
    public void Video_qualities_sources_codecs_and_audio(string title, string quality, string source, string codec, string audio, string group)
    {
        var p = ReleaseParser.Parse(title);
        Assert.Equal((quality, source, codec, audio, group), (p.Quality, p.Source, p.Codec, p.Audio, p.Group));
        Assert.Equal("Film", p.Title);
        Assert.Equal(2019, p.Year);
    }

    [Fact]
    public void Dolby_vision_with_hdr10_plus()
    {
        Assert.Equal("DV HDR10+", ReleaseParser.Parse("Film.2023.2160p.WEB-DL.DV.HDR10+.H.265-X").Hdr);
        Assert.Null(ReleaseParser.Parse("Dune.Part.Two.2024.1080p.WEB-DL-X").Hdr);
    }

    [Fact]
    public void The_last_plausible_year_counts()
    {
        var odyssey = ReleaseParser.Parse("2001.A.Space.Odyssey.1968.1080p.BluRay.x264-GRP");
        Assert.Equal(1968, odyssey.Year);
        Assert.Equal("2001 A Space Odyssey", odyssey.Title);

        var runner = ReleaseParser.Parse("Blade.Runner.2049.2017.2160p.UHD.BluRay.x265-GRP");
        Assert.Equal(2017, runner.Year);
        Assert.Equal("Blade Runner 2049", runner.Title);
    }

    [Theory]
    [InlineData("Show.Name.S02E05.1080p.WEB.h264-GRP", 2, 5)]
    [InlineData("Show Name 3x07 720p HDTV x264-GRP", 3, 7)]
    [InlineData("Show.Name.S01.COMPLETE.1080p.BluRay.x265-GRP", 1, null)]
    public void Seasons_and_episodes(string title, int season, int? episode)
    {
        var p = ReleaseParser.Parse(title);
        Assert.Equal(season, p.Season);
        Assert.Equal(episode, p.Episode);
        Assert.Equal("Show Name", p.Title);
        Assert.Equal(MediaType.Series, p.GuessedType);
    }

    [Fact]
    public void German_releases_name_their_languages()
    {
        var dl = ReleaseParser.Parse("Der.Film.2020.German.DL.1080p.BluRay.x264-DEFiNE");
        Assert.Equal("Der Film", dl.Title);
        Assert.Contains("de", dl.Languages);
        Assert.Contains("en", dl.Languages);
        Assert.Equal("DEFiNE", dl.Group);

        var german = ReleaseParser.Parse("Der.Film.2020.GERMAN.720p.WEB.x264-GRP");
        Assert.Equal(["de"], german.Languages);

        Assert.Equal(["mul"], ReleaseParser.Parse("Film.2020.MULTi.1080p.WEB.x264-GRP").Languages);

        // "De" inside a title is a word, not the German tag
        Assert.Empty(ReleaseParser.Parse("Film.De.La.Mer.2020.1080p.WEB.x264-GRP").Languages);
    }

    [Fact]
    public void Proper_and_repack()
    {
        Assert.True(ReleaseParser.Parse("Film.2020.PROPER.1080p.WEB.x264-GRP").Proper);
        Assert.True(ReleaseParser.Parse("Film.2020.REPACK.1080p.WEB.x264-GRP").Repack);
        Assert.False(ReleaseParser.Parse("Film.2020.1080p.WEB.x264-GRP").Proper);
    }

    [Fact]
    public void A_book_is_author_title_year_and_format()
    {
        var p = ReleaseParser.Parse("Jane Doe - The Example (2019) [epub]");
        Assert.Equal("Jane Doe - The Example", p.Title);
        Assert.Equal(2019, p.Year);
        Assert.Equal("epub", p.Quality);
        Assert.Equal(MediaType.Book, p.GuessedType);
        Assert.Null(p.Group);

        // the format the indexer gives wins, the media type decides that the quality is a format
        var pdf = ReleaseParser.Parse("Some Book Title", MediaType.Book, ".PDF");
        Assert.Equal("pdf", pdf.Quality);
        Assert.Equal("Some Book Title", pdf.Title);
    }

    [Fact]
    public void Audiobooks_and_music()
    {
        var audiobook = ReleaseParser.Parse("Jane Doe - The Example (Ungekürzt) [m4b]");
        Assert.Equal(MediaType.Audiobook, audiobook.GuessedType);
        Assert.Equal("m4b", audiobook.Quality);

        var flac = ReleaseParser.Parse("Artist - Album (2020) [FLAC]");
        Assert.Equal(MediaType.Music, flac.GuessedType);
        Assert.Equal("flac", flac.Quality);
        Assert.Equal(2020, flac.Year);
        Assert.Equal("Artist - Album", flac.Title);

        Assert.Equal("mp3-320", ReleaseParser.Parse("Artist - Album (2020) [MP3 320]").Quality);
        Assert.Equal("mp3-v0", ReleaseParser.Parse("Artist-Album-2020-MP3-V0", MediaType.Music).Quality);
        Assert.Equal("mp3", ReleaseParser.Parse("Author - Story [mp3 320]", MediaType.Audiobook).Quality);
    }

    [Fact]
    public void Suspicious_words_are_named()
    {
        Assert.Equal(["passworded"], ReleaseParser.Parse("Film.2020.1080p.WEB.x264.PASSWORDED-GRP").Suspicious);
        Assert.Contains("exe", ReleaseParser.Parse("Film.2020.1080p.WEB.x264-GRP.exe").Suspicious);
        Assert.Contains("keygen", ReleaseParser.Parse("Film 2020 1080p incl keygen").Suspicious);
        Assert.Empty(ReleaseParser.Parse("Tool.v2.x64.incl.Keygen-GRP").Suspicious); // software: a keygen is expected there
        Assert.Contains("sample", ReleaseParser.Parse("Film.2020.1080p.WEB.x264-GRP.sample").Suspicious);
    }

    [Fact]
    public void A_title_without_technical_words_stays_whole()
    {
        var p = ReleaseParser.Parse("Just_Some_Name");
        Assert.Equal("Just Some Name", p.Title);
        Assert.Null(p.Quality);
        Assert.Null(p.Year);
        Assert.Null(p.GuessedType);
    }

    [Fact]
    public void A_dash_word_that_is_a_codec_is_no_group()
    {
        Assert.Null(ReleaseParser.Parse("Film.2020.1080p.BluRay-x264").Group);
        Assert.Null(ReleaseParser.Parse("Film 2020 1080p WEB-DL").Group);
    }

    [Fact]
    public void The_given_media_type_wins()
    {
        Assert.Equal(MediaType.Video, ReleaseParser.Parse("A video 1080p", MediaType.Video).GuessedType);
        Assert.Equal("1080p", ReleaseParser.Parse("A video 1080p", MediaType.Video).Quality);
    }
}
