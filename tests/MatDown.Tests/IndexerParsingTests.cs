using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Indexers;

namespace MatDown.Tests;

/// <summary>The answers of the indexers, read without a network: Newznab RSS and errors, the advanced search of the Internet Archive, a search page of Anna's Archive, yt-dlp.</summary>
public sealed class IndexerParsingTests
{
    private static readonly Indexer Geek = new() { Id = 7, Name = "Geek", Kind = IndexerKind.Newznab, Url = "https://api.example.com", Priority = 10 };

    private const string Feed = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0" xmlns:atom="http://www.w3.org/2005/Atom" xmlns:newznab="http://www.newznab.com/DTD/2010/feeds/attributes/">
          <channel>
            <title>example</title>
            <item>
              <title>Some.Movie.2024.1080p.WEB-DL.x264-GRP</title>
              <guid isPermaLink="true">https://example.com/details/abc</guid>
              <link>https://api.example.com/api?t=get&amp;id=abc&amp;apikey=0123456789abcdef0123456789abcdef</link>
              <comments>https://example.com/details/abc#comments</comments>
              <pubDate>Sat, 01 Jun 2024 10:00:00 +0000</pubDate>
              <category>Movies &gt; HD</category>
              <enclosure url="https://api.example.com/api?t=get&amp;id=abc&amp;apikey=0123456789abcdef0123456789abcdef" length="4294967296" type="application/x-nzb" />
              <newznab:attr name="category" value="2000" />
              <newznab:attr name="category" value="2040" />
              <newznab:attr name="size" value="4294967296" />
              <newznab:attr name="grabs" value="123" />
              <newznab:attr name="usenetdate" value="Fri, 31 May 2024 22:00:00 +0000" />
            </item>
            <item>
              <title>Jane Doe - The Example (2019) [epub]</title>
              <link>https://api.example.com/api?t=get&amp;id=def</link>
              <newznab:attr name="size" value="1048576" />
              <newznab:attr name="author" value="Jane Doe" />
              <newznab:attr name="year" value="2019" />
            </item>
            <item><title>no link</title></item>
          </channel>
        </rss>
        """;

    [Fact]
    public void A_newznab_feed_becomes_releases()
    {
        var releases = NewznabSource.ParseFeed(Feed, Geek);
        Assert.Equal(2, releases.Count);
        var movie = releases[0];
        Assert.Equal("Some.Movie.2024.1080p.WEB-DL.x264-GRP", movie.Title);
        Assert.Equal(DownloadKind.Usenet, movie.DownloadKind);
        Assert.Equal(4294967296L, movie.Size);
        Assert.Equal(123, movie.Grabs);
        Assert.Equal("2000,2040", movie.Categories);
        Assert.Equal(new DateTime(2024, 5, 31, 22, 0, 0, DateTimeKind.Utc), movie.PublishDate);
        Assert.StartsWith("https://api.example.com/api?t=get&id=abc", movie.Source, StringComparison.Ordinal);
        Assert.Equal("https://example.com/details/abc#comments", movie.InfoUrl);
        Assert.Equal((7L, "Geek", 10), (movie.IndexerId, movie.IndexerName, movie.IndexerPriority));

        var book = releases[1];
        Assert.Equal(("Jane Doe", 2019, 1048576L), (book.Author, book.Year, book.Size));
    }

    [Theory]
    [InlineData("100", "Search.Error.WrongKey")]
    [InlineData("101", "Search.Error.WrongKey")]
    [InlineData("500", "Search.Error.Limit")]
    public void Newznab_errors_are_worded(string code, string key)
    {
        var xml = $"""<?xml version="1.0" encoding="UTF-8"?><error code="{code}" description="Incorrect user credentials"/>""";
        var ex = Assert.Throws<IndexerException>(() => NewznabSource.ParseFeed(xml, Geek));
        Assert.Equal(Text.T(key, "Geek"), ex.Message);
    }

    [Fact]
    public void Another_newznab_error_keeps_its_description_without_a_key()
    {
        var xml = """<error code="201" description="Incorrect parameter apikey=0123456789abcdef0123456789abcdef"/>""";
        var ex = Assert.Throws<IndexerException>(() => NewznabSource.ParseFeed(xml, Geek));
        Assert.DoesNotContain("0123456789abcdef", ex.Message, StringComparison.Ordinal);
        Assert.Contains("201", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_address_of_a_call_carries_the_key_but_a_page_address_does_not()
    {
        var url = NewznabSource.ApiUrl(new Indexer { Name = "Geek", Url = "https://api.example.com/", ApiPath = "api/v2" }, "secret", [("t", "search"), ("q", "a b"), ("cat", null)]);
        Assert.Equal("https://api.example.com/api/v2?t=search&q=a%20b&apikey=secret", url);
        Assert.Equal("https://example.com/details/abc?x=1", NewznabSource.StripKey("https://example.com/details/abc?apikey=secret&x=1"));
        Assert.Throws<IndexerException>(() => NewznabSource.ApiUrl(new Indexer { Name = "Empty" }, null, []));
    }

    [Fact]
    public void Newznab_caps_name_categories_and_searches()
    {
        const string caps = """
            <caps>
              <server title="example" />
              <searching>
                <search available="yes" supportedParams="q" />
                <tv-search available="yes" supportedParams="q,season,ep" />
                <movie-search available="no" />
                <book-search available="yes" supportedParams="q,author,title" />
              </searching>
              <categories>
                <category id="2000" name="Movies"><subcat id="2040" name="HD" /></category>
                <category id="7000" name="Books"><subcat id="7020" name="Ebook" /></category>
              </categories>
            </caps>
            """;
        var parsed = NewznabSource.ParseCaps(caps);
        Assert.Equal(["search", "tv-search", "book-search"], parsed.Searches);
        Assert.Equal(2, parsed.Categories.Count);
        Assert.Equal("HD", parsed.Categories[0].Subcategories.Single().Name);

        var back = NewznabSource.ParseCapsOrNull(NewznabSource.CapsJson(parsed))!;
        Assert.True(back.Can("book-search"));
        Assert.False(back.Can("movie-search"));
        Assert.Null(NewznabSource.ParseCapsOrNull("not json"));
    }

    [Fact]
    public void The_internet_archive_answers_items()
    {
        const string json = """
            {"responseHeader":{"status":0},"response":{"numFound":2,"start":0,"docs":[
              {"identifier":"example_book_1923","title":"An Example Book","creator":["Jane Doe","John Roe"],"year":"1923","mediatype":"texts",
               "downloads":5321,"item_size":10485760,"format":["Abbyy GZ","EPUB","Text PDF"],"language":["eng"],"publicdate":"2010-03-04T05:06:07Z"},
              {"identifier":"example film","title":"A Film","mediatype":"movies","format":"MPEG4","year":1950}
            ]}}
            """;
        var ia = new Indexer { Id = 3, Name = "Archive", Kind = IndexerKind.InternetArchive };
        var books = InternetArchiveSource.Parse(json, ia, MediaType.Book);
        Assert.Equal(2, books.Count);
        var book = books[0];
        Assert.Equal(("example_book_1923", "An Example Book [epub]", "Jane Doe", 1923), (book.Source, book.Title, book.Author, book.Year));
        Assert.Equal((10485760L, 5321, "en", "epub"), (book.Size, book.Grabs, book.Language, book.Format));
        Assert.Equal("https://archive.org/details/example_book_1923", book.InfoUrl);
        Assert.Equal(DownloadKind.InternetArchive, book.DownloadKind);
        Assert.Equal("https://archive.org/details/example%20film", books[1].InfoUrl);

        var films = InternetArchiveSource.Parse(json, ia, MediaType.Movie);
        Assert.Equal("mp4", films[1].Format);

        Assert.Throws<IndexerException>(() => InternetArchiveSource.Parse("{\"error\":\"x\"}", ia, null));
    }

    [Fact]
    public void The_search_of_the_internet_archive_narrows_by_media_type()
    {
        var url = InternetArchiveSource.SearchUrl(new Indexer { Name = "Archive" }, new SearchQuery("moby dick", MediaType.Book, Limit: 20));
        Assert.StartsWith("https://archive.org/advancedsearch.php?q=", url, StringComparison.Ordinal);
        Assert.Contains(Uri.EscapeDataString("(moby AND dick) AND mediatype:(texts)"), url, StringComparison.Ordinal);
        Assert.Equal(@"a\:b AND c", InternetArchiveSource.AllWords(" a:b  c "));
        Assert.Contains("rows=20", url, StringComparison.Ordinal);
        Assert.Contains("output=json", url, StringComparison.Ordinal);
    }

    /// <summary>A synthetic page with the structure of a search page of Anna's Archive (two results, the second inside a comment like the ones loaded later).</summary>
    private const string AnnasPage = """
        <html><body><main>
        <div class="h-[125] flex">
          <a href="/md5/0123456789abcdef0123456789abcdef" class="js-vim-focus custom-a flex items-center">
            <div class="cover"><img src="https://covers.example.org/abc.jpg" alt=""></div>
            <div class="relative top-[-1] pl-4 grow overflow-hidden">
              <div class="line-clamp-[2] text-xs text-gray-500">German [de], .epub, 🚀/lgli, 1.5MB, 📘 Book (fiction), example.epub</div>
              <h3 class="max-lg:text-sm font-bold">Ein Beispiel &amp; mehr</h3>
              <div class="max-lg:text-xs italic">Beispielverlag, 2018</div>
              <div class="max-lg:text-sm italic">Erika Muster</div>
            </div>
          </a>
        </div>
        <div class="h-[125] flex js-scroll-hidden"><!--
          <a href="/md5/fedcba9876543210fedcba9876543210" class="js-vim-focus custom-a flex items-center">
            <div class="relative">
              <div class="line-clamp-[2] text-xs text-gray-500">English [en], .pdf, 🚀/zlib, 12.3MB, 📗 Book (non-fiction)</div>
              <h3 class="font-bold">Another Example</h3>
              <div class="italic">John Roe</div>
            </div>
          </a>
        --></div>
        <a href="/md5/0123456789abcdef0123456789abcdef">again the first</a>
        </main></body></html>
        """;

    [Fact]
    public void A_search_page_of_annas_archive_becomes_releases()
    {
        var anna = new Indexer { Id = 5, Name = "Anna", Kind = IndexerKind.AnnasArchive, Priority = 20 };
        var releases = AnnasArchiveSource.Parse(AnnasPage, anna, "annas-archive.example");
        Assert.Equal(2, releases.Count);

        var first = releases[0];
        Assert.Equal("0123456789abcdef0123456789abcdef", first.Source);
        Assert.Equal("Ein Beispiel & mehr [epub]", first.Title);
        Assert.Equal(("Erika Muster", 2018, "Beispielverlag"), (first.Author, first.Year, first.Publisher));
        Assert.Equal(("de", "epub"), (first.Language, first.Format));
        Assert.Equal((long)(1.5 * 1024 * 1024), first.Size);
        Assert.Equal("https://covers.example.org/abc.jpg", first.CoverUrl);
        Assert.Equal("https://annas-archive.example/md5/0123456789abcdef0123456789abcdef", first.InfoUrl);
        Assert.Equal(DownloadKind.AnnasArchive, first.DownloadKind);

        var second = releases[1];
        Assert.Equal(("Another Example [pdf]", "John Roe", "en", "pdf"), (second.Title, second.Author, second.Language, second.Format));
        Assert.Null(second.Year);
        Assert.Equal((long)(12.3 * 1024 * 1024), second.Size);
    }

    [Theory]
    [InlineData(null, "annas-archive.org")]
    [InlineData("https://annas-archive.se/", "annas-archive.se")]
    [InlineData("annas-archive.li", "annas-archive.li")]
    public void The_domain_of_annas_archive(string? url, string domain)
        => Assert.Equal(domain, AnnasArchiveSource.DomainOf(new Indexer { Url = url }));

    [Fact]
    public void A_flat_search_of_yt_dlp_becomes_videos()
    {
        const string output = """
            WARNING: something harmless
            {"_type":"playlist","id":"example","entries":[
              {"_type":"url","ie_key":"Youtube","id":"abcdefghijk","url":"https://www.youtube.com/watch?v=abcdefghijk","title":"An Example Video",
               "channel":"Example Channel","duration":634.0,"view_count":12345,"timestamp":1717236000,
               "thumbnails":[{"url":"https://i.ytimg.com/vi/abcdefghijk/hq.jpg","width":480},{"url":"https://i.ytimg.com/vi/abcdefghijk/max.jpg","width":1280}]},
              {"_type":"url","id":"lmnopqrstuv","title":"Second","uploader":"Someone","upload_date":"20230102"},
              {"_type":"url","id":"","title":"broken"}
            ]}
            """;
        var yt = new Indexer { Id = 9, Name = "YouTube", Kind = IndexerKind.YouTube };
        var videos = YouTubeSource.Parse(output, yt);
        Assert.Equal(2, videos.Count);
        var first = videos[0];
        Assert.Equal(("An Example Video", "Example Channel", 634, 12345), (first.Title, first.Author, first.Duration, first.Grabs));
        Assert.Equal("https://www.youtube.com/watch?v=abcdefghijk", first.Source);
        Assert.Equal("https://i.ytimg.com/vi/abcdefghijk/max.jpg", first.CoverUrl);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1717236000).UtcDateTime, first.PublishDate);
        Assert.Equal(DownloadKind.YouTube, first.DownloadKind);

        var second = videos[1];
        Assert.Equal("https://www.youtube.com/watch?v=lmnopqrstuv", second.Source);
        Assert.Equal(("Someone", 2023), (second.Author, second.Year));
        Assert.Empty(YouTubeSource.Parse("no json at all", yt));
    }
}
