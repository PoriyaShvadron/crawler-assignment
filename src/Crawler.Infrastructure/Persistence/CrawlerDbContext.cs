using Crawler.Domain.Jobs;
using Crawler.Infrastructure.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Crawler.Infrastructure.Persistence;

public sealed class CrawlerDbContext(DbContextOptions<CrawlerDbContext> options) : DbContext(options)
{
    public DbSet<CrawlJob> Jobs => Set<CrawlJob>();
    public DbSet<CrawlPage> Pages => Set<CrawlPage>();
    public DbSet<CrawlEdge> Edges => Set<CrawlEdge>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CrawlJob>(job =>
        {
            job.ToTable("jobs");
            job.HasKey(j => j.Id);
            job.Property(j => j.Id).HasColumnName("id");
            job.Property(j => j.InputUrl).HasColumnName("input_url").IsRequired();
            job.Property(j => j.StartHost).HasColumnName("start_host").IsRequired();
            job.Property(j => j.MaxDepth).HasColumnName("max_depth");
            job.Property(j => j.MaxPages).HasColumnName("max_pages");
            job.Property(j => j.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16);
            job.Property(j => j.FailureReason).HasColumnName("failure_reason");
            job.Property(j => j.CreatedAt).HasColumnName("created_at");
            job.Property(j => j.StartedAt).HasColumnName("started_at");
            job.Property(j => j.CompletedAt).HasColumnName("completed_at");
            job.Property(j => j.LastActivityAt).HasColumnName("last_activity_at");
            job.Property(j => j.PagesTotal).HasColumnName("pages_total");
            job.Property(j => j.PagesProcessed).HasColumnName("pages_processed");

            // History screen: newest first, id as tie-breaker for stable paging.
            job.HasIndex(j => new { j.CreatedAt, j.Id })
                .IsDescending(true, true)
                .HasDatabaseName("ix_jobs_created_at_id");

            // Stalled-job reaper: only active jobs are indexed, so the index stays small however long the history gets.
            job.HasIndex(j => j.LastActivityAt)
                .HasFilter("status IN ('Pending', 'Running')")
                .HasDatabaseName("ix_jobs_active_last_activity_at");
        });

        modelBuilder.Entity<CrawlPage>(page =>
        {
            page.ToTable("pages");
            page.HasKey(p => p.Id);
            page.Property(p => p.Id).HasColumnName("id");
            page.Property(p => p.JobId).HasColumnName("job_id");
            page.Property(p => p.Url).HasColumnName("url").IsRequired();
            page.Property(p => p.NormalizedUrl).HasColumnName("normalized_url").IsRequired();
            page.Property(p => p.Depth).HasColumnName("depth");
            page.Property(p => p.ParentPageId).HasColumnName("parent_page_id");
            page.Property(p => p.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16);
            page.Property(p => p.HttpStatus).HasColumnName("http_status");
            page.Property(p => p.Error).HasColumnName("error");
            page.Property(p => p.TotalLinks).HasColumnName("total_links");
            page.Property(p => p.InternalLinks).HasColumnName("internal_links");
            page.Property(p => p.DomainLinkRatio).HasColumnName("domain_link_ratio").HasPrecision(5, 4);
            page.Property(p => p.CrawledAt).HasColumnName("crawled_at");

            page.HasOne<CrawlJob>().WithMany().HasForeignKey(p => p.JobId).OnDelete(DeleteBehavior.Cascade);

            // De-dup key: a normalized URL is crawled at most once per job.
            // Also serves "all pages of a job" (tree query) via its job_id prefix.
            page.HasIndex(p => new { p.JobId, p.NormalizedUrl })
                .IsUnique()
                .HasDatabaseName("ux_pages_job_id_normalized_url");
        });

        modelBuilder.Entity<CrawlEdge>(edge =>
        {
            edge.ToTable("edges");
            // Natural key => inserting the same link twice is a no-op (ON CONFLICT DO NOTHING).
            edge.HasKey(e => new { e.FromPageId, e.TargetUrl });
            edge.Property(e => e.JobId).HasColumnName("job_id");
            edge.Property(e => e.FromPageId).HasColumnName("from_page_id");
            edge.Property(e => e.TargetUrl).HasColumnName("target_url");
            edge.Property(e => e.IsInternal).HasColumnName("is_internal");

            edge.HasOne<CrawlPage>().WithMany().HasForeignKey(e => e.FromPageId).OnDelete(DeleteBehavior.Cascade);
            edge.HasIndex(e => e.JobId).HasDatabaseName("ix_edges_job_id");
        });

        modelBuilder.Entity<OutboxMessage>(outbox =>
        {
            // Rows live only until the relay published them, so the table stays tiny; the relay reads it
            // in primary-key order, which the primary key index serves directly.
            outbox.ToTable("outbox_messages");
            outbox.HasKey(m => m.Id);
            outbox.Property(m => m.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            outbox.Property(m => m.JobId).HasColumnName("job_id");
            outbox.Property(m => m.MessageId).HasColumnName("message_id");
            outbox.Property(m => m.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
            outbox.Property(m => m.CreatedAt).HasColumnName("created_at");
        });
    }
}
