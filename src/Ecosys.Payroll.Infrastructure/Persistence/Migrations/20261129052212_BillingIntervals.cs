using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecosys.Payroll.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BillingIntervals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_subscription_invoices_subscription_id_period_start",
                table: "subscription_invoices");

            migrationBuilder.AddColumn<string>(
                name: "interval",
                table: "subscriptions",
                type: "text",
                nullable: false,
                // Every existing subscription is billed monthly; "" would not read back as an interval.
                defaultValue: "Monthly");

            migrationBuilder.AddColumn<string>(
                name: "next_interval",
                table: "subscriptions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "term_end",
                table: "subscriptions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "term_start",
                table: "subscriptions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "subscription_invoices",
                type: "text",
                nullable: false,
                // Every existing invoice is a monthly period invoice.
                defaultValue: "Period");

            migrationBuilder.AddColumn<decimal>(
                name: "annual_discount_percent",
                table: "plans",
                type: "numeric(18,4)",
                precision: 5,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "quarterly_discount_percent",
                table: "plans",
                type: "numeric(18,4)",
                precision: 5,
                scale: 2,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_subscription_invoices_subscription_id_period_start_kind",
                table: "subscription_invoices",
                columns: new[] { "subscription_id", "period_start", "kind" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_subscription_invoices_subscription_id_period_start_kind",
                table: "subscription_invoices");

            migrationBuilder.DropColumn(
                name: "interval",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "next_interval",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "term_end",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "term_start",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "subscription_invoices");

            migrationBuilder.DropColumn(
                name: "annual_discount_percent",
                table: "plans");

            migrationBuilder.DropColumn(
                name: "quarterly_discount_percent",
                table: "plans");

            migrationBuilder.CreateIndex(
                name: "ix_subscription_invoices_subscription_id_period_start",
                table: "subscription_invoices",
                columns: new[] { "subscription_id", "period_start" },
                unique: true);
        }
    }
}
