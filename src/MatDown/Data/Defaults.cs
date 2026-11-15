using Microsoft.EntityFrameworkCore;

namespace MatDown.Data;

/// <summary>
/// What a new installation starts with, so the first download already lands in a sensible place: categories like SABnzbd's (movies, tv, books, audiobooks, music,
/// youtube, software, misc), a naming scheme per media type, quality profiles and a few custom formats. Each table is filled only while it is empty: what an
/// administrator deleted stays deleted after a restart.
/// </summary>
public static class Defaults
{
    public static async Task<int> SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        var added = 0;
        if (!await db.SystemSettings.AnyAsync(ct))
        {
            db.SystemSettings.Add(new SystemSetting { Id = 1 });
            added++;
        }

        Dictionary<string, NamingScheme> schemes = [];
        if (!await db.NamingSchemes.IgnoreQueryFilters().AnyAsync(ct))
        {
            schemes = new Dictionary<string, NamingScheme>
            {
                ["movies"] = new() { Name = "Movies", MediaType = MediaType.Movie, FolderTemplate = "{Title} ({Year})", FileTemplate = "{Title} ({Year}) [{Quality}]" },
                ["tv"] = new() { Name = "TV", MediaType = MediaType.Series, FolderTemplate = "{Title}/Season {Season:00}", FileTemplate = "{Title} - S{Season:00}E{Episode:00} [{Quality}]" },
                ["books"] = new() { Name = "Books", MediaType = MediaType.Book, FolderTemplate = "{Author}/{Title} ({Year})", FileTemplate = "{Title} - {Author}" },
                ["audiobooks"] = new() { Name = "Audiobooks", MediaType = MediaType.Audiobook, FolderTemplate = "{Author}/{Title}" },
                ["music"] = new() { Name = "Music", MediaType = MediaType.Music, FolderTemplate = "{Author}/{Title} ({Year})" },
                ["youtube"] = new() { Name = "YouTube", MediaType = MediaType.Video, FolderTemplate = "{Channel}", FileTemplate = "{UploadDate:yyyy-MM-dd} - {Title} [{Id}]" },
            };
            db.NamingSchemes.AddRange(schemes.Values);
            added += schemes.Count;
        }

        if (!await db.Categories.IgnoreQueryFilters().AnyAsync(ct))
        {
            NamingScheme? S(string key) => schemes.GetValueOrDefault(key);
            var categories = new List<Category>
            {
                new() { Name = "movies", MediaType = MediaType.Movie, Folder = "Movies", NamingScheme = S("movies"), IndexerCategories = "2000", SortOrder = 1 },
                new() { Name = "tv", MediaType = MediaType.Series, Folder = "TV", NamingScheme = S("tv"), IndexerCategories = "5000", SortOrder = 2 },
                new() { Name = "books", MediaType = MediaType.Book, Folder = "Books", NamingScheme = S("books"), IndexerCategories = "7020", PostProcessing = PostProcessing.Delete, SortOrder = 3 },
                new() { Name = "audiobooks", MediaType = MediaType.Audiobook, Folder = "Audiobooks", NamingScheme = S("audiobooks"), IndexerCategories = "3030", SortOrder = 4 },
                new() { Name = "music", MediaType = MediaType.Music, Folder = "Music", NamingScheme = S("music"), IndexerCategories = "3000", SortOrder = 5 },
                new() { Name = "youtube", MediaType = MediaType.Video, Folder = "YouTube", NamingScheme = S("youtube"), PostProcessing = PostProcessing.None, SortOrder = 6 },
                new() { Name = "software", MediaType = MediaType.Software, Folder = "Software", IndexerCategories = "4000", SortOrder = 7 },
                new() { Name = "misc", MediaType = MediaType.Other, Folder = "Downloads", IsDefault = true, SortOrder = 8 },
            };
            db.Categories.AddRange(categories);
            added += categories.Count;
        }

        Dictionary<string, CustomFormat> formats = [];
        if (!await db.CustomFormats.IgnoreQueryFilters().AnyAsync(ct))
        {
            formats = new Dictionary<string, CustomFormat>
            {
                ["proper"] = new() { Name = "Proper / Repack", Pattern = @"\b(proper|repack|rerip)\b", DefaultScore = 5, Note = "A fixed release of the same group." },
                ["x265"] = new() { Name = "x265 / HEVC", Pattern = @"\b(x265|h\.?265|hevc)\b", DefaultScore = 10, Note = "Smaller files at the same quality." },
                ["remux"] = new() { Name = "Remux", Pattern = @"\bremux\b", DefaultScore = 15 },
                ["hdr"] = new() { Name = "HDR / Dolby Vision", Pattern = @"\b(hdr10\+?|hdr|dv|dovi|dolby[ .]?vision)\b", DefaultScore = 10 },
                ["german"] = new() { Name = "German audio", Pattern = @"\b(german|deutsch|ger)\b|\.dl\.", DefaultScore = 0, Note = "Give it points in a profile to prefer German releases." },
                ["cam"] = new() { Name = "CAM / Telesync", Pattern = @"\b(cam|camrip|hdcam|ts|telesync|hdts|tc|telecine)\b", DefaultScore = -1000, Note = "Filmed in a cinema: refused by the minimum score." },
                ["upscaled"] = new() { Name = "Upscaled", Pattern = @"\b(upscaled?|ai[ ._-]?upscale)\b", DefaultScore = -100 },
                ["retail"] = new() { Name = "Retail e-book", Pattern = @"\bretail\b", DefaultScore = 10 },
            };
            db.CustomFormats.AddRange(formats.Values);
            added += formats.Count;
        }

        if (!await db.QualityProfiles.IgnoreQueryFilters().AnyAsync(ct))
        {
            CustomFormat? F(string key) => formats.GetValueOrDefault(key);
            QualityProfile Profile(string name, MediaType type, string qualities, string? languages, long maxMb, bool isDefault, params string[] keys)
            {
                var profile = new QualityProfile { Name = name, MediaType = type, Qualities = qualities, Languages = languages, MaxSizeMb = maxMb, IsDefault = isDefault };
                foreach (var key in keys)
                {
                    if (F(key) is { } format)
                    {
                        profile.Formats.Add(new QualityProfileFormat { CustomFormat = format, Score = format.DefaultScore });
                    }
                }

                return profile;
            }

            var profiles = new List<QualityProfile>
            {
                Profile("Movies HD", MediaType.Movie, "2160p,1080p,720p", null, 80_000, true, "proper", "x265", "remux", "hdr", "german", "cam", "upscaled"),
                Profile("TV HD", MediaType.Series, "1080p,720p,2160p", null, 20_000, false, "proper", "x265", "german", "cam", "upscaled"),
                Profile("E-Books", MediaType.Book, "epub,azw3,mobi,pdf", "de,en", 500, false, "retail"),
                Profile("Audiobooks", MediaType.Audiobook, "m4b,mp3,flac", "de,en", 5_000, false),
                Profile("Music", MediaType.Music, "flac,mp3-320,mp3", null, 5_000, false),
                Profile("Comics", MediaType.Comic, "cbz,cbr,pdf", null, 2_000, false),
            };
            db.QualityProfiles.AddRange(profiles);
            added += profiles.Count;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return added;
    }
}
