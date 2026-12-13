using Crawler.Domain.Jobs;

namespace Crawler.Api.Jobs;

public sealed record CreateJobRequest(string? Url, int? MaxDepth);

public sealed record CreateJobResponse(Guid JobId);

public sealed record JobSummary(
    Guid JobId,
    string InputUrl,
    int MaxDepth,
    int MaxPages,
    JobStatus Status,
    string? FailureReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    int PagesTotal,
    int PagesProcessed)
{
    public static JobSummary From(CrawlJob job) => new(
        job.Id, job.InputUrl, job.MaxDepth, job.MaxPages, job.Status, job.FailureReason,
        job.CreatedAt, job.StartedAt, job.CompletedAt, job.PagesTotal, job.PagesProcessed);
}

public sealed record JobHistoryPage(IReadOnlyList<JobSummary> Items, int Page, int PageSize, int Total);

public sealed record TreeNode(
    Guid PageId,
    string Url,
    int Depth,
    PageStatus Status,
    int? HttpStatus,
    string? Error,
    int TotalLinks,
    int InternalLinks,
    decimal DomainLinkRatio,
    List<TreeNode> Children);

public sealed record JobTree(Guid JobId, TreeNode? Root);

public sealed record PageLink(string Url, bool IsInternal);

public sealed record PageLinks(Guid PageId, string Url, IReadOnlyList<PageLink> Links);
