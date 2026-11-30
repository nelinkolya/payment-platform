using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261130224853_ReconciliationChecks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ReconciliationChecks",
            columns: table => new
            {
                PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Checks = table.Column<int>(type: "int", nullable: false),
                LastCheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                NextCheckAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LastOutcome = table.Column<string>(type: "varchar(30)", unicode: false, maxLength: 30, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReconciliationChecks", x => x.PaymentId);
                table.ForeignKey(
                    name: "FK_ReconciliationChecks_Payments_PaymentId",
                    column: x => x.PaymentId,
                    principalTable: "Payments",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ReconciliationChecks_NextCheckAt",
            table: "ReconciliationChecks",
            column: "NextCheckAt");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ReconciliationChecks");
    }
}
