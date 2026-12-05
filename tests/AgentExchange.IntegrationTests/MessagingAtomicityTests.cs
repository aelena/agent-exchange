using System.Data.Common;
using AgentExchange.Contracts;
using AgentExchange.Hub.Infrastructure;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// AC-12: a failure after the message rows were written (on the audit insert) rolls back the whole command —
/// message, recipients, thread, events and idempotency record — and nothing is reported as success.
/// </summary>
public sealed class MessagingAtomicityTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private readonly FailAfterAuditInsert _fault = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureServices(IServiceCollection services) =>
        services.ConfigureDbContext<HubDbContext>(o => o.AddInterceptors(_fault));

    [Fact]
    public async Task Failure_after_the_message_insert_leaves_no_rows_and_no_success()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        long eventsBefore;
        await using (var db = Hub.CreateDbContext())
        {
            eventsBefore = await db.Events.CountAsync(Ct);
        }

        var request = new SendMessageRequest([AgentB], "Atomic", "body", WorkItemKey: "DEMO-142");
        _fault.Armed = true;
        HttpResponseMessage? response = null;
        try
        {
            response = await a.SendRawAsync(request, "atomic-1");
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message == FailAfterAuditInsert.Marker)
        {
            // The in-memory test server rethrows an unhandled server exception to the client; a real
            // Kestrel host answers 500. Either way, no success is reported.
        }
        finally
        {
            _fault.Armed = false;
        }

        Assert.True(_fault.Fired, "The injected failure did not trigger.");
        Assert.True(response is null || !response.IsSuccessStatusCode, $"Expected failure, got {(int?)response?.StatusCode}");

        await using (var db = Hub.CreateDbContext())
        {
            Assert.Equal(0, await db.Messages.CountAsync(Ct));
            Assert.Equal(0, await db.MessageRecipients.CountAsync(Ct));
            Assert.Equal(0, await db.Threads.CountAsync(Ct));
            Assert.Equal(0, await db.ThreadParticipants.CountAsync(Ct));
            Assert.Equal(0, await db.IdempotencyRecords.CountAsync(Ct));
            Assert.Equal(eventsBefore, await db.Events.CountAsync(Ct));
            Assert.Equal(0, await db.AuditEvents.CountAsync(e => e.Action == "message.send", Ct));
        }

        Assert.Empty((await b.InboxAsync()).Messages);

        // The key was not consumed: the retry is a fresh, successful send.
        var retry = await a.SendAsync(request, "atomic-1");
        Assert.False(retry.Replayed);
        Assert.Single((await b.InboxAsync()).Messages);
    }

    /// <summary>Throws right after a batch containing the audit insert has executed (rows written, not committed).</summary>
    private sealed class FailAfterAuditInsert : DbCommandInterceptor
    {
        public const string Marker = "injected failure after audit insert";

        public volatile bool Armed;

        public volatile bool Fired;

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Check(command);
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        private void Check(DbCommand command)
        {
            if (Armed
                && command.CommandText.Contains("INSERT INTO audit_events", StringComparison.Ordinal)
                && command.CommandText.Contains("INSERT INTO messages", StringComparison.Ordinal))
            {
                Fired = true;
                throw new InvalidOperationException(Marker);
            }
        }
    }
}
