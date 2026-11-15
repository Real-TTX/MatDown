using System.Text.Json;
using MatDown.Services;
using MatDown.Services.Downloads;
using MatDown.Services.Locations;
using MatPlatform;

namespace MatDown.Platform;

/// <summary>
/// MatDown as an app of the platform contract (MatDesign docs/PLATFORM.md, contract 2) on the shared package MatPlatform (the folder <c>MatPlatform/</c>, a copy):
/// how a consumer such as Mattiverse shows MatDown (<see cref="Describe"/>: tiles, the few settings, buttons), what it consumes (the sign-in through MatIdentity and the
/// mail through MatSMTP, both set by their variables), what it adds to a shell (the launcher Downloads, two widgets), its values and what its buttons do.
/// The values come from the services (no DbContext here: this is the web layer).
/// </summary>
public sealed class MatDownPlatform(InstanceService instance, LocationMonitor locations, DownloadQueue queue, MatPlatformSettings settings, ILogger<MatDownPlatform> log)
    : IMatPlatformState, IMatPlatformConfiguration, IMatPlatformActions, IMatPlatformHealth
{
    /// <summary>The id of MatDown in the platform (and the default client id at MatIdentity).</summary>
    public const string AppId = "matdown";

    /// <summary>The accent of MatDown (an olive green, white text 5:1; see <c>wwwroot/css/app.css</c>).</summary>
    public const string Accent = "#4d7c0f";

    /// <summary>The MatApiDefinition of MatDown (<c>GET /api</c>) without <c>MAT_PUBLIC_URL</c>.</summary>
    public static void Describe(MatPlatformBuilder o) => Describe(o, null);

    /// <summary>
    /// The MatApiDefinition of MatDown (<c>GET /api</c>); <c>auth</c> and <c>endpoints</c> are set by MatPlatform. <paramref name="publicUrl"/> is the value of
    /// <c>MAT_PUBLIC_URL</c>: while it is set, the field <c>publicUrl</c> is fixed.
    /// </summary>
    public static void Describe(MatPlatformBuilder o, string? publicUrl)
    {
        var T = o.T;

        o.App(AppId, "MatDown", T("Downloader mit Bibliothek: Usenet, Anna's Archive, archive.org und YouTube", "Downloader with a library: Usenet, Anna's Archive, archive.org and YouTube"),
            AppInfo.Version, "/img/logo/matdown-mark.svg", Accent, "/Dashboard");

        // What MatDown uses from other apps: the sign-in and the mail, set by their variables.
        o.Consumes(MatCapabilities.IdentityOidc, optional: true);
        o.Consumes(MatCapabilities.MailSmtp, optional: true);

        // What MatDown adds to the home screen of a shell (Mattiverse): the downloads with the views of its menu, and two widgets.
        o.Launcher("downloads", "MatDown", "/img/logo/matdown-mark.svg", "/Dashboard");
        o.QuickAction("downloads", T("Download hinzufügen", "Add a download"), "plus", url: "/Downloads/Add");
        o.QuickAction("downloads", T("Warteschlange", "Queue"), "download", url: "/Downloads");
        o.QuickAction("downloads", T("Suche", "Search"), "search", url: "/Search");
        o.QuickAction("downloads", T("Bibliothek", "Library"), "book", url: "/Library");
        o.Widget(new MatWidget("queue", T("Downloads", "Downloads"), MatWidgetKinds.Tiles, "medium")
        {
            Items = ["queued", "running", "completed7", "failed7"],
            Icon = "download",
            Url = "/Downloads",
        });
        o.Widget(new MatWidget("library", T("Bibliothek", "Library"), MatWidgetKinds.Stat)
        {
            Items = ["library"],
            Icon = "book",
            Url = "/Library",
        });

        o.Page("overview", T("Übersicht", "Overview"), "dashboard",
            MatSection.Tiles("queued", "running", "paused", "completed7", "failed7", "downloaded7", "library", "wanted", "subscriptions", "indexers", "servers", "locations", "free", "users", "registration", "lastActivity"),
            MatSection.Actions("openApp", "openQueue", "openIndexers", "openServers", "openConnections", "openActivity", "openSystem", "pauseQueue", "resumeQueue", "cleanUp", "checkLocations"));
        o.Page("settings", T("Einstellungen", "Settings"), "settings",
            MatSection.Form(T("Allgemein", "General"), "registrationOpen", "publicUrl"),
            MatSection.Form(T("Downloader", "Downloader"), "speedLimitKbps", "maxParallel"));

        o.Tile("queued", T("In der Warteschlange", "Queued"), icon: "list");
        o.Tile("running", T("Laufen gerade", "Running"), icon: "download");
        o.Tile("paused", T("Warteschlange", "Queue"), "status", icon: "pause");
        o.Tile("completed7", T("Fertig in 7 Tagen", "Completed in 7 days"), icon: "check-circle");
        o.Tile("failed7", T("Fehlgeschlagen in 7 Tagen", "Failed in 7 days"), icon: "x-circle");
        o.Tile("downloaded7", T("Geladen in 7 Tagen", "Downloaded in 7 days"), "text", icon: "hard-drive");
        o.Tile("library", T("In der Bibliothek", "In the library"), icon: "book");
        o.Tile("wanted", T("Gesucht", "Wanted"), icon: "star");
        o.Tile("subscriptions", T("Abonnements", "Subscriptions"), icon: "tv");
        o.Tile("indexers", T("Indexer", "Indexers"), icon: "search");
        o.Tile("servers", T("Usenet-Server", "Usenet servers"), icon: "globe");
        o.Tile("locations", T("Speicher", "Storages"), icon: "server");
        o.Tile("free", T("Frei für Downloads", "Free for downloads"), "text", icon: "hard-drive");
        o.Tile("users", T("Aktive Benutzer", "Active users"), icon: "users");
        o.Tile("registration", T("Registrierung", "Sign-up"), "status", icon: "user");
        o.Tile("lastActivity", T("Letzte Aktivität", "Last activity"), "time", icon: "activity");

        o.Field(new MatField("registrationOpen", T("Registrierung offen", "Open sign-up"), "bool")
        {
            Hint = T("Aus: nur Administratoren legen Konten an.", "Off: only administrators create accounts."),
        });
        var address = new MatField("publicUrl", T("Öffentliche Adresse", "Public address"), "url")
        {
            Max = 300,
            Placeholder = "https://down.example.com",
            Hint = T("Für Links in E-Mails; leer: die Adresse des Aufrufs.", "For links in mails; empty: the address of the request."),
        };
        o.Field(publicUrl is null ? address : address with
        {
            Fixed = true,
            Hint = T("Festgelegt durch MAT_PUBLIC_URL (Mattiverse); hier lässt sie sich nicht ändern.", "Set by MAT_PUBLIC_URL (Mattiverse); it cannot be changed here."),
        });
        o.Field(new MatField("speedLimitKbps", T("Geschwindigkeitslimit (KB/s)", "Speed limit (KB/s)"), "number") { Min = 0, Max = 10_000_000, Hint = T("0 = unbegrenzt.", "0 = no limit.") });
        o.Field(new MatField("maxParallel", T("Parallele Downloads (außer Usenet)", "Parallel downloads (besides Usenet)"), "number") { Min = 1, Max = 20 });

        o.LinkAction("openApp", T("Öffnen", "Open"), "external", "/Dashboard");
        o.LinkAction("openQueue", T("Warteschlange", "Queue"), "download", "/Downloads");
        o.LinkAction("openIndexers", T("Indexer", "Indexers"), "search", "/Admin/Indexers");
        o.LinkAction("openServers", T("Usenet-Server", "Usenet servers"), "globe", "/Admin/Servers");
        o.LinkAction("openConnections", T("Verbindungen", "Connections"), "plug", "/Admin/Connections");
        o.LinkAction("openActivity", T("Aktivität", "Activity"), "activity", "/Admin/Activity");
        o.LinkAction("openSystem", T("System", "System"), "settings", "/Admin/System");
        o.PostAction("pauseQueue", T("Warteschlange anhalten", "Pause the queue"), "pause");
        o.PostAction("resumeQueue", T("Warteschlange fortsetzen", "Resume the queue"), "play");
        o.PostAction(
            "cleanUp",
            T("Aufräumen", "Clean up"),
            "broom",
            T("Beendete Sitzungen, alte Einträge des Verlaufs und verwaiste Arbeitsordner jetzt entfernen?",
              "Remove ended sessions, old entries of the history and orphaned work folders now?"));
        o.PostAction("checkLocations", T("Speicher prüfen", "Check storages"), "refresh");

        o.Role("admin", T("Administrator", "Administrator"));
        o.Role("user", T("Benutzer", "User"));
    }

    public async Task<IReadOnlyList<MatHealthCheck>> CheckHealthAsync(MatPlatformCall call, CancellationToken ct)
    {
        if (!await instance.CanConnectAsync(ct))
        {
            return [new MatHealthCheck("database", "down", call.T("Die Datenbank ist nicht erreichbar.", "The database cannot be reached."))];
        }

        var checks = new List<MatHealthCheck> { new("database", "ok") };
        checks.Add(instance.CanWriteFiles()
            ? new MatHealthCheck("files", "ok")
            : new MatHealthCheck("files", "down", call.T("Der Download-Ordner ist nicht beschreibbar.", "The download folder cannot be written.")));
        var snapshot = await instance.SnapshotAsync(ct);
        if (await instance.AnyUserAsync() && snapshot.Admins == 0)
        {
            checks.Add(new MatHealthCheck("administrators", "degraded", call.T("Kein aktiver Administrator.", "No active administrator.")));
        }

        checks.Add(snapshot.FreeBytes is > 0 and < 2L * 1024 * 1024 * 1024
            ? new MatHealthCheck("space", "degraded", call.T("Weniger als 2 GB frei für Downloads.", "Less than 2 GB free for downloads."))
            : new MatHealthCheck("space", "ok"));
        checks.Add(await LocationHealthAsync(call, ct));
        return checks;
    }

    public async Task<IReadOnlyDictionary<string, MatStateValue>> GetStateAsync(MatPlatformCall call, CancellationToken ct)
    {
        var s = await instance.SnapshotAsync(ct);
        var (open, _) = await instance.SettingsAsync();
        var status = await queue.StatusAsync(ct);
        return new Dictionary<string, MatStateValue>
        {
            ["queued"] = new(s.Queued),
            ["running"] = new(s.Running),
            ["paused"] = status.Paused
                ? new MatStateValue("warning", Text: call.T("Angehalten", "Paused"))
                : new MatStateValue("ok", Text: call.T("Läuft", "Running")),
            ["completed7"] = new(s.CompletedLast7Days),
            ["failed7"] = s.FailedLast7Days > 0 ? new MatStateValue(s.FailedLast7Days, "warning") : new MatStateValue(s.FailedLast7Days),
            ["downloaded7"] = new(Ui.Bytes(s.DownloadedBytesLast7Days)),
            ["library"] = new(s.LibraryItems),
            ["wanted"] = new(s.Wanted),
            ["subscriptions"] = new(s.Subscriptions),
            ["indexers"] = new(s.Indexers),
            ["servers"] = new(s.Servers),
            ["locations"] = new(s.Storages),
            ["free"] = new(s.FreeBytes <= 0 ? null : Ui.Bytes(s.FreeBytes)),
            ["users"] = new(s.Users),
            ["registration"] = open
                ? new MatStateValue("info", Text: call.T("Offen", "Open"))
                : new MatStateValue("ok", Text: call.T("Geschlossen", "Closed")),
            ["lastActivity"] = new(s.LastActivityUtc is { } last ? new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Utc)) : null),
        };
    }

    public async Task<IReadOnlyDictionary<string, object?>> GetConfigurationAsync(MatPlatformCall call, CancellationToken ct)
    {
        var st = await instance.SystemSettingsAsync();
        var downloader = await queue.SettingsAsync(ct);
        return new Dictionary<string, object?>
        {
            ["registrationOpen"] = st.RegistrationOpen,
            ["publicUrl"] = st.PublicUrl ?? string.Empty,
            ["speedLimitKbps"] = downloader.SpeedLimitKbps,
            ["maxParallel"] = downloader.MaxParallelDownloads,
        };
    }

    /// <summary>The values are checked against the definition already (MatPlatform, <c>CheckValues</c>); the address is checked once more like on the admin page.</summary>
    public async Task<IReadOnlyDictionary<string, string>> ConfigureAsync(IReadOnlyDictionary<string, JsonElement> values, MatPlatformCall call, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>();
        bool? open = null;
        string? url = null;
        int? limit = null, parallel = null;
        foreach (var (key, value) in values)
        {
            switch (key)
            {
                case "registrationOpen" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    open = value.GetBoolean();
                    break;
                case "publicUrl" when settings.AppPublicUrl is not null:
                    errors[key] = call.T("Festgelegt durch MAT_PUBLIC_URL.", "Set by MAT_PUBLIC_URL.");
                    break;
                case "publicUrl" when value.ValueKind is JsonValueKind.String:
                    url = value.GetString()!;
                    break;
                case "publicUrl" when value.ValueKind is JsonValueKind.Null:
                    url = string.Empty;
                    break;
                case "speedLimitKbps" when value.TryGetInt32(out var l) && l is >= 0 and <= 10_000_000:
                    limit = l;
                    break;
                case "maxParallel" when value.TryGetInt32(out var p) && p is >= 1 and <= 20:
                    parallel = p;
                    break;
                default:
                    errors[key] = call.T("Dieser Wert passt nicht.", "This value does not fit.");
                    break;
            }
        }

        if (url is not null && InstanceService.NormalizePublicUrl(url) is { } normalized && !InstanceService.IsPublicUrl(normalized))
        {
            errors["publicUrl"] = call.T("Eine vollständige Adresse mit http:// oder https://.", "A complete address with http:// or https://.");
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        await instance.SaveSettingsAsync(open, url);
        if (limit is { } kbps)
        {
            await queue.SetSpeedLimitAsync(kbps, null, ct);
        }

        if (parallel is { } n)
        {
            await queue.SetParallelAsync(n, ct);
        }

        log.LogInformation("Settings changed through the platform API by {Caller}: {Keys}", call.Caller, string.Join(", ", values.Keys));
        return errors;
    }

    public async Task<MatActionResult?> RunActionAsync(string id, MatPlatformCall call, CancellationToken ct)
    {
        switch (id)
        {
            case "checkLocations":
                return await CheckLocationsAsync(call, ct);
            case "pauseQueue":
                await queue.PauseAllAsync(null, null, ct);
                log.LogInformation("Queue paused through the platform API by {Caller}", call.Caller);
                return new MatActionResult(true, call.T("Die Warteschlange ist angehalten.", "The queue is paused."));
            case "resumeQueue":
                await queue.ResumeAllAsync(null, ct);
                log.LogInformation("Queue resumed through the platform API by {Caller}", call.Caller);
                return new MatActionResult(true, call.T("Die Warteschlange läuft wieder.", "The queue runs again."));
            case "cleanUp":
                var result = await instance.CleanUpAsync(ct);
                log.LogInformation("Clean-up through the platform API by {Caller}: {Sessions} sessions, {History} history entries", call.Caller, result.Sessions, result.History);
                return new MatActionResult(true, call.T(
                    $"Aufgeräumt: {result.Sessions} Sitzungen, {result.History} Einträge des Verlaufs, {result.Folders} Arbeitsordner.",
                    $"Cleaned up: {result.Sessions} sessions, {result.History} entries of the history, {result.Folders} work folders."));
            default:
                return null;
        }
    }

    // ---- the storages ----------------------------------------------------------------------------------------------------------

    /// <summary>The health entry <c>locations</c>: degraded while the last check could not reach an active storage.</summary>
    private async Task<MatHealthCheck> LocationHealthAsync(MatPlatformCall call, CancellationToken ct)
    {
        var (active, down) = await locations.HealthAsync(ct);
        return down.Count == 0
            ? new MatHealthCheck("locations", "ok", active == 0 ? call.T("Keine aktiven Speicher.", "No active storages.") : null)
            : new MatHealthCheck("locations", "degraded", call.T($"Nicht erreichbar: {string.Join(", ", down)}.", $"Not reachable: {string.Join(", ", down)}."));
    }

    /// <summary>The action <c>checkLocations</c>: checks every active storage now.</summary>
    private async Task<MatActionResult> CheckLocationsAsync(MatPlatformCall call, CancellationToken ct)
    {
        var summary = await locations.CheckAllAsync(ct);
        log.LogInformation("Storages checked through the platform API by {Caller}: {Reachable} of {Total} reachable", call.Caller, summary.Reachable, summary.Total);
        return new MatActionResult(summary.Unreachable == 0, call.T(
            $"{summary.Reachable} von {summary.Total} Speichern erreichbar.",
            $"{summary.Reachable} of {summary.Total} storages reachable."));
    }
}
