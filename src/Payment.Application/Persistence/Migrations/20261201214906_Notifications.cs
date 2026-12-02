using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201214906_Notifications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Notifications",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                Kinds = table.Column<int>(type: "int", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                PublishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Notifications", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Notifications_Pending",
            table: "Notifications",
            column: "Id",
            filter: "[PublishedAt] IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Notifications_PublishedAt",
            table: "Notifications",
            column: "PublishedAt",
            filter: "[PublishedAt] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Notifications");
    }
}
