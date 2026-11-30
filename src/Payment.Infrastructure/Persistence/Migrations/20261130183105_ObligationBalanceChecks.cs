using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261130183105_ObligationBalanceChecks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddCheckConstraint(
            name: "CK_Obligations_Outstanding_NonNegative",
            table: "Obligations",
            sql: "[OutstandingAmount] >= 0");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Obligations_Reserved_WithinOutstanding",
            table: "Obligations",
            sql: "[ReservedAmount] >= 0 AND [ReservedAmount] <= [OutstandingAmount]");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_Obligations_Outstanding_NonNegative",
            table: "Obligations");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Obligations_Reserved_WithinOutstanding",
            table: "Obligations");
    }
}
