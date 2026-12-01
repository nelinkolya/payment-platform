using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Payment.Application.Persistence;

public static class SqlServerErrors
{
    /// <summary>A unique index or key rejected the write (SQL Server 2601 / 2627).</summary>
    public static bool IsUniqueKeyViolation(DbUpdateException exception) =>
        exception?.InnerException is SqlException { Number: 2601 or 2627 };
}
