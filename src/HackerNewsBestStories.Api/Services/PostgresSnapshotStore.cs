using HackerNewsBestStories.Api.Models;
using HackerNewsBestStories.Data.Repositories;

namespace HackerNewsBestStories.Api.Services;

public sealed class PostgresSnapshotStore(
    IRankingReadRepository repository,
    ILogger<PostgresSnapshotStore> logger) : IPostgresSnapshotStore
{
    public async Task<StorySnapshot?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await repository.ReadAsync(cancellationToken);
            if (snapshot is null) return null;

            var stories = snapshot.Stories.Select(story => new StoryResponse(
                story.Title, story.Url, story.Author, story.PublishedAt,
                story.Score, story.CommentCount, checked((int)story.Id))).ToArray();

            return new StorySnapshot(snapshot.FetchedAt, stories);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "PostgreSQL snapshot unavailable");
            return null;
        }
    }
}
