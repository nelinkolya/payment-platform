using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201164344_Refunds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "RefundId",
            table: "OutboxMessages",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TraceParent",
            table: "OutboxMessages",
            type: "varchar(100)",
            unicode: false,
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "RefundId",
            table: "LedgerEntries",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Refunds",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                ObligationId = table.Column<int>(type: "int", nullable: false),
                PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CreatedByOperatorId = table.Column<int>(type: "int", nullable: false),
                Amount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                Currency = table.Column<string>(type: "char(3)", unicode: false, fixedLength: true, maxLength: 3, nullable: false),
                Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                ProviderRefundId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                FailureReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Refunds", x => x.Id);
                table.ForeignKey(
                    name: "FK_Refunds_Obligations_ObligationId",
                    column: x => x.ObligationId,
                    principalTable: "Obligations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Refunds_Operators_CreatedByOperatorId",
                    column: x => x.CreatedByOperatorId,
                    principalTable: "Operators",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Refunds_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Refunds_Payments_PaymentId",
                    column: x => x.PaymentId,
                    principalTable: "Payments",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "RefundReconciliationChecks",
            columns: table => new
            {
                RefundId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Checks = table.Column<int>(type: "int", nullable: false),
                LastCheckedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                NextCheckAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                LastOutcome = table.Column<string>(type: "varchar(30)", unicode: false, maxLength: 30, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RefundReconciliationChecks", x => x.RefundId);
                table.ForeignKey(
                    name: "FK_RefundReconciliationChecks_Refunds_RefundId",
                    column: x => x.RefundId,
                    principalTable: "Refunds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_OutboxMessages_RefundId",
            table: "OutboxMessages",
            column: "RefundId",
            filter: "[RefundId] IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Obligations_Outstanding_WithinPrincipal",
            table: "Obligations",
            sql: "[OutstandingAmount] <= [PrincipalAmount]");

        migrationBuilder.CreateIndex(
            name: "IX_LedgerEntries_RefundId",
            table: "LedgerEntries",
            column: "RefundId");

        migrationBuilder.CreateIndex(
            name: "IX_RefundReconciliationChecks_NextCheckAt",
            table: "RefundReconciliationChecks",
            column: "NextCheckAt");

        migrationBuilder.CreateIndex(
            name: "IX_Refunds_CreatedByOperatorId",
            table: "Refunds",
            column: "CreatedByOperatorId");

        migrationBuilder.CreateIndex(
            name: "IX_Refunds_ObligationId",
            table: "Refunds",
            column: "ObligationId");

        migrationBuilder.CreateIndex(
            name: "IX_Refunds_PartnerId",
            table: "Refunds",
            column: "PartnerId");

        migrationBuilder.CreateIndex(
            name: "IX_Refunds_PaymentId_CreatedAt",
            table: "Refunds",
            columns: new[] { "PaymentId", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Refunds_Status_UpdatedAt",
            table: "Refunds",
            columns: new[] { "Status", "UpdatedAt" });

        migrationBuilder.CreateIndex(
            name: "UX_Refunds_Payment_Active",
            table: "Refunds",
            column: "PaymentId",
            unique: true,
            filter: "[Status] <> N'Failed'");

        migrationBuilder.AddForeignKey(
            name: "FK_LedgerEntries_Refunds_RefundId",
            table: "LedgerEntries",
            column: "RefundId",
            principalTable: "Refunds",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_OutboxMessages_Refunds_RefundId",
            table: "OutboxMessages",
            column: "RefundId",
            principalTable: "Refunds",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_LedgerEntries_Refunds_RefundId",
            table: "LedgerEntries");

        migrationBuilder.DropForeignKey(
            name: "FK_OutboxMessages_Refunds_RefundId",
            table: "OutboxMessages");

        migrationBuilder.DropTable(
            name: "RefundReconciliationChecks");

        migrationBuilder.DropTable(
            name: "Refunds");

        migrationBuilder.DropIndex(
            name: "IX_OutboxMessages_RefundId",
            table: "OutboxMessages");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Obligations_Outstanding_WithinPrincipal",
            table: "Obligations");

        migrationBuilder.DropIndex(
            name: "IX_LedgerEntries_RefundId",
            table: "LedgerEntries");

        migrationBuilder.DropColumn(
            name: "RefundId",
            table: "OutboxMessages");

        migrationBuilder.DropColumn(
            name: "TraceParent",
            table: "OutboxMessages");

        migrationBuilder.DropColumn(
            name: "RefundId",
            table: "LedgerEntries");
    }
}
