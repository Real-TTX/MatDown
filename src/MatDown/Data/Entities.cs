namespace MatDown.Data;

/// <summary>What every record has: an Id (BIGINT) and who created and changed it, and when (the columns are filled by <see cref="AppDbContext"/>).</summary>
public abstract class Entity
{
    public long Id { get; set; }

    public DateTime CreateDate { get; set; }

    public long? CreateUserId { get; set; }

    public DateTime UpdateDate { get; set; }

    public long? UpdateUserId { get; set; }
}

/// <summary>A record that supports soft delete: 0 = deleted, 1 = created, 2 = updated. A deleted record is hidden by a query filter.</summary>
public abstract class SoftEntity : Entity
{
    public const short Deleted = 0;
    public const short Created = 1;
    public const short Updated = 2;

    public short UpdateState { get; set; } = Created;
}

public enum UserRole
{
    Admin = 1,
    User = 2,
}

/// <summary>What a person may do in a storage: look (Viewer) or also change (Editor).</summary>
public enum AccessRole
{
    None = 0,

    /// <summary>May browse and download.</summary>
    Viewer = 1,

    /// <summary>May also upload, rename, move and delete.</summary>
    Editor = 2,
}

/// <summary>What kind of thing a download, a category, a naming scheme or a library item is about.</summary>
public enum MediaType
{
    Other = 0,
    Movie = 1,
    Series = 2,
    Book = 3,
    Audiobook = 4,
    Music = 5,
    Video = 6,
    Software = 7,
    Comic = 8,
    Magazine = 9,
}

public sealed class User : SoftEntity
{
    /// <summary>The address to sign in with; unique, stored in lower case.</summary>
    public string Email { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string PasswordHash { get; set; } = string.Empty;

    public UserRole Role { get; set; } = UserRole.User;

    public bool IsActive { get; set; } = true;

    /// <summary>The IANA time zone dates are shown in.</summary>
    public string TimeZone { get; set; } = "Europe/Berlin";

    /// <summary>The language of the interface: en or de; empty = the language of the browser.</summary>
    public string Language { get; set; } = string.Empty;

    public int FailedLogins { get; set; }

    public DateTime? LockoutUntil { get; set; }

    public DateTime? LastLoginDate { get; set; }

    /// <summary>system, light or dark.</summary>
    public string Theme { get; set; } = "system";

    /// <summary>standard, paper, contrast or oled.</summary>
    public string Scheme { get; set; } = "standard";

    /// <summary>A mail when a download the person added is complete (only when the installation can send mail).</summary>
    public bool MailOnComplete { get; set; }

    /// <summary>A mail when a download the person added failed.</summary>
    public bool MailOnFailure { get; set; } = true;

    /// <summary>The person of MatIdentity (the claim <c>sub</c>) this account is linked with; null = a local account only.</summary>
    public string? ExternalSubject { get; set; }
}

/// <summary>A signed-in browser. The cookie carries the <see cref="Token"/>; the session lives in the database.</summary>
public sealed class UserSession : Entity
{
    public Guid Token { get; set; } = Guid.NewGuid();

    public long UserId { get; set; }

    public User? User { get; set; }

    public DateTime LastSeenDate { get; set; }

    public DateTime ExpiresDate { get; set; }

    public bool IsRevoked { get; set; }

    public string? UserAgent { get; set; }

    public string? IpAddress { get; set; }

    /// <summary>The ID token of a sign-in through MatIdentity (for the sign-out there); null for a local sign-in. A secret: never exported.</summary>
    public string? IdentityToken { get; set; }

    /// <summary>The session of MatIdentity (the claim <c>sid</c>) this session started with: the back-channel logout ends it by this.</summary>
    public string? IdentitySessionId { get; set; }
}

/// <summary>
/// A key for a program: the MCP server (<c>/mcp</c>), the API (<c>/api/v1</c>) and the SABnzbd-compatible API (<c>/sabnzbd/api</c>, for Sonarr, Radarr and the like).
/// It acts as its person; only a hash is kept and the key is shown once.
/// </summary>
public sealed class ApiKey : Entity
{
    public long UserId { get; set; }

