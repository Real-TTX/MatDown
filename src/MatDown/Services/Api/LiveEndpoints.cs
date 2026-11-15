using System.Text.Json;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services.Downloads;
using Microsoft.AspNetCore.DataProtection;

namespace MatDown.Services.Api;

public sealed record QueueActionRequest(long[]? Ids, string? Action, string? Value);

public sealed record SpeedRequest(int Kbps);

public sealed record PauseRequest(int? Minutes);

/// <summary>
/// What the scripts of the pages ask for (<c>/live/*</c>, the cookie of the signed-in person, every change with the antiforgery header): the queue with its live
/// progress (polled every two seconds by <c>queue.js</c>), the state of the menu (speed, limit, paused; polled by <c>status.js</c>), actions on downloads and on the
/// queue as a whole. Everything goes through the business layer (<see cref="DownloadService"/>), which checks who may.
/// </summary>
public static class LiveEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapLiveEndpoints(this WebApplication app)
    {
        var live = app.MapGroup("/live").AddEndpointFilter(WebHelpers.Antiforgery);

        live.MapGet("/status", async (HttpContext http, DownloadQueue queue, CurrentUser me) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var status = await queue.StatusAsync(http.RequestAborted);
            return Results.Json(StatusView(status), Json);
        });

        live.MapGet("/queue", async (HttpContext http, AppDbContext db, DownloadManager manager, DownloadQueue queue, CurrentUser me) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = Actor.Person(me.RequiredId, me.IsAdmin);
            var rows = await DownloadService.QueueAsync(db, manager, actor, null, http.RequestAborted);
            var status = await queue.StatusAsync(http.RequestAborted);
            return Results.Json(new { status = StatusView(status), rows = rows.Select(r => RowView(r, actor)) }, Json);
        });

        live.MapPost("/queue/action", async (QueueActionRequest body, HttpContext http, AppDbContext db, DownloadManager manager, DownloadFolders folders, CurrentUser me) =>
        {
            var actor = Actor.Person(me.RequiredId, me.IsAdmin);
            var ids = body.Ids ?? [];
            var ct = http.RequestAborted;
            Outcome<int> result = body.Action switch
            {
                "pause" => await DownloadService.PauseAsync(db, manager, actor, ids, ct),
                "resume" => await DownloadService.ResumeAsync(db, manager, actor, ids, ct),
                "retry" => await DownloadService.RetryAsync(db, manager, actor, ids, ct),
                "delete" => await DownloadService.DeleteAsync(db, manager, folders, actor, ids, deleteFiles: false, ct),
                "delete-files" => await DownloadService.DeleteAsync(db, manager, folders, actor, ids, deleteFiles: true, ct),
                "priority" when Enum.TryParse<DownloadPriority>(body.Value, true, out var p) => await DownloadService.SetPriorityAsync(db, manager, actor, ids, p, ct),
                "move" when ids.Length == 1 && body.Value is "top" or "up" or "down" or "bottom" => Count(await DownloadService.MoveAsync(db, actor, ids[0], body.Value!, ct)),
                _ => Outcome<int>.Fail(Text.T("Common.NotAllowed")),
            };
            return result.NotAllowed ? Results.NotFound() : result.Ok ? Results.Json(new { count = result.Value }, Json) : Results.BadRequest(new { error = result.Error });
        });

        live.MapPost("/queue/speed", async (SpeedRequest body, HttpContext http, AppDbContext db, DownloadManager manager, CurrentUser me) =>
        {
            var result = await DownloadService.SetSpeedLimitAsync(db, manager, Actor.Person(me.RequiredId, me.IsAdmin), body.Kbps, http.RequestAborted);
            return result.Ok ? Results.Json(new { ok = true }, Json) : Results.NotFound();
        });

        live.MapPost("/queue/pause", async (PauseRequest body, HttpContext http, AppDbContext db, DownloadManager manager, CurrentUser me) =>
        {
            var result = await DownloadService.PauseQueueAsync(db, manager, Actor.Person(me.RequiredId, me.IsAdmin), body.Minutes, http.RequestAborted);
            return result.Ok ? Results.Json(new { ok = true }, Json) : Results.NotFound();
        });

        live.MapPost("/queue/resume", async (HttpContext http, AppDbContext db, DownloadManager manager, CurrentUser me) =>
        {
            var result = await DownloadService.ResumeQueueAsync(db, manager, Actor.Person(me.RequiredId, me.IsAdmin), http.RequestAborted);
            return result.Ok ? Results.Json(new { ok = true }, Json) : Results.NotFound();
        });

        // what a source is, while it is typed on the page "Add" (the kind is chosen by itself)
        live.MapGet("/detect", (string? source) =>
        {
            var kind = DownloadService.DetectKind(source);
            return Results.Json(new { kind = kind?.ToString(), name = kind is { } k ? KindName(k) : null }, Json);
        });
    }

    private static Outcome<int> Count(Outcome<bool> moved) => moved.NotAllowed ? Outcome<int>.Denied() : Outcome<int>.Success(1);

    public static object StatusView(QueueStatus status) => new
    {
        paused = status.Paused,
        pausedUntil = status.PausedUntil,
        speed = status.Speed,
        speedText = Ui.Speed(status.Speed),
        limitKbps = status.SpeedLimitKbps,
        limitInForceKbps = status.LimitInForceKbps,
        limitText = status.LimitInForceKbps > 0 ? Text.T("Queue.LimitShort", Ui.Speed(status.LimitInForceKbps * 1024L)) : Text.T("Queue.NoLimit"),
        stateText = status.Paused ? Text.T("Queue.Paused") : status.Running > 0 ? Ui.Speed(status.Speed) : Text.T("Queue.Idle"),
        queued = status.Queued,
        running = status.Running,
        count = status.Queued + status.Running,
    };

    public static object RowView(QueueRow r, Actor actor) => new
    {
        id = r.Id,
        name = r.Name,
        status = r.Status.ToString(),
        statusText = StatusName(r.Status),
        tone = Tone(r.Status),
        priority = r.Priority.ToString(),
        percent = r.Status is DownloadStatus.Verifying or DownloadStatus.Extracting or DownloadStatus.Moving && r.StageShare is { } share
            ? (int)Math.Round(share * 100)
            : Ui.Percent(r.Downloaded, r.Total),
        downloaded = r.Downloaded,
        total = r.Total,
        sizeText = r.Total > 0 ? $"{Ui.Bytes(r.Downloaded)} / {Ui.Bytes(r.Total)}" : Ui.Bytes(r.Downloaded),
        speedText = r.Speed > 0 ? Ui.Speed(r.Speed) : null,
        etaText = r.Eta is { } eta ? Ui.Duration(eta) : null,
        detail = r.Detail,
        missing = r.Missing,
        canChange = actor.MayChange(r.OwnerId),
    };

    public static string StatusName(DownloadStatus status) => Text.T("Downloads.Status." + status);

    public static string KindName(DownloadKind kind) => Text.T("Downloads.Kind." + kind);

    /// <summary>The tone of a state pill (the words still say the state).</summary>
    public static string Tone(DownloadStatus status) => status switch
    {
        DownloadStatus.Downloading or DownloadStatus.Fetching => "info",
        DownloadStatus.Verifying or DownloadStatus.Extracting or DownloadStatus.Moving => "accent",
        DownloadStatus.Completed => "ok",
        DownloadStatus.Failed => "error",
        DownloadStatus.Paused => "warn",
        _ => "plain",
    };
}
