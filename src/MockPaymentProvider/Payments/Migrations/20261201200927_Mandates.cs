using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MockPaymentProvider.Payments.Migrations;

/// <inheritdoc />
public partial class _20261201200927_Mandates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Mandates",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                MerchantReference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                AccountLast4 = table.Column<string>(type: "char(4)", unicode: false, fixedLength: true, maxLength: 4, nullable: false),
                IdempotencyKey = table.Column<string>(type: "varchar(100)", unicode: false, maxLength: 100, nullable: true),
                Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                RevokedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Mandates", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Mandates_IdempotencyKey",
            table: "Mandates",
            column: "IdempotencyKey",
            unique: true,
            filter: "[IdempotencyKey] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Mandates_MerchantReference",
            table: "Mandates",
            column: "MerchantReference");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Mandates");
    }
}
