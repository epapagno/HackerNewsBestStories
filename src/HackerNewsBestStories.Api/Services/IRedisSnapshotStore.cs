namespace HackerNewsBestStories.Api.Services;

public interface IRedisSnapshotStore
{
    Task<StorySnapshot?> ReadAsync();
    Task<bool> TryAcquireAsync(string token, TimeSpan duration);
    Task<bool> PublishAsync(string token, StorySnapshot snapshot);
    Task<bool> IsRetryDelayedAsync();
    Task DelayRetryAsync(string token, TimeSpan duration);
    Task ReleaseAsync(string token);
}
