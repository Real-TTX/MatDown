using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using MatDown.Data;
using MatDown.Localization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Win32.SafeHandles;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>
/// Downloads the articles of an NZB from the news servers (like SABnzbd): the files and the par2 index first, all segments side by side over every connection of
/// the servers (<see cref="UsenetServerPool"/>), each decoded part written at its place in its file. Recovery volumes are fetched only when articles were missing,
/// as many as the missing bytes need. A small state file in the work folder remembers the finished segments, so a paused or restarted job goes on where it was.
/// When more is missing than the settings allow and the recovery volumes cannot make up for it, the job fails early.
/// </summary>
public sealed class UsenetDownloader : IDownloader
{
    /// <summary>The state of a job in its work folder; its name starts with <c>.matdown</c>, so the import never takes it.</summary>
    public const string StateFile = ".matdown-usenet.json";

    private readonly Func<JobContext, CancellationToken, Task<IReadOnlyList<UsenetServerSettings>>>? _servers;

    public UsenetDownloader()
    {
    }

    /// <summary>For tests: the servers come from <paramref name="servers"/> instead of the database.</summary>
    internal UsenetDownloader(Func<JobContext, CancellationToken, Task<IReadOnlyList<UsenetServerSettings>>> servers) => _servers = servers;

    public DownloadKind Kind => DownloadKind.Usenet;

    /// <summary>How long a job waits for a server that cannot be asked right now (all connections broken or resting) before it gives up.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    public async Task<DownloadResult> RunAsync(JobContext context)
    {
        var ct = context.Cancellation;
        if (!File.Exists(context.Source))
        {
            throw new DownloadException(Text.T("Usenet.Error.NzbMissing"));
        }

        NzbDocument nzb;
        await using (var stream = File.OpenRead(context.Source))
        {
            try
            {
                nzb = NzbParser.Parse(stream);
            }
            catch (FormatException ex)
            {
                throw new DownloadException(ex.Message, inner: ex);
            }
        }

        if (nzb.Files.Count == 0)
        {
            throw new DownloadException(Text.T("Usenet.Error.NoFiles"));
        }

        var servers = await (_servers?.Invoke(context, ct) ?? LoadServersAsync(context, ct));
        if (servers.Count == 0)
        {
            throw new DownloadException(Text.T("Usenet.Error.NoServers"));
        }

        var state = await JobState.LoadAsync(Path.Combine(context.WorkFolder, StateFile), ct);
        var main = Enumerable.Range(0, nzb.Files.Count).Where(i => !nzb.Files[i].IsRecoveryVolume).ToList();
        var recovery = Enumerable.Range(0, nzb.Files.Count).Where(i => nzb.Files[i].IsRecoveryVolume).ToList();
        var recoveryBytes = recovery.Sum(i => nzb.Files[i].Bytes);
        var plannedBytes = main.Sum(i => nzb.Files[i].Bytes);

        var progress = context.Progress;
        progress.SetTotal(plannedBytes);
        progress.SetDownloaded(state.DoneBytes(nzb, main));
        var missingBefore = state.MissingBytes(nzb);
        if (missingBefore > 0)
        {
            progress.AddMissing(missingBefore - progress.Missing);
        }

        if (state.Count > 0)
        {
            context.Log("download", Text.T("Usenet.Log.Resume", state.Count));
        }

        context.Log("download", Text.T("Usenet.Log.Start", nzb.Files.Count, Ui.Bytes(nzb.TotalBytes), string.Join(", ", servers.Select(s => s.Name))));

        await using var pool = new UsenetServerPool(servers, line => context.Log("download", line));
        var run = new Run(context, nzb, pool, state, RetryDelay);
        try
        {
            progress.Detail = Text.T("Usenet.Detail.Connections", pool.PrimaryConnections);
            await run.DownloadAsync(main, abortAbove: recoveryBytes, plannedBytes);

            if (run.MissingBytes > 0 && recovery.Count > 0)
            {
                var chosen = ChooseRecovery(nzb, recovery, run.MissingBytes);
                var extra = chosen.Sum(i => nzb.Files[i].Bytes);
                progress.SetTotal(plannedBytes + extra);
                progress.Detail = Text.T("Usenet.Detail.Recovery", chosen.Count);
                context.Log("download", Text.T("Usenet.Log.Recovery", chosen.Count, Ui.Bytes(extra)));
                await run.DownloadAsync(chosen, abortAbove: long.MaxValue, plannedBytes + extra);
            }
        }
        finally
        {
            await run.CloseAsync();
            await state.SaveAsync(CancellationToken.None);
        }

        progress.Detail = null;
        context.Log("download", Text.T("Usenet.Log.Done", run.MissingArticles, run.DamagedArticles));
        nzb.Meta.TryGetValue("password", out var password);
        return new DownloadResult(
            Name: nzb.Meta.GetValueOrDefault("title"),
            NeedsRepair: run.MissingArticles + run.DamagedArticles > 0,
            Password: string.IsNullOrWhiteSpace(password) ? null : password);
    }

