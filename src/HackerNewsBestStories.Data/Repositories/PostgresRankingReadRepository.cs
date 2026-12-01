using System.Data;
using Microsoft.EntityFrameworkCore;

namespace HackerNewsBestStories.Data.Repositories;

public sealed class PostgresRankingReadRepository(
    IDbContextFactory<HackerNewsDbContext> contextFactory) : IRankingReadRepository
{
    public async Task<RankingReadSnapshot?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);

        var metadata = await context.RankingMetadata
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);

        if (metadata is null) return null;

        var stories = await context.Stories
            .AsNoTracking()
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.PublishedAt)
            .ThenBy(x => x.Id)
            .Take(500)
            .ToListAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return new RankingReadSnapshot(metadata.FetchedAt, stories);
    }
}
