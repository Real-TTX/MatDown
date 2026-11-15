using System.Text.RegularExpressions;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Admin;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Tests;

/// <summary>The business layer of the administration: only administrators, secrets never back, names checked, templates and patterns checked, profile points kept.</summary>
public sealed class AdminTests
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    private static IndexerInput Newznab(string name = "Geek", string? key = "secret-key-123")
        => new(name, IndexerKind.Newznab, "https://api.example.com/", "api", key, false, "2000, 5000", 10, true, true, true, null);

    [DbFact]
    public async Task A_person_who_is_no_administrator_is_refused_everywhere()
    {
        await using var t = await TestDatabase.CreateAsync();
        var bob = await t.AddUserAsync("Bob");
        var criteria = new AdminCriteria(null, null, null, "name", false, 1, 25);

        Assert.Null(await IndexerAdmin.ListAsync(t.Db, bob.Id, criteria));
        Assert.True((await IndexerAdmin.SaveAsync(t.Db, Protection, bob.Id, null, Newznab())).NotAllowed);
        Assert.Null(await ServerAdmin.ListAsync(t.Db, bob.Id, criteria));
        Assert.Null(await CategoryAdmin.ListAsync(t.Db, bob.Id, criteria));
        Assert.Null(await NamingAdmin.ListAsync(t.Db, bob.Id, criteria));
        Assert.Null(await ProfileAdmin.ListAsync(t.Db, bob.Id, criteria));
        Assert.Null(await FormatAdmin.ListAsync(t.Db, bob.Id, criteria));
        Assert.Null(await DownloaderSettingsAdmin.GetAsync(t.Db, bob.Id));
        Assert.False(await FormatAdmin.DeleteAsync(t.Db, bob.Id, 1));
    }

    [DbFact]
    public async Task The_key_of_an_indexer_is_encrypted_kept_when_empty_and_never_returned()
    {
        await using var t = await TestDatabase.CreateAsync();
        var admin = await t.AddUserAsync("Ada", UserRole.Admin);

        var saved = await IndexerAdmin.SaveAsync(t.Db, Protection, admin.Id, null, Newznab());
        Assert.True(saved.Ok);
        var stored = await t.Db.Indexers.AsNoTracking().SingleAsync();
        Assert.NotEqual("secret-key-123", stored.ApiKeyProtected);
        Assert.Equal("secret-key-123", Protection.CreateProtector(IndexerAdmin.Purpose).Unprotect(stored.ApiKeyProtected!));
        Assert.Equal("https://api.example.com", stored.Url);
        Assert.Equal("/api", stored.ApiPath);
        Assert.Equal("2000,5000", stored.Categories);

        var detail = (await IndexerAdmin.GetAsync(t.Db, admin.Id, saved.Id!.Value))!;
        Assert.True(detail.HasKey);
        Assert.DoesNotContain("secret", detail.ToString(), StringComparison.Ordinal);

        // an empty field keeps the key, "remove" clears it
        Assert.True((await IndexerAdmin.SaveAsync(t.Db, Protection, admin.Id, saved.Id, Newznab(key: null))).Ok);
        Assert.NotNull((await t.Db.Indexers.AsNoTracking().SingleAsync()).ApiKeyProtected);
        Assert.True((await IndexerAdmin.SaveAsync(t.Db, Protection, admin.Id, saved.Id, Newznab(key: null) with { ClearKey = true })).Ok);
        Assert.Null((await t.Db.Indexers.AsNoTracking().SingleAsync()).ApiKeyProtected);
    }

    [DbFact]
    public async Task An_indexer_is_checked_and_sources_with_one_site_get_a_name()
    {
        await using var t = await TestDatabase.CreateAsync();
        var admin = await t.AddUserAsync("Ada", UserRole.Admin);

        var wrong = await IndexerAdmin.SaveAsync(t.Db, Protection, admin.Id, null, Newznab() with { Address = null, Categories = "movies", Priority = 99 });
        Assert.Equal(["Address", "Categories", "Priority"], wrong.Errors.Select(e => e.Field).Order(StringComparer.Ordinal));

        var youtube = await IndexerAdmin.SaveAsync(t.Db, Protection, admin.Id, null,
            new IndexerInput(string.Empty, IndexerKind.YouTube, "https://ignored.example.com", null, null, false, "2000", 25, true, true, false, null));
        Assert.True(youtube.Ok);
        var stored = await t.Db.Indexers.AsNoTracking().SingleAsync(i => i.Id == youtube.Id);
        Assert.Equal(("YouTube", null, null), (stored.Name, stored.Url, stored.Categories));
    }

    [DbFact]
    public async Task The_password_of_a_server_is_encrypted_and_its_values_checked()
    {
        await using var t = await TestDatabase.CreateAsync();
        var admin = await t.AddUserAsync("Ada", UserRole.Admin);
        var input = new ServerInput(string.Empty, "news.example.com", 563, true, false, "user", "pa55word", false, 20, 0, 3000, true, null);

        var saved = await ServerAdmin.SaveAsync(t.Db, Protection, admin.Id, null, input);
        Assert.True(saved.Ok);
        var stored = await t.Db.UsenetServers.AsNoTracking().SingleAsync();
        Assert.Equal("news.example.com", stored.Name);
        Assert.Equal("pa55word", Protection.CreateProtector(ServerAdmin.Purpose).Unprotect(stored.PasswordProtected!));
        Assert.True((await ServerAdmin.GetAsync(t.Db, admin.Id, saved.Id!.Value))!.HasPassword);

        var wrong = await ServerAdmin.SaveAsync(t.Db, Protection, admin.Id, null, input with { Host = "not a host", Port = 0, Connections = 500 });
        Assert.Equal(["Connections", "Host", "Port"], wrong.Errors.Select(e => e.Field).Order(StringComparer.Ordinal));
    }

    [DbFact]
    public async Task A_category_name_is_lower_case_unique_and_one_category_is_the_default()
    {
        await using var t = await TestDatabase.CreateAsync();
        var admin = await t.AddUserAsync("Ada", UserRole.Admin);
        var seeded = await t.Db.Categories.CountAsync();
        CategoryInput Input(string name, bool isDefault = false)
            => new(name, MediaType.Movie, null, " Films / HD ", null, PostProcessing.Unpack, DownloadPriority.High, "2000 , 2040", isDefault, 9, null);

        var saved = await CategoryAdmin.SaveAsync(t.Db, admin.Id, null, Input(" Kino4K ", isDefault: true));
        Assert.True(saved.Ok);
        var stored = await t.Db.Categories.AsNoTracking().SingleAsync(c => c.Id == saved.Id);
        Assert.Equal(("kino4k", "Films/HD", "2000,2040", true), (stored.Name, stored.Folder, stored.IndexerCategories, stored.IsDefault));
        Assert.Equal(1, await t.Db.Categories.CountAsync(c => c.IsDefault));

        var taken = await CategoryAdmin.SaveAsync(t.Db, admin.Id, null, Input("KINO4K"));
        Assert.Contains(taken.Errors, e => e.Field == "Name");
        Assert.Contains((await CategoryAdmin.SaveAsync(t.Db, admin.Id, null, Input("not ok!"))).Errors, e => e.Field == "Name");
        Assert.Contains((await CategoryAdmin.SaveAsync(t.Db, admin.Id, null, Input("x") with { Folder = "../etc" })).Errors, e => e.Field == "Folder");

        // a deleted category frees its name
        Assert.True(await CategoryAdmin.DeleteAsync(t.Db, admin.Id, saved.Id!.Value));
        Assert.True((await CategoryAdmin.SaveAsync(t.Db, admin.Id, null, Input("kino4k"))).Ok);
        Assert.Equal(seeded + 1, await t.Db.Categories.CountAsync());
    }

    [DbFact]
    public async Task A_naming_scheme_with_an_unknown_token_is_refused_and_one_in_use_is_not_deleted()
    {
        await using var t = await TestDatabase.CreateAsync();
        var admin = await t.AddUserAsync("Ada", UserRole.Admin);

        var wrong = await NamingAdmin.SaveAsync(t.Db, admin.Id, null, new NamingInput("X", MediaType.Book, "{Autor}/{Title}", "{Title}/{Year}", "/", null, null));
        Assert.Equal(["FileTemplate", "FolderTemplate", "SpaceReplacement"], wrong.Errors.Select(e => e.Field).Order(StringComparer.Ordinal));
        Assert.Contains("{Autor}", wrong.Errors.Single(e => e.Field == "FolderTemplate").Message, StringComparison.Ordinal);

        var input = new NamingInput("Books", MediaType.Book, "{Author}/{Title} ({Year})", "{Title} - {Author}", null, null, null);
        Assert.Equal(("Jane Doe/The Example (2024)", "The Example - Jane Doe"), NamingAdmin.Preview(input));
        var saved = await NamingAdmin.SaveAsync(t.Db, admin.Id, null, input);
        Assert.True(saved.Ok);
        var category = await CategoryAdmin.SaveAsync(t.Db, admin.Id, null, new CategoryInput("ebooks", MediaType.Book, null, null, saved.Id, PostProcessing.None, DownloadPriority.Normal, null, false, 1, null));
        Assert.True(category.Ok);
        Assert.Equal(NamingDeleted.InUse, await NamingAdmin.DeleteAsync(t.Db, admin.Id, saved.Id!.Value));
    }

    [DbFact]
    public async Task The_points_of_custom_formats_in_a_profile_are_saved_and_0_removes_them()
    {
        await using var t = await TestDatabase.CreateAsync();
        var admin = await t.AddUserAsync("Ada", UserRole.Admin);
        var format = await FormatAdmin.SaveAsync(t.Db, admin.Id, null, new FormatInput("Dolby Atmos", @"\batmos\b", false, 25, null));
        Assert.True(format.Ok);

        var profile = await ProfileAdmin.SaveAsync(t.Db, admin.Id, null,
            new ProfileInput("UHD", MediaType.Movie, "2160P, 1080p, 2160p", "DE,en", 10, 200, 0, 50_000, true, true, null));
        Assert.True(profile.Ok);
        var stored = await t.Db.QualityProfiles.AsNoTracking().SingleAsync(p => p.Id == profile.Id);
        Assert.Equal(("2160p,1080p", "de,en"), (stored.Qualities, stored.Languages));
        Assert.Equal(1, await t.Db.QualityProfiles.CountAsync(p => p.MediaType == MediaType.Movie && p.IsDefault));

        // a new profile takes the formats with default points
        var rows = (await ProfileAdmin.FormatsAsync(t.Db, admin.Id, profile.Id!.Value))!;
        Assert.Equal(25, rows.Single(r => r.FormatId == format.Id).Score);

        Assert.True(await ProfileAdmin.SaveFormatsAsync(t.Db, admin.Id, profile.Id!.Value, new Dictionary<long, int> { [format.Id!.Value] = -50 }));
        Assert.Equal(-50, (await t.Db.QualityProfileFormats.AsNoTracking().SingleAsync(f => f.QualityProfileId == profile.Id && f.CustomFormatId == format.Id)).Score);
        Assert.True(await ProfileAdmin.SaveFormatsAsync(t.Db, admin.Id, profile.Id!.Value, new Dictionary<long, int>()));
        Assert.False(await t.Db.QualityProfileFormats.AnyAsync(f => f.QualityProfileId == profile.Id));

        var tooLarge = await ProfileAdmin.SaveAsync(t.Db, admin.Id, null, new ProfileInput("X", MediaType.Movie, "4k!", "deutsch", 0, 0, 100, 50, true, false, null));
        Assert.Equal(["Languages", "MaxSizeMb", "Qualities"], tooLarge.Errors.Select(e => e.Field).Order(StringComparer.Ordinal));
    }

    [DbFact]
    public async Task Deleting_a_custom_format_removes_its_points_from_every_profile()
    {
        await using var t = await TestDatabase.CreateAsync();
        var admin = await t.AddUserAsync("Ada", UserRole.Admin);
        var format = await FormatAdmin.SaveAsync(t.Db, admin.Id, null, new FormatInput("Bad group", "-(BAD|WORSE)$", false, -1000, null));
        await ProfileAdmin.SaveAsync(t.Db, admin.Id, null, new ProfileInput("P", MediaType.Movie, null, null, 0, 0, 0, 0, true, false, null));
        Assert.True(await t.Db.QualityProfileFormats.AnyAsync(f => f.CustomFormatId == format.Id));

        Assert.True(await FormatAdmin.DeleteAsync(t.Db, admin.Id, format.Id!.Value));
        Assert.False(await t.Db.QualityProfileFormats.AnyAsync(f => f.CustomFormatId == format.Id));
    }

    [Fact]
    public void The_settings_of_a_section_are_checked()
    {
        var input = new DownloaderInput(2048, 512, "08:00", "23:30", "Europe/Berlin", 4, 3, 30, 10, 90, "Annas-Archive.ORG", "bv*+ba/b", "mkv", "de,en", "# cookies", false, 6, 3, 5);

        Assert.Empty(DownloaderSettingsAdmin.Check(DownloaderSection.Queue, input));
        Assert.Contains(DownloaderSettingsAdmin.Check(DownloaderSection.Queue, input with { ScheduledFrom = "8 Uhr" }), e => e.Field == "ScheduledFrom");
        Assert.Contains(DownloaderSettingsAdmin.Check(DownloaderSection.Queue, input with { ScheduledTo = string.Empty }), e => e.Field == "ScheduledFrom");
        Assert.Contains(DownloaderSettingsAdmin.Check(DownloaderSection.Queue, input with { TimeZone = "Mars/Base" }), e => e.Field == "TimeZone");
        Assert.Contains(DownloaderSettingsAdmin.Check(DownloaderSection.Videos, input with { YtDlpMergeFormat = "avi" }), e => e.Field == "YtDlpMergeFormat");
        Assert.Contains(DownloaderSettingsAdmin.Check(DownloaderSection.Anna, input with { AnnasArchiveDomain = "https://x/" }), e => e.Field == "AnnasArchiveDomain");
        Assert.Empty(DownloaderSettingsAdmin.Check(DownloaderSection.Anna, input));
    }

    [Fact]
    public void A_custom_format_compiles_and_matches_with_negation()
    {
        Assert.Null(FormatAdmin.PatternProblem(@"\b(x265|hevc)\b"));
        Assert.NotNull(FormatAdmin.PatternProblem("(unclosed"));
        Assert.NotNull(FormatAdmin.PatternProblem(" "));
        Assert.True(FormatAdmin.Matches(@"\bx265\b", false, "Some.Movie.2024.1080p.WEB.X265-GROUP"));
        Assert.False(FormatAdmin.Matches(@"\bx265\b", true, "Some.Movie.2024.1080p.WEB.x265-GROUP"));
        Assert.Null(FormatAdmin.Matches("(broken", false, "anything"));
    }

    [Fact]
    public void Folders_of_categories_are_cleaned_part_by_part()
    {
        Assert.Equal("Movies/HD", CategoryAdmin.Folder(" Movies // HD ", out var ok));
        Assert.True(ok);
        Assert.Null(CategoryAdmin.Folder(string.Empty, out ok));
        Assert.True(ok);
        Assert.Null(CategoryAdmin.Folder("a/../b", out ok));
        Assert.False(ok);
    }
}

