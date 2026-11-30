using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecosys.Payroll.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RecruitmentEmailsAndHiringManagers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "attachment_content",
                table: "notification_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "attachment_content_type",
                table: "notification_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "attachment_name",
                table: "notification_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "hiring_manager_employee_id",
                table: "job_requisitions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "candidate_email_templates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    body = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    legal_entity_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_candidate_email_templates", x => x.id);
                    table.ForeignKey(
                        name: "fk_candidate_email_templates_legal_entities_legal_entity_id",
                        column: x => x.legal_entity_id,
                        principalTable: "legal_entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_job_requisitions_hiring_manager_employee_id",
                table: "job_requisitions",
                column: "hiring_manager_employee_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_email_templates_legal_entity_id",
                table: "candidate_email_templates",
                column: "legal_entity_id");

            migrationBuilder.CreateIndex(
                name: "ix_candidate_email_templates_legal_entity_id_kind",
                table: "candidate_email_templates",
                columns: new[] { "legal_entity_id", "kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_candidate_email_templates_tenant_id",
                table: "candidate_email_templates",
                column: "tenant_id");
            // Interviews recorded before interview ids existed get one, so feedback and calendar invitations can refer to them.
            migrationBuilder.Sql("""
                UPDATE job_applications
                SET interviews = (
                    SELECT jsonb_agg(CASE WHEN e ? 'id' THEN e ELSE e || jsonb_build_object('id', gen_random_uuid()::text) END ORDER BY o)
                    FROM jsonb_array_elements(interviews) WITH ORDINALITY AS t(e, o))
                WHERE jsonb_typeof(interviews) = 'array'
                  AND EXISTS (SELECT 1 FROM jsonb_array_elements(interviews) AS x(e) WHERE NOT x.e ? 'id');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "candidate_email_templates");

            migrationBuilder.DropIndex(
                name: "ix_job_requisitions_hiring_manager_employee_id",
                table: "job_requisitions");

            migrationBuilder.DropColumn(
                name: "attachment_content",
                table: "notification_messages");

            migrationBuilder.DropColumn(
                name: "attachment_content_type",
                table: "notification_messages");

            migrationBuilder.DropColumn(
                name: "attachment_name",
                table: "notification_messages");

            migrationBuilder.DropColumn(
                name: "hiring_manager_employee_id",
                table: "job_requisitions");
        }
    }
}
