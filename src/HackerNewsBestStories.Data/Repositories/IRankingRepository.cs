namespace HackerNewsBestStories.Data.Repositories;

public interface IRankingRepository
{
    Task<RankingSnapshot?> ReadAsync(CancellationToken cancellationToken);
    Task SaveAsync(RankingSnapshot snapshot, CancellationToken cancellationToken);
}