    public User? User { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>SHA-256 of the key (hex).</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>The first characters, to recognise it in the list.</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>False: the key only reads (queue, history, library, search); true: it may also add, change and remove.</summary>
    public bool CanWrite { get; set; }

    public DateTime? ExpiresDate { get; set; }

    public DateTime? LastUsedDate { get; set; }
}

/// <summary>What happened: a download added or finished, a setting changed, a release grabbed … (the log of the administration).</summary>
public sealed class Activity : Entity
{
    public long? UserId { get; set; }

    /// <summary>The download it is about, if any.</summary>
    public long? JobId { get; set; }

    /// <summary>download, complete, failed, grab, search, indexer, server, category, profile, library, storage, apikey, settings, mcp, api …</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>The name of the object at the time (it may be gone later).</summary>
    public string? Target { get; set; }

    public string? Detail { get; set; }

    public DateTime OccurredDate { get; set; }
}

public enum LocationKind
{
    /// <summary>A folder of the server (a bind mount of the NAS below /storage).</summary>
    Local = 1,
    Smb = 2,
    Sftp = 3,
    Ftp = 4,
    WebDav = 5,
}

/// <summary>
/// A storage: a folder of the server or a share of another machine (a NAS over SMB, SFTP, FTP or WebDAV). Finished downloads are moved there (by their category) and the
/// library lives there. Its files are not in the database; the administrators decide who may browse and change it.
/// </summary>
public sealed class StorageLocation : SoftEntity
{
    public string Name { get; set; } = string.Empty;

    public LocationKind Kind { get; set; }

    /// <summary>The folder (local: inside the container, e.g. /storage/media; remote: the path on the server).</summary>
    public string RootPath { get; set; } = "/";

    public string? Host { get; set; }

    public int? Port { get; set; }

    /// <summary>The share of an SMB server (empty: every share is a folder on the top level).</summary>
    public string? Share { get; set; }

    public string? Username { get; set; }

    /// <summary>The password, encrypted with the keys of the data volume (DataProtection). Never sent to a browser. With a private key (SFTP) it is the passphrase of the key.</summary>
    public string? SecretProtected { get; set; }

    /// <summary>The domain of an SMB account (empty: the account of the server itself).</summary>
    public string? Domain { get; set; }

    /// <summary>The address of a WebDAV share (https://cloud.example.com/remote.php/dav/files/anna).</summary>
    public string? Url { get; set; }

    /// <summary>FTP: an encrypted connection (FTPS, explicit TLS).</summary>
    public bool UseTls { get; set; }

    /// <summary>FTPS and WebDAV over https: accept a certificate that is not trusted (a NAS with a certificate of its own).</summary>
    public bool AcceptAnyCertificate { get; set; }

    /// <summary>SFTP: the private key (OpenSSH or PEM), encrypted like the password. Never sent to a browser.</summary>
    public string? PrivateKeyProtected { get; set; }

    public bool IsReadOnly { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Every person may browse it (with <see cref="EveryoneRole"/>); otherwise only the people in <see cref="Access"/>.</summary>
    public bool ForEveryone { get; set; }

    public AccessRole EveryoneRole { get; set; } = AccessRole.Viewer;

    public string? Note { get; set; }

    public ICollection<StorageLocationAccess> Access { get; set; } = [];
}

public sealed class StorageLocationAccess : Entity
{
    public long LocationId { get; set; }

    public StorageLocation? Location { get; set; }

    public long UserId { get; set; }

    public User? User { get; set; }

    public AccessRole Role { get; set; } = AccessRole.Viewer;
}

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------
// Sources: indexers (search) and Usenet servers (download)
// ---------------------------------------------------------------------------------------------------------------------------------------------------------------

public enum IndexerKind
{
    /// <summary>A Usenet indexer with the Newznab API (NZBgeek, DrunkenSlug, NZBFinder, a Prowlarr or NZBHydra proxy …).</summary>
    Newznab = 1,

    /// <summary>Anna's Archive: books, papers, comics and magazines (search on the site, downloads through its mirrors or the fast downloads of a member key).</summary>
    AnnasArchive = 2,

