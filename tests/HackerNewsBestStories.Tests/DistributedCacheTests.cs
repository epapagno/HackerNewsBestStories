using HackerNewsBestStories.Api.Models;
using HackerNewsBestStories.Api.Options;
using HackerNewsBestStories.Api.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HackerNewsBestStories.Tests;

public sealed class DistributedCacheTests
{
    [Theory]
    [InlineData(5, 5)]
    [InlineData(10, 10)]
    [InlineData(15, 10)]
    public async Task FreshRedisSnapshot_ReturnsAvailableStories(int requestedCount, int expectedCount)
    {
        // Arrange
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var fetchedAt = now.AddHours(-2);
        var stories = Enumerable.Range(1, 10)
            .Select(id => new StoryResponse($"Story {id}", $"https://example.com/{id}",
                "tester", fetchedAt, 100 - id, id, id))
            .ToArray();
        var redis = new FakeRedis(new StorySnapshot(fetchedAt, stories));
        var hackerNews = new FakeHackerNews();
        var postgres = new FakePostgres();
        var publisher = new FakePublisher();
        var service = new BestStoriesService(hackerNews,
            Options.Create(new HackerNewsOptions { CacheSeconds = 21600 }),
            NullLogger<BestStoriesService>.Instance, new FixedClock(now),
            new TestLifetime(), redis, publisher, postgres);

        // Act
        var result = await service.GetBestStoriesResultAsync(requestedCount, CancellationToken.None);

        // Assert
        Assert.Equal(expectedCount, result.Stories.Count);
        Assert.Equal(stories.Take(expectedCount).Select(s => s.Id), result.Stories.Select(s => s.Id));
        Assert.Equal(DataOrigin.Cache, result.Origin);
        Assert.Equal(fetchedAt, result.FetchedAt);
        Assert.False(result.IsStale);
        Assert.Equal(1, redis.ReadCalls);
        Assert.Equal(0, redis.RefreshCalls);
        Assert.Equal(0, hackerNews.Calls);
        Assert.Equal(0, postgres.Calls);
        Assert.Equal(0, publisher.Calls);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class FakeRedis(StorySnapshot snapshot) : IRedisSnapshotStore
    {
        public int ReadCalls { get; private set; }
        public int RefreshCalls { get; private set; }

        public Task<StorySnapshot?> ReadAsync()
        {
            ReadCalls++;
            return Task.FromResult<StorySnapshot?>(snapshot);
        }

        public Task<bool> TryAcquireAsync(string token, TimeSpan duration)
        {
            RefreshCalls++;
            return Task.FromResult(false);
        }

        public Task<bool> IsRetryDelayedAsync()
        {
            RefreshCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> PublishAsync(string token, StorySnapshot value)
        {
            RefreshCalls++;
            return Task.FromResult(false);
        }

        public Task DelayRetryAsync(string token, TimeSpan duration)
        {
            RefreshCalls++;
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string token)
        {
            RefreshCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHackerNews : IHackerNewsClient
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<int>> GetBestStoryIdsAsync(CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Hacker News must not be called for a fresh snapshot.");
        }

        public Task<HackerNewsItem?> GetStoryAsync(int id, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Hacker News must not be called for a fresh snapshot.");
        }
    }

    private sealed class FakePostgres : IPostgresSnapshotStore
    {
        public int Calls { get; private set; }

        public Task<StorySnapshot?> ReadAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<StorySnapshot?>(null);
        }
    }

    private sealed class FakePublisher : ISnapshotPublisher
    {
        public int Calls { get; private set; }

        public Task PublishAsync(StorySnapshot snapshot, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
