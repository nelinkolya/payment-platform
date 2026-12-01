using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201181114_ListIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Refunds_PartnerId",
            table: "Refunds");

        migrationBuilder.DropIndex(
            name: "IX_Payments_PartnerId_Status_CreatedAt",
            table: "Payments");

        migrationBuilder.CreateIndex(
            name: "IX_Refunds_PartnerId_Status",
            table: "Refunds",
            columns: new[] { "PartnerId", "Status" })
            .Annotation("SqlServer:Include", new[] { "Amount" });

        migrationBuilder.CreateIndex(
            name: "IX_Payments_PartnerId_ProviderPaymentId",
            table: "Payments",
            columns: new[] { "PartnerId", "ProviderPaymentId" },
            filter: "[ProviderPaymentId] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Payments_PartnerId_Status_CreatedAt",
            table: "Payments",
            columns: new[] { "PartnerId", "Status", "CreatedAt" })
            .Annotation("SqlServer:Include", new[] { "Amount" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Refunds_PartnerId_Status",
            table: "Refunds");

        migrationBuilder.DropIndex(
            name: "IX_Payments_PartnerId_ProviderPaymentId",
            table: "Payments");

        migrationBuilder.DropIndex(
            name: "IX_Payments_PartnerId_Status_CreatedAt",
            table: "Payments");

        migrationBuilder.CreateIndex(
            name: "IX_Refunds_PartnerId",
            table: "Refunds",
            column: "PartnerId");

        migrationBuilder.CreateIndex(
            name: "IX_Payments_PartnerId_Status_CreatedAt",
            table: "Payments",
            columns: new[] { "PartnerId", "Status", "CreatedAt" });
    }
}
