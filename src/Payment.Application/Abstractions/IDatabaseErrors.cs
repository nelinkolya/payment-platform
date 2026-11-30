using Microsoft.EntityFrameworkCore;

namespace Payment.Application.Abstractions;

/// <summary>Classifies database errors without tying use cases to a database provider.</summary>
public interface IDatabaseErrors
{
    /// <summary>A unique index or key rejected the write (SQL Server 2601 / 2627).</summary>
    bool IsUniqueKeyViolation(DbUpdateException exception);
}
