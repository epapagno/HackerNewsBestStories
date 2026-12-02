using HackerNewsBestStories.Data.Entities;

namespace HackerNewsBestStories.Data.Repositories;

public record RankingSnapshot(DateTimeOffset FetchedAt, IReadOnlyList<StoryEntity> Stories);
