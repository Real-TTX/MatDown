<div align="center">

<img src="docs/logo/matdown-mark-512.png" width="96" alt="MatDown" />

# MatDown

**A downloader with a library – Usenet, Anna's Archive, archive.org, YouTube.**

One app instead of Sonarr, Radarr, Readarr, Prowlarr and SABnzbd side by side: a queue like SABnzbd, the search over all your indexers like Prowlarr with release
ranking, a library that searches by itself, subscriptions to channels, naming schemes and your NAS as storage. One container plus PostgreSQL.

</div>

![The queue: two downloads running under a speed limit, the state of the queue above, the actions below](docs/images/queue.png)

---

## What it does

| Area | What you get |
|---|---|
| **Downloads** | One queue for every source: **Usenet** (NZB links and files; news servers with connections, priorities and retention, backup servers for missing articles, par2 repair, unrar/7-Zip unpacking with passwords), **Anna's Archive** (by MD5; the fast downloads of a member key, else the mirrors), the **Internet Archive** (all original files of an item), **YouTube** and every site of yt-dlp (videos, playlists, channels, subtitles), and plain **http** addresses. The kind is recognised by itself |
| **Queue** | Async downloads with live progress, priorities (Low … Force), order, pause and resume, pause the whole queue for a while, a speed limit (and a second limit for a time window of the day), parallel downloads, retries, resume after a restart |
| **Search** | All indexers at once like Prowlarr: **Newznab** indexers, Anna's Archive, the Internet Archive, YouTube; every release parsed (resolution, source, codec, HDR, audio, group, languages, formats) and **ranked** by a quality profile and custom formats, with the reasons; grab into a category |
| **Library** | Wanted books, movies, series, music … searched and grabbed by themselves; **subscriptions** to channels and playlists whose new videos come by themselves; books looked up in Open Library |
| **Naming** | Naming schemes per category with tokens like `{Title}`, `{Year}`, `{Author}`, `{Quality}`, `{Channel}`, `{UploadDate:yyyy-MM-dd}` and a preview |
| **Storages** | Finished downloads go to a folder of the server or a share of a NAS over **SMB**, SFTP, FTP or WebDAV; the storages can be browsed like a file explorer |
| **Programs** | An **MCP server** for AI clients (`/mcp`), the **SABnzbd API** for Sonarr, Radarr, Readarr and Lidarr (`/sabnzbd/api`) and an API (`/api/v1`) – with API keys that only read or also change |
| **Mat family** | Sign-in through MatIdentity, mail through MatSMTP (done or failed downloads), set up and watched by Mattiverse (MatPlatform 2.4) |

English and German, light and dark, a phone layout, and an installable app (PWA); without a network the pages you opened can still be read.

| | |
|---|---|
| ![The overview with the key figures, what runs and what finished](docs/images/dashboard.png) | ![The search over the indexers, every release with its score](docs/images/search.png) |
| ![The library: wanted books and a subscription](docs/images/library.png) | ![The history with where every download went](docs/images/history.png) |

<p align="center"><img src="docs/images/phone.png" width="300" alt="The queue on a phone" /></p>

## Quick start

```yaml
name: matdown

services:
  web:
    image: ghcr.io/real-ttx/matdown:latest
    restart: unless-stopped
    ports:
      - "7671:7671"
    volumes:
      - web-data:/data
    depends_on:
      db:
        condition: service_healthy

  db:
    image: postgres:17
    restart: unless-stopped
    environment:
      POSTGRES_DB: matdown
      POSTGRES_USER: matdown
      POSTGRES_PASSWORD: matdown
    volumes:
      - db-data:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U matdown -d matdown"]
      interval: 5s
      timeout: 5s
      retries: 20

volumes:
  web-data:
  db-data:
```

`docker compose up -d`, open <http://localhost:7671> and register: the first account is the administrator. Then:

1. **Administration → Indexers**: a Newznab indexer (address and API key), Anna's Archive (optionally with a member key), the Internet Archive, YouTube.
2. **Administration → Usenet servers**: your news servers (host, port, SSL, account, connections; priority 0 = primary, higher = backup).
3. **Administration → Storages**: your NAS (SMB, SFTP, FTP, WebDAV) or a folder of the host mounted below `/storage` (e.g. `- /mnt/nas/media:/storage/media` under `volumes:` of `web`).
4. **Administration → Categories**: which storage and folder a category goes to (movies, tv, books, audiobooks, music, youtube, software and misc are there already, with naming schemes and quality profiles).

The image contains `par2`, `unrar`, `7-Zip`, `ffmpeg` and `yt-dlp` (a newer yt-dlp can be fetched under Administration → Downloader).

## Programs

| | |
|---|---|
| **Sonarr, Radarr, Readarr, Lidarr** | Add a download client **SABnzbd**: host and port of MatDown, URL base `sabnzbd`, an API key of MatDown (Settings → API keys, "may change things"), the category of MatDown |
| **AI clients (MCP)** | `claude mcp add --transport http matdown http://<host>:7671/mcp --header "Authorization: Bearer md_…"` – tools for the state, the queue, the history, adding, pausing, the speed limit, the search with grab and the library; a read-only key sees only the tools that change nothing |
| **API** | `GET /api/v1/status`, `/queue`, `/history`, `/search?q=`, `/library`, `/categories`; `POST /api/v1/downloads`, `/grab`, `/queue/pause`, `/queue/resume`, `/library`; `PUT /api/v1/queue/speed`; `DELETE /api/v1/downloads/{id}` – with `Authorization: Bearer`, `X-Api-Key` or `?apikey=` |

## Versions and images

| Branch | Version | Image |
|---|---|---|
| `main` | `<major>.<minor>.<build>-<date>` (e.g. `0.1.12-20261115`) | `ghcr.io/real-ttx/matdown:latest`, `:release`, `:<version>` |
| `dev` | `nightly-<build>-<date>` | `ghcr.io/real-ttx/matdown:nightly`, `:<version>` – `docker-compose.dev.yml` (with pgAdmin) |
| local | `local-<date>` | `docker-compose.local.yml` builds it (with pgAdmin and Postgres on 7673): `./scripts/redeploy.ps1` |

The version at the foot of the menu leads to the About page.

## Development

```powershell
dotnet build MatDown.slnx          # 0 warnings, 0 errors
dotnet test                         # database tests with MATDOWN_TEST_DB=Host=localhost;Port=7673;Username=matdown;Password=matdown;Database=postgres
./scripts/redeploy.ps1              # rebuild the container and start the local stack (-Clean: empty volumes)
```

ASP.NET Core 10 with Razor Pages, EF Core and PostgreSQL, the MatUi toolkit of MatDesign, plain JavaScript modules. More in [CLAUDE.md](CLAUDE.md).

Made by Matthias Schmoldt.
