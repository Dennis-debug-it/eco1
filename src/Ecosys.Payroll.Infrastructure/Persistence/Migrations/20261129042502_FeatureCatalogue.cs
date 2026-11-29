using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecosys.Payroll.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FeatureCatalogue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "limits_override_reason",
                table: "subscriptions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_employees_override",
                table: "subscriptions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_legal_entities_override",
                table: "subscriptions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_users_override",
                table: "subscriptions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_users",
                table: "plans",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "tenant_feature_overrides",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    feature = table.Column<string>(type: "text", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    expires_on = table.Column<DateOnly>(type: "date", nullable: true),
                    set_by_name = table.Column<string>(type: "text", nullable: true),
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
                    table.PrimaryKey("pk_tenant_feature_overrides", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_tenant_feature_overrides_tenant_id",
                table: "tenant_feature_overrides",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_tenant_feature_overrides_tenant_id_feature",
                table: "tenant_feature_overrides",
                columns: new[] { "tenant_id", "feature" },
                unique: true);

            // The single "HR suite" switch becomes one feature per module, so a plan keeps exactly what it had.
            migrationBuilder.Sql("""
                UPDATE plans
                SET features = (SELECT COALESCE(jsonb_agg(DISTINCT f), '[]'::jsonb)
                                FROM (SELECT jsonb_array_elements_text(features) AS f
                                      UNION ALL SELECT unnest(ARRAY['recruitment', 'performance', 'learning', 'cases', 'people_records'])) x
                                WHERE f <> 'hr_suite')
                WHERE features ? 'hr_suite';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE plans
                SET features = (SELECT COALESCE(jsonb_agg(f), '[]'::jsonb) FROM jsonb_array_elements_text(features) f
                                WHERE f NOT IN ('recruitment', 'performance', 'learning', 'cases', 'people_records')) || '["hr_suite"]'::jsonb
                WHERE features ?| ARRAY['recruitment', 'performance', 'learning', 'cases', 'people_records'];
                """);
            migrationBuilder.DropTable(
                name: "tenant_feature_overrides");

            migrationBuilder.DropColumn(
                name: "limits_override_reason",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "max_employees_override",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "max_legal_entities_override",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "max_users_override",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "max_users",
                table: "plans");
        }
    }
}