    /// <summary>
    /// The recovery volumes for <paramref name="missingBytes"/>: the smallest first until their bytes cover the missing ones with a fifth to spare (a recovery block
    /// is a slice of the files, so its bytes repair as many bytes); all when that is not enough.
    /// </summary>
    internal static List<int> ChooseRecovery(NzbDocument nzb, IReadOnlyList<int> recovery, long missingBytes)
    {
        var needed = missingBytes + (missingBytes / 5);
        var chosen = new List<int>();
        long sum = 0;
        foreach (var i in recovery.OrderBy(i => NzbParser.RecoveryBlocks(nzb.Files[i].FileName) ?? int.MaxValue).ThenBy(i => nzb.Files[i].Bytes))
        {
            if (sum >= needed)
            {
                break;
            }

            chosen.Add(i);
            sum += nzb.Files[i].Bytes;
        }

        return chosen;
    }

    private static async Task<IReadOnlyList<UsenetServerSettings>> LoadServersAsync(JobContext context, CancellationToken ct)
    {
        var db = context.Services.GetRequiredService<AppDbContext>();
        var protection = context.Services.GetRequiredService<IDataProtectionProvider>();
        return await UsenetServerPool.LoadAsync(db, protection, ct);
    }

    /// <summary>One run of a job: the workers, the open files and the counters.</summary>
    private sealed class Run(JobContext context, NzbDocument nzb, UsenetServerPool pool, JobState state, TimeSpan retryDelay)
    {
        private readonly ConcurrentDictionary<int, Lazy<FileWriter>> _files = new();
        private long _missingBytes = state.MissingBytes(nzb);
        private int _missingArticles = state.MissingCount;
        private int _damagedArticles;

        /// <summary>The bytes of the missing articles, those of an earlier run of the job included.</summary>
        public long MissingBytes => Interlocked.Read(ref _missingBytes);

        public int MissingArticles => Volatile.Read(ref _missingArticles);

        public int DamagedArticles => Volatile.Read(ref _damagedArticles);

