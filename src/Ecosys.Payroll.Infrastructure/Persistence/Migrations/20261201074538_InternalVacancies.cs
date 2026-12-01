using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecosys.Payroll.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InternalVacancies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "audience",
                table: "job_requisitions",
                type: "text",
                nullable: false,
                defaultValue: "Public"); // jobs posted before this keep going to the public careers page

            migrationBuilder.AddColumn<string>(
                name: "internal_legal_entity_ids",
                table: "job_requisitions",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<int>(
                name: "minimum_months_in_post",
                table: "job_requisitions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "public_from",
                table: "job_requisitions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "employee_id",
                table: "job_applications",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_job_applications_employee_id",
                table: "job_applications",
                column: "employee_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_job_applications_employee_id",
                table: "job_applications");

            migrationBuilder.DropColumn(
                name: "audience",
                table: "job_requisitions");

            migrationBuilder.DropColumn(
                name: "internal_legal_entity_ids",
                table: "job_requisitions");

            migrationBuilder.DropColumn(
                name: "minimum_months_in_post",
                table: "job_requisitions");

            migrationBuilder.DropColumn(
                name: "public_from",
                table: "job_requisitions");

            migrationBuilder.DropColumn(
                name: "employee_id",
                table: "job_applications");
        }
    }
}