    /// <summary>The Internet Archive (archive.org): the advanced search API and the files of an item.</summary>
    InternetArchive = 3,

    /// <summary>YouTube (and every site yt-dlp knows) through yt-dlp.</summary>
    YouTube = 4,
}

/// <summary>A source to search in (like an indexer of Prowlarr). The manual search asks every enabled one at the same time; the automatic search of the library those with <see cref="EnableAutomatic"/>.</summary>
public sealed class Indexer : SoftEntity
{
    public string Name { get; set; } = string.Empty;

    public IndexerKind Kind { get; set; }

    /// <summary>The address of the site or API (Newznab: https://api.nzbgeek.info; Anna's Archive: a mirror; others: empty = the default).</summary>
    public string? Url { get; set; }

    /// <summary>Newznab: the path of the API (default /api).</summary>
    public string? ApiPath { get; set; }

    /// <summary>The API key (Newznab) or the member key (Anna's Archive), encrypted (DataProtection). Never sent to a browser.</summary>
    public string? ApiKeyProtected { get; set; }

    /// <summary>Newznab: the categories to search when the search names none, comma separated (e.g. 2000,5000,7000).</summary>
    public string? Categories { get; set; }

    /// <summary>1 (first) to 50 (last): with equal scores the release of the indexer with the smaller number wins.</summary>
    public int Priority { get; set; } = 25;

    public bool IsEnabled { get; set; } = true;

    /// <summary>Takes part in the manual search.</summary>
    public bool EnableSearch { get; set; } = true;

    /// <summary>Takes part in the automatic search of the library.</summary>
    public bool EnableAutomatic { get; set; } = true;

    /// <summary>Newznab: the capabilities the indexer answered (JSON: categories, search types), fetched on a test.</summary>
    public string? Capabilities { get; set; }

    public DateTime? LastCheckDate { get; set; }

    /// <summary>Why the last request failed; null after one that worked.</summary>
    public string? LastProblem { get; set; }

    public string? Note { get; set; }
}

/// <summary>A news server (like a server of SABnzbd). The servers of priority 0 are asked first; an article they miss is fetched from the next priority (a backup or fill server).</summary>
public sealed class UsenetServer : SoftEntity
{
    public string Name { get; set; } = string.Empty;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 563;

    public bool UseSsl { get; set; } = true;

    /// <summary>Accept a certificate that is not trusted.</summary>
    public bool AcceptAnyCertificate { get; set; }

    public string? Username { get; set; }

    /// <summary>The password, encrypted (DataProtection). Never sent to a browser.</summary>
    public string? PasswordProtected { get; set; }

    /// <summary>How many connections at the same time (the provider's limit).</summary>
    public int Connections { get; set; } = 8;

    /// <summary>0 = primary; a higher number is only asked for articles the lower ones miss.</summary>
    public int Priority { get; set; }

    /// <summary>Articles older than this are not asked for here (0 = no limit).</summary>
    public int RetentionDays { get; set; }

    public bool IsEnabled { get; set; } = true;

    public DateTime? LastCheckDate { get; set; }

    public string? LastProblem { get; set; }

    public string? Note { get; set; }
}

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------
// Where downloads go: categories and naming schemes
// ---------------------------------------------------------------------------------------------------------------------------------------------------------------

/// <summary>What happens after a download (like the +R +U +D of SABnzbd).</summary>
public enum PostProcessing
{
    /// <summary>Only download.</summary>
    None = 0,

    /// <summary>Check and repair with par2.</summary>
    Repair = 1,

    /// <summary>Repair and unpack the archives.</summary>
    Unpack = 2,

    /// <summary>Repair, unpack and delete the archives and par2 files afterwards.</summary>
    Delete = 3,
}

/// <summary>
/// A category (like a category of SABnzbd: movies, tv, books, youtube): where a finished download goes (a storage and a folder in it), how it is named and what is done
/// with it. Programs that use the SABnzbd API name it by <see cref="Name"/>.
/// </summary>
public sealed class Category : SoftEntity
{
    /// <summary>Unique, lower case (a-z, 0-9, - and _), as programs send it.</summary>
    public string Name { get; set; } = string.Empty;

