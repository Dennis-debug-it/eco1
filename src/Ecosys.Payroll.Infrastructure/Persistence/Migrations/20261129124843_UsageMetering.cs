using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecosys.Payroll.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UsageMetering : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "api_call_counts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    calls = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_api_call_counts", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "tenant_usage_snapshots",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    employees = table.Column<int>(type: "integer", nullable: false),
                    staff_users = table.Column<int>(type: "integer", nullable: false),
                    self_service_users = table.Column<int>(type: "integer", nullable: false),
                    active_users30d = table.Column<int>(type: "integer", nullable: false),
                    payroll_runs_finalised = table.Column<int>(type: "integer", nullable: false),
                    storage_bytes = table.Column<long>(type: "bigint", nullable: false),
                    api_calls = table.Column<long>(type: "bigint", nullable: false),
                    emails_sent = table.Column<int>(type: "integer", nullable: false),
                    sms_sent = table.Column<int>(type: "integer", nullable: false),
                    whats_app_sent = table.Column<int>(type: "integer", nullable: false),
                    webhooks_delivered = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_usage_snapshots", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_api_call_counts_tenant_id",
                table: "api_call_counts",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_api_call_counts_tenant_id_day",
                table: "api_call_counts",
                columns: new[] { "tenant_id", "day" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_tenant_usage_snapshots_day",
                table: "tenant_usage_snapshots",
                column: "day");

            migrationBuilder.CreateIndex(
                name: "ix_tenant_usage_snapshots_tenant_id",
                table: "tenant_usage_snapshots",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_tenant_usage_snapshots_tenant_id_day",
                table: "tenant_usage_snapshots",
                columns: new[] { "tenant_id", "day" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "api_call_counts");

            migrationBuilder.DropTable(
                name: "tenant_usage_snapshots");
        }
    }
}
