namespace HackerNewsBestStories.Worker;

public interface IRankingRepository
{
    Task SaveAsync(DateTimeOffset fetchedAt, string storiesJson, long[] ids,
        CancellationToken cancellationToken);
}
