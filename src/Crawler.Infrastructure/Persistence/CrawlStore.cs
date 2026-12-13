using Crawler.Domain.Jobs;
using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Outbox;
using Npgsql;

namespace Crawler.Infrastructure.Persistence;

public sealed record TaskContext(JobStatus JobStatus, int MaxDepth, string StartHost, PageStatus PageStatus);

public sealed record QueuedPage(Guid PageId, string Url, int Depth);

public sealed record OutgoingLink(string Url, bool IsInternal);

public sealed record PageResult(
    Guid JobId,
    Guid PageId,
    Guid CorrelationId,
    int Depth,
    PageStatus Status,
    int? HttpStatus,
    string? Error,
    IReadOnlyList<OutgoingLink> Links)
{
    public int TotalLinks => Links.Count;
    public int InternalLinks => Links.Count(l => l.IsInternal);
}

/// <param name="Applied">False when another delivery already recorded this page, or the job is no longer running.</param>
public sealed record PageCompletion(bool Applied, IReadOnlyList<QueuedPage> NewPages, JobStatus JobStatus)
{
    public static PageCompletion NotApplied(JobStatus status) => new(false, [], status);
}

/// <summary>
/// Write side of the crawl, in hand-written SQL because idempotency lives in the statements themselves:
/// unique keys + ON CONFLICT DO NOTHING + status-guarded transitions.
/// </summary>
public sealed class CrawlStore(NpgsqlDataSource dataSource)
{
    /// <summary>Moves the job Pending → Running (first task wins) and returns what the handler needs to decide.</summary>
    public async Task<TaskContext?> BeginTaskAsync(Guid jobId, Guid pageId, CancellationToken ct)
    {
        const string sql = """
            UPDATE jobs SET status = 'Running', started_at = now(), last_activity_at = now() WHERE id = @job AND status = 'Pending';

            SELECT j.status, j.max_depth, j.start_host, p.status
            FROM jobs j JOIN pages p ON p.job_id = j.id
            WHERE j.id = @job AND p.id = @page;
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("page", pageId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return new TaskContext(
            Enum.Parse<JobStatus>(reader.GetString(0)),
            reader.GetInt32(1),
            reader.GetString(2),
            Enum.Parse<PageStatus>(reader.GetString(3)));
    }

    /// <summary>
    /// Records the outcome of one page in a single transaction, serialized per job by a row lock:
    /// page result, edges, newly discovered child pages (bounded by the job's page budget) together with
    /// their tasks in the outbox, progress counters and, when nothing is left, job completion.
    /// </summary>
    public async Task<PageCompletion> CompletePageAsync(PageResult result, int maxDepth, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var job = await LockJobAsync(connection, tx, result.JobId, ct);
        if (job is null || job.Status.IsTerminal()) return PageCompletion.NotApplied(job?.Status ?? JobStatus.Failed);

        // The stored depth is authoritative: it may have been lowered since the task was published.
        if (await TryMarkPageDoneAsync(connection, tx, result, ct) is not { } depth) return PageCompletion.NotApplied(job.Status);
        result = result with { Depth = depth };

        await InsertEdgesAsync(connection, tx, result, ct);

        var newPages = new List<QueuedPage>();
        if (result.Status == PageStatus.Crawled)
        {
            var budget = job.MaxPages - job.PagesTotal;
            if (result.Depth < maxDepth && budget > 0)
                newPages.AddRange(await InsertChildPagesAsync(connection, tx, result, budget, ct));

            newPages.AddRange(await ShortenPathsAsync(connection, tx, result, maxDepth, budget - newPages.Count, ct));
            await EnqueueTasksAsync(connection, tx, result, newPages, ct);
        }

        var status = await UpdateJobProgressAsync(connection, tx, job, result, newPages.Count, ct);
        await tx.CommitAsync(ct);
        return new PageCompletion(true, newPages, status);
    }

    /// <summary>
    /// Fails every Pending/Running job that recorded nothing for <paramref name="stallTimeout"/>, and marks its
    /// still-queued pages Failed, in one statement. This is the safety net for a task that never completes:
    /// lost outside the outbox, or dead-lettered while the database was unreachable.
    ///
    /// Safe against a worker finishing a page at the same moment: both take the job's row lock, and under
    /// READ COMMITTED the <c>WHERE</c> is re-checked after the lock is acquired, so a job whose
    /// <c>last_activity_at</c> was just refreshed is not reaped, and a page result arriving after the reap
    /// sees a terminal job and is discarded.
    /// </summary>
    /// <returns>The ids of the jobs that were failed.</returns>
    public async Task<IReadOnlyList<Guid>> FailStalledJobsAsync(TimeSpan stallTimeout, CancellationToken ct)
    {
        const string sql = """
            WITH stalled AS (
                UPDATE jobs
                SET status = 'Failed', completed_at = now(),
                    failure_reason = 'No progress for ' || @minutes || ' minutes; remaining pages were abandoned.'
                WHERE status IN ('Pending', 'Running') AND last_activity_at < now() - @timeout
                RETURNING id
            ), abandoned AS (
                UPDATE pages p
                SET status = 'Failed', error = 'Not processed: the job stalled', crawled_at = now()
                FROM stalled s
                WHERE p.job_id = s.id AND p.status = 'Queued'
            )
            SELECT id FROM stalled
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("timeout", stallTimeout);
        command.Parameters.AddWithValue("minutes", ((int)Math.Round(stallTimeout.TotalMinutes)).ToString());

        var jobs = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) jobs.Add(reader.GetGuid(0));
        return jobs;
    }

    private sealed record LockedJob(JobStatus Status, int MaxPages, int PagesTotal, int PagesProcessed);

    private static async Task<LockedJob?> LockJobAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid jobId, CancellationToken ct)
    {
        const string sql = "SELECT status, max_pages, pages_total, pages_processed FROM jobs WHERE id = @job FOR UPDATE";

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("job", jobId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return new LockedJob(Enum.Parse<JobStatus>(reader.GetString(0)), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    /// <summary>
    /// The status guard makes a duplicate delivery a no-op and keeps the counters exact.
    /// Returns the page's stored depth, or null when the page was already recorded.
    /// </summary>
    private static async Task<int?> TryMarkPageDoneAsync(NpgsqlConnection connection, NpgsqlTransaction tx, PageResult result, CancellationToken ct)
    {
        const string sql = """
            UPDATE pages
            SET status = @status, http_status = @http, error = @error,
                total_links = @total, internal_links = @internal, domain_link_ratio = @ratio, crawled_at = now()
            WHERE id = @page AND status = 'Queued'
            RETURNING depth
            """;

        var ratio = new Domain.Urls.LinkRatio(result.TotalLinks, result.InternalLinks).Value;

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("page", result.PageId);
        command.Parameters.AddWithValue("status", result.Status.ToString());
        command.Parameters.AddWithValue("http", (object?)result.HttpStatus ?? DBNull.Value);
        command.Parameters.AddWithValue("error", (object?)result.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("total", result.TotalLinks);
        command.Parameters.AddWithValue("internal", result.InternalLinks);
        command.Parameters.AddWithValue("ratio", ratio);
        return await command.ExecuteScalarAsync(ct) is int depth ? depth : null;
    }

    private static async Task InsertEdgesAsync(NpgsqlConnection connection, NpgsqlTransaction tx, PageResult result, CancellationToken ct)
    {
        if (result.Links.Count == 0) return;

        const string sql = """
            INSERT INTO edges (job_id, from_page_id, target_url, is_internal)
            SELECT @job, @page, l.url, l.is_internal
            FROM unnest(@urls, @internals) AS l(url, is_internal)
            ON CONFLICT DO NOTHING
            """;

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("job", result.JobId);
        command.Parameters.AddWithValue("page", result.PageId);
        command.Parameters.AddWithValue("urls", result.Links.Select(l => l.Url).ToArray());
        command.Parameters.AddWithValue("internals", result.Links.Select(l => l.IsInternal).ToArray());
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record DepthChange(Guid PageId, int Depth);

    /// <summary>
    /// Pages run concurrently, so a page may first be recorded through a longer path than its shortest one.
    /// When the page just recorded offers a shorter path to pages that already exist, their depth is lowered and
    /// it becomes their parent. The change then spreads along the stored edges of every lowered page:
    /// <list type="bullet">
    /// <item>a page still queued is simply crawled later at its new depth (its completion reads the depth back);</item>
    /// <item>a page already crawled passes the shorter depth on to the pages it links to, and links it could not
    /// follow before, because it was at <paramref name="maxDepth"/>, are queued now, within the page budget.</item>
    /// </list>
    /// Depths only decrease and are bounded by <paramref name="maxDepth"/>, so the loop ends. Everything runs in the
    /// recording transaction under the job's row lock, so the counters stay exact and a redelivery repeats nothing.
    /// </summary>
    /// <returns>Pages queued for the first time, which still need a task.</returns>
    private static async Task<IReadOnlyList<QueuedPage>> ShortenPathsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, PageResult result, int maxDepth, int budget, CancellationToken ct)
    {
        var reopened = new List<QueuedPage>();
        var lowered = new Queue<DepthChange>(await LowerLinkedPagesAsync(connection, tx, result.JobId, result.PageId, result.Depth, ct));

        while (lowered.TryDequeue(out var page))
        {
            foreach (var child in await LowerLinkedPagesAsync(connection, tx, result.JobId, page.PageId, page.Depth, ct))
                lowered.Enqueue(child);

            var remaining = budget - reopened.Count;
            if (page.Depth < maxDepth && remaining > 0)
                reopened.AddRange(await InsertUnfollowedLinksAsync(connection, tx, result.JobId, page, remaining, ct));
        }
        return reopened;
    }

    /// <summary>Lowers every page that <paramref name="pageId"/> links to and that is stored deeper than one level below it.</summary>
    private static async Task<IReadOnlyList<DepthChange>> LowerLinkedPagesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid jobId, Guid pageId, int depth, CancellationToken ct)
    {
        const string sql = """
            UPDATE pages c
            SET depth = @depth, parent_page_id = @page
            FROM edges e
            WHERE e.from_page_id = @page AND e.is_internal
              AND c.job_id = @job AND c.normalized_url = e.target_url AND c.depth > @depth
            RETURNING c.id, c.depth
            """;

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("page", pageId);
        command.Parameters.AddWithValue("depth", depth + 1);

        var changes = new List<DepthChange>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) changes.Add(new DepthChange(reader.GetGuid(0), reader.GetInt32(1)));
        return changes;
    }

    /// <summary>
    /// Queues the internal links of an already crawled page that have no page row yet, taken from its stored edges.
    /// Same guards as <see cref="InsertChildPagesAsync"/>; edges keep no document order, so the order is by URL.
    /// </summary>
    private static async Task<IReadOnlyList<QueuedPage>> InsertUnfollowedLinksAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid jobId, DepthChange page, int budget, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO pages (id, job_id, url, normalized_url, depth, parent_page_id, status,
                               total_links, internal_links, domain_link_ratio)
            SELECT gen_random_uuid(), @job, e.target_url, e.target_url, @depth, @page, 'Queued', 0, 0, 0
            FROM edges e
            WHERE e.from_page_id = @page AND e.is_internal
              AND NOT EXISTS (SELECT 1 FROM pages p WHERE p.job_id = @job AND p.normalized_url = e.target_url)
            ORDER BY e.target_url
            LIMIT @budget
            ON CONFLICT (job_id, normalized_url) DO NOTHING
            RETURNING id, url, depth
            """;

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("page", page.PageId);
        command.Parameters.AddWithValue("depth", page.Depth + 1);
        command.Parameters.AddWithValue("budget", budget);
        return await ReadQueuedPagesAsync(command, ct);
    }

    /// <summary>
    /// Inserts internal links not seen before in this job, in document order, up to the remaining page budget.
    /// Only rows actually inserted are returned, so only they get a task published.
    /// </summary>
    private static async Task<IReadOnlyList<QueuedPage>> InsertChildPagesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, PageResult result, int budget, CancellationToken ct)
    {
        var candidates = result.Links.Where(l => l.IsInternal).Select(l => l.Url).ToArray();
        if (candidates.Length == 0) return [];

        const string sql = """
            INSERT INTO pages (id, job_id, url, normalized_url, depth, parent_page_id, status,
                               total_links, internal_links, domain_link_ratio)
            SELECT gen_random_uuid(), @job, c.url, c.url, @depth, @page, 'Queued', 0, 0, 0
            FROM unnest(@urls) WITH ORDINALITY AS c(url, ord)
            WHERE NOT EXISTS (SELECT 1 FROM pages p WHERE p.job_id = @job AND p.normalized_url = c.url)
            ORDER BY c.ord
            LIMIT @budget
            ON CONFLICT (job_id, normalized_url) DO NOTHING
            RETURNING id, url, depth
            """;

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("job", result.JobId);
        command.Parameters.AddWithValue("page", result.PageId);
        command.Parameters.AddWithValue("depth", result.Depth + 1);
        command.Parameters.AddWithValue("urls", candidates);
        command.Parameters.AddWithValue("budget", budget);
        return await ReadQueuedPagesAsync(command, ct);
    }

    /// <summary>
    /// One outbox row per page actually inserted above, in the same transaction: the tasks exist if and only if
    /// the pages do, so a crash can neither lose a child task nor publish one for a page that was rolled back.
    /// </summary>
    private static async Task EnqueueTasksAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, PageResult parent, IReadOnlyList<QueuedPage> pages, CancellationToken ct)
    {
        if (pages.Count == 0) return;

        const string sql = """
            INSERT INTO outbox_messages (job_id, message_id, payload, created_at)
            SELECT @job, m.id, m.payload::jsonb, now()
            FROM unnest(@ids, @payloads) AS m(id, payload)
            """;

        var tasks = pages.Select(p => CrawlPageTask.Create(parent.JobId, p.PageId, p.Url, p.Depth, parent.CorrelationId)).ToArray();

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("job", parent.JobId);
        command.Parameters.AddWithValue("ids", tasks.Select(t => t.PageId).ToArray());
        command.Parameters.AddWithValue("payloads", tasks.Select(OutboxMessage.Serialize).ToArray());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<JobStatus> UpdateJobProgressAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, LockedJob job, PageResult result, int newPages, CancellationToken ct)
    {
        var total = job.PagesTotal + newPages;
        var processed = job.PagesProcessed + 1;
        var rootFailed = result.Depth == 0 && result.Status != PageStatus.Crawled;

        var status = rootFailed ? JobStatus.Failed
            : processed >= total ? JobStatus.Completed
            : job.Status;
        var failureReason = rootFailed ? $"Start URL could not be crawled: {result.Error ?? result.Status.ToString()}" : null;

        const string sql = """
            UPDATE jobs
            SET pages_total = @total, pages_processed = @processed, status = @status, last_activity_at = now(),
                failure_reason = COALESCE(@reason, failure_reason),
                completed_at = CASE WHEN @finished THEN now() ELSE completed_at END
            WHERE id = @job
            """;

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("job", result.JobId);
        command.Parameters.AddWithValue("total", total);
        command.Parameters.AddWithValue("processed", processed);
        command.Parameters.AddWithValue("status", status.ToString());
        command.Parameters.Add(new NpgsqlParameter("reason", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)failureReason ?? DBNull.Value });
        command.Parameters.AddWithValue("finished", status.IsTerminal());
        await command.ExecuteNonQueryAsync(ct);
        return status;
    }

    private static async Task<IReadOnlyList<QueuedPage>> ReadQueuedPagesAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var pages = new List<QueuedPage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            pages.Add(new QueuedPage(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
        }
        return pages;
    }
}