    public MediaType MediaType { get; set; }

    /// <summary>The storage a finished download is moved to; null = it stays in the complete folder of the data volume.</summary>
    public long? StorageLocationId { get; set; }

    public StorageLocation? StorageLocation { get; set; }

    /// <summary>The folder inside the storage (e.g. Movies); empty = its top.</summary>
    public string? Folder { get; set; }

    /// <summary>How the folder and the files are named; null = the name of the download.</summary>
    public long? NamingSchemeId { get; set; }

    public NamingScheme? NamingScheme { get; set; }

    public PostProcessing PostProcessing { get; set; } = PostProcessing.Delete;

    /// <summary>The priority of a download of this category when the caller names none.</summary>
    public DownloadPriority Priority { get; set; } = DownloadPriority.Normal;

    /// <summary>Newznab categories a search for this category asks for (comma separated, e.g. 2000 for movies, 7020 for e-books).</summary>
    public string? IndexerCategories { get; set; }

    /// <summary>The category of a download that names none (one at most).</summary>
    public bool IsDefault { get; set; }

    public int SortOrder { get; set; }

    public string? Note { get; set; }
}

/// <summary>
/// A naming scheme: templates for the folder and the file name of a finished download, with tokens like <c>{Title}</c>, <c>{Year}</c>, <c>{Author}</c>,
/// <c>{Quality}</c> or <c>{UploadDate:yyyy-MM-dd}</c> (Services/Library/NamingEngine).
/// </summary>
public sealed class NamingScheme : SoftEntity
{
    public string Name { get; set; } = string.Empty;

    public MediaType MediaType { get; set; }

    /// <summary>The folder below the folder of the category, may hold slashes (e.g. <c>{Author}/{Title} ({Year})</c>); empty = no folder of its own.</summary>
    public string? FolderTemplate { get; set; }

    /// <summary>The name of the file without its extension (e.g. <c>{Title} ({Year}) [{Quality}]</c>); empty = the file keeps its name.</summary>
    public string? FileTemplate { get; set; }

    /// <summary>Replace spaces with this text (e.g. "." or "_"); empty = keep spaces.</summary>
    public string? SpaceReplacement { get; set; }

    /// <summary>What a character that is not allowed in a file name becomes (default: nothing; a colon becomes " -").</summary>
    public string? InvalidReplacement { get; set; }

    public string? Note { get; set; }
}

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------
// Ranking of releases: quality profiles and custom formats
// ---------------------------------------------------------------------------------------------------------------------------------------------------------------

/// <summary>
/// A quality profile: which releases are wanted and how they rank. A release gets points for its quality (by the order of <see cref="Qualities"/>), for preferred
/// formats and languages and for every custom format that matches; below <see cref="MinScore"/>, outside the sizes or with a quality not in the list it is refused.
/// </summary>
public sealed class QualityProfile : SoftEntity
{
    public string Name { get; set; } = string.Empty;

    public MediaType MediaType { get; set; }

    /// <summary>The wanted qualities, best first, comma separated (e.g. 2160p,1080p,720p or epub,azw3,pdf); empty = any.</summary>
    public string? Qualities { get; set; }

    /// <summary>The wanted languages, best first (ISO 639-1, e.g. de,en); empty = any.</summary>
    public string? Languages { get; set; }

    /// <summary>A release must reach at least this score.</summary>
    public int MinScore { get; set; }

    /// <summary>A file in the library with this score or more is not upgraded any more (0 = never upgrade).</summary>
    public int CutoffScore { get; set; }

    /// <summary>Smallest size in MB (0 = no limit).</summary>
    public long MinSizeMb { get; set; }

    /// <summary>Largest size in MB (0 = no limit).</summary>
    public long MaxSizeMb { get; set; }

    /// <summary>Refuse releases that look like a fake or a password protected archive (the words of <c>ReleaseParser.SuspiciousWords</c>).</summary>
    public bool RejectSuspicious { get; set; } = true;

    public bool IsDefault { get; set; }

    public string? Note { get; set; }

