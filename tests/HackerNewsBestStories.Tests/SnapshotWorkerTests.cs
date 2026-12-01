using Azure.Messaging.ServiceBus;
using HackerNewsBestStories.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HackerNewsBestStories.Tests;

public sealed class SnapshotWorkerTests
{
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
        var saved = false;

        repository.Setup(r => r.SaveAsync(fetchedAt, storiesJson,
                It.Is<long[]>(ids => ids.SequenceEqual(new long[] { 1 })),
                CancellationToken.None))
            .Callback(() => saved = true)
            .Returns(Task.CompletedTask);

        receiver.Setup(r => r.CompleteMessageAsync(message, CancellationToken.None))
            .Callback(() => Assert.True(saved))
            .Returns(Task.CompletedTask);

        var worker = new SnapshotWorker(new Mock<ServiceBusClient>().Object,
            repository.Object, NullLogger<SnapshotWorker>.Instance);
        var args = new ProcessMessageEventArgs(message, receiver.Object, CancellationToken.None);

        // Act
        await worker.PersistAsync(args);

        // Assert
        repository.Verify(r => r.SaveAsync(fetchedAt, storiesJson,
            It.Is<long[]>(ids => ids.SequenceEqual(new long[] { 1 })),
            CancellationToken.None), Times.Once);
        receiver.Verify(r => r.CompleteMessageAsync(message, CancellationToken.None), Times.Once);
    }
}
