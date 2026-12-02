using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HackerNewsBestStories.Data.Migrations;

[DbContext(typeof(HackerNewsDbContext))]
[Migration("20261202010000_InitialRanking")]
public class InitialRanking : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Adopt the tables created by previous releases, or initialize an empty database.
        // This is schema-only SQL; all application reads and writes use EF Core.
        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS stories (
                id bigint PRIMARY KEY,
                title text NOT NULL,
                url text,
                score integer NOT NULL,
                author text NOT NULL,
                published_at timestamptz NOT NULL,
                comment_count integer NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS ranking_metadata (
                id integer PRIMARY KEY CHECK (id = 1),
                fetched_at timestamptz NOT NULL,
                persisted_at timestamptz NOT NULL
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The tables may predate EF migrations and contain existing rankings.
        throw new NotSupportedException("The initial schema adoption cannot be rolled back automatically.");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        InitialRankingModel.Build(modelBuilder);
}
