using HackerNewsBestStories.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace HackerNewsBestStories.Data;

public sealed class HackerNewsDbContext(DbContextOptions<HackerNewsDbContext> options) : DbContext(options)
{
    public DbSet<StoryEntity> Stories => Set<StoryEntity>();
    public DbSet<RankingMetadataEntity> RankingMetadata => Set<RankingMetadataEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(HackerNewsDbContext).Assembly);
    }
}
