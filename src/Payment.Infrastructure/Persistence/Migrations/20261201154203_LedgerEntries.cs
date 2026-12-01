using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201154203_LedgerEntries : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "LedgerEntries",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                ObligationId = table.Column<int>(type: "int", nullable: false),
                PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Type = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                Amount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                Currency = table.Column<string>(type: "char(3)", unicode: false, fixedLength: true, maxLength: 3, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_LedgerEntries", x => x.Id);
                table.CheckConstraint("CK_LedgerEntries_Amount_Positive", "[Amount] > 0");
                table.ForeignKey(
                    name: "FK_LedgerEntries_Obligations_ObligationId",
                    column: x => x.ObligationId,
                    principalTable: "Obligations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_LedgerEntries_Payments_PaymentId",
                    column: x => x.PaymentId,
                    principalTable: "Payments",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_LedgerEntries_ObligationId",
            table: "LedgerEntries",
            column: "ObligationId");

        migrationBuilder.CreateIndex(
            name: "UX_LedgerEntries_Payment_Type",
            table: "LedgerEntries",
            columns: new[] { "PaymentId", "Type" },
            unique: true);

        // ADR 0008: entries are immutable. Not even a manual UPDATE/DELETE gets through; a correction is a new,
        // compensating entry. (Dropping the table in Down still works: triggers do not fire on DROP.)
        migrationBuilder.Sql(
            """
            CREATE TRIGGER dbo.TR_LedgerEntries_Immutable ON dbo.LedgerEntries
            INSTEAD OF UPDATE, DELETE
            AS
            BEGIN
                SET NOCOUNT ON;
                THROW 51000, 'Ledger entries are immutable: record a compensating entry instead.', 1;
            END
            """
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "LedgerEntries");
    }
}
