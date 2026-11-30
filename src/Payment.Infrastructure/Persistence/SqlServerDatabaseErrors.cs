using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;

namespace Payment.Infrastructure.Persistence;

internal sealed class SqlServerDatabaseErrors : IDatabaseErrors
{
    public bool IsUniqueKeyViolation(DbUpdateException exception) =>
        exception?.InnerException is SqlException { Number: 2601 or 2627 };
}