        /// <summary>Downloads the segments of <paramref name="fileIndexes"/> not done yet; fails early when the missing share passes the limit and exceeds <paramref name="abortAbove"/>.</summary>
        public async Task DownloadAsync(IReadOnlyList<int> fileIndexes, long abortAbove, long plannedBytes)
        {
            var work = Channel.CreateUnbounded<(int File, NzbSegment Segment)>(new UnboundedChannelOptions { SingleWriter = true });
            foreach (var i in fileIndexes)
            {
                foreach (var segment in nzb.Files[i].Segments.Where(s => !state.IsHandled(i, s.Number)))
                {
                    work.Writer.TryWrite((i, segment));
                }
            }

            work.Writer.Complete();
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
            var tooMuch = false;
            var percent = context.Settings.AbortMissingPercent;

            async Task WorkerAsync()
            {
                using var body = new PooledBuffer();
                var decoded = ArrayPool<byte>.Shared.Rent(1024 * 1024);
                try
                {
                    await foreach (var (file, segment) in work.Reader.ReadAllAsync(abort.Token))
                    {
                        try
                        {
                            decoded = await FetchAsync(file, segment, body, decoded, abort.Token);
                        }
                        catch (DownloadException)
                        {
                            await abort.CancelAsync(); // no server works: the other workers stop too
                            throw;
                        }

                        if (percent > 0 && plannedBytes > 0 && MissingBytes * 100 > plannedBytes * percent && MissingBytes > abortAbove)
                        {
                            tooMuch = true;
                            await abort.CancelAsync();
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(decoded);
                }
            }

            var saver = SaveRegularlyAsync(abort.Token);
            var workers = Enumerable.Range(0, Math.Max(1, pool.PrimaryConnections)).Select(_ => Task.Run(WorkerAsync, CancellationToken.None)).ToList();
            try
            {
                await Task.WhenAll(workers);
            }
            catch (OperationCanceledException) when (tooMuch && !context.Cancellation.IsCancellationRequested)
            {
                throw new DownloadException(Text.T("Usenet.Error.TooMuchMissing", percent, Ui.Bytes(MissingBytes)));
            }
            catch when (workers.Any(w => w.IsFaulted) && workers.Select(w => w.Exception?.InnerException).OfType<DownloadException>().FirstOrDefault() is { } failed)
            {
                throw failed;
            }
            finally
            {
                await abort.CancelAsync();
                await saver;
            }
        }

        /// <summary>Fetches, decodes and writes one segment; answers the decode buffer (it may have grown).</summary>
        private async Task<byte[]> FetchAsync(int file, NzbSegment segment, PooledBuffer body, byte[] decoded, CancellationToken ct)
        {
            var nzbFile = nzb.Files[file];
            var outcome = ArticleOutcome.Failed;
            for (var attempt = 0; attempt < 12 && outcome == ArticleOutcome.Failed; attempt++)
            {
                if (pool.AllRefused)
                {
                    throw new DownloadException(Text.T("Usenet.Error.AllRefused", string.Join(", ", pool.RefusedServers)));
                }

                if (attempt > 0)
                {
                    await Task.Delay(retryDelay, ct);
                }

                outcome = await pool.FetchAsync(segment.MessageId, nzbFile.Date, body, ct);
            }

            if (outcome == ArticleOutcome.Failed)
            {
                throw new DownloadException(Text.T("Usenet.Error.NoServerWorks", pool.LastError ?? "-"), retry: true);
            }

            if (outcome == ArticleOutcome.Missing)
            {
                Missing(file, segment);
                return decoded;
            }

            await context.Limiter.WaitAsync(body.Length, ct);
            if (decoded.Length < body.Length)
            {
                ArrayPool<byte>.Shared.Return(decoded);
                decoded = ArrayPool<byte>.Shared.Rent(body.Length);
            }

            YencPart part;
            try
            {
                part = YencDecoder.Decode(body.Span, decoded);
            }
            catch (YencException)
            {
                Missing(file, segment); // not yEnc (an old uuencoded post): par2 has to make up for it
                return decoded;
            }

            if (!part.CrcOk)
            {
                Interlocked.Increment(ref _damagedArticles);
            }

            var writer = Writer(file);
            if (part.FileSize > 0)
            {
                writer.EnsureLength(part.FileSize);
            }

            await RandomAccess.WriteAsync(writer.Handle, decoded.AsMemory(0, part.Length), part.Offset, ct);
            state.Done(file, segment.Number);
            context.Progress.Add(segment.Bytes);
            return decoded;
        }

        /// <summary>The open file of a file of the NZB (opened once, also when two workers ask at the same time).</summary>
        private FileWriter Writer(int file)
            => _files.GetOrAdd(file, i => new Lazy<FileWriter>(() => new FileWriter(Path.Combine(context.WorkFolder, nzb.Files[i].FileName)))).Value;

        private void Missing(int file, NzbSegment segment)
        {
            Interlocked.Add(ref _missingBytes, segment.Bytes);
            Interlocked.Increment(ref _missingArticles);
            context.Progress.AddMissing(segment.Bytes);
            state.Missing(file, segment.Number);

            // a file whose parts are all missing still exists (empty), so par2 finds its name
            _ = Writer(file);
        }

        private async Task SaveRegularlyAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    await state.SaveAsync(CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
                // the run ended: the caller saves once more
            }
        }

        public Task CloseAsync()
        {
            foreach (var writer in _files.Values.Where(w => w.IsValueCreated))
            {
                writer.Value.Dispose();
            }

            _files.Clear();
            return Task.CompletedTask;
        }
    }

