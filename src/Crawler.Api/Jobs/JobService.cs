using Crawler.Domain.Jobs;
using Crawler.Domain.Urls;
using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Outbox;
using Crawler.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Crawler.Api.Jobs;

public enum CancelResult { Canceled, NotFound, AlreadyFinished }

/// <summary>Use cases of the API: create/cancel a job and the read models for the UI.</summary>
public sealed class JobService(CrawlerDbContext db, ILogger<JobService> logger)
{
    public const int MaxPageSize = 100;

    /// <summary>
    /// Persists the job, its root page and the root task (as an outbox row) in one transaction. The worker's relay
    /// publishes the task, so creating a job needs only the database: no dual write, and the broker being down
    /// delays the crawl instead of failing it.
    /// </summary>
    public async Task<Guid> CreateAsync(string normalizedUrl, string inputUrl, int maxDepth, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var job = new CrawlJob
        {
            Id = Guid.NewGuid(),
            InputUrl = inputUrl,
            StartHost = new Uri(normalizedUrl).Host,
            MaxDepth = maxDepth,
            CreatedAt = now,
            LastActivityAt = now,
            PagesTotal = 1
        };
        var root = new CrawlPage { Id = Guid.NewGuid(), JobId = job.Id, Url = normalizedUrl, NormalizedUrl = normalizedUrl, Depth = 0 };

        db.Jobs.Add(job);
        db.Pages.Add(root);
        // The jobId doubles as the correlation id of every message and log line of this crawl.
        db.Outbox.Add(OutboxMessage.For(CrawlPageTask.Create(job.Id, root.Id, root.Url, 0, correlationId: job.Id)));
        await db.SaveChangesAsync(ct); // one transaction

        logger.LogInformation("Job {JobId} created for {Url} (maxDepth {MaxDepth})", job.Id, normalizedUrl, maxDepth);
        return job.Id;
    }

    public async Task<JobSummary?> GetAsync(Guid jobId, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        return job is null ? null : JobSummary.From(job);
    }

    public async Task<JobHistoryPage> ListAsync(int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var total = await db.Jobs.CountAsync(ct);
        var offset = (long)(page - 1) * pageSize; // long: a huge page number must not overflow into a negative OFFSET
        if (offset >= total) return new JobHistoryPage([], page, pageSize, total);

        var jobs = await db.Jobs.AsNoTracking()
            .OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id) // matches ix_jobs_created_at_id
            .Skip((int)offset).Take(pageSize)
            .ToListAsync(ct);

        return new JobHistoryPage(jobs.Select(JobSummary.From).ToList(), page, pageSize, total);
    }

    /// <summary>One indexed query for all pages of the job (bounded by maxPages), assembled in memory.</summary>
    public async Task<JobTree?> GetTreeAsync(Guid jobId, CancellationToken ct)
    {
        if (!await db.Jobs.AnyAsync(j => j.Id == jobId, ct)) return null;

        var pages = await db.Pages.AsNoTracking().Where(p => p.JobId == jobId).OrderBy(p => p.NormalizedUrl).ToListAsync(ct);
        var nodes = pages.ToDictionary(p => p.Id, p => new TreeNode(
            p.Id, p.Url, p.Depth, p.Status, p.HttpStatus, p.Error, p.TotalLinks, p.InternalLinks, p.DomainLinkRatio, []));

        TreeNode? root = null;
        foreach (var page in pages)
        {
            if (page.ParentPageId is { } parentId && nodes.TryGetValue(parentId, out var parent)) parent.Children.Add(nodes[page.Id]);
            else if (page.ParentPageId is null) root = nodes[page.Id];
        }
        return new JobTree(jobId, root);
    }

    public async Task<PageLinks?> GetLinksAsync(Guid jobId, Guid pageId, CancellationToken ct)
    {
        var page = await db.Pages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == pageId && p.JobId == jobId, ct);
        if (page is null) return null;

        var links = await db.Edges.AsNoTracking()
            .Where(e => e.FromPageId == pageId)
            .OrderBy(e => e.TargetUrl)
            .Select(e => new PageLink(e.TargetUrl, e.IsInternal))
            .ToListAsync(ct);
        return new PageLinks(page.Id, page.Url, links);
    }

    /// <summary>
    /// One transaction: a guarded UPDATE of the job, so it cannot race with the worker completing it, then every page
    /// still waiting becomes <see cref="PageStatus.Canceled"/>, so no page of a finished job is left Queued.
    /// The job UPDATE takes the job's row lock, the same lock the worker holds while recording a page: a page result
    /// either commits before the cancel (and stays) or sees a terminal job afterwards and is discarded.
    /// Workers notice the terminal status on their next task and drop it.
    /// </summary>
    public async Task<CancelResult> CancelAsync(Guid jobId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var updated = await db.Jobs
            .Where(j => j.Id == jobId && (j.Status == JobStatus.Pending || j.Status == JobStatus.Running))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Canceled)
                .SetProperty(j => j.CompletedAt, now), ct);

        if (updated == 1)
        {
            var pages = await db.Pages
                .Where(p => p.JobId == jobId && p.Status == PageStatus.Queued)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PageStatus.Canceled), ct);
            await tx.CommitAsync(ct);

            logger.LogInformation("Job {JobId} canceled; {CanceledPages} waiting pages canceled", jobId, pages);
            return CancelResult.Canceled;
        }
        return await db.Jobs.AnyAsync(j => j.Id == jobId, ct) ? CancelResult.AlreadyFinished : CancelResult.NotFound;
    }

    /// <param name="allowPrivateNetworks">
    /// When false, <c>localhost</c> and literal private IPs are refused here with a clear message. Host names that
    /// resolve to private addresses are refused by the worker's connect guard, which is the authoritative check.
    /// </param>
    public static bool TryValidate(CreateJobRequest request, bool allowPrivateNetworks,
        out string normalizedUrl, out int maxDepth, out Dictionary<string, string[]> errors)
    {
        errors = [];
        normalizedUrl = "";
        maxDepth = request.MaxDepth ?? CrawlJob.DefaultMaxDepth;

        if (!UrlNormalizer.TryNormalize(request.Url, out var normalized))
            errors["url"] = [$"url must be an absolute http or https URL of at most {UrlNormalizer.MaxLength} characters."];
        else if (!allowPrivateNetworks && AddressPolicy.IsObviouslyPrivateHost(new Uri(normalized).Host))
            errors["url"] = ["url must point to a public host (localhost and private addresses are not crawled)."];
        else
            normalizedUrl = normalized;

        if (maxDepth is < 0 or > CrawlJob.MaxAllowedDepth)
            errors["maxDepth"] = [$"maxDepth must be between 0 and {CrawlJob.MaxAllowedDepth}."];

        return errors.Count == 0;
    }
}
