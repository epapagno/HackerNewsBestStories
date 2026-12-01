namespace HackerNewsBestStories.Api.Services;

public interface IPostgresSnapshotStore
{
    Task<StorySnapshot?> ReadAsync(CancellationToken cancellationToken);
}
