using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecosys.Payroll.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AppendOnlyAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "audit_checkpoints",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    row_count = table.Column<int>(type: "integer", nullable: false),
                    hash = table.Column<string>(type: "text", nullable: false),
                    previous_hash = table.Column<string>(type: "text", nullable: true),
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
                    table.PrimaryKey("pk_audit_checkpoints", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_audit_checkpoints_tenant_id",
                table: "audit_checkpoints",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_audit_checkpoints_tenant_id_day",
                table: "audit_checkpoints",
                columns: new[] { "tenant_id", "day" },
                unique: true);

            // The audit trail is append-only in the database itself: the application role can add rows, never change or
            // remove them, whatever the code does. Sealed days (audit_checkpoints) are protected the same way.
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION refuse_audit_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'The audit trail is append-only: % on % is not allowed.', TG_OP, TG_TABLE_NAME
                        USING ERRCODE = 'insufficient_privilege';
                END $$;
                CREATE TRIGGER payroll_audit_logs_append_only BEFORE UPDATE OR DELETE ON payroll_audit_logs FOR EACH ROW EXECUTE FUNCTION refuse_audit_change();
                CREATE TRIGGER payroll_audit_logs_no_truncate BEFORE TRUNCATE ON payroll_audit_logs FOR EACH STATEMENT EXECUTE FUNCTION refuse_audit_change();
                CREATE TRIGGER audit_checkpoints_append_only BEFORE UPDATE OR DELETE ON audit_checkpoints FOR EACH ROW EXECUTE FUNCTION refuse_audit_change();
                CREATE TRIGGER audit_checkpoints_no_truncate BEFORE TRUNCATE ON audit_checkpoints FOR EACH STATEMENT EXECUTE FUNCTION refuse_audit_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS payroll_audit_logs_append_only ON payroll_audit_logs;
                DROP TRIGGER IF EXISTS payroll_audit_logs_no_truncate ON payroll_audit_logs;
                DROP TRIGGER IF EXISTS audit_checkpoints_append_only ON audit_checkpoints;
                DROP TRIGGER IF EXISTS audit_checkpoints_no_truncate ON audit_checkpoints;
                DROP FUNCTION IF EXISTS refuse_audit_change();
                """);

            migrationBuilder.DropTable(
                name: "audit_checkpoints");
        }
    }
}
