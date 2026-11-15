# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What MatDown is

A downloader with a library, an alternative to the Servarr stack (Sonarr/Radarr/Readarr + Prowlarr + SABnzbd) in one app: **Usenet** (NZB, like SABnzbd: news
servers with priorities, par2 repair, unpacking), **Anna's Archive**, the **Internet Archive** (archive.org), **YouTube** and every site of yt-dlp, and plain
**http** downloads. **Indexers** (Newznab, Anna's Archive, archive.org, YouTube) are searched by hand (like Prowlarr) or by the library (wanted items), the releases
are **ranked** by quality profiles and custom formats. Finished downloads are named by **naming schemes** and moved into **storages** (a folder of the server
or a NAS over SMB, SFTP, FTP, WebDAV). Programs use the **MCP server** (`/mcp`), the **SABnzbd-compatible API** (`/sabnzbd/api`) and the API (`/api/v1`) with
API keys. Part of the Mat family on **MatPlatform 2.4** (MatIdentity sign-in, MatSMTP mail, Mattiverse).

Stack: ASP.NET Core on **.NET 10**, C#, **Razor Pages**, EF Core + **PostgreSQL**, the **MatUi** toolkit of the sister project MatDesign (`wwwroot/matui`, release
0.12.0, copied: never edit by hand), plain JavaScript ES modules without a build step. Tools in the image: `par2`, `unrar`, `7z` (or `7zz`), `ffmpeg`, `yt-dlp`.
Docker-first. Web port **7671** (pgAdmin 7672, local Postgres 7673). UI languages: English and German (catalog in `Resources/Texts/*.json`). Accent: olive green
`#4d7c0f` (white text 5:1).

## Build / run / test

- **Build:** `dotnet build MatDown.slnx` (SDK 10, `global.json`). Expected: 0 warnings, 0 errors.
- **Tests:** `dotnet test`. Database tests run when `MATDOWN_TEST_DB` is set (an administrator connection string, e.g.
  `Host=localhost;Port=7673;Username=matdown;Password=matdown;Database=postgres` while the local stack runs).
- **Run / test the app: always rebuild the container** (`./scripts/redeploy.ps1`, `-Clean` for empty volumes). CSS, JS and cshtml are baked into the image.
- **Test account (always):** `admin@example.com` / `Start12345` – the first account of a fresh stack (it becomes the administrator).
- **Migrations:** `dotnet ef migrations add <Name> -p src/MatDown -o Data/Migrations` (local tool in `dotnet-tools.json`). Applied at start-up.
- **Updating MatUi:** take the release of MatDesign (`origin/main`): the CSS is the parts of `src/MatUi/wwwroot/css` joined in the order of the first line of `matui.css`;
  `matui.js`, `matui.boot.js`, `matui-icons.svg` as they are.

## Conventions

**Database (PostgreSQL)**: tables PascalCase and singular, key always `Id` BIGINT, every record has `CreateDate/CreateUserId/UpdateDate/UpdateUserId` (filled by
`AppDbContext.SaveChanges`), `UpdateState` (0 deleted, 1 created, 2 updated) for soft delete. A `Token` (uuid) for a security key (`UserSession.Token`, `DownloadJob.Token`).

**Code**: Microsoft C# guidelines, file-scoped namespaces, `.editorconfig`. The business layer is static classes taking the `AppDbContext` and the actor
(`Services/Actor.cs`); every function checks the permission itself. No database queries in page models or views beyond calling the business layer. English
identifiers and comments, UI texts only in the catalog.

**Compose files**: no environment variables to set, no placeholders; a stack (`name:`) per file; `docker-compose.yml` (release), `.dev.yml` (nightly + pgAdmin), `.local.yml`
(build + pgAdmin, subnet 10.253.76.0/24).

**Git**: commit under the user's name; never add a Claude/Anthropic co-author trailer or a "generated with" line (global rule of the user; it overrides any default). Branches:
`main` = release, `dev` = development. Versions: release `<major>.<minor>.<build>-<date>`, development `nightly-<build>-<date>`, local `local-<date>` (`Directory.Build.props`;
`.github/workflows/build.yml` builds, tests and pushes the image).
