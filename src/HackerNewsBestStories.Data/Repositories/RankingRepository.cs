using System.Data;
using HackerNewsBestStories.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace HackerNewsBestStories.Data.Repositories;

public class RankingRepository(
    IDbContextFactory<HackerNewsDbContext> contextFactory) : IRankingRepository
{
    public async Task<RankingSnapshot?> ReadAsync(CancellationToken cancellationToken)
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
        return new RankingSnapshot(metadata.FetchedAt, stories);
    }

    public async Task SaveAsync(RankingSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Stories.Count > 500 ||
            snapshot.Stories.Any(x => x.Id <= 0) ||
            snapshot.Stories.Select(x => x.Id).Distinct().Count() != snapshot.Stories.Count)
            throw new InvalidDataException("Invalid snapshot stories");

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Conflicting concurrent writes fail rather than overwrite a newer ranking.
        // Service Bus can redeliver the unacknowledged message.
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);

        var metadata = await context.RankingMetadata
            .SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);

        var fetchedAt = snapshot.FetchedAt.ToUniversalTime();
        if (metadata is not null && metadata.FetchedAt >= fetchedAt)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var existing = await context.Stories.ToDictionaryAsync(x => x.Id, cancellationToken);
        var incomingIds = snapshot.Stories.Select(x => x.Id).ToHashSet();

        context.Stories.RemoveRange(existing.Values.Where(x => !incomingIds.Contains(x.Id)));

        foreach (var incoming in snapshot.Stories)
        {
            if (!existing.TryGetValue(incoming.Id, out var story))
            {
                story = new StoryEntity { Id = incoming.Id };
                context.Stories.Add(story);
            }

            story.Title = incoming.Title;
            story.Url = incoming.Url;
            story.Author = incoming.Author;
            story.Score = incoming.Score;
            story.PublishedAt = incoming.PublishedAt.ToUniversalTime();
            story.CommentCount = incoming.CommentCount;
            story.UpdatedAt = now;
        }

        if (metadata is null)
        {
            metadata = new RankingMetadataEntity { Id = 1 };
            context.RankingMetadata.Add(metadata);
        }

        metadata.FetchedAt = fetchedAt;
        metadata.PersistedAt = now;

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
