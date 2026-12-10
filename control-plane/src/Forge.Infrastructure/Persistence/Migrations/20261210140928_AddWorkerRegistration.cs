using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Forge.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkerRegistration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A registration is a sign of life (F009): a worker that never sent a heartbeat was last seen when it registered.
            migrationBuilder.Sql("UPDATE workers SET last_heartbeat_at = registered_at WHERE last_heartbeat_at IS NULL;");

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "last_heartbeat_at",
                table: "workers",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_workers_job_types",
                table: "workers",
                sql: "cardinality(job_types) >= 1");

            migrationBuilder.AddCheckConstraint(
                name: "ck_workers_max_concurrency",
                table: "workers",
                sql: "max_concurrency >= 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_workers_job_types",
                table: "workers");

            migrationBuilder.DropCheckConstraint(
                name: "ck_workers_max_concurrency",
                table: "workers");

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "last_heartbeat_at",
                table: "workers",
                type: "timestamp with time zone",
                nullable: true,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone");
        }
    }
}
