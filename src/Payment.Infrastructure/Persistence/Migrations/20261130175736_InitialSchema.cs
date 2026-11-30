using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Payment.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261130175736_InitialSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Partners",
            columns: table => new
            {
                Id = table.Column<int>(type: "int", nullable: false),
                Code = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Partners", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Customers",
            columns: table => new
            {
                Id = table.Column<int>(type: "int", nullable: false)
                    .Annotation("SqlServer:Identity", "1000, 1"),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                FullName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                Email = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Customers", x => x.Id);
                table.ForeignKey(
                    name: "FK_Customers_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Operators",
            columns: table => new
            {
                Id = table.Column<int>(type: "int", nullable: false),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                Code = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Operators", x => x.Id);
                table.ForeignKey(
                    name: "FK_Operators_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Obligations",
            columns: table => new
            {
                Id = table.Column<int>(type: "int", nullable: false)
                    .Annotation("SqlServer:Identity", "1000, 1"),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                CustomerId = table.Column<int>(type: "int", nullable: false),
                Reference = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                PrincipalAmount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                OutstandingAmount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                ReservedAmount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Obligations", x => x.Id);
                table.ForeignKey(
                    name: "FK_Obligations_Customers_CustomerId",
                    column: x => x.CustomerId,
                    principalTable: "Customers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Obligations_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Payments",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                ObligationId = table.Column<int>(type: "int", nullable: false),
                CreatedByOperatorId = table.Column<int>(type: "int", nullable: false),
                Amount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                Currency = table.Column<string>(type: "char(3)", unicode: false, fixedLength: true, maxLength: 3, nullable: false),
                Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                ProviderPaymentId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                FailureReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Payments", x => x.Id);
                table.ForeignKey(
                    name: "FK_Payments_Obligations_ObligationId",
                    column: x => x.ObligationId,
                    principalTable: "Obligations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Payments_Operators_CreatedByOperatorId",
                    column: x => x.CreatedByOperatorId,
                    principalTable: "Operators",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Payments_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.InsertData(
            table: "Partners",
            columns: new[] { "Id", "Code", "Name" },
            values: new object[,]
            {
                { 1, "acme", "Acme Lending" },
                { 2, "globex", "Globex Finance" }
            });

        migrationBuilder.InsertData(
            table: "Customers",
            columns: new[] { "Id", "Email", "FullName", "PartnerId" },
            values: new object[,]
            {
                { 1, "john.carter@example.com", "John Carter", 1 },
                { 2, "maria.lopez@example.com", "Maria Lopez", 1 },
                { 3, "david.kim@example.com", "David Kim", 1 },
                { 4, "sarah.thompson@example.com", "Sarah Thompson", 2 }
            });

        migrationBuilder.InsertData(
            table: "Operators",
            columns: new[] { "Id", "Code", "Name", "PartnerId" },
            values: new object[,]
            {
                { 1, "alice", "Alice Walker", 1 },
                { 2, "bob", "Bob Martinez", 1 },
                { 3, "carol", "Carol Nguyen", 2 }
            });

        migrationBuilder.InsertData(
            table: "Obligations",
            columns: new[] { "Id", "CreatedAt", "CustomerId", "OutstandingAmount", "PartnerId", "PrincipalAmount", "Reference", "ReservedAmount", "Status" },
            values: new object[,]
            {
                { 1, new DateTimeOffset(new DateTime(2026, 11, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), 1, 1000.00m, 1, 1000.00m, "LN-1001", 0.00m, "Active" },
                { 2, new DateTimeOffset(new DateTime(2026, 11, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), 2, 2500.00m, 1, 2500.00m, "LN-1002", 0.00m, "Active" },
                { 3, new DateTimeOffset(new DateTime(2026, 11, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), 3, 750.50m, 1, 750.50m, "LN-1003", 0.00m, "Active" },
                { 4, new DateTimeOffset(new DateTime(2026, 11, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), 4, 1200.00m, 2, 1200.00m, "GX-2001", 0.00m, "Active" }
            });

        migrationBuilder.CreateIndex(
            name: "IX_Customers_PartnerId",
            table: "Customers",
            column: "PartnerId");

        migrationBuilder.CreateIndex(
            name: "IX_Obligations_CustomerId",
            table: "Obligations",
            column: "CustomerId");

        migrationBuilder.CreateIndex(
            name: "IX_Obligations_PartnerId_Reference",
            table: "Obligations",
            columns: new[] { "PartnerId", "Reference" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Operators_PartnerId_Code",
            table: "Operators",
            columns: new[] { "PartnerId", "Code" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Partners_Code",
            table: "Partners",
            column: "Code",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Payments_CreatedByOperatorId",
            table: "Payments",
            column: "CreatedByOperatorId");

        migrationBuilder.CreateIndex(
            name: "IX_Payments_ObligationId",
            table: "Payments",
            column: "ObligationId");

        migrationBuilder.CreateIndex(
            name: "IX_Payments_PartnerId_CreatedAt_Id",
            table: "Payments",
            columns: new[] { "PartnerId", "CreatedAt", "Id" },
            descending: new[] { false, true, true });

        migrationBuilder.CreateIndex(
            name: "IX_Payments_PartnerId_Status_CreatedAt",
            table: "Payments",
            columns: new[] { "PartnerId", "Status", "CreatedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Payments");

        migrationBuilder.DropTable(
            name: "Obligations");

        migrationBuilder.DropTable(
            name: "Operators");

        migrationBuilder.DropTable(
            name: "Customers");

        migrationBuilder.DropTable(
            name: "Partners");
    }
}
