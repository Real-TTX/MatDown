using MatDown.Data;
using MatDown.Services.Api;
using MatDown.Services.Downloads;
using MatDown.Services.Indexers;
using MatDown.Services.Library;

namespace MatDown.Tests;

/// <summary>Which indexer is asked for which media type, how sources are recognised, and the pieces of the SABnzbd API and the subscriptions that need no network.</summary>
public sealed class SearchFitTests
{
    [Theory]
    [InlineData(IndexerKind.YouTube, MediaType.Book, false)]
    [InlineData(IndexerKind.YouTube, MediaType.Video, true)]
    [InlineData(IndexerKind.YouTube, MediaType.Audiobook, true)]
    [InlineData(IndexerKind.AnnasArchive, MediaType.Movie, false)]
    [InlineData(IndexerKind.AnnasArchive, MediaType.Book, true)]
    [InlineData(IndexerKind.Newznab, MediaType.Book, true)]
    [InlineData(IndexerKind.InternetArchive, MediaType.Music, true)]
    public void An_indexer_is_asked_only_for_what_it_can_have(IndexerKind kind, MediaType type, bool fits)
        => Assert.Equal(fits, SearchService.Fits(kind, type));

    [Fact]
    public void Without_a_media_type_every_indexer_is_asked()
        => Assert.All(Enum.GetValues<IndexerKind>(), k => Assert.True(SearchService.Fits(k, null)));

    [Theory]
    [InlineData("0123456789abcdef0123456789ABCDEF", DownloadKind.AnnasArchive)]
    [InlineData("https://annas-archive.org/md5/0123456789abcdef0123456789abcdef", DownloadKind.AnnasArchive)]
    [InlineData("https://archive.org/details/some_item-2020", DownloadKind.InternetArchive)]
    [InlineData("https://archive.org/download/some_item/file.pdf", DownloadKind.Http)]
    [InlineData("https://www.youtube.com/watch?v=abc", DownloadKind.YouTube)]
    [InlineData("https://youtu.be/abc", DownloadKind.YouTube)]
    [InlineData("https://indexer.example.com/getnzb/123.nzb?r=key", DownloadKind.Usenet)]
    [InlineData("https://indexer.example.com/api?t=get&id=1", DownloadKind.Usenet)]
    [InlineData("https://example.com/file.zip", DownloadKind.Http)]
    public void A_source_is_recognised(string source, DownloadKind kind) => Assert.Equal(kind, DownloadService.DetectKind(source));

    [Fact]
    public void Nothing_is_no_source() => Assert.Null(DownloadService.DetectKind("  "));

    [Theory]
    [InlineData("500K", 500)]
    [InlineData("5M", 5120)]
    [InlineData("1.5M", 1536)]
    [InlineData("800", 800)]
    [InlineData("", 0)]
    public void The_speed_limit_of_the_SABnzbd_API_is_read(string value, int kbps) => Assert.Equal(kbps, SabnzbdApi.SpeedOf(value));

    [Fact]
    public void An_id_of_the_SABnzbd_API_is_the_token()
    {
        var token = Guid.NewGuid();
        Assert.Equal(token, SabnzbdApi.TokenOf(SabnzbdApi.Prefix + token.ToString("N")));
        Assert.Null(SabnzbdApi.TokenOf("SABnzbd_nzo_nonsense"));
    }

    [Fact]
    public void The_entries_of_a_channel_are_read_also_from_its_tabs()
    {
        const string json = """
            {"_type":"playlist","title":"Channel","entries":[
              {"_type":"playlist","title":"Videos","entries":[
                {"id":"a1","title":"First","url":"https://www.youtube.com/watch?v=a1","timestamp":1700000000},
                {"id":"b2","title":"Second","upload_date":"20240102"}]},
              {"id":"c3","title":"Third","url":"c3"}]}
            """;
        var entries = SubscriptionMonitor.Parse("[youtube:tab] noise\n" + json);
        Assert.Equal(["a1", "b2", "c3"], entries.Select(e => e.Id));
        Assert.Equal("https://www.youtube.com/watch?v=c3", entries[2].Url);
        Assert.Equal(new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc), entries[1].Date);
        Assert.NotNull(entries[0].Date);
    }
}
