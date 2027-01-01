# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What MatDown is

A downloader with a library, an alternative to the Servarr stack (Sonarr/Radarr/Readarr + Prowlarr + SABnzbd) in one app: **Usenet** (NZB, like SABnzbd: news
servers with priorities, par2 repair, unpacking), **Anna's Archive**, the **Internet Archive** (archive.org), **YouTube** and every site of yt-dlp, and plain
**http** downloads. **Indexers** (Newznab, Anna's Archive, archive.org, YouTube) are searched by hand (like Prowlarr) or by the library (wanted items), the releases
are **ranked** by quality profiles and custom formats. Finished downloads are named by **naming schemes** and moved into **storages** (a folder of the server
or a NAS over SMB, SFTP, FTP, WebDAV). Programs use the **MCP server** (`/mcp`), the **SABnzbd-compatible API** (`/sabnzbd/api`) and the API (`/api/v1`) with
API keys. Part of the Mat family on **MatPlatform 2.4** (MatIdentity sign-in, MatSMTP mail, Mattiverse); it consumes `identity.oidc` and `mail.smtp`, contributes
the launcher MatDown and the widgets queue/library, and offers the platform actions pauseQueue, resumeQueue, cleanUp, checkLocations.

Stack: ASP.NET Core on **.NET 10**, C#, **Razor Pages**, EF Core + **PostgreSQL**, the **MatUi** toolkit of the sister project MatDesign (`wwwroot/matui`, release
0.13.0, copied: never edit by hand), plain JavaScript ES modules without a build step, `ModelContextProtocol.AspNetCore` for MCP. Tools in the image (Ubuntu 24.04):
`par2`, `unrar`, `7z` (or `7zz`), `ffmpeg`, `yt-dlp` (standalone build; a newer one in `/data/tools`). Docker-first. Web port **7671** (pgAdmin 7672, local Postgres
7673). UI languages: English and German (catalog in `Resources/Texts/*.json`). Accent: olive green `#4d7c0f` (white text 5:1; dark accent text `#a8d65e`) – not
yet registered in MatDesign's `matui.apps.css` (it is set in `wwwroot/css/app.css`).

## Build / run / test

- **Build:** `dotnet build MatDown.slnx` (SDK 10, `global.json`). Expected: 0 warnings, 0 errors.
- **Tests:** `dotnet test`. Database tests run when `MATDOWN_TEST_DB` is set (an administrator connection string, e.g.
  `Host=localhost;Port=7673;Username=matdown;Password=matdown;Database=postgres` while the local stack runs); each creates, migrates and drops its own database.
  `UsenetDownloaderTests` run a fake NNTP server in process; `PostProcessorTests` with a tool (`[ToolFact]`) skip when it is not on the PATH. `TextCatalogTests`
  checks every key of the code (areas in its `KeyRegex`) and of the scripts (`t('Queue.X')` → `Js.Queue.X`) in English and German.
