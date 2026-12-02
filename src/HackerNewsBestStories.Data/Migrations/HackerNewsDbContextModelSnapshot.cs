using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace HackerNewsBestStories.Data.Migrations;

[DbContext(typeof(HackerNewsDbContext))]
public class HackerNewsDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder) =>
        InitialRankingModel.Build(modelBuilder);
}

// Frozen mapping for the first migration. Do not change this when updating the live model.
internal static class InitialRankingModel
{
    internal static void Build(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "8.0.11");
        modelBuilder.HasAnnotation("Relational:MaxIdentifierLength", 63);
        modelBuilder.Entity("HackerNewsBestStories.Data.Entities.StoryEntity", b =>
        {
            b.Property<long>("Id").ValueGeneratedNever().HasColumnType("bigint").HasColumnName("id");
            b.Property<string>("Title").IsRequired().HasColumnType("text").HasColumnName("title");
            b.Property<string>("Url").HasColumnType("text").HasColumnName("url");
            b.Property<int>("Score").HasColumnType("integer").HasColumnName("score");
            b.Property<string>("Author").IsRequired().HasColumnType("text").HasColumnName("author");
            b.Property<DateTimeOffset>("PublishedAt").HasColumnType("timestamp with time zone").HasColumnName("published_at");
            b.Property<int>("CommentCount").HasColumnType("integer").HasColumnName("comment_count");
            b.Property<DateTimeOffset>("UpdatedAt").ValueGeneratedOnAdd().HasColumnType("timestamp with time zone").HasColumnName("updated_at").HasDefaultValueSql("now()");
            b.HasKey("Id");
            b.ToTable("stories");
        });
        modelBuilder.Entity("HackerNewsBestStories.Data.Entities.RankingMetadataEntity", b =>
        {
            b.Property<int>("Id").ValueGeneratedNever().HasColumnType("integer").HasColumnName("id");
            b.Property<DateTimeOffset>("FetchedAt").HasColumnType("timestamp with time zone").HasColumnName("fetched_at");
            b.Property<DateTimeOffset>("PersistedAt").HasColumnType("timestamp with time zone").HasColumnName("persisted_at");
            b.HasKey("Id");
            b.ToTable("ranking_metadata", t => t.HasCheckConstraint("ranking_metadata_id_check", "id = 1"));
        });
    }
}
