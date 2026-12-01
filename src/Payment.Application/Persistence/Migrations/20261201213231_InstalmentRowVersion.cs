using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201213231_InstalmentRowVersion : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<byte[]>(
            name: "Version",
            table: "ScheduledInstalments",
            type: "rowversion",
            rowVersion: true,
            nullable: false,
            defaultValue: new byte[0]);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Version",
            table: "ScheduledInstalments");
    }
}
