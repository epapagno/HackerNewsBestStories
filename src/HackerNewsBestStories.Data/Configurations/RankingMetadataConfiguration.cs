using HackerNewsBestStories.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HackerNewsBestStories.Data.Configurations;

public sealed class RankingMetadataConfiguration : IEntityTypeConfiguration<RankingMetadataEntity>
{
    public void Configure(EntityTypeBuilder<RankingMetadataEntity> builder)
    {
        builder.ToTable("ranking_metadata", table => table.HasCheckConstraint("ranking_metadata_id_check", "id = 1"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.FetchedAt).HasColumnName("fetched_at");
        builder.Property(x => x.PersistedAt).HasColumnName("persisted_at");
    }
}