    public ICollection<QualityProfileFormat> Formats { get; set; } = [];
}

/// <summary>A custom format: a pattern on the release title (a regular expression). Its points come from the profile that uses it.</summary>
public sealed class CustomFormat : SoftEntity
{
    public string Name { get; set; } = string.Empty;

    /// <summary>The regular expression (case insensitive) the title must match.</summary>
    public string Pattern { get; set; } = string.Empty;

    /// <summary>The format matches when the title does NOT match the pattern.</summary>
    public bool Negate { get; set; }

    /// <summary>The points a new profile gives it.</summary>
    public int DefaultScore { get; set; }

    public string? Note { get; set; }
}

/// <summary>The points of a custom format in a profile (negative points push a release down, a very negative score refuses it through the minimum).</summary>
public sealed class QualityProfileFormat : Entity
{
    public long QualityProfileId { get; set; }

    public QualityProfile? QualityProfile { get; set; }

    public long CustomFormatId { get; set; }

    public CustomFormat? CustomFormat { get; set; }

    public int Score { get; set; }
}

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------
// The library
// ---------------------------------------------------------------------------------------------------------------------------------------------------------------

public enum LibraryStatus
{
    /// <summary>Not there yet: the automatic search looks for it while it is monitored.</summary>
    Wanted = 1,

    /// <summary>A download is running.</summary>
    Downloading = 2,

    /// <summary>At least one file is in the library.</summary>
    Available = 3,

    /// <summary>Not wanted any more (kept in the list).</summary>
    Ignored = 4,
}

/// <summary>
/// Something in the library: a book, a movie, a series, an album … or a subscription (a YouTube channel or playlist whose new videos are downloaded by themselves).
/// </summary>
public sealed class LibraryItem : SoftEntity
{
    public MediaType MediaType { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>The author, the artist, the director or the channel.</summary>
    public string? Creator { get; set; }

    public int? Year { get; set; }

    /// <summary>A series the item belongs to (a book series) and its place in it.</summary>
    public string? Series { get; set; }

    public string? SeriesIndex { get; set; }

    public string? Isbn { get; set; }

    /// <summary>ISO 639-1 (de, en …).</summary>
    public string? Language { get; set; }

    public string? Description { get; set; }

    /// <summary>The address of a cover (Open Library, a thumbnail of YouTube).</summary>
    public string? CoverUrl { get; set; }

    /// <summary>Keys of other sites (Open Library work, IMDb, YouTube channel …), as <c>key=value</c> lines.</summary>
    public string? ExternalIds { get; set; }

    public LibraryStatus Status { get; set; } = LibraryStatus.Wanted;

    /// <summary>The automatic search (or the subscription) looks for it.</summary>
    public bool Monitored { get; set; } = true;

    public long? QualityProfileId { get; set; }

    public QualityProfile? QualityProfile { get; set; }

    public long? CategoryId { get; set; }

    public Category? Category { get; set; }

    /// <summary>What the automatic search asks for; empty = title and creator.</summary>
    public string? SearchTerm { get; set; }

    public DateTime? LastSearchDate { get; set; }

    /// <summary>A subscription: the channel, playlist or feed whose new entries are downloaded (yt-dlp); null = a single item.</summary>
    public string? SubscriptionUrl { get; set; }

    /// <summary>A subscription takes only entries of the last days (0 = all).</summary>
    public int SubscriptionMaxAgeDays { get; set; } = 30;

    /// <summary>A subscription keeps only the newest files (0 = all).</summary>
    public int SubscriptionKeepCount { get; set; }

    public DateTime? SubscriptionCheckedDate { get; set; }

    public string? Note { get; set; }

    public ICollection<LibraryFile> Files { get; set; } = [];
}

/// <summary>A file of a library item in a storage.</summary>
public sealed class LibraryFile : Entity
{
    public long LibraryItemId { get; set; }

    public LibraryItem? LibraryItem { get; set; }

    /// <summary>The storage; null = the complete folder of the data volume.</summary>
    public long? StorageLocationId { get; set; }

    /// <summary>The path inside the storage.</summary>
    public string Path { get; set; } = string.Empty;

    public long Size { get; set; }

    /// <summary>The quality key the release was parsed as (1080p, epub …).</summary>
    public string? Quality { get; set; }

