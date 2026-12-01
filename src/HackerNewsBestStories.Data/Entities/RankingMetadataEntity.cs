namespace HackerNewsBestStories.Data.Entities;

public sealed class RankingMetadataEntity
{
    public int Id { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
    public DateTimeOffset PersistedAt { get; set; }
}
