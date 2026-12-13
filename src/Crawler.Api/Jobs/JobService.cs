using Crawler.Domain.Jobs;
using Crawler.Domain.Urls;
using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Crawler.Api.Jobs;

public enum CancelResult { Canceled, NotFound, AlreadyFinished }

public sealed class EnqueueFailedException(Exception inner) : Exception("The crawl task could not be enqueued.", inner);

/// <summary>Use cases of the API: create/cancel a job and the read models for the UI.</summary>
public sealed class JobService(CrawlerDbContext db, IPageTaskPublisher publisher, ILogger<JobService> logger)
{
    public const int MaxPageSize = 100;

    /// <summary>
    /// Persists the job together with its root page (one transaction), then publishes the root task.
    /// There is no outbox: if the publish fails the job is marked Failed so it never hangs in Pending.
    /// </summary>
    public async Task<Guid> CreateAsync(string normalizedUrl, string inputUrl, int maxDepth, CancellationToken ct)
    {
        var job = new CrawlJob
        {
            Id = Guid.NewGuid(),
            InputUrl = inputUrl,
            StartHost = new Uri(normalizedUrl).Host,
            MaxDepth = maxDepth,
            CreatedAt = DateTimeOffset.UtcNow,
            PagesTotal = 1
        };
        var root = new CrawlPage { Id = Guid.NewGuid(), JobId = job.Id, Url = normalizedUrl, NormalizedUrl = normalizedUrl, Depth = 0 };

        db.Jobs.Add(job);
        db.Pages.Add(root);
        await db.SaveChangesAsync(ct);

        try
        {
            // The jobId doubles as the correlation id of every message and log line of this crawl.
            await publisher.PublishAsync([CrawlPageTask.Create(job.Id, root.Id, root.Url, 0, correlationId: job.Id)], ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not enqueue root task for job {JobId}", job.Id);
            await MarkEnqueueFailedAsync(job.Id);
            throw new EnqueueFailedException(ex);
        }

        logger.LogInformation("Job {JobId} created for {Url} (maxDepth {MaxDepth})", job.Id, normalizedUrl, maxDepth);
        return job.Id;
    }

    private Task MarkEnqueueFailedAsync(Guid jobId) =>
        db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.Status, JobStatus.Failed)
            .SetProperty(j => j.FailureReason, "Could not enqueue the crawl task (message broker unavailable).")
            .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow));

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
        var jobs = await db.Jobs.AsNoTracking()
            .OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id) // matches ix_jobs_created_at_id
            .Skip((page - 1) * pageSize).Take(pageSize)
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
    /// A single guarded UPDATE, so it cannot race with the worker completing the job.
    /// Workers notice the terminal status on their next task and drop it.
    /// </summary>
    public async Task<CancelResult> CancelAsync(Guid jobId, CancellationToken ct)
    {
        var updated = await db.Jobs
            .Where(j => j.Id == jobId && (j.Status == JobStatus.Pending || j.Status == JobStatus.Running))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Canceled)
                .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow), ct);

        if (updated == 1)
        {
            logger.LogInformation("Job {JobId} canceled", jobId);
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
            errors["url"] = ["url must be an absolute http or https URL."];
        else if (!allowPrivateNetworks && AddressPolicy.IsObviouslyPrivateHost(new Uri(normalized).Host))
            errors["url"] = ["url must point to a public host (localhost and private addresses are not crawled)."];
        else
            normalizedUrl = normalized;

        if (maxDepth is < 0 or > CrawlJob.MaxAllowedDepth)
            errors["maxDepth"] = [$"maxDepth must be between 0 and {CrawlJob.MaxAllowedDepth}."];

        return errors.Count == 0;
    }
}
