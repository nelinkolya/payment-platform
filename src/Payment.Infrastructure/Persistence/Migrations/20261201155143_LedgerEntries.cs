using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201155143_LedgerEntries : Migration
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
                    name: "FK_LedgerEntries_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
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
            name: "IX_LedgerEntries_PartnerId",
            table: "LedgerEntries",
            column: "PartnerId");

        migrationBuilder.CreateIndex(
            name: "UX_LedgerEntries_Payment_Type",
            table: "LedgerEntries",
            columns: new[] { "PaymentId", "Type" },
            unique: true);

        // Payments that succeeded before the ledger existed: one settlement each, at the time the payment
        // became final, so Outstanding = Principal - sum(PaymentSettled) holds for existing data too.
        migrationBuilder.Sql(
            """
            INSERT INTO dbo.LedgerEntries (PartnerId, ObligationId, PaymentId, Type, Amount, Currency, CreatedAt)
            SELECT PartnerId, ObligationId, Id, N'PaymentSettled', Amount, Currency, UpdatedAt
            FROM dbo.Payments
            WHERE Status = N'Succeeded';
            """
        );

        // ADR 0008: UPDATE and DELETE of an entry are refused by the database itself; a correction is a new,
        // compensating entry. TRUNCATE, DISABLE TRIGGER and DDL bypass a trigger: those are kept from the
        // application by permissions, not by this. (Down drops the table, and the trigger with it.)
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
