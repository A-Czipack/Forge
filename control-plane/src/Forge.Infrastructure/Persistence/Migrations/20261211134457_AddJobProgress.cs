using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Forge.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddJobProgress : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<float>(
                name: "progress",
                table: "jobs",
                type: "real",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "progress_message",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "progress_updated_at",
                table: "jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_jobs_progress",
                table: "jobs",
                sql: "progress BETWEEN 0 AND 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_jobs_progress",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "progress",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "progress_message",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "progress_updated_at",
                table: "jobs");
        }
    }
}
