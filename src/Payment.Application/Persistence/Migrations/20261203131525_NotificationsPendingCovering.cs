using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261203131525_NotificationsPendingCovering : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Notifications_Pending",
            table: "Notifications");

        migrationBuilder.CreateIndex(
            name: "IX_Notifications_Pending",
            table: "Notifications",
            column: "Id",
            filter: "[PublishedAt] IS NULL")
            .Annotation("SqlServer:Include", new[] { "PartnerId", "Kinds", "PublishedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Notifications_Pending",
            table: "Notifications");

        migrationBuilder.CreateIndex(
            name: "IX_Notifications_Pending",
            table: "Notifications",
            column: "Id",
            filter: "[PublishedAt] IS NULL");
    }
}
