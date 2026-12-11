using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Forge.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddJobRetryOf : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "retry_of_job_id",
                table: "jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_jobs_retry_of_job_id",
                table: "jobs",
                column: "retry_of_job_id");

            migrationBuilder.AddForeignKey(
                name: "fk_jobs_jobs_retry_of_job_id",
                table: "jobs",
                column: "retry_of_job_id",
                principalTable: "jobs",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_jobs_jobs_retry_of_job_id",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "ix_jobs_retry_of_job_id",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "retry_of_job_id",
                table: "jobs");
        }
    }
}
