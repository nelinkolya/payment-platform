using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201152858_CleanupIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_OutboxMessages_Processed",
            table: "OutboxMessages",
            column: "ProcessedAt",
            filter: "[ProcessedAt] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_InboxMessages_ReceivedAt",
            table: "InboxMessages",
            column: "ReceivedAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_OutboxMessages_Processed",
            table: "OutboxMessages");

        migrationBuilder.DropIndex(
            name: "IX_InboxMessages_ReceivedAt",
            table: "InboxMessages");
    }
}
