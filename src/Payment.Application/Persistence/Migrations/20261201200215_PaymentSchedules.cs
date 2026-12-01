using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201200215_PaymentSchedules : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BankHolidays",
            columns: table => new
            {
                Date = table.Column<DateOnly>(type: "date", nullable: false),
                Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BankHolidays", x => x.Date);
            });

        migrationBuilder.CreateTable(
            name: "PaymentSchedules",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                PartnerId = table.Column<int>(type: "int", nullable: false),
                ObligationId = table.Column<int>(type: "int", nullable: false),
                CreatedByOperatorId = table.Column<int>(type: "int", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PaymentSchedules", x => x.Id);
                table.ForeignKey(
                    name: "FK_PaymentSchedules_Obligations_ObligationId",
                    column: x => x.ObligationId,
                    principalTable: "Obligations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentSchedules_Operators_CreatedByOperatorId",
                    column: x => x.CreatedByOperatorId,
                    principalTable: "Operators",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_PaymentSchedules_Partners_PartnerId",
                    column: x => x.PartnerId,
                    principalTable: "Partners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "ScheduledInstalments",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ScheduleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Sequence = table.Column<int>(type: "int", nullable: false),
                NominalDate = table.Column<DateOnly>(type: "date", nullable: false),
                DueDate = table.Column<DateOnly>(type: "date", nullable: false),
                Amount = table.Column<decimal>(type: "decimal(19,2)", precision: 19, scale: 2, nullable: false),
                Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                UpdatedByOperatorId = table.Column<int>(type: "int", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ScheduledInstalments", x => x.Id);
                table.CheckConstraint("CK_ScheduledInstalments_Amount_Positive", "[Amount] > 0");
                table.ForeignKey(
                    name: "FK_ScheduledInstalments_Operators_UpdatedByOperatorId",
                    column: x => x.UpdatedByOperatorId,
                    principalTable: "Operators",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_ScheduledInstalments_PaymentSchedules_ScheduleId",
                    column: x => x.ScheduleId,
                    principalTable: "PaymentSchedules",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.InsertData(
            table: "BankHolidays",
            columns: new[] { "Date", "Name" },
            values: new object[,]
            {
                { new DateOnly(2026, 1, 1), "New Year's Day" },
                { new DateOnly(2026, 1, 19), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2026, 2, 16), "Washington's Birthday" },
                { new DateOnly(2026, 5, 25), "Memorial Day" },
                { new DateOnly(2026, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2026, 7, 4), "Independence Day" },
                { new DateOnly(2026, 9, 7), "Labor Day" },
                { new DateOnly(2026, 10, 12), "Columbus Day" },
                { new DateOnly(2026, 11, 11), "Veterans Day" },
                { new DateOnly(2026, 11, 26), "Thanksgiving Day" },
                { new DateOnly(2026, 12, 25), "Christmas Day" },
                { new DateOnly(2027, 1, 1), "New Year's Day" },
                { new DateOnly(2027, 1, 18), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2027, 2, 15), "Washington's Birthday" },
                { new DateOnly(2027, 5, 31), "Memorial Day" },
                { new DateOnly(2027, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2027, 7, 5), "Independence Day" },
                { new DateOnly(2027, 9, 6), "Labor Day" },
                { new DateOnly(2027, 10, 11), "Columbus Day" },
                { new DateOnly(2027, 11, 11), "Veterans Day" },
                { new DateOnly(2027, 11, 25), "Thanksgiving Day" },
                { new DateOnly(2027, 12, 25), "Christmas Day" },
                { new DateOnly(2028, 1, 1), "New Year's Day" },
                { new DateOnly(2028, 1, 17), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2028, 2, 21), "Washington's Birthday" },
                { new DateOnly(2028, 5, 29), "Memorial Day" },
                { new DateOnly(2028, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2028, 7, 4), "Independence Day" },
                { new DateOnly(2028, 9, 4), "Labor Day" },
                { new DateOnly(2028, 10, 9), "Columbus Day" },
                { new DateOnly(2028, 11, 11), "Veterans Day" },
                { new DateOnly(2028, 11, 23), "Thanksgiving Day" },
                { new DateOnly(2028, 12, 25), "Christmas Day" },
                { new DateOnly(2029, 1, 1), "New Year's Day" },
                { new DateOnly(2029, 1, 15), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2029, 2, 19), "Washington's Birthday" },
                { new DateOnly(2029, 5, 28), "Memorial Day" },
                { new DateOnly(2029, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2029, 7, 4), "Independence Day" },
                { new DateOnly(2029, 9, 3), "Labor Day" },
                { new DateOnly(2029, 10, 8), "Columbus Day" },
                { new DateOnly(2029, 11, 12), "Veterans Day" },
                { new DateOnly(2029, 11, 22), "Thanksgiving Day" },
                { new DateOnly(2029, 12, 25), "Christmas Day" },
                { new DateOnly(2030, 1, 1), "New Year's Day" },
                { new DateOnly(2030, 1, 21), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2030, 2, 18), "Washington's Birthday" },
                { new DateOnly(2030, 5, 27), "Memorial Day" },
                { new DateOnly(2030, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2030, 7, 4), "Independence Day" },
                { new DateOnly(2030, 9, 2), "Labor Day" },
                { new DateOnly(2030, 10, 14), "Columbus Day" },
                { new DateOnly(2030, 11, 11), "Veterans Day" },
                { new DateOnly(2030, 11, 28), "Thanksgiving Day" },
                { new DateOnly(2030, 12, 25), "Christmas Day" },
                { new DateOnly(2031, 1, 1), "New Year's Day" },
                { new DateOnly(2031, 1, 20), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2031, 2, 17), "Washington's Birthday" },
                { new DateOnly(2031, 5, 26), "Memorial Day" },
                { new DateOnly(2031, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2031, 7, 4), "Independence Day" },
                { new DateOnly(2031, 9, 1), "Labor Day" },
                { new DateOnly(2031, 10, 13), "Columbus Day" },
                { new DateOnly(2031, 11, 11), "Veterans Day" },
                { new DateOnly(2031, 11, 27), "Thanksgiving Day" },
                { new DateOnly(2031, 12, 25), "Christmas Day" },
                { new DateOnly(2032, 1, 1), "New Year's Day" },
                { new DateOnly(2032, 1, 19), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2032, 2, 16), "Washington's Birthday" },
                { new DateOnly(2032, 5, 31), "Memorial Day" },
                { new DateOnly(2032, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2032, 7, 5), "Independence Day" },
                { new DateOnly(2032, 9, 6), "Labor Day" },
                { new DateOnly(2032, 10, 11), "Columbus Day" },
                { new DateOnly(2032, 11, 11), "Veterans Day" },
                { new DateOnly(2032, 11, 25), "Thanksgiving Day" },
                { new DateOnly(2032, 12, 25), "Christmas Day" },
                { new DateOnly(2033, 1, 1), "New Year's Day" },
                { new DateOnly(2033, 1, 17), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2033, 2, 21), "Washington's Birthday" },
                { new DateOnly(2033, 5, 30), "Memorial Day" },
                { new DateOnly(2033, 6, 20), "Juneteenth National Independence Day" },
                { new DateOnly(2033, 7, 4), "Independence Day" },
                { new DateOnly(2033, 9, 5), "Labor Day" },
                { new DateOnly(2033, 10, 10), "Columbus Day" },
                { new DateOnly(2033, 11, 11), "Veterans Day" },
                { new DateOnly(2033, 11, 24), "Thanksgiving Day" },
                { new DateOnly(2033, 12, 26), "Christmas Day" },
                { new DateOnly(2034, 1, 2), "New Year's Day" },
                { new DateOnly(2034, 1, 16), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2034, 2, 20), "Washington's Birthday" },
                { new DateOnly(2034, 5, 29), "Memorial Day" },
                { new DateOnly(2034, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2034, 7, 4), "Independence Day" },
                { new DateOnly(2034, 9, 4), "Labor Day" },
                { new DateOnly(2034, 10, 9), "Columbus Day" },
                { new DateOnly(2034, 11, 11), "Veterans Day" },
                { new DateOnly(2034, 11, 23), "Thanksgiving Day" },
                { new DateOnly(2034, 12, 25), "Christmas Day" },
                { new DateOnly(2035, 1, 1), "New Year's Day" },
                { new DateOnly(2035, 1, 15), "Birthday of Martin Luther King, Jr." },
                { new DateOnly(2035, 2, 19), "Washington's Birthday" },
                { new DateOnly(2035, 5, 28), "Memorial Day" },
                { new DateOnly(2035, 6, 19), "Juneteenth National Independence Day" },
                { new DateOnly(2035, 7, 4), "Independence Day" },
                { new DateOnly(2035, 9, 3), "Labor Day" },
                { new DateOnly(2035, 10, 8), "Columbus Day" },
                { new DateOnly(2035, 11, 12), "Veterans Day" },
                { new DateOnly(2035, 11, 22), "Thanksgiving Day" },
                { new DateOnly(2035, 12, 25), "Christmas Day" }
            });

        migrationBuilder.CreateIndex(
            name: "IX_PaymentSchedules_CreatedByOperatorId",
            table: "PaymentSchedules",
            column: "CreatedByOperatorId");

        migrationBuilder.CreateIndex(
            name: "IX_PaymentSchedules_ObligationId",
            table: "PaymentSchedules",
            column: "ObligationId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PaymentSchedules_PartnerId",
            table: "PaymentSchedules",
            column: "PartnerId");

        migrationBuilder.CreateIndex(
            name: "IX_ScheduledInstalments_ScheduleId_Sequence",
            table: "ScheduledInstalments",
            columns: new[] { "ScheduleId", "Sequence" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ScheduledInstalments_UpdatedByOperatorId",
            table: "ScheduledInstalments",
            column: "UpdatedByOperatorId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BankHolidays");

        migrationBuilder.DropTable(
            name: "ScheduledInstalments");

        migrationBuilder.DropTable(
            name: "PaymentSchedules");
    }
}
