namespace HackerNewsBestStories.Data.Entities;

public sealed class StoryEntity
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Url { get; set; }
    public int Score { get; set; }
    public string Author { get; set; } = string.Empty;
    public DateTimeOffset PublishedAt { get; set; }
    public int CommentCount { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
