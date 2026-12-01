using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201202747_Mandates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<Guid>(
            name: "PaymentId",
            table: "OutboxMessages",
            type: "uniqueidentifier",
            nullable: true,
            oldClrType: typeof(Guid),
            oldType: "uniqueidentifier");

        migrationBuilder.AddColumn<Guid>(
            name: "MandateId",
            table: "OutboxMessages",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Mandates",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                ObligationId = table.Column<int>(type: "int", nullable: false),
                AccountLast4 = table.Column<string>(type: "char(4)", unicode: false, fixedLength: true, maxLength: 4, nullable: false),
                Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                ProviderMandateId = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: true),
                FailureReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                CreatedByOperatorId = table.Column<int>(type: "int", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                RevokedByOperatorId = table.Column<int>(type: "int", nullable: true),
                RevokedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                ProviderRevokedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Mandates", x => x.Id);
                table.ForeignKey(
                    name: "FK_Mandates_Obligations_ObligationId",
                    column: x => x.ObligationId,
                    principalTable: "Obligations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Mandates_Operators_CreatedByOperatorId",
                    column: x => x.CreatedByOperatorId,
                    principalTable: "Operators",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Mandates_Operators_RevokedByOperatorId",
                    column: x => x.RevokedByOperatorId,
                    principalTable: "Operators",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Mandates_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_OutboxMessages_MandateId",
            table: "OutboxMessages",
            column: "MandateId",
            filter: "[MandateId] IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "CK_OutboxMessages_Subject",
            table: "OutboxMessages",
            sql: "([Type] IN ('submit-payment', 'submit-refund') AND [PaymentId] IS NOT NULL AND [MandateId] IS NULL) OR ([Type] IN ('register-mandate', 'revoke-mandate') AND [PaymentId] IS NULL AND [MandateId] IS NOT NULL AND [RefundId] IS NULL)");

        migrationBuilder.CreateIndex(
            name: "IX_Mandates_CreatedByOperatorId",
            table: "Mandates",
            column: "CreatedByOperatorId");

        migrationBuilder.CreateIndex(
            name: "IX_Mandates_ObligationId_CreatedAt",
            table: "Mandates",
            columns: new[] { "ObligationId", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_Mandates_PartnerId",
            table: "Mandates",
            column: "PartnerId");

        migrationBuilder.CreateIndex(
            name: "IX_Mandates_RevokedByOperatorId",
            table: "Mandates",
            column: "RevokedByOperatorId");

        migrationBuilder.CreateIndex(
            name: "UX_Mandates_Obligation_Live",
            table: "Mandates",
            column: "ObligationId",
            unique: true,
            filter: "[Status] IN ('Pending', 'Active')");

        migrationBuilder.AddForeignKey(
            name: "FK_OutboxMessages_Mandates_MandateId",
            table: "OutboxMessages",
            column: "MandateId",
            principalTable: "Mandates",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
            // PaymentId becomes NOT NULL again: mandate messages have none, so they cannot survive the rollback.
            migrationBuilder.Sql("DELETE FROM [OutboxMessages] WHERE [MandateId] IS NOT NULL;");

        migrationBuilder.DropForeignKey(
            name: "FK_OutboxMessages_Mandates_MandateId",
            table: "OutboxMessages");

        migrationBuilder.DropTable(
            name: "Mandates");

        migrationBuilder.DropIndex(
            name: "IX_OutboxMessages_MandateId",
            table: "OutboxMessages");

        migrationBuilder.DropCheckConstraint(
            name: "CK_OutboxMessages_Subject",
            table: "OutboxMessages");

        migrationBuilder.DropColumn(
            name: "MandateId",
            table: "OutboxMessages");

        migrationBuilder.AlterColumn<Guid>(
            name: "PaymentId",
            table: "OutboxMessages",
            type: "uniqueidentifier",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
            oldClrType: typeof(Guid),
            oldType: "uniqueidentifier",
            oldNullable: true);
    }
}