- **Run / test the app: always rebuild the container** (`./scripts/redeploy.ps1`, `-Clean` for empty volumes). CSS, JS and cshtml are baked into the image.
- **Test account (always):** `admin@example.com` / `Start12345` – the first account of a fresh stack (it becomes the administrator).
- **Real tests are end to end in a browser** (Playwright's own headless shell via `__launchTarget()`; see the `screenshots` skill): add an http file and a short
  YouTube video, watch the queue, the history, the search, the library; the SABnzbd API with curl (`mode=version|queue|history|addurl`), MCP with a JSON-RPC
  `initialize` / `tools/list` to `/mcp` (Accept: application/json, text/event-stream). Usenet needs a real news server (or the fake one of the tests).
- **Migrations:** `dotnet ef migrations add <Name> -p src/MatDown -o Data/Migrations` (local tool in `dotnet-tools.json`; a design-time factory exists). Applied at start-up.
- **Updating MatUi:** take the release of MatDesign (`origin/main`): the CSS is the parts of `src/MatUi/wwwroot/css` joined in the order of the first line of `matui.css`;
  `matui.js`, `matui.boot.js`, `matui-icons.svg` as they are.
- Write files with the editor tools, not with shell heredocs that contain apostrophes or backslashes. Python is not installed; use node for helper scripts.

## Map

```
src/MatDown
  Program.cs                 composition root: DB, data protection (keys in /data/keys), auth (cookie + MatIdentity), downloaders, indexers, library, MCP, MatPlatform,
                             rate limits (signin, api), forwarded headers from private networks, ApiAuth before the endpoints of programs
  Infrastructure.cs          HealthCheck (--healthcheck, port 7671), Database (migrate with retry, SeedDefaults), SecurityHeaders (CSP; covers from https), MaintenanceService
  Data/                      Entities.cs (User, UserSession, ApiKey, Activity, StorageLocation(+Access), Indexer, UsenetServer, Category, NamingScheme, QualityProfile,
                             CustomFormat, QualityProfileFormat, LibraryItem, LibraryFile, DownloadJob, SystemSetting), AppDbContext.cs, Defaults.cs (categories, naming
                             schemes, profiles, custom formats of a new installation, only while their tables are empty), Migrations/
  Services/Downloads/        THE downloader:
                             DownloadService (static business layer: add with kind detection, pause/resume/retry/delete/priority/move/update, queue as a whole, speed
                             limit, lists of queue and history; permission in every function via Actor), DownloadManager (BackgroundService: picks jobs – Usenet one at a
                             time with all connections, the others up to MaxParallelDownloads, Force ignores the pause –, runs downloader → PostProcessor → Importer,
                             live progress, saves every 3 s, resumes after a restart, notifies by mail), DownloadQueue (scoped facade for platform/MCP/SAB), SpeedLimiter
                             (token bucket, window of the day), JobProgress, IDownloader/JobContext/DownloadResult/DownloadException, DownloadFolders (/data/downloads:
                             incomplete/<token>, complete, nzb; /data/tools), Importer (naming scheme + move into the storage or the complete folder, library files),
                             PostProcessor (+ Unpacking/Par2Repair, Unpacker: par2 r, unrar, 7z; +R +U +D), GrabService (a cached release → a download),
                             Http/ (HttpFetcher: resumable ranges, retries; HttpDownloader), InternetArchive/, AnnasArchive/ (fast download API with the member key of an
                             indexer, else libgen mirrors), YouTube/ (YtDlpDownloader: progress template, info json → naming values, --limit-rate),
                             Usenet/ (NzbParser, NntpConnection (TLS, AUTHINFO, BODY, dot-unstuffing), YencDecoder (CRC32), UsenetServerPool (priorities, retention,
                             connections), UsenetDownloader (state file .matdown-usenet.json, recovery volumes only when articles are missing), UsenetServerTester)
  Services/Indexers/         ISearchSource + NewznabSource, AnnasArchiveSource, InternetArchiveSource, YouTubeSource; SearchService (static: all fitting indexers in
                             parallel – Fits(kind, mediaType) –, rank, cache 6 h, dedupe, order; TestAsync), SearchContext (sources, cache, protector "MatDown.Indexers")
  Services/Ranking/          ReleaseParser (title → ParsedRelease), QualityCatalog (quality keys per media type), ReleaseRanker (profile qualities, languages, custom
                             formats with a regex timeout, sizes, suspicious words, minimum score; every line a ScoreReason)
  Services/Library/          LibraryService (static), AutomaticSearch (BackgroundService: wanted items every AutomaticSearchHours; only releases of a quality the profile
                             lists), SubscriptionMonitor (BackgroundService: yt-dlp --flat-playlist; new entries → downloads; keep count), OpenLibrary, NamingEngine
                             (tokens, formats, cleaning, preview), LibraryUi
  Services/Admin/            the business layer of the administration (static, admin check in every function): Indexer/Server/Category/Naming/Profile/Format/
                             DownloaderSettings admin; secrets with the protectors "MatDown.Indexers", "MatDown.Servers", "MatDown.Downloader"
  Services/Api/              ApiAuth (API key middleware for /api/v1, /sabnzbd, /mcp), LiveEndpoints (/live/*: queue, status, actions, detect – antiforgery),
                             SabnzbdApi (/sabnzbd/api: version, get_config, get_cats, queue, history, addurl, addfile, pause, resume, priority, retry, change_cat,
                             speedlimit; ids SABnzbd_nzo_<token>), RestApi (/api/v1)
  Services/Mcp/              McpSetup (stateless streamable HTTP at /mcp, read-only keys see only ReadOnly tools, changes audited), DownloadTools, SearchTools
  Services/Locations/        the storages (from MatDrive/MatFile): providers Local/SMB/SFTP/FTP/WebDAV, PathGuard, ConnectionPool, LocationMonitor, LocationService
                             (half a file never counts as whole, a replaced file is never deleted first, a delete hits a link itself, also one that Samba follows silently, a move deletes only what it copied:
                             LocationSafetyTests, against small servers in the process; keep the providers the same as MatDrive's)
  Services/Tools/            ProcessRunner + ToolPaths (par2, unrar, 7zz/7z, ffmpeg, yt-dlp), YtDlpUpdater
  Services/Accounts|Auth/    profiles, users, API keys (hash only, read-only or full), sessions, MatIdentity sign-in, GDPR export/erase
  Services/                  Actor, Outcome, Ui (icons, bytes, speed, duration, age), MenuService, InstanceService, ListModels, Dates, FileNames, WebHelpers
  MatPlatform/               copy of the shared package (MatDesign, 2.4.0). Never edit here.
  Platform/                  MatDownPlatform (definition, state, configure, actions, health), MatDownIdentityUsers
  Controls/                  ONE code base per control: <md-field>, <md-buttons>, <md-table>, <md-tabs>/<md-tab>
  Pages/                     Index (landing), Dashboard, Downloads/ (Index = queue, Add, History, Item/{id}), Search/, Library/ (Index, Edit with tabs), Locations/ (browse
                             a storage), Account/ (profile, password, ApiKeys, data), Admin/ (Indexers, Servers, Categories, Naming, Profiles (+Formats tab), Formats,
                             Downloader, Locations, Users, Connections, Activity, System), About
  wwwroot/js/                util.js, queue.js (live queue), status.js (menu speed box), add.js (kind detection), locations.js, offline.js, pwa.js; sw.js (PWA)
  wwwroot/css/               app.css (accent, md-*), admin.css, locations.css
docs/logo/                   the logo: matdown-logo(-dark).svg (word mark), -mark.svg, -favicon.svg (simplified), -maskable.svg, -mono.svg, -mark-512.png
```

## Conventions

**Database (PostgreSQL)**: tables PascalCase and singular, key always `Id` BIGINT, every record has `CreateDate/CreateUserId/UpdateDate/UpdateUserId` (filled by
`AppDbContext.SaveChanges`), `UpdateState` (0 deleted, 1 created, 2 updated) for soft delete. A `Token` (uuid) for a security key (`UserSession.Token`, `DownloadJob.Token`).

**Security**: secrets (server passwords, indexer keys, archive passwords, yt-dlp cookies) encrypted with DataProtection (keys in the volume), never sent to a browser;
API keys only as SHA-256. The Newznab NZB link carries the indexer key: show sources only through `GrabService.Display`. Every change of `/live` needs the antiforgery
header. External tools run through `ProcessRunner` (arguments one by one, never a shell). Every path of a storage goes through `PathGuard`.

**Permissions**: everyone sees the queue, the history and the library; a person changes their own downloads and library items, an administrator all of them and the
queue as a whole (pause, speed limit) and the administration. Checked in the business layer (`Actor.MayChange`, `Actor.MayAdminister`), not only in the pages.

**UI (MatDesign rules)**: CRUD = list page (toolbar above, table, pager under it, actions left below) + separate edit page (Save, Back, space, Delete); entities with
areas use tabs (a download, a library item, a profile, the downloader settings). Icons via `Ui.Icon`. Every `td` has `data-label`. The version at the foot of the
menu links to `/About`. The look is `airy` (`data-look` on `<html>` in every layout, MatDesign rule COLOR-12).

**Code**: Microsoft C# guidelines, file-scoped namespaces, `.editorconfig`. The business layer is static classes taking the `AppDbContext` and the actor. No database
queries in page models or views beyond calling the business layer. English identifiers and comments, UI texts only in the catalog.

**Compose files**: no environment variables to set, no placeholders; a stack (`name:`) per file; `docker-compose.yml` (release), `.dev.yml` (nightly + pgAdmin), `.local.yml`
(build + pgAdmin, subnet 10.253.76.0/24). Volumes `web-data` and `db-data` (Compose adds the stack name).

**Git**: commit under the user's name; never add a Claude/Anthropic co-author trailer or a "generated with" line (global rule of the user; it overrides any default). Branches:
`main` = release, `dev` = development. Versions: release `<major>.<minor>.<build>-<date>`, development `nightly-<build>-<date>`, local `local-<date>` (`Directory.Build.props`;
`.github/workflows/build.yml` builds, tests and pushes the image for both branches).
