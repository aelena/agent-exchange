using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentExchange.UnitTests;

public sealed class ServerErrorsTests
{
    private static PostgresException Pg(string sqlState, string message = "boom", string? table = null, string? column = null,
        string? constraint = null, string? detail = null) =>
        new(messageText: message, severity: "ERROR", invariantSeverity: "ERROR", sqlState: sqlState, detail: detail,
            tableName: table, columnName: column, constraintName: constraint);

    private static DbUpdateException Saving(Exception inner) => new("An error occurred while saving the entity changes.", inner);

    [Fact]
    public void Unique_violation_names_the_constraint_table_and_detail()
    {
        var m = ServerErrors.Map(Saving(Pg(PostgresErrorCodes.UniqueViolation, table: "work_items", constraint: "ix_work_items_key",
            detail: "Key (workspace_id, key)=(1, ENG-1) already exists.")));

        Assert.Equal(StatusCodes.Status409Conflict, m.Status);
        Assert.Equal(ErrorCodes.DatabaseConflict, m.Code);
        Assert.Contains("ix_work_items_key", m.Detail, StringComparison.Ordinal);
        Assert.Contains("work_items", m.Detail, StringComparison.Ordinal);
        Assert.Contains("ENG-1", m.Detail, StringComparison.Ordinal);
        Assert.False(m.Retryable);
    }

    [Fact]
    public void Missing_value_and_too_long_value_are_validation_errors_naming_the_column()
    {
        var notNull = ServerErrors.Map(Saving(Pg(PostgresErrorCodes.NotNullViolation, table: "messages", column: "subject")));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, notNull.Status);
        Assert.Equal(ErrorCodes.ValidationFailed, notNull.Code);
        Assert.Contains("subject", notNull.Detail, StringComparison.Ordinal);

        var tooLong = ServerErrors.Map(Saving(Pg(PostgresErrorCodes.StringDataRightTruncation, "value too long for type character varying(200)")));
        Assert.Equal(ErrorCodes.ValidationFailed, tooLong.Code);
        Assert.Contains("varying(200)", tooLong.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    [InlineData(PostgresErrorCodes.SerializationFailure)]
    public void Deadlocks_and_serialization_failures_are_busy_and_retryable(string sqlState)
    {
        var m = ServerErrors.Map(Saving(Pg(sqlState)));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, m.Status);
        Assert.Equal(ErrorCodes.DatabaseBusy, m.Code);
        Assert.True(m.Retryable);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.InvalidCatalogName)]   // database does not exist
    [InlineData(PostgresErrorCodes.InvalidPassword)]
    [InlineData(PostgresErrorCodes.AdminShutdown)]
    [InlineData(PostgresErrorCodes.TooManyConnections)]
    public void Unusable_database_is_unavailable_and_says_what_to_check(string sqlState)
    {
        var m = ServerErrors.Map(Pg(sqlState));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, m.Status);
        Assert.Equal(ErrorCodes.DatabaseUnavailable, m.Code);
        Assert.Contains("connection string", m.Detail, StringComparison.Ordinal);
        Assert.True(m.Retryable);
    }

    [Fact]
    public void Schema_mismatch_says_to_apply_the_migrations()
    {
        var m = ServerErrors.Map(Pg(PostgresErrorCodes.UndefinedColumn, "column \"usage\" does not exist"));
        Assert.Equal(ErrorCodes.DatabaseError, m.Code);
        Assert.Contains("migrations", m.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_npgsql_cannot_write_is_a_database_error_with_the_root_cause()
    {
        // The real case from the Jira sync: a non-UTC DateTimeOffset never reaches PostgreSQL.
        var m = ServerErrors.Map(Saving(new ArgumentException("Cannot write DateTimeOffset with Offset=01:00:00 to PostgreSQL type 'timestamp with time zone', only offset 0 (UTC) is supported.")));
        Assert.Equal(StatusCodes.Status500InternalServerError, m.Status);
        Assert.Equal(ErrorCodes.DatabaseError, m.Code);
        Assert.Contains("Offset=01:00:00", m.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Anything_else_is_an_internal_error_naming_the_exception()
    {
        var m = ServerErrors.Map(new InvalidOperationException("Sequence contains no elements"));
        Assert.Equal(StatusCodes.Status500InternalServerError, m.Status);
        Assert.Equal(ErrorCodes.InternalError, m.Code);
        Assert.Contains("InvalidOperationException: Sequence contains no elements", m.Detail, StringComparison.Ordinal);
        Assert.Contains("correlation id", m.Detail, StringComparison.Ordinal);
    }
}
