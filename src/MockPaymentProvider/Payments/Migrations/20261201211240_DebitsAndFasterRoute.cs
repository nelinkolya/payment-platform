using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MockPaymentProvider.Payments.Migrations;

/// <inheritdoc />
public partial class _20261201211240_DebitsAndFasterRoute : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "Faster",
            table: "Payments",
            type: "bit",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<Guid>(
            name: "MandateId",
            table: "Payments",
            type: "uniqueidentifier",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Faster",
            table: "Payments");

        migrationBuilder.DropColumn(
            name: "MandateId",
            table: "Payments");
    }
}
