using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Indexers;
using MatDown.Services.Ranking;

namespace MatDown.Tests;

/// <summary>The score of a release against a quality profile: quality order, languages, custom formats, sizes, suspicious words, the minimum.</summary>
public sealed class ReleaseRankerTests
{
    private const long Gb = 1024L * 1024 * 1024;

    private static QualityProfile Movies(int minScore = 0, long maxMb = 0, long minMb = 0, string? languages = null) => new()
    {
        Name = "Movies",
        MediaType = MediaType.Movie,
        Qualities = "2160p,1080p,720p",
        Languages = languages,
        MinScore = minScore,
        MaxSizeMb = maxMb,
        MinSizeMb = minMb,
        RejectSuspicious = true,
    };

    private static (int Score, bool Rejected, IReadOnlyList<ScoreReason> Reasons) Rank(string title, QualityProfile? profile, long size = 0,
        IReadOnlyList<(CustomFormat, int)>? formats = null, string? language = null)
    {
        var release = new ReleaseInfo { Title = title, Size = size, Language = language };
        return ReleaseRanker.Rank(release, ReleaseParser.Parse(title, profile?.MediaType), profile, formats ?? []);
    }

    [Fact]
    public void The_place_in_the_profile_gives_the_points()
    {
        Assert.Equal(100, Rank("Film.2020.2160p.WEB.x265-G", Movies()).Score);
        Assert.Equal(85, Rank("Film.2020.1080p.WEB.x265-G", Movies()).Score);
        Assert.Equal(70, Rank("Film.2020.720p.WEB.x265-G", Movies()).Score);
        Assert.Equal(10, ReleaseRanker.PointsOf(20));
    }

    [Fact]
    public void A_known_quality_the_profile_does_not_want_is_refused()
    {
        var (score, rejected, reasons) = Rank("Film.2020.480p.WEB.x264-G", Movies());
        Assert.True(rejected);
        Assert.Equal(0, score);
        Assert.Contains(reasons, r => r.Rejects && r.Text == Text.T("Ranking.QualityNotWanted", "480p"));
    }

    [Fact]
    public void An_unknown_quality_is_not_refused()
    {
        var (score, rejected, _) = Rank("Film without anything", Movies());
        Assert.False(rejected);
        Assert.Equal(0, score);
    }

    [Fact]
    public void Sizes_outside_the_limits_are_refused()
    {
        var large = Rank("Film.2020.1080p.WEB.x264-G", Movies(maxMb: 10_240), size: 12 * Gb);
        Assert.True(large.Rejected);
        Assert.Contains(large.Reasons, r => r.Rejects && r.Text == Text.T("Ranking.TooLarge", "12 GB", "10 GB"));

        Assert.True(Rank("Film.2020.1080p.WEB.x264-G", Movies(minMb: 1024), size: 100 * 1024 * 1024).Rejected);
        Assert.False(Rank("Film.2020.1080p.WEB.x264-G", Movies(minMb: 1024, maxMb: 10_240), size: 4 * Gb).Rejected);
        Assert.False(Rank("Film.2020.1080p.WEB.x264-G", Movies(maxMb: 1), size: 0).Rejected); // size unknown: not judged
    }

    [Fact]
    public void Custom_formats_add_their_points_and_negated_ones_count_when_they_do_not_match()
    {
        var x265 = new CustomFormat { Name = "x265", Pattern = @"\b(x265|hevc)\b" };
        var notGerman = new CustomFormat { Name = "Not German", Pattern = @"\bgerman\b", Negate = true };
        var formats = new List<(CustomFormat, int)> { (x265, 10), (notGerman, -30) };

        Assert.Equal(85 + 10 - 30, Rank("Film.2020.1080p.WEB.x265-G", Movies(), formats: formats).Score);
        Assert.Equal(85 + 10, Rank("Film.2020.German.1080p.WEB.x265-G", Movies(), formats: formats).Score);
        Assert.Equal(85, Rank("Film.2020.German.1080p.WEB.x264-G", Movies(), formats: formats).Score);
    }

    [Fact]
    public void The_minimum_score_refuses()
    {
        var cam = new CustomFormat { Name = "CAM", Pattern = @"\b(cam|ts)\b" };
        var (score, rejected, reasons) = Rank("Film.2020.1080p.CAM.x264-G", Movies(minScore: 0), formats: [(cam, -1000)]);
        Assert.True(rejected);
        Assert.Equal(85 - 1000, score);
        Assert.Contains(reasons, r => r.Rejects && r.Text == Text.T("Ranking.BelowMinimum", score, 0));
    }

