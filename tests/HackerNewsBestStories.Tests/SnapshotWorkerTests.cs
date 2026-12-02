using Azure.Messaging.ServiceBus;
using HackerNewsBestStories.Worker;
using HackerNewsBestStories.Data.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HackerNewsBestStories.Tests;

public sealed class SnapshotWorkerTests
{
    private static bool Matches(RankingSnapshot snapshot, DateTimeOffset fetchedAt) =>
        snapshot.FetchedAt == fetchedAt &&
        snapshot.Stories.Count == 1 &&
        snapshot.Stories[0].Id == 1 &&
        snapshot.Stories[0].Title == "Story 1" &&
        snapshot.Stories[0].Url == "https://example.com/1" &&
        snapshot.Stories[0].Author == "tester" &&
        snapshot.Stories[0].PublishedAt == new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero) &&
        snapshot.Stories[0].Score == 100 &&
        snapshot.Stories[0].CommentCount == 5;

    [Fact]
    public async Task NewRanking_SavesBeforeCompletingMessage()
    {
        // Arrange
        var fetchedAt = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        const string storiesJson = """
            [{"Id":1,"Title":"Story 1","Uri":"https://example.com/1","PostedBy":"tester","Time":"2026-01-01T10:00:00Z","Score":100,"CommentCount":5}]
            """;
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString($"{{\"FetchedAt\":\"{fetchedAt:O}\",\"Stories\":{storiesJson}}}"));
        var repository = new Mock<IRankingRepository>();
        var receiver = new Mock<ServiceBusReceiver>();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        repository.Setup(r => r.SaveAsync(It.Is<RankingSnapshot>(snapshot => Matches(snapshot, fetchedAt)), CancellationToken.None))
            .Callback(() => started.TrySetResult())
            .Returns(saved.Task);

        receiver.Setup(r => r.CompleteMessageAsync(message, CancellationToken.None))
            .Callback(() => Assert.True(saved.Task.IsCompletedSuccessfully))
            .Returns(Task.CompletedTask);

        var worker = new SnapshotWorker(new Mock<ServiceBusClient>().Object,
            repository.Object, NullLogger<SnapshotWorker>.Instance);
        var args = new ProcessMessageEventArgs(message, receiver.Object, CancellationToken.None);

        // Act
        var processing = worker.PersistAsync(args);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(processing.IsCompleted);
            receiver.Verify(r => r.CompleteMessageAsync(message, CancellationToken.None), Times.Never);
        }
        finally
        {
            saved.TrySetResult();
        }
        await processing.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        repository.Verify(r => r.SaveAsync(It.Is<RankingSnapshot>(snapshot => Matches(snapshot, fetchedAt)), CancellationToken.None), Times.Once);
        receiver.Verify(r => r.CompleteMessageAsync(message, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task PersistenceFailure_DoesNotCompleteMessage()
    {
        // Arrange
        var fetchedAt = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        const string storiesJson = """
            [{"Id":1,"Title":"Story 1","Uri":"https://example.com/1","PostedBy":"tester","Time":"2026-01-01T10:00:00Z","Score":100,"CommentCount":5}]
            """;
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString($"{{\"FetchedAt\":\"{fetchedAt:O}\",\"Stories\":{storiesJson}}}"));
        var repository = new Mock<IRankingRepository>(MockBehavior.Strict);
        var receiver = new Mock<ServiceBusReceiver>();
        var failure = new InvalidOperationException("Synthetic transaction failure.");

        repository.Setup(r => r.SaveAsync(It.Is<RankingSnapshot>(snapshot => Matches(snapshot, fetchedAt)), CancellationToken.None))
            .ThrowsAsync(failure);

        var worker = new SnapshotWorker(new Mock<ServiceBusClient>().Object,
            repository.Object, NullLogger<SnapshotWorker>.Instance);
        var args = new ProcessMessageEventArgs(message, receiver.Object, CancellationToken.None);

        // Act
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => worker.PersistAsync(args));

        // Assert
        Assert.Same(failure, error);
        repository.Verify(r => r.SaveAsync(It.Is<RankingSnapshot>(snapshot => Matches(snapshot, fetchedAt)), CancellationToken.None), Times.Once);
        receiver.Verify(r => r.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
