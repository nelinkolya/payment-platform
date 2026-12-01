using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payment.Application.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201204336_ReadCommittedSnapshot : Migration
{
    /// <inheritdoc />
    /// <remarks>
    /// Spec §7 and ADR 0004: PaymentDb runs with READ COMMITTED SNAPSHOT. Until now only docker-compose's init
    /// script turned it on, so the test databases (Testcontainers) ran under locking READ COMMITTED: the
    /// isolation the code relies on (e.g. one statement reading a schedule and its outstanding amount from one
    /// snapshot) was never what the tests exercised. Outside a transaction: ALTER DATABASE cannot run inside one.
    /// </remarks>
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(
            "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;",
            suppressTransaction: true
        );

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(
            "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE;",
            suppressTransaction: true
        );
}
