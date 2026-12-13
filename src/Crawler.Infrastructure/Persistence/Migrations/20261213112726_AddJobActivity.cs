using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Crawler.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddJobActivity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_activity_at",
                table: "jobs",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()"); // backfill: existing active jobs get a full stall timeout, not an instant reap

            // The application always sets the value; the default was only for the backfill.
            migrationBuilder.Sql("ALTER TABLE jobs ALTER COLUMN last_activity_at DROP DEFAULT;");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_active_last_activity_at",
                table: "jobs",
                column: "last_activity_at",
                filter: "status IN ('Pending', 'Running')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_jobs_active_last_activity_at",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "last_activity_at",
                table: "jobs");
        }
    }
}
