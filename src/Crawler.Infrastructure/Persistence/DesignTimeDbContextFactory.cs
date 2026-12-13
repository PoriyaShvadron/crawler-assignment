using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Crawler.Infrastructure.Persistence;

/// <summary>Lets <c>dotnet ef migrations add</c> run without a host or a live database.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<CrawlerDbContext>
{
    public CrawlerDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CrawlerDbContext>()
            .UseNpgsql("Host=localhost;Database=crawler;Username=crawler;Password=crawler")
            .Options);
}
