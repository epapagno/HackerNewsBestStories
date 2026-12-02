using System.Text.Json;
using Azure.Messaging.ServiceBus;
using HackerNewsBestStories.Data.Entities;
using HackerNewsBestStories.Data.Repositories;

namespace HackerNewsBestStories.Worker;

public sealed class SnapshotWorker(ServiceBusClient bus, IRankingRepository repository,
    ILogger<SnapshotWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var processor = bus.CreateProcessor("story-snapshots",
            new ServiceBusProcessorOptions { AutoCompleteMessages = false, MaxConcurrentCalls = 1 });
        processor.ProcessMessageAsync += PersistAsync;
        processor.ProcessErrorAsync += args =>
        {
            logger.LogError(args.Exception, "Service Bus processing error");
            return Task.CompletedTask;
        };
        await processor.StartProcessingAsync(stoppingToken);
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await processor.StopProcessingAsync(CancellationToken.None); }
    }

    public async Task PersistAsync(ProcessMessageEventArgs args)
    {
        var token = args.CancellationToken;
        using var document = JsonDocument.Parse(args.Message.Body.ToMemory());
        var root = document.RootElement;
        var fetchedAt = root.GetProperty("FetchedAt").GetDateTimeOffset().ToUniversalTime();
        var stories = root.GetProperty("Stories");
        if (stories.ValueKind != JsonValueKind.Array || stories.GetArrayLength() > 500)
            throw new InvalidDataException("Invalid snapshot size");
        var ids = new HashSet<long>();
        var entities = new List<StoryEntity>();
        foreach (var story in stories.EnumerateArray())
        {
            var id = story.GetProperty("Id").GetInt64();
            if (id <= 0 || !ids.Add(id))
                throw new InvalidDataException("Invalid or duplicate story identifier");

            entities.Add(new StoryEntity
            {
                Id = id,
                Title = story.GetProperty("Title").GetString() ?? throw new InvalidDataException("Missing title"),
                Url = story.GetProperty("Uri").GetString(),
                Author = story.GetProperty("PostedBy").GetString() ?? throw new InvalidDataException("Missing author"),
                PublishedAt = story.GetProperty("Time").GetDateTimeOffset().ToUniversalTime(),
                Score = story.GetProperty("Score").GetInt32(),
                CommentCount = story.GetProperty("CommentCount").GetInt32()
            });
        }

        await repository.SaveAsync(new RankingSnapshot(fetchedAt, entities), token);
        await args.CompleteMessageAsync(args.Message, token);
    }
}