    public string? ReleaseTitle { get; set; }

    public int Score { get; set; }

    /// <summary>The id of the entry at its source (the video id of a subscription), so it is never downloaded twice.</summary>
    public string? SourceId { get; set; }

    /// <summary>The download it came from.</summary>
    public long? JobId { get; set; }
}

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------
// The downloader
// ---------------------------------------------------------------------------------------------------------------------------------------------------------------

/// <summary>Where a download comes from, and so which downloader handles it.</summary>
public enum DownloadKind
{
    /// <summary>An NZB: articles from the news servers.</summary>
    Usenet = 1,

    /// <summary>A plain address (http, https).</summary>
    Http = 2,

    /// <summary>An item of the Internet Archive (all its files or some).</summary>
    InternetArchive = 3,

    /// <summary>A file of Anna's Archive (by its MD5).</summary>
    AnnasArchive = 4,

    /// <summary>A video, a playlist or a channel through yt-dlp.</summary>
    YouTube = 5,
}

/// <summary>The priorities of SABnzbd (same numbers): Force starts even while the queue is paused.</summary>
public enum DownloadPriority
{
    Low = -1,
    Normal = 0,
    High = 1,
    Force = 2,
}

public enum DownloadStatus
{
    /// <summary>Waiting for its turn.</summary>
    Queued = 1,

    /// <summary>Paused by a person (the queue goes on with the others).</summary>
    Paused = 2,

    /// <summary>Fetching what it needs before the download (the NZB, the files of an item, the mirror of a book).</summary>
    Fetching = 3,

    Downloading = 4,

    /// <summary>par2: checking and repairing.</summary>
    Verifying = 5,

    /// <summary>Unpacking the archives.</summary>
    Extracting = 6,

    /// <summary>Renaming and moving into the storage.</summary>
    Moving = 7,

    Completed = 8,

    Failed = 9,
}

/// <summary>
/// A download: in the queue while it is not done, in the history afterwards. Its files are written into its work folder (<c>/data/downloads/incomplete/&lt;Token&gt;</c>)
/// and, when done, named by the category's scheme and moved into its storage.
/// </summary>
public sealed class DownloadJob : Entity
{
    /// <summary>The id of the download for programs (the <c>nzo_id</c> of the SABnzbd API).</summary>
    public Guid Token { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public DownloadKind Kind { get; set; }

    /// <summary>The address, the identifier or the MD5 it comes from; for an uploaded NZB its file name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>What the downloader needs besides (JSON: the files of an item, the format of yt-dlp, the mirrors of a book …).</summary>
    public string? SourceDetail { get; set; }

    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;

    public DownloadPriority Priority { get; set; } = DownloadPriority.Normal;

    /// <summary>The order inside one priority (smaller first).</summary>
    public int QueuePosition { get; set; }

    public long? CategoryId { get; set; }

    public Category? Category { get; set; }

    /// <summary>The post-processing of this download; null = the category's.</summary>
    public PostProcessing? PostProcessing { get; set; }

    /// <summary>The password of the archives (from the NZB or given by a person), encrypted (DataProtection).</summary>
    public string? PasswordProtected { get; set; }

    public long TotalBytes { get; set; }

    public long DownloadedBytes { get; set; }

    /// <summary>Usenet: articles that no server had.</summary>
    public long MissingBytes { get; set; }

    public DateTime? StartedDate { get; set; }

    public DateTime? CompletedDate { get; set; }

    /// <summary>Seconds spent downloading (for the average speed of the history).</summary>
    public int DownloadSeconds { get; set; }

    /// <summary>Why it failed (a sentence); null while it did not.</summary>
    public string? Error { get; set; }

    /// <summary>The steps of the download as lines (<c>[stage] text</c>): download, repair, unpack, move.</summary>
    public string? StageLog { get; set; }

    /// <summary>Where the files are now: the work folder while running; afterwards the folder in the storage.</summary>
    public string? StoragePath { get; set; }

    /// <summary>The storage the files were moved to; null = the complete folder of the data volume.</summary>
    public long? StorageLocationId { get; set; }

    /// <summary>The library item it is for (a grab from the library or a subscription).</summary>
    public long? LibraryItemId { get; set; }

    /// <summary>The indexer the release was found at.</summary>
    public long? IndexerId { get; set; }

    /// <summary>The release as the indexer named it, its quality key and its score (when it was grabbed from a search).</summary>
    public string? ReleaseTitle { get; set; }

    public string? Quality { get; set; }

    public int? Score { get; set; }

    /// <summary>Who or what added it: web, api, sabnzbd, mcp, library, subscription.</summary>
    public string AddedBy { get; set; } = "web";
}

/// <summary>The settings of the whole installation (one row, Id 1).</summary>
public sealed class SystemSetting : Entity
{
    /// <summary>Whether anyone may create an account (the first account of an installation can always sign up and becomes the administrator).</summary>
    public bool RegistrationOpen { get; set; }

