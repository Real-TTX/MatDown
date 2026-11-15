# syntax=docker/dockerfile:1

# ---------------------------------------------------------------------------
# Build stage
# ---------------------------------------------------------------------------
# The build runs on the builder's own platform: the published app is portable (no native host), so the arm64 image needs no emulation here.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG Channel=local
ARG BuildNumber=0
ARG BuildDate=
WORKDIR /src

# Restore first (better layer caching).
COPY ["global.json", "Directory.Build.props", "./"]
COPY ["src/MatDown/MatDown.csproj", "src/MatDown/"]
RUN dotnet restore "src/MatDown/MatDown.csproj"

COPY src src
# Fall back to today's date when BuildDate is not supplied, so the version never ends in "-".
RUN BUILD_DATE="${BuildDate:-$(date -u +%Y%m%d)}" && \
    dotnet publish "src/MatDown/MatDown.csproj" \
    -c Release -o /app/publish --no-restore \
    -p:UseAppHost=false \
    -p:Channel=$Channel -p:BuildNumber=$BuildNumber -p:BuildDate=$BUILD_DATE

# ---------------------------------------------------------------------------
# Runtime stage (ASP.NET Core base image, Ubuntu 24.04)
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG TARGETARCH

LABEL org.opencontainers.image.title="MatDown" \
      org.opencontainers.image.description="Downloader mit Bibliothek – Usenet (NZB), Anna's Archive, archive.org und YouTube, Indexer-Suche mit Release-Ranking, Speicher auf dem NAS" \
      org.opencontainers.image.source="https://github.com/Real-TTX/MatDown"

# The tools of the post-processing and of the videos:
#   par2           verify and repair (par2cmdline)
#   unrar, 7z      unpack rar (also RAR5), 7z and zip
#   ffmpeg         yt-dlp merges video and audio and embeds subtitles and thumbnails with it
#   yt-dlp         the standalone build of the release (no Python needed); a newer one can be fetched at run time into /data/tools (Administration → Downloader)
RUN apt-get update \
    && apt-get install -y --no-install-recommends par2 unrar 7zip ffmpeg ca-certificates curl \
    && rm -rf /var/lib/apt/lists/* \
    && case "$TARGETARCH" in arm64) ytdlp=yt-dlp_linux_aarch64 ;; *) ytdlp=yt-dlp_linux ;; esac \
    && curl -fsSL -o /usr/local/bin/yt-dlp "https://github.com/yt-dlp/yt-dlp/releases/latest/download/$ytdlp" \
    && chmod 0755 /usr/local/bin/yt-dlp \
    && apt-get purge -y curl && apt-get autoremove -y

WORKDIR /app

ENV ASPNETCORE_URLS=http://+:7671 \
    HTTP_PORTS="" \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=0 \
    TZ=Europe/Berlin

EXPOSE 7671

COPY --from=build /app/publish .

# One volume for what the app keeps in files: the keys that protect the sessions and secrets, the downloads (incomplete, complete, nzb), newer tools.
# The storages (a NAS) are bind mounts below /storage or shares (SMB, SFTP, FTP, WebDAV); the database is the other container.
RUN mkdir -p /data/keys /data/downloads /data/tools /storage && chown -R $APP_UID:$APP_UID /data /storage
VOLUME /data
USER $APP_UID

# The app checks itself on /api/health (200 for ok and degraded, 503 for down), so the image needs no curl.
HEALTHCHECK --interval=30s --timeout=8s --start-period=30s --retries=3 \
    CMD ["dotnet", "MatDown.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "MatDown.dll"]
