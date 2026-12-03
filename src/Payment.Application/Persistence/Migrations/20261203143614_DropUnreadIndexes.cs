using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261203143614_DropUnreadIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Payments_CreatedByOperatorId",
            table: "Payments");

        migrationBuilder.DropIndex(
            name: "IX_LedgerEntries_PartnerId",
            table: "LedgerEntries");

        migrationBuilder.DropIndex(
            name: "IX_InboxMessages_PaymentId",
            table: "InboxMessages");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_Payments_CreatedByOperatorId",
            table: "Payments",
            column: "CreatedByOperatorId");

        migrationBuilder.CreateIndex(
            name: "IX_LedgerEntries_PartnerId",
            table: "LedgerEntries",
            column: "PartnerId");

        migrationBuilder.CreateIndex(
            name: "IX_InboxMessages_PaymentId",
            table: "InboxMessages",
            column: "PaymentId");
    }
}
