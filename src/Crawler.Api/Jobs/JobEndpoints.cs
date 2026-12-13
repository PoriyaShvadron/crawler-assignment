using Microsoft.Extensions.Options;

namespace Crawler.Api.Jobs;

/// <summary>Same "Crawl" section the worker reads, so one setting switches the SSRF guard in both services.</summary>
public sealed class CrawlPolicyOptions
{
    public const string SectionName = "Crawl";
    public bool AllowPrivateNetworks { get; set; }
}

public static class JobEndpoints
{
    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var jobs = app.MapGroup("/api/jobs");

        jobs.MapPost("/", async (CreateJobRequest request, JobService service, IOptions<CrawlPolicyOptions> policy, CancellationToken ct) =>
        {
            if (!JobService.TryValidate(request, policy.Value.AllowPrivateNetworks, out var url, out var maxDepth, out var errors))
                return Results.ValidationProblem(errors);

            try
            {
                var jobId = await service.CreateAsync(url, request.Url!.Trim(), maxDepth, ct);
                return Results.Accepted($"/api/jobs/{jobId}", new CreateJobResponse(jobId));
            }
            catch (EnqueueFailedException ex)
            {
                return Results.Problem(title: "Crawl could not be started", detail: ex.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        jobs.MapGet("/", async (JobService service, CancellationToken ct, int page = 1, int pageSize = 20) =>
            Results.Ok(await service.ListAsync(page, pageSize, ct)));

        jobs.MapGet("/{jobId:guid}", async (Guid jobId, JobService service, CancellationToken ct) =>
            await service.GetAsync(jobId, ct) is { } job ? Results.Ok(job) : JobNotFound(jobId));

        jobs.MapGet("/{jobId:guid}/tree", async (Guid jobId, JobService service, CancellationToken ct) =>
            await service.GetTreeAsync(jobId, ct) is { } tree ? Results.Ok(tree) : JobNotFound(jobId));

        jobs.MapGet("/{jobId:guid}/pages/{pageId:guid}/links", async (Guid jobId, Guid pageId, JobService service, CancellationToken ct) =>
            await service.GetLinksAsync(jobId, pageId, ct) is { } links
                ? Results.Ok(links)
                : Results.Problem(title: "Page not found", statusCode: StatusCodes.Status404NotFound));

        jobs.MapPost("/{jobId:guid}/cancel", async (Guid jobId, JobService service, CancellationToken ct) =>
            await service.CancelAsync(jobId, ct) switch
            {
                CancelResult.Canceled => Results.Ok(await service.GetAsync(jobId, ct)),
                CancelResult.AlreadyFinished => Results.Problem(title: "Job already finished",
                    detail: "Only Pending or Running jobs can be canceled.", statusCode: StatusCodes.Status409Conflict),
                _ => JobNotFound(jobId)
            });

        return app;
    }

    private static IResult JobNotFound(Guid jobId) =>
        Results.Problem(title: "Job not found", detail: $"No job with id {jobId}.", statusCode: StatusCodes.Status404NotFound);
}
