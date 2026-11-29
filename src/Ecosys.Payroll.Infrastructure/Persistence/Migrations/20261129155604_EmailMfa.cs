using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecosys.Payroll.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EmailMfa : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "mfa_code_expires_at",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "mfa_code_hash",
                table: "users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "mfa_code_sent_at",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "mfa_method",
                table: "users",
                type: "text",
                nullable: false,
                defaultValue: "Authenticator"); // every existing enrolment is an authenticator app
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "mfa_code_expires_at",
                table: "users");

            migrationBuilder.DropColumn(
                name: "mfa_code_hash",
                table: "users");

            migrationBuilder.DropColumn(
                name: "mfa_code_sent_at",
                table: "users");

            migrationBuilder.DropColumn(
                name: "mfa_method",
                table: "users");
        }
    }
}
