namespace MatDown.Services.Downloads;

/// <summary>
/// The folders of the downloader in the data volume: <c>incomplete/&lt;token&gt;</c> (the work folder of a running download), <c>complete</c> (finished downloads of a
/// category without a storage) and <c>nzb</c> (the NZB files of the queue).
/// </summary>
public sealed class DownloadFolders
{
    public DownloadFolders(IConfiguration configuration)
    {
        var data = configuration["DataDirectory"] ?? "/data";
        Root = Path.GetFullPath(Path.Combine(data, "downloads"));
        Incomplete = Path.Combine(Root, "incomplete");
        Complete = Path.Combine(Root, "complete");
        Nzb = Path.Combine(Root, "nzb");
        Tools = Path.GetFullPath(Path.Combine(data, "tools"));
        foreach (var dir in new[] { Incomplete, Complete, Nzb, Tools })
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // reported by CanWrite (the health check)
            }
        }
    }

    public string Root { get; }

    public string Incomplete { get; }

    public string Complete { get; }

    public string Nzb { get; }

    /// <summary>Tools updated at run time (a newer yt-dlp).</summary>
    public string Tools { get; }

    /// <summary>The work folder of a download (created).</summary>
    public string WorkFolder(Guid token)
    {
        var path = Path.Combine(Incomplete, token.ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>The stored NZB of a download.</summary>
    public string NzbFile(Guid token) => Path.Combine(Nzb, token.ToString("N") + ".nzb");

    public bool CanWrite()
    {
        try
        {
            var probe = Path.Combine(Incomplete, ".probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The free bytes of the volume of the downloads (0 when unknown).</summary>
    public long FreeSpace()
    {
        try
        {
            return new DriveInfo(Root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    /// <summary>Removes the work folders and NZB files of downloads that are gone; answers how many.</summary>
    public int RemoveOrphanWorkFolders(IReadOnlySet<Guid> active)
    {
        var removed = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(Incomplete))
            {
                if (Guid.TryParseExact(Path.GetFileName(dir), "N", out var token) && !active.Contains(token))
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
            }

            foreach (var file in Directory.EnumerateFiles(Nzb, "*.nzb"))
            {
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var token) && !active.Contains(token))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the next round tries again
        }

        return removed;
    }
}