    /// <summary>The address the app is reached at from outside (links in mails); empty = the address of the request.</summary>
    public string? PublicUrl { get; set; }

    // ---- the downloader ----

    /// <summary>The whole queue is paused (Force downloads still run).</summary>
    public bool QueuePaused { get; set; }

    /// <summary>The queue starts again by itself at this time (a pause for a while); null = until resumed.</summary>
    public DateTime? QueuePausedUntil { get; set; }

    /// <summary>The speed limit in KB/s (0 = no limit).</summary>
    public int SpeedLimitKbps { get; set; }

    /// <summary>A second limit for a window of the day (e.g. 500 KB/s from 08:00 to 23:00); 0 = no window.</summary>
    public int ScheduledSpeedLimitKbps { get; set; }

    /// <summary>The window of <see cref="ScheduledSpeedLimitKbps"/> in the time zone of the installation (<c>HH:mm</c>); from after to = across midnight.</summary>
    public string? ScheduledFrom { get; set; }

    public string? ScheduledTo { get; set; }

    /// <summary>The time zone of the window (IANA).</summary>
    public string TimeZone { get; set; } = "Europe/Berlin";

    /// <summary>How many downloads run at the same time besides Usenet (http, archive.org, Anna's Archive, yt-dlp); Usenet downloads run one after the other with all connections.</summary>
    public int MaxParallelDownloads { get; set; } = 3;

    /// <summary>Retries of a failed request of an http download before it fails.</summary>
    public int Retries { get; set; } = 3;

    /// <summary>Failed downloads that are retried by themselves (once, after this many minutes; 0 = never).</summary>
    public int RetryFailedMinutes { get; set; }

    /// <summary>Usenet: fail a download early when more than this share of its articles is missing and par2 cannot make up for it (percent; 0 = never early).</summary>
    public int AbortMissingPercent { get; set; } = 10;

    /// <summary>Entries of the history older than this are removed (days; 0 = keep).</summary>
    public int HistoryDays { get; set; } = 90;

    /// <summary>Anna's Archive: the domain of the site (it moves now and then).</summary>
    public string AnnasArchiveDomain { get; set; } = "annas-archive.org";

    /// <summary>yt-dlp: the format (default: the best video and audio, merged).</summary>
    public string? YtDlpFormat { get; set; }

    /// <summary>yt-dlp: the container to merge into (mp4, mkv, webm; empty = what yt-dlp chooses).</summary>
    public string? YtDlpMergeFormat { get; set; }

    /// <summary>yt-dlp: also download and embed the subtitles in these languages (comma separated; empty = none).</summary>
    public string? YtDlpSubtitles { get; set; }

    /// <summary>yt-dlp: cookies (Netscape format) for content behind a sign-in, encrypted. Never sent to a browser.</summary>
    public string? YtDlpCookiesProtected { get; set; }

    /// <summary>The automatic search of wanted library items every this many hours (0 = off).</summary>
    public int AutomaticSearchHours { get; set; } = 12;

    /// <summary>Subscriptions are checked every this many hours (0 = off).</summary>
    public int SubscriptionCheckHours { get; set; } = 6;

    /// <summary>The automatic search takes a release only with at least this score (besides the minimum of the profile).</summary>
    public int AutomaticMinScore { get; set; }
}