    /// <summary>One file of the job, open for writing at any place; its length is set once from the size yEnc names.</summary>
    private sealed class FileWriter : IDisposable
    {
        private readonly object _gate = new();
        private bool _sized;

        public FileWriter(string path)
        {
            Handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous);
        }

        public SafeFileHandle Handle { get; }

        public void EnsureLength(long size)
        {
            if (_sized)
            {
                return;
            }

            lock (_gate)
            {
                if (!_sized && RandomAccess.GetLength(Handle) < size)
                {
                    RandomAccess.SetLength(Handle, size);
                }

                _sized = true;
            }
        }

        public void Dispose() => Handle.Dispose();
    }

    /// <summary>The finished and the missing segments of a job (file index and segment number), kept in <see cref="StateFile"/>.</summary>
    private sealed class JobState
    {
        private readonly string _path;
        private readonly ConcurrentDictionary<long, byte> _done = new();
        private readonly ConcurrentDictionary<long, byte> _missing = new();
        private int _dirty;

        private JobState(string path) => _path = path;

        public int Count => _done.Count + _missing.Count;

        public int MissingCount => _missing.Count;

        public static async Task<JobState> LoadAsync(string path, CancellationToken ct)
        {
            var state = new JobState(path);
            if (!File.Exists(path))
            {
                return state;
            }

            try
            {
                await using var stream = File.OpenRead(path);
                var saved = await JsonSerializer.DeserializeAsync<Saved>(stream, cancellationToken: ct);
                foreach (var key in saved?.Done ?? [])
                {
                    state._done.TryAdd(key, 0);
                }

                foreach (var key in saved?.Missing ?? [])
                {
                    state._missing.TryAdd(key, 0);
                }
            }
            catch (JsonException)
            {
                // a broken state: the segments are fetched again (they overwrite the same bytes)
            }

            return state;
        }

        private static long Key(int file, int number) => ((long)file << 32) | (uint)number;

        public bool IsHandled(int file, int number) => _done.ContainsKey(Key(file, number)) || _missing.ContainsKey(Key(file, number));

        public void Done(int file, int number)
        {
            _done.TryAdd(Key(file, number), 0);
            Interlocked.Exchange(ref _dirty, 1);
        }

        public void Missing(int file, int number)
        {
            _missing.TryAdd(Key(file, number), 0);
            Interlocked.Exchange(ref _dirty, 1);
        }

        public long DoneBytes(NzbDocument nzb, IReadOnlyList<int> files)
            => files.Sum(i => nzb.Files[i].Segments.Where(s => _done.ContainsKey(Key(i, s.Number))).Sum(s => s.Bytes));

        /// <summary>The bytes of the segments that were missing in an earlier run.</summary>
        public long MissingBytes(NzbDocument nzb)
            => _missing.Keys.Sum(key =>
            {
                var file = (int)(key >> 32);
                var number = (int)(key & 0xFFFFFFFF);
                return file < nzb.Files.Count ? nzb.Files[file].Segments.FirstOrDefault(s => s.Number == number)?.Bytes ?? 0 : 0;
            });

        public async Task SaveAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _dirty, 0) == 0)
            {
                return;
            }

            var temp = _path + ".tmp";
            await using (var stream = File.Create(temp))
            {
                await JsonSerializer.SerializeAsync(stream, new Saved(_done.Keys.ToArray(), _missing.Keys.ToArray()), cancellationToken: ct);
            }

            File.Move(temp, _path, overwrite: true);
        }

        private sealed record Saved(long[] Done, long[] Missing);
    }
}
