using HackerNewsBestStories.Api.Models;
using HackerNewsBestStories.Api.Options;
using HackerNewsBestStories.Api.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using HackerNewsBestStories.Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using StackExchange.Redis;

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

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public async Task StaleRedisSnapshot_ReturnsOldDataAndStartsRefresh(int ageHours)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var snapshot = CreateSnapshot(now.AddHours(-ageHours));
        var redis = new FakeRedis(snapshot, allowRefresh: true);
        var hackerNews = new FakeHackerNews();
        var postgres = new FakePostgres();
        var publisher = new FakePublisher();
        var service = CreateService(now, redis, hackerNews, postgres, publisher);

        var result = await service.GetBestStoriesResultAsync(10, CancellationToken.None);
        await redis.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DataOrigin.Cache, result.Origin);
        Assert.True(result.IsStale);
        Assert.Equal(snapshot.FetchedAt, result.FetchedAt);
        Assert.Equal(snapshot.Stories.Select(s => s.Id), result.Stories.Select(s => s.Id));
        Assert.Equal(1, redis.AcquireCalls);
        Assert.Equal(1, hackerNews.Calls);
        Assert.Equal(0, postgres.Calls);
        Assert.Equal(0, publisher.Calls);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(8, true)]
    public async Task RedisMiss_RecoversPostgresSnapshotAndHydratesRedis(int ageHours, bool stale)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var snapshot = CreateSnapshot(now.AddHours(-ageHours));
        var redis = new FakeRedis(null, allowRefresh: true);
        var hackerNews = new FakeHackerNews();
        var postgres = new FakePostgres(snapshot);
        var publisher = new FakePublisher();
        var service = CreateService(now, redis, hackerNews, postgres, publisher);

        var result = await service.GetBestStoriesResultAsync(10, CancellationToken.None);
        await redis.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DataOrigin.Local, result.Origin);
        Assert.Equal(stale, result.IsStale);
        Assert.Equal(snapshot.FetchedAt, result.FetchedAt);
        Assert.Equal(snapshot.Stories.Select(s => s.Id), result.Stories.Select(s => s.Id));
        Assert.Equal(2, postgres.Calls);
        Assert.Same(snapshot, redis.StoredSnapshot);
        Assert.Equal(1, redis.PublishCalls);
        Assert.Equal(stale ? 1 : 0, hackerNews.Calls);
        Assert.Equal(0, publisher.Calls);
    }

    [Fact]
    public async Task EmptyStores_FetchesFullRanking_CachesAndPublishesIt()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var redis = new FakeRedis(null, allowRefresh: true);
        var postgres = new FakePostgres();
        var hackerNews = new FakeHackerNews(succeed: true);
        var publisher = new FakePublisher();
        var service = CreateService(now, redis, hackerNews, postgres, publisher);

        // Act
        var result = await service.GetBestStoriesResultAsync(5, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(DataOrigin.External, result.Origin);
        Assert.False(result.IsStale);
        Assert.Equal(now, result.FetchedAt);
        Assert.Equal(5, result.Stories.Count);
        Assert.Equal(Enumerable.Range(1, 5), result.Stories.Select(s => s.Id));
        Assert.Equal(2, postgres.Calls);
        Assert.Equal(11, hackerNews.Calls);
        Assert.Equal(1, redis.AcquireCalls);
        Assert.Equal(1, redis.PublishCalls);
        Assert.Equal(1, publisher.Calls);

        var cached = Assert.IsType<StorySnapshot>(redis.StoredSnapshot);
        Assert.Equal(now, cached.FetchedAt);
        // Ten synthetic stories keep this test small. In production, the full available
        // ranking may contain 350 stories, for example, up to MaxRequestedStories (500),
        // regardless of the number requested by the caller.
        Assert.Equal(10, cached.Stories.Count);
        Assert.Equal(Enumerable.Range(1, 10), cached.Stories.Select(s => s.Id));
        Assert.Same(cached, publisher.PublishedSnapshot);

        var next = await service.GetBestStoriesResultAsync(10, CancellationToken.None);
        Assert.Equal(DataOrigin.Cache, next.Origin);
        Assert.Equal(10, next.Stories.Count);
        Assert.Equal(11, hackerNews.Calls);
        Assert.Equal(1, publisher.Calls);
    }

    [Fact]
    public async Task RedisUnavailable_ReturnsPostgresSnapshot()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var snapshot = CreateSnapshot(now.AddHours(-2));
        var redis = new FakeRedis(null, unavailable: true);
        var postgres = new FakePostgres(snapshot);
        var hackerNews = new FakeHackerNews();
        var publisher = new FakePublisher();
        var service = CreateService(now, redis, hackerNews, postgres, publisher);

        // Act
        var result = await service.GetBestStoriesResultAsync(5, CancellationToken.None);

        // Assert
        Assert.Equal(DataOrigin.Local, result.Origin);
        Assert.False(result.IsStale);
        Assert.Equal(snapshot.FetchedAt, result.FetchedAt);
        Assert.Equal(5, result.Stories.Count);
        Assert.Equal(snapshot.Stories.Take(5).Select(s => s.Id), result.Stories.Select(s => s.Id));
        Assert.Equal(1, redis.ReadCalls);
        Assert.Equal(1, postgres.Calls);
        Assert.Equal(0, redis.RefreshCalls);
        Assert.Equal(0, hackerNews.Calls);
        Assert.Equal(0, publisher.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoAvailableSnapshot_AndUpstreamFailure_Returns503(bool redisUnavailable)
    {
        // Arrange
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var redis = new FakeRedis(null, allowRefresh: true, unavailable: redisUnavailable);
        var postgres = new FakePostgres();
        var hackerNews = new FakeHackerNews();
        var publisher = new FakePublisher();
        var service = CreateService(now, redis, hackerNews, postgres, publisher);
        var controller = new StoriesController(service, Options.Create(new HackerNewsOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // Act
        var response = await controller.GetBestStories(5, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        var error = Assert.IsType<ObjectResult>(response.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, error.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(error.Value);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, problem.Status);
        Assert.Null(response.Value);
        Assert.Equal(redisUnavailable ? 1 : 2, postgres.Calls);
        Assert.Equal(1, hackerNews.Calls);
        Assert.Null(redis.StoredSnapshot);
        Assert.Equal(0, redis.PublishCalls);
        Assert.Equal(0, publisher.Calls);
        Assert.Equal(redisUnavailable ? 0 : 1, redis.AcquireCalls);
        Assert.Equal(redisUnavailable ? (TimeSpan?)null : TimeSpan.FromSeconds(15), redis.RetryDelay);
    }

    [Fact]
    public async Task MultipleReplicas_OnlyOneRefreshesSharedRanking()
    {
        // Arrange: independent services share the same simulated Redis.
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var old = CreateSnapshot(now.AddHours(-8));
        var redis = new FakeRedis(old, allowRefresh: true);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hackerNews = new FakeHackerNews(succeed: true, resume: resume.Task);
        var postgres = new FakePostgres();
        var publisher = new FakePublisher();
        var replicas = Enumerable.Range(1, 3)
            .Select(_ => CreateService(now, redis, hackerNews, postgres, publisher))
            .ToArray();

        // Act: keep the winning refresh pending until all replicas have tried the lease.
        try
        {
            var results = await Task.WhenAll(replicas.Select(service =>
                service.GetBestStoriesResultAsync(5, CancellationToken.None)))
                .WaitAsync(TimeSpan.FromSeconds(5));

            await redis.TwoRejectedAcquisitions.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await hackerNews.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.All(results, result =>
            {
                Assert.Equal(DataOrigin.Cache, result.Origin);
                Assert.True(result.IsStale);
                Assert.Equal(old.FetchedAt, result.FetchedAt);
                Assert.Equal(old.Stories.Take(5).Select(s => s.Id), result.Stories.Select(s => s.Id));
            });
            Assert.Equal(3, redis.AcquireCalls);
            Assert.Equal(1, hackerNews.Calls);
            Assert.Equal(0, publisher.Calls);
        }
        finally
        {
            resume.TrySetResult();
        }

        await redis.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(11, hackerNews.Calls);
        Assert.Equal(1, redis.PublishCalls);
        Assert.Equal(1, publisher.Calls);
        Assert.Equal(0, postgres.Calls);
        var cached = Assert.IsType<StorySnapshot>(redis.StoredSnapshot);
        Assert.Equal(now, cached.FetchedAt);
        Assert.Equal(10, cached.Stories.Count);
        Assert.Same(cached, publisher.PublishedSnapshot);
    }

    [Fact]
    public async Task PartialUpstreamFailure_PreservesPreviousRanking()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var old = CreateSnapshot(now.AddHours(-8));
        var redis = new FakeRedis(old, allowRefresh: true);
        var hackerNews = new FakeHackerNews(succeed: true, failingStoryId: 10);
        var postgres = new FakePostgres();
        var publisher = new FakePublisher();
        var service = CreateService(now, redis, hackerNews, postgres, publisher);

        // Act
        var result = await service.GetBestStoriesResultAsync(10, CancellationToken.None);
        await redis.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Equal(DataOrigin.Cache, result.Origin);
        Assert.True(result.IsStale);
        Assert.Equal(old.FetchedAt, result.FetchedAt);
        Assert.Equal(old.Stories.Select(s => s.Id), result.Stories.Select(s => s.Id));
        Assert.Equal(11, hackerNews.Calls);
        Assert.Same(old, redis.StoredSnapshot);
        Assert.Equal(0, redis.PublishCalls);
        Assert.Equal(0, publisher.Calls);
        Assert.Equal(0, postgres.Calls);
    }

    [Fact]
    public async Task FailedRefresh_RetriesOnlyAfterThreeHours()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);
        var old = CreateSnapshot(now.AddHours(-8));
        var redis = new FakeRedis(old, allowRefresh: true, clock: clock);
        var failingClient = new FakeHackerNews();
        var recoveredClient = new FakeHackerNews(succeed: true);
        var postgres = new FakePostgres();
        var publisher = new FakePublisher();

        // Separate replicas avoid depending on the previous replica's background task.
        var first = CreateService(now, redis, failingClient, postgres, publisher);
        var initial = await first.GetBestStoriesResultAsync(5, CancellationToken.None);
        await redis.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(initial.IsStale);
        Assert.Equal(TimeSpan.FromHours(3), redis.RetryDelay);
        Assert.Equal(1, failingClient.Calls);
        Assert.Same(old, redis.StoredSnapshot);

        clock.Advance(TimeSpan.FromMinutes(179));
        var before = CreateService(clock.GetUtcNow(), redis, recoveredClient, postgres, publisher);
        var stale = await before.GetBestStoriesResultAsync(5, CancellationToken.None);
        await redis.RetryBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(stale.IsStale);
        Assert.Equal(old.FetchedAt, stale.FetchedAt);
        Assert.Equal(0, recoveredClient.Calls);
        Assert.Equal(1, redis.AcquireCalls);
        Assert.Equal(0, publisher.Calls);

        clock.Advance(TimeSpan.FromMinutes(1));
        var after = CreateService(clock.GetUtcNow(), redis, recoveredClient, postgres, publisher);
        await after.GetBestStoriesResultAsync(5, CancellationToken.None);
        await redis.SecondRelease.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, redis.AcquireCalls);
        Assert.Equal(11, recoveredClient.Calls);
        Assert.Equal(1, redis.PublishCalls);
        Assert.Equal(1, publisher.Calls);
        Assert.Equal(clock.GetUtcNow(), redis.StoredSnapshot!.FetchedAt);
        Assert.Null(redis.RetryDelay);
        Assert.Equal(0, postgres.Calls);
    }

    private static StorySnapshot CreateSnapshot(DateTimeOffset fetchedAt) =>
        new(fetchedAt, Enumerable.Range(1, 10)
            .Select(id => new StoryResponse($"Story {id}", $"https://example.com/{id}",
                "tester", fetchedAt, 100 - id, id, id)).ToArray());

    private static BestStoriesService CreateService(DateTimeOffset now, FakeRedis redis,
        FakeHackerNews hackerNews, FakePostgres postgres, FakePublisher publisher) =>
        new(hackerNews, Options.Create(new HackerNewsOptions { CacheSeconds = 21600 }),
            NullLogger<BestStoriesService>.Instance, new FixedClock(now),
            new TestLifetime(), redis, publisher, postgres);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now = now.Add(duration);
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class FakeRedis(StorySnapshot? snapshot, bool allowRefresh = false, bool unavailable = false, TimeProvider? clock = null) : IRedisSnapshotStore
    {
        public StorySnapshot? StoredSnapshot { get; private set; } = snapshot;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan? RetryDelay { get; private set; }
        private DateTimeOffset? _retryUntil;
        private int _releaseCount;
        public TaskCompletionSource RetryBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _leaseGate = new();
        private string? _leaseOwner;
        private int _rejectedAcquisitions;
        public TaskCompletionSource TwoRejectedAcquisitions { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AcquireCalls { get; private set; }
        public int PublishCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public int RefreshCalls { get; private set; }

        public Task<StorySnapshot?> ReadAsync()
        {
            ReadCalls++;
            if (unavailable)
                throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Synthetic Redis outage.");
            return Task.FromResult(StoredSnapshot);
        }

        public Task<bool> TryAcquireAsync(string token, TimeSpan duration)
        {
            lock (_leaseGate)
            {
                RefreshCalls++;
                AcquireCalls++;
                if (!allowRefresh || _leaseOwner is not null)
                {
                    if (++_rejectedAcquisitions == 2) TwoRejectedAcquisitions.TrySetResult();
                    return Task.FromResult(false);
                }
                _leaseOwner = token;
                return Task.FromResult(true);
            }
        }

        public Task<bool> IsRetryDelayedAsync()
        {
            RefreshCalls++;
            var delayed = !allowRefresh || (RetryDelay.HasValue &&
                (clock is null || clock.GetUtcNow() < _retryUntil!.Value));
            if (delayed && RetryDelay.HasValue) RetryBlocked.TrySetResult();
            return Task.FromResult(delayed);
        }

        public Task<bool> PublishAsync(string token, StorySnapshot value)
        {
            RefreshCalls++;
            PublishCalls++;
            StoredSnapshot = value;
            RetryDelay = null;
            _retryUntil = null;
            return Task.FromResult(true);
        }

        public Task DelayRetryAsync(string token, TimeSpan duration)
        {
            RefreshCalls++;
            RetryDelay = duration;
            _retryUntil = clock?.GetUtcNow().Add(duration);
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string token)
        {
            RefreshCalls++;
            lock (_leaseGate)
            {
                if (_leaseOwner == token) _leaseOwner = null;
            }
            if (Interlocked.Increment(ref _releaseCount) == 2) SecondRelease.TrySetResult();
            Released.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHackerNews(bool succeed = false, Task? resume = null, int? failingStoryId = null) : IHackerNewsClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<int>> GetBestStoryIdsAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Started.TrySetResult();
            if (resume is not null) await resume.WaitAsync(cancellationToken);
            if (!succeed) throw new InvalidOperationException("Synthetic upstream failure.");
            return Enumerable.Range(1, 10).Reverse().ToArray();
        }

        public Task<HackerNewsItem?> GetStoryAsync(int id, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (!succeed) throw new InvalidOperationException("Synthetic upstream failure.");
            if (id == failingStoryId) throw new HttpRequestException("Synthetic story retrieval failure.");
            return Task.FromResult<HackerNewsItem?>(new HackerNewsItem
            {
                Id = id,
                Title = $"Story {id}",
                By = "tester",
                Url = $"https://example.com/{id}",
                Type = "story",
                Time = 1700000000 + id,
                Score = 100 - id,
                CommentCount = id
            });
        }
    }

    private sealed class FakePostgres(StorySnapshot? snapshot = null) : IPostgresSnapshotStore
    {
        public int Calls { get; private set; }

        public Task<StorySnapshot?> ReadAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(snapshot);
        }
    }

    private sealed class FakePublisher : ISnapshotPublisher
    {
        public int Calls { get; private set; }

        public StorySnapshot? PublishedSnapshot { get; private set; }

        public Task PublishAsync(StorySnapshot snapshot, CancellationToken cancellationToken)
        {
            Calls++;
            PublishedSnapshot = snapshot;
            return Task.CompletedTask;
        }
    }
}
