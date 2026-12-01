namespace HackerNewsBestStories.Data.Repositories;

public interface IRankingReadRepository
{
    Task<RankingReadSnapshot?> ReadAsync(CancellationToken cancellationToken);
}
