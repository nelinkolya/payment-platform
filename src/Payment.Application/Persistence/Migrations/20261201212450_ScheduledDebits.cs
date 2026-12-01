using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201212450_ScheduledDebits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "PaymentId",
            table: "ScheduledInstalments",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Faster",
            table: "Payments",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<Guid>(
            name: "InstalmentId",
            table: "Payments",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "MandateId",
            table: "Payments",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "SentAt",
            table: "OutboxMessages",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.InsertData(
            table: "Operators",
            columns: new[] { "Id", "Code", "Name", "PartnerId" },
            values: new object[,]
            {
                { 4, "system", "Scheduled collection", 1 },
                { 5, "system", "Scheduled collection", 2 }
            });

        migrationBuilder.CreateIndex(
            name: "IX_Payments_MandateId",
            table: "Payments",
            column: "MandateId",
            filter: "[MandateId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "UX_Payments_Instalment_Live",
            table: "Payments",
            column: "InstalmentId",
            unique: true,
            filter: "[InstalmentId] IS NOT NULL AND [Status] <> 'Failed'");

        migrationBuilder.AddForeignKey(
            name: "FK_Payments_Mandates_MandateId",
            table: "Payments",
            column: "MandateId",
            principalTable: "Mandates",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_Payments_ScheduledInstalments_InstalmentId",
            table: "Payments",
            column: "InstalmentId",
            principalTable: "ScheduledInstalments",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Payments_Mandates_MandateId",
            table: "Payments");

        migrationBuilder.DropForeignKey(
            name: "FK_Payments_ScheduledInstalments_InstalmentId",
            table: "Payments");

        migrationBuilder.DropIndex(
            name: "IX_Payments_MandateId",
            table: "Payments");

        migrationBuilder.DropIndex(
            name: "UX_Payments_Instalment_Live",
            table: "Payments");

        migrationBuilder.DeleteData(
            table: "Operators",
            keyColumn: "Id",
            keyValue: 4);

        migrationBuilder.DeleteData(
            table: "Operators",
            keyColumn: "Id",
            keyValue: 5);

        migrationBuilder.DropColumn(
            name: "PaymentId",
            table: "ScheduledInstalments");

        migrationBuilder.DropColumn(
            name: "Faster",
            table: "Payments");

        migrationBuilder.DropColumn(
            name: "InstalmentId",
            table: "Payments");

        migrationBuilder.DropColumn(
            name: "MandateId",
            table: "Payments");

        migrationBuilder.DropColumn(
            name: "SentAt",
            table: "OutboxMessages");
    }
}
