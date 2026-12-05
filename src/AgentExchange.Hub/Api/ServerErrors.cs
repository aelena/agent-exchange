using System.Net.Sockets;
using System.Text;
using AgentExchange.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentExchange.Hub.Api;

/// <summary>
/// Turns unexpected exceptions into problem responses that say what failed and what to do, instead of a bare 500.
/// AgentExchange is an internal tool: operators and agents need the real cause (constraint, column, PostgreSQL
/// error) to fix things fast. Every answer carries the correlation id, which is also in the Hub log with the stack.
/// Connection strings and credentials never appear: Npgsql does not put them in its messages.
/// </summary>
public static class ServerErrors
{
    public sealed record Mapped(int Status, string Code, string Detail, bool Retryable);

    public static Mapped Map(Exception ex)
    {
        var pg = Find<PostgresException>(ex);
        if (pg is not null)
        {
            return FromPostgres(pg);
        }

        if (Find<DbUpdateConcurrencyException>(ex) is { } concurrency)
        {
            return new(StatusCodes.Status409Conflict, ErrorCodes.DatabaseConflict,
                "The row changed or disappeared while this request was saving it (concurrency check). Retry the request. " + Root(concurrency), true);
        }

        if (Find<NpgsqlException>(ex) is { } npgsql && (npgsql.IsTransient || Find<SocketException>(ex) is not null || Find<TimeoutException>(ex) is not null))
        {
            return new(StatusCodes.Status503ServiceUnavailable, ErrorCodes.DatabaseUnavailable,
                "The Hub cannot reach its PostgreSQL database: " + Root(npgsql)
                + ". Check that the database container is running (docker compose ps) and the connection string. Nothing was saved.", true);
        }

        if (Find<DbUpdateException>(ex) is { } update)
        {
            // Raised before PostgreSQL saw the statement, e.g. a value Npgsql cannot write.
            return new(StatusCodes.Status500InternalServerError, ErrorCodes.DatabaseError,
                "Saving to the database failed before PostgreSQL ran the statement: " + Root(update)
                + Entities(update) + ". This is a Hub bug: report it with the correlation id.", false);
        }

        if (Find<NpgsqlException>(ex) is { } other)
        {
            return new(StatusCodes.Status500InternalServerError, ErrorCodes.DatabaseError,
                "Database error: " + Root(other) + ". Report it with the correlation id.", false);
        }

        return new(StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
            $"Unexpected {Root(ex, withType: true)}. This is a Hub bug: report it with the correlation id.", false);
    }

    private static Mapped FromPostgres(PostgresException pg)
    {
        var where = Where(pg);
        switch (pg.SqlState)
        {
            case PostgresErrorCodes.UniqueViolation:
                return new(StatusCodes.Status409Conflict, ErrorCodes.DatabaseConflict,
                    $"That already exists: unique constraint {pg.ConstraintName}{where} was violated. {pg.Detail}".TrimEnd()
                    + " Use the existing record, or change the value that must be unique.", false);
            case PostgresErrorCodes.ForeignKeyViolation:
                return new(StatusCodes.Status409Conflict, ErrorCodes.DatabaseConflict,
                    $"A referenced record does not exist (or is still referenced): foreign key {pg.ConstraintName}{where}. {pg.Detail}".TrimEnd(), false);
            case PostgresErrorCodes.NotNullViolation:
                return new(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                    $"A required value is missing: column {pg.ColumnName}{where} cannot be empty.", false);
            case PostgresErrorCodes.StringDataRightTruncation:
                return new(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                    $"A value is too long for the database{where}: {pg.MessageText}. Shorten it.", false);
            case PostgresErrorCodes.CheckViolation:
                return new(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                    $"A value is not allowed: check constraint {pg.ConstraintName}{where}.", false);
            case PostgresErrorCodes.SerializationFailure:
            case PostgresErrorCodes.DeadlockDetected:
            case PostgresErrorCodes.LockNotAvailable:
            case PostgresErrorCodes.QueryCanceled:
                return new(StatusCodes.Status503ServiceUnavailable, ErrorCodes.DatabaseBusy,
                    $"The database was busy and cancelled the statement ({pg.SqlState}: {pg.MessageText}). Retry the request.", true);
            case PostgresErrorCodes.UndefinedTable:
            case PostgresErrorCodes.UndefinedColumn:
                return new(StatusCodes.Status500InternalServerError, ErrorCodes.DatabaseError,
                    $"The database schema does not match this Hub version ({pg.SqlState}: {pg.MessageText}). Apply the migrations: restart the Hub with Hub:ApplyMigrationsOnStartup=true.", false);
        }

        // Class 08 = connection exception, 3D000 = database missing, 28xxx = authentication, 53xxx = resources, 57P0x = shutdown.
        if (pg.SqlState.StartsWith("08", StringComparison.Ordinal) || pg.SqlState.StartsWith("28", StringComparison.Ordinal)
            || pg.SqlState.StartsWith("53", StringComparison.Ordinal) || pg.SqlState.StartsWith("57P", StringComparison.Ordinal)
            || pg.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            return new(StatusCodes.Status503ServiceUnavailable, ErrorCodes.DatabaseUnavailable,
                $"The Hub cannot use its PostgreSQL database ({pg.SqlState}: {pg.MessageText}). Check the database container, the database name and the credentials in the connection string. Nothing was saved.", true);
        }

        return new(StatusCodes.Status500InternalServerError, ErrorCodes.DatabaseError,
            $"PostgreSQL refused the statement ({pg.SqlState}: {pg.MessageText}{where}). {pg.Detail} Report it with the correlation id.".Replace(" .", ".").TrimEnd(), false);
    }

    private static string Where(PostgresException pg) =>
        pg.TableName is { Length: > 0 } table ? $" on table {table}" : string.Empty;

    private static string Entities(DbUpdateException ex)
    {
        var names = ex.Entries.Select(e => e.Metadata.ClrType.Name).Distinct().ToList();
        return names.Count == 0 ? string.Empty : $" (entities: {string.Join(", ", names)})";
    }

    /// <summary>The innermost message, which is where Npgsql and EF put the actual cause.</summary>
    private static string Root(Exception ex, bool withType = false)
    {
        var inner = ex;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        var text = new StringBuilder();
        if (withType)
        {
            text.Append(inner.GetType().Name).Append(": ");
        }

        text.Append(inner.Message.TrimEnd('.'));
        return text.ToString();
    }

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is T match)
            {
                return match;
            }

            if (e is AggregateException agg && agg.InnerExceptions.Select(Find<T>).FirstOrDefault(x => x is not null) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
