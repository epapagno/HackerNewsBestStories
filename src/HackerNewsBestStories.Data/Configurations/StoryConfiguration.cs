using HackerNewsBestStories.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HackerNewsBestStories.Data.Configurations;

public sealed class StoryConfiguration : IEntityTypeConfiguration<StoryEntity>
{
    public void Configure(EntityTypeBuilder<StoryEntity> builder)
    {
        builder.ToTable("stories");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.Title).HasColumnName("title").IsRequired();
        builder.Property(x => x.Url).HasColumnName("url");
        builder.Property(x => x.Score).HasColumnName("score");
        builder.Property(x => x.Author).HasColumnName("author").IsRequired();
        builder.Property(x => x.PublishedAt).HasColumnName("published_at");
        builder.Property(x => x.CommentCount).HasColumnName("comment_count");
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
    }
}
