using HackerNewsBestStories.Data.Entities;

namespace HackerNewsBestStories.Data.Repositories;

public sealed record RankingReadSnapshot(DateTimeOffset FetchedAt, IReadOnlyList<StoryEntity> Stories);
