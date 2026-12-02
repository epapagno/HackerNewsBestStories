namespace HackerNewsBestStories.Data.Entities;

public class RankingMetadataEntity
{
    public int Id { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
    public DateTimeOffset PersistedAt { get; set; }
}
