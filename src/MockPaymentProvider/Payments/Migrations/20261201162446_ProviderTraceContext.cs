using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MockPaymentProvider.Payments.Migrations;

/// <inheritdoc />
public partial class _20261201162446_ProviderTraceContext : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "TraceParent",
            table: "Refunds",
            type: "varchar(100)",
            unicode: false,
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TraceParent",
            table: "Payments",
            type: "varchar(100)",
            unicode: false,
            maxLength: 100,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "TraceParent",
            table: "Refunds");

        migrationBuilder.DropColumn(
            name: "TraceParent",
            table: "Payments");
    }
}
