namespace HackerNewsBestStories.Api.Services;

public interface ISnapshotPublisher
{
    Task PublishAsync(StorySnapshot snapshot, CancellationToken cancellationToken);
}