    [Fact]
    public void A_broken_or_slow_pattern_is_named_and_ignored()
    {
        var broken = new CustomFormat { Name = "Broken", Pattern = "([a-z" };
        var (score, rejected, reasons) = Rank("Film.2020.1080p.WEB.x264-G", Movies(), formats: [(broken, 50)]);
        Assert.False(rejected);
        Assert.Equal(85, score);
        Assert.Contains(reasons, r => r.Text == Text.T("Ranking.PatternBroken", "Broken"));

        // catastrophic backtracking: stopped by the timeout, the search goes on
        var slow = new CustomFormat { Name = "Slow", Pattern = "^(a+)+$" };
        var title = new string('a', 40) + "!";
        var result = ReleaseRanker.Rank(new ReleaseInfo { Title = title }, ReleaseParser.Parse(title), Movies(), [(slow, 50)]);
        Assert.Contains(result.Reasons, r => r.Text == Text.T("Ranking.PatternSlow", "Slow"));
        Assert.DoesNotContain(result.Reasons, r => r.Text == "Slow");
    }

    [Fact]
    public void Suspicious_releases_are_refused_by_the_profile_only()
    {
        Assert.True(Rank("Film.2020.1080p.WEB.x264.PASSWORDED-G", Movies()).Rejected);
        var flagged = Rank("Film.2020.1080p.WEB.x264.PASSWORDED-G", null);
        Assert.False(flagged.Rejected);
        Assert.Contains(flagged.Reasons, r => r.Text == Text.T("Ranking.Suspicious", "passworded"));
    }

    [Fact]
    public void Wanted_languages_add_points_and_others_take_some()
    {
        var profile = Movies(languages: "de,en");
        Assert.Equal(85 + 20, Rank("Film.2020.German.1080p.WEB.x264-G", profile).Score);
        Assert.Equal(85 + 10, Rank("Film.2020.English.1080p.WEB.x264-G", profile).Score);
        Assert.Equal(85 - 50, Rank("Film.2020.French.1080p.WEB.x264-G", profile).Score);
        Assert.Equal(85, Rank("Film.2020.MULTi.1080p.WEB.x264-G", profile).Score);
        Assert.Equal(85, Rank("Film.2020.1080p.WEB.x264-G", profile).Score); // nothing said: nothing counted

        // the language of the indexer (Anna's Archive) counts too
        var books = new QualityProfile { Name = "Books", MediaType = MediaType.Book, Qualities = "epub,pdf", Languages = "de,en" };
        Assert.Equal(100 + 20, Rank("Ein Buch [epub]", books, language: "de").Score);
        Assert.Equal(85 + 10, Rank("A Book [pdf]", books, language: "eng").Score);
    }

    [Fact]
    public void Proper_counts_unless_a_custom_format_is_about_it()
    {
        Assert.Equal(90, Rank("Film.2020.PROPER.1080p.WEB.x264-G", Movies()).Score);
        var proper = new CustomFormat { Name = "Proper", Pattern = @"\b(proper|repack)\b" };
        Assert.Equal(85 + 7, Rank("Film.2020.PROPER.1080p.WEB.x264-G", Movies(), formats: [(proper, 7)]).Score);
    }

    [Fact]
    public void Without_a_profile_the_order_of_the_media_type_counts()
    {
        Assert.Equal(100, Rank("Film.2020.2160p.WEB.x264-G", null).Score);
        Assert.Equal(85, Rank("Film.2020.1080p.WEB.x264-G", null).Score);
        Assert.False(Rank("Film.2020.480p.WEB.x264-G", null).Rejected);
    }

    [Fact]
    public void An_mp3_quality_counts_as_mp3_in_a_list_that_only_knows_mp3()
    {
        var audio = new QualityProfile { Name = "Audiobooks", MediaType = MediaType.Audiobook, Qualities = "m4b,mp3" };
        var release = new ReleaseInfo { Title = "Artist - Album [MP3 320]" };
        var parsed = ReleaseParser.Parse(release.Title, MediaType.Music);
        Assert.Equal("mp3-320", parsed.Quality);
        Assert.Equal(85, ReleaseRanker.Rank(release, parsed, audio, []).Score);
    }

    [Theory]
    [InlineData("eng", "en")]
    [InlineData("German", "de")]
    [InlineData("[fr]", "fr")]
    [InlineData("xx", "xx")]
    [InlineData("klingon", null)]
    public void Language_codes(string given, string? code) => Assert.Equal(code, ReleaseRanker.LanguageCode(given));

    [Fact]
    public void Sizes_are_written_the_same_in_every_language()
    {
        Assert.Equal("12 GB", ReleaseRanker.Bytes(12 * Gb));
        Assert.Equal("1.5 MB", ReleaseRanker.Bytes(1536 * 1024));
        Assert.Equal("512 B", ReleaseRanker.Bytes(512));
    }
}