/// <summary>The texts of the administration pages: every key they ask for, also the keys built from enums at run time, is in the catalog.</summary>
public sealed partial class AdminTextTests
{
    [Fact]
    public void Every_key_of_the_administration_pages_is_in_the_catalog()
    {
        var source = Path.Combine(PlatformTests.Root(), "src", "MatDown");
        var files = new[] { "Services/Admin", "Pages/Admin/Indexers", "Pages/Admin/Servers", "Pages/Admin/Categories", "Pages/Admin/Naming", "Pages/Admin/Profiles", "Pages/Admin/Formats" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(source, d)))
            .Concat(new[] { "Pages/Admin/Downloader.cshtml", "Pages/Admin/Downloader.cshtml.cs", "Pages/Admin/AdminChoices.cs" }.Select(f => Path.Combine(source, f)));
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (Match m in KeyRegex().Matches(File.ReadAllText(file)))
            {
                used.Add(m.Groups["key"].Value);
            }
        }

        Assert.NotEmpty(used);
        var missing = used.Where(k => !k.EndsWith('.') && !TextCatalog.Entries.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, string.Join(", ", missing));
    }

    [Fact]
    public void The_words_of_the_enums_exist()
    {
        var keys = Enum.GetValues<MediaType>().Select(t => "Categories.Media." + t)
            .Concat(Enum.GetValues<IndexerKind>().SelectMany(k => new[] { "Indexers.Kind." + k, "Indexers.Kind." + k + ".Hint" }))
            .Concat(Enum.GetValues<PostProcessing>().SelectMany(p => new[] { "Categories.Post." + p, "Categories.Post." + p + ".Hint" }))
            .Concat(Enum.GetValues<DownloadPriority>().Select(p => "Categories.Priority." + p));
        var missing = keys.Where(k => !TextCatalog.Entries.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, string.Join(", ", missing));
    }

    [GeneratedRegex("""["'](?<key>(Indexers|Servers|Categories|Naming|Profiles|Formats|Downloader|Admin|Common|Lists)\.[A-Za-z0-9.]+)["']""")]
    private static partial Regex KeyRegex();
}
