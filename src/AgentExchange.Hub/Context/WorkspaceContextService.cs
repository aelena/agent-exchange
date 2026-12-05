using System.Collections.Concurrent;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Context;

/// <summary>
/// Hub-side context sources (ADR-0005): syncs Jira issues into work items, snapshots the scratchpad page into
/// <c>workspace_sources</c>, and serves both to agents with their freshness. Every failure is recorded on the
/// source (status <c>stale</c> with the last good content, or <c>error</c> when there never was any) and never
/// propagates to messaging or claims. Runs are serialised per workspace.
/// </summary>
public sealed class WorkspaceContextService(
    IDbContextFactory<HubDbContext> dbFactory,
    IOptionsMonitor<WorkspaceContextOptions> options,
    IConfiguration configuration,
    IHttpClientFactory httpFactory,
    ContextPaths paths,
    AtlassianRetryPolicy retry,
    EventSignal eventSignal,
    TimeProvider clock,
    HubActivity activity,
    ILogger<WorkspaceContextService> logger)
{
    public const string NotFetchedYet = "Not fetched yet; the first refresh is pending.";
    private const int MaxErrorLength = 500;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public WorkspaceContextOptions Current => options.CurrentValue;

    // -----------------------------------------------------------------------------------------------------------
    // Refresh
    // -----------------------------------------------------------------------------------------------------------

    /// <summary>Re-read the settings files, sync Jira, refresh the scratchpad and tell the workspace's Nodes.</summary>
    public async Task<ReloadResponse> ReloadAsync(string slug, CancellationToken ct)
    {
        (configuration as IConfigurationRoot)?.Reload();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ws = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Slug == slug, ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Workspace '{slug}' not found.");

        var gate = Gate(slug);
        await gate.WaitAsync(ct);
        try
        {
            var (jira, _) = await SyncJiraCoreAsync(ws, ct);
            var (pad, _) = await RefreshScratchpadCoreAsync(ws, ct);
            await AppendContextChangedAsync(ws.Id, ct);
            activity.ContextReloaded(slug);
            return new ReloadResponse(slug, [jira, pad]);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Sync Jira now (also used at start and periodically). Emits <c>workspace.context_changed</c> when items changed.</summary>
    public Task<SourceInfo?> SyncJiraAsync(string slug, CancellationToken ct) =>
        RunAsync(slug, SyncJiraCoreAsync, ct);

    /// <summary>Refresh the scratchpad now. Emits <c>workspace.context_changed</c> when the version changed.</summary>
    public Task<SourceInfo?> RefreshScratchpadAsync(string slug, CancellationToken ct) =>
        RunAsync(slug, RefreshScratchpadCoreAsync, ct);

    /// <summary>One pass of the periodic refresher: every configured workspace's sources that are due.</summary>
    public async Task RefreshDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var (slug, settings) in Current.Workspaces)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var ws = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Slug == slug, ct);
            if (ws is null)
            {
                continue; // not created yet; picked up once it is (workspace upserts wake the refresher)
            }

            var rows = await db.WorkspaceSources.AsNoTracking().Where(s => s.WorkspaceId == ws.Id).ToListAsync(ct);
            if (IsDue(rows.FirstOrDefault(r => r.Kind == SourceKinds.Jira), settings.Jira.Mode, settings.Jira.SyncMinutes, now))
            {
                await SyncJiraAsync(slug, ct);
            }

            if (IsDue(rows.FirstOrDefault(r => r.Kind == SourceKinds.Scratchpad), settings.Scratchpad.Mode, settings.Scratchpad.RefreshMinutes, now))
            {
                await RefreshScratchpadAsync(slug, ct);
            }
        }
    }

    /// <summary>Log configuration problems once at startup (they are also recorded on each source as <c>error</c>).</summary>
    public void LogConfigurationProblems()
    {
        foreach (var (slug, settings) in Current.Workspaces)
        {
            if (ContextValidation.Validate(settings.Jira, paths) is { } jiraError)
            {
                logger.LogWarning("Workspace {Workspace} Jira source misconfigured: {Error}", slug, jiraError);
            }

            if (ContextValidation.Validate(settings.Scratchpad, paths) is { } padError)
            {
                logger.LogWarning("Workspace {Workspace} scratchpad source misconfigured: {Error}", slug, padError);
            }
        }
    }

    private static bool IsDue(WorkspaceSource? row, string mode, int minutes, DateTimeOffset now)
    {
        if (SourceModes.Normalize(mode) == SourceModes.Off)
        {
            return row is not null && row.Status != SourceStatuses.Disabled;
        }

        return row?.LastAttemptAt is not { } last
            || row.Mode != SourceModes.Normalize(mode)
            || now - last >= TimeSpan.FromMinutes(Math.Max(1, minutes));
    }

    private async Task<SourceInfo?> RunAsync(string slug, Func<Workspace, CancellationToken, Task<(SourceInfo Info, bool Changed)>> body, CancellationToken ct)
    {
        Workspace? ws;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            ws = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Slug == slug, ct);
        }

        if (ws is null)
        {
            return null;
        }

        var gate = Gate(slug);
        await gate.WaitAsync(ct);
        try
        {
            var (info, changed) = await body(ws, ct);
            if (changed)
            {
                await AppendContextChangedAsync(ws.Id, ct);
            }

            return info;
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim Gate(string slug) => _locks.GetOrAdd(slug, _ => new SemaphoreSlim(1, 1));

    private async Task<(SourceInfo Info, bool Changed)> SyncJiraCoreAsync(Workspace ws, CancellationToken ct)
    {
        var settings = Current.For(ws.Slug).Jira;
        var mode = SourceModes.Normalize(settings.Mode);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await RowAsync(db, ws.Id, SourceKinds.Jira, mode, ct);
        var now = clock.GetUtcNow();
        row.Mode = mode;
        row.Title = ContextValidation.SourceTitle(settings);
        row.Url = ContextValidation.SafeBaseUrl(settings.BaseUrl);
        var changed = false;

        if (mode == SourceModes.Off)
        {
            row.Status = SourceStatuses.Disabled;
            row.Error = null;
        }
        else if (ContextValidation.Validate(settings, paths) is { } configError)
        {
            Fail(row, configError, now, configProblem: true);
        }
        else
        {
            row.LastAttemptAt = now;
            try
            {
                var issues = await CreateTracker(settings).SearchAsync(ct);
                try
                {
                    changed = await UpsertIssuesAsync(ws.Id, issues, now, ct);
                }
                catch (DbUpdateException)
                {
                    // A key was inserted concurrently (e.g. an admin seed); a second pass sees it and updates it.
                    changed = await UpsertIssuesAsync(ws.Id, issues, now, ct);
                }
                row.Status = SourceStatuses.Ok;
                row.Error = null;
                row.ItemCount = issues.Count;
                row.FetchedAt = now;
            }
            catch (SourceFetchException ex)
            {
                Fail(row, ex.Message, now);
            }
            catch (DbUpdateException ex)
            {
                // E.g. an admin created the same key concurrently; the next sync converges. The cause goes to the log
                // only: the status is shown to agents and may not carry database details.
                logger.LogWarning(ex, "Workspace {Workspace}: Jira work items could not be saved", ws.Slug);
                Fail(row, "Work items could not be saved (" + ex.GetType().Name + "); retrying on the next sync.", now);
            }
        }

        await db.SaveChangesAsync(ct);
        var info = ToInfo(row, settings);
        activity.SourceRefreshed(ws.Slug, info);
        return (info, changed);
    }

    private async Task<(SourceInfo Info, bool Changed)> RefreshScratchpadCoreAsync(Workspace ws, CancellationToken ct)
    {
        var settings = Current.For(ws.Slug).Scratchpad;
        var mode = SourceModes.Normalize(settings.Mode);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await RowAsync(db, ws.Id, SourceKinds.Scratchpad, mode, ct);
        var now = clock.GetUtcNow();
        row.Mode = mode;
        var changed = false;

        if (mode == SourceModes.Off)
        {
            row.Status = SourceStatuses.Disabled;
            row.Error = null;
        }
        else if (ContextValidation.Validate(settings, paths) is { } configError)
        {
            Fail(row, configError, now, configProblem: true);
        }
        else
        {
            row.LastAttemptAt = now;
            try
            {
                var page = await CreateScratchpad(settings).FetchAsync(ct);
                changed = row.Version != page.Version || row.Content != page.Markdown || row.Status != SourceStatuses.Ok;
                var plan = WorkPlanParser.Parse(page.Markdown);
                try
                {
                    changed |= await ApplyPlanAsync(ws.Id, plan, now, ct);
                }
                catch (DbUpdateException)
                {
                    // A key was inserted concurrently (Jira sync or an admin seed); a second pass sees it and updates it.
                    changed |= await ApplyPlanAsync(ws.Id, plan, now, ct);
                }

                row.ItemCount = plan.Found ? plan.Rows.Count : null;
                row.Problems = [.. plan.Problems];
                row.Title = Truncate(page.Title, 500);
                row.Url = page.Url is { Length: <= 1000 } url ? url : null;
                row.Version = Truncate(page.Version, 100);
                row.Content = page.Markdown;
                row.Truncated = page.Truncated;
                row.Status = SourceStatuses.Ok;
                row.Error = null;
                row.FetchedAt = now;
            }
            catch (SourceFetchException ex)
            {
                Fail(row, ex.Message, now);
            }
        }

        await db.SaveChangesAsync(ct);
        var info = ToInfo(row, settings);
        activity.SourceRefreshed(ws.Slug, info);
        return (info, changed);
    }

    /// <summary>Keep the last good snapshot: <c>stale</c> when there is one, <c>error</c> when there never was.</summary>
    private static void Fail(WorkspaceSource row, string error, DateTimeOffset now, bool configProblem = false)
    {
        row.LastAttemptAt = now;
        row.Error = Truncate(error, MaxErrorLength);
        row.Status = !configProblem && row.FetchedAt is not null ? SourceStatuses.Stale : SourceStatuses.Error;
    }

    private static async Task<WorkspaceSource> RowAsync(HubDbContext db, Guid workspaceId, string kind, string mode, CancellationToken ct)
    {
        var row = await db.WorkspaceSources.SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId && s.Kind == kind, ct);
        if (row is null)
        {
            row = new WorkspaceSource { Id = Guid.CreateVersion7(), WorkspaceId = workspaceId, Kind = kind, Mode = mode, Status = SourceStatuses.Stale };
            db.WorkspaceSources.Add(row);
        }

        return row;
    }

    /// <summary>
    /// Applies the scratchpad's work plan (ADR-0007): plan detail on existing items, new <c>scratchpad</c> items for keys
    /// nobody else defines, and clears the plan detail of items whose row disappeared. Never deletes. Returns whether
    /// anything changed.
    /// </summary>
    private async Task<bool> ApplyPlanAsync(Guid workspaceId, WorkPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var keys = plan.Rows.Select(r => r.Key).ToList();
        var items = await db.WorkItems
            .Where(w => w.WorkspaceId == workspaceId && (w.InScratchpadPlan || keys.Contains(w.Key)))
            .ToDictionaryAsync(w => w.Key, StringComparer.Ordinal, ct);
        var changed = false;
        foreach (var row in plan.Rows)
        {
            if (!items.TryGetValue(row.Key, out var item))
            {
                item = new WorkItem
                {
                    Id = Guid.CreateVersion7(), WorkspaceId = workspaceId, Key = row.Key, Title = row.Title ?? row.Key,
                    Source = WorkItemSources.Scratchpad, CreatedAt = now, UpdatedAt = now,
                };
                db.WorkItems.Add(item);
                changed = true;
            }

            var title = item.Source == WorkItemSources.Scratchpad && row.Title is { } t ? t : item.Title;
            if (item.InScratchpadPlan && item.Title == title && item.PadEpicKey == row.EpicKey && item.PadAgentId == row.AgentId
                && item.PadRank == row.Rank && item.PadDependsOn.SequenceEqual(row.DependsOn) && item.PadRoles.SequenceEqual(row.Roles)
                && item.PadSupervision == row.Supervision)
            {
                continue;
            }

            item.Title = title;
            item.InScratchpadPlan = true;
            item.PadEpicKey = row.EpicKey;
            item.PadAgentId = row.AgentId;
            item.PadRank = row.Rank;
            item.PadDependsOn = [.. row.DependsOn];
            item.PadRoles = [.. row.Roles];
            item.PadSupervision = row.Supervision;
            item.UpdatedAt = now;
            changed = true;
        }

        var listed = keys.ToHashSet(StringComparer.Ordinal);
        foreach (var gone in items.Values.Where(i => i.InScratchpadPlan && !listed.Contains(i.Key)))
        {
            gone.InScratchpadPlan = false;
            gone.PadEpicKey = null;
            gone.PadAgentId = null;
            gone.PadRank = null;
            gone.PadDependsOn = [];
            gone.PadRoles = [];
            gone.PadSupervision = null;
            gone.UpdatedAt = now;
            changed = true;
        }

        await db.SaveChangesAsync(ct);
        return changed;
    }

    /// <summary>Upsert by key; never deletes. Returns whether anything changed.</summary>
    private async Task<bool> UpsertIssuesAsync(Guid workspaceId, IReadOnlyList<TrackerIssue> issues, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var unique = issues.GroupBy(i => i.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var keys = unique.Select(i => i.Key).ToList();
        var existing = await db.WorkItems.Where(w => w.WorkspaceId == workspaceId && keys.Contains(w.Key)).ToDictionaryAsync(w => w.Key, StringComparer.Ordinal, ct);
        var changed = false;
        var rank = 0;
        foreach (var issue in unique)
        {
            rank++;
            if (!existing.TryGetValue(issue.Key, out var item))
            {
                item = new WorkItem { Id = Guid.CreateVersion7(), WorkspaceId = workspaceId, Key = issue.Key, Title = issue.Summary, CreatedAt = now };
                db.WorkItems.Add(item);
                changed = true;
            }
            else if (Same(item, issue, rank))
            {
                continue;
            }

            item.Title = issue.Summary;
            item.Description = issue.Description;
            item.AcceptanceCriteria = [.. issue.AcceptanceCriteria];
            item.ExternalRef = "jira:" + issue.Key;
            item.Source = WorkItemSources.Jira;
            item.ExternalStatus = issue.Status;
            item.ExternalPriority = issue.Priority;
            item.ExternalType = issue.IssueType;
            item.ExternalUrl = issue.Url is { Length: <= 1000 } url ? url : null;
            item.ExternalUpdatedAt = issue.Updated;
            item.StatusCategory = issue.StatusCategory;
            item.JiraEpicKey = issue.EpicKey;
            item.JiraDependsOn = [.. issue.BlockedBy ?? []];
            item.JiraRoles = [.. issue.Roles ?? []];
            item.JiraRank = rank;
            item.JiraSupervision = issue.Supervision;
            item.UpdatedAt = now;
            changed = true;
        }

        await db.SaveChangesAsync(ct);
        return changed;
    }

    private static bool Same(WorkItem item, TrackerIssue issue, int rank) =>
        item.Source == WorkItemSources.Jira
        && item.Title == issue.Summary
        && item.Description == issue.Description
        && item.AcceptanceCriteria.SequenceEqual(issue.AcceptanceCriteria)
        && item.ExternalStatus == issue.Status
        && item.ExternalPriority == issue.Priority
        && item.ExternalType == issue.IssueType
        && item.ExternalUrl == issue.Url
        && item.ExternalUpdatedAt == issue.Updated
        && item.StatusCategory == issue.StatusCategory
        && item.JiraEpicKey == issue.EpicKey
        && item.JiraDependsOn.SequenceEqual(issue.BlockedBy ?? [])
        && item.JiraRoles.SequenceEqual(issue.Roles ?? [])
        && item.JiraRank == rank
        && item.JiraSupervision == issue.Supervision;

    private async Task AppendContextChangedAsync(Guid workspaceId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var events = new EventStore(clock, eventSignal);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await EventStore.LockForAppendAsync(db, ct);
        await events.AppendAsync(db, workspaceId, EventTypes.WorkspaceContextChanged, ct: ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        events.NotifyCommitted();
    }

    // -----------------------------------------------------------------------------------------------------------
    // Adapters
    // -----------------------------------------------------------------------------------------------------------

    private IIssueTrackerAdapter CreateTracker(JiraSettings settings) =>
        SourceModes.Normalize(settings.Mode) == SourceModes.Fake
            ? new FakeJiraAdapter(paths.Resolve(settings.FixturePath!), settings,
                string.IsNullOrWhiteSpace(settings.CommentsPath) ? null : paths.Resolve(settings.CommentsPath))
            : new JiraCloudAdapter(Http(settings.Email!, settings.ApiTokenEnv!), settings);

    /// <summary>
    /// Why agents of this workspace cannot comment on Jira right now, or null when they can: the source is off or
    /// misconfigured, or <c>Jira:AgentComments</c> is false.
    /// </summary>
    public string? JiraCommentsRefusal(string slug)
    {
        var settings = Current.For(slug).Jira;
        if (SourceModes.Normalize(settings.Mode) == SourceModes.Off)
        {
            return $"Workspace '{slug}' has no Jira source, so there is nothing to comment on.";
        }

        if (!settings.AgentComments)
        {
            return $"Agents' Jira comments are switched off for workspace '{slug}' (Jira:AgentComments).";
        }

        return ContextValidation.Validate(settings, paths) is { } error ? "The Jira source is misconfigured: " + error : null;
    }

    /// <summary>Post an agent's comment on a Jira issue (no snapshot change, no lock: comments do not touch the plan).</summary>
    public Task<TrackerComment> AddJiraCommentAsync(string slug, string key, string author, string text, CancellationToken ct) =>
        CreateTracker(Current.For(slug).Jira).AddCommentAsync(key, author, text, ct);

    private IScratchpadSource CreateScratchpad(ScratchpadSettings settings) =>
        SourceModes.Normalize(settings.Mode) == SourceModes.Fake
            ? new FakeScratchpadSource(paths.Resolve(settings.FixturePath!), settings,
                string.IsNullOrWhiteSpace(settings.WorkingCopyPath) ? null : paths.Resolve(settings.WorkingCopyPath))
            : new ConfluenceCloudSource(Http(settings.Email!, settings.ApiTokenEnv!), settings);

    /// <summary>
    /// Apply an agent's edit to the scratchpad (ADR-0008 §6) and refresh the snapshot, serialised with the workspace's
    /// other refreshes. Returns the new page version.
    /// </summary>
    public async Task<string> WriteScratchpadAsync(string slug, ScratchpadEdit edit, string author, CancellationToken ct)
    {
        var settings = Current.For(slug).Scratchpad;
        if (SourceModes.Normalize(settings.Mode) == SourceModes.Off || !settings.AgentWrites)
        {
            throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly, $"Workspace '{slug}' has no scratchpad that agents may change.");
        }

        if (ContextValidation.Validate(settings, paths) is { } configError)
        {
            throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly, configError);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ws = await db.Workspaces.AsNoTracking().SingleAsync(w => w.Slug == slug, ct);
        var gate = Gate(slug);
        await gate.WaitAsync(ct);
        try
        {
            string version;
            try
            {
                version = await ((IScratchpadWriter)CreateScratchpad(settings)).ApplyAsync(edit, author, ct);
            }
            catch (SourceFetchException ex)
            {
                throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly, ex.Message, ex);
            }

            var (_, changed) = await RefreshScratchpadCoreAsync(ws, ct);
            if (changed)
            {
                await AppendContextChangedAsync(ws.Id, ct);
            }

            return version;
        }
        finally
        {
            gate.Release();
        }
    }

    private AtlassianHttp Http(string email, string tokenEnv) =>
        new(httpFactory.CreateClient(AtlassianHttp.ClientName), email.Trim(), tokenEnv.Trim(), retry);

    // -----------------------------------------------------------------------------------------------------------
    // Reads for agents
    // -----------------------------------------------------------------------------------------------------------

    public async Task<WorkspaceInfoDto> GetInfoAsync(HubDbContext db, Guid workspaceId, string slug, CancellationToken ct)
    {
        var settings = Current.For(slug);
        var rows = await db.WorkspaceSources.AsNoTracking().Where(s => s.WorkspaceId == workspaceId).ToListAsync(ct);
        var displayName = settings.DisplayName
            ?? await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.DisplayName).SingleAsync(ct);
        return new WorkspaceInfoDto(
            slug,
            displayName,
            Info(rows.FirstOrDefault(r => r.Kind == SourceKinds.Jira), settings.Jira),
            Info(rows.FirstOrDefault(r => r.Kind == SourceKinds.Scratchpad), settings.Scratchpad));
    }

    public async Task<SourceInfo> GetJiraInfoAsync(HubDbContext db, Guid workspaceId, string slug, CancellationToken ct)
    {
        var row = await db.WorkspaceSources.AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId && s.Kind == SourceKinds.Jira, ct);
        return Info(row, Current.For(slug).Jira);
    }

    /// <summary>The last good page with its freshness; <c>404 source_disabled</c> when the scratchpad is off.</summary>
    public async Task<ScratchpadDto> GetScratchpadAsync(HubDbContext db, Guid workspaceId, string slug, CancellationToken ct)
    {
        var settings = Current.For(slug).Scratchpad;
        if (SourceModes.Normalize(settings.Mode) == SourceModes.Off)
        {
            throw new ProblemException(StatusCodes.Status404NotFound, M3ErrorCodes.SourceDisabled,
                $"Workspace '{slug}' has no scratchpad configured.");
        }

        var row = await db.WorkspaceSources.AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId && s.Kind == SourceKinds.Scratchpad, ct);
        return new ScratchpadDto(Info(row, settings), row?.Content ?? string.Empty, row?.Truncated ?? false);
    }

    private static SourceInfo Info(WorkspaceSource? row, JiraSettings settings)
    {
        var mode = SourceModes.Normalize(settings.Mode);
        if (mode == SourceModes.Off)
        {
            return new SourceInfo(SourceKinds.Jira, mode, SourceStatuses.Disabled, null, null, null, null, null);
        }

        return row is null
            ? new SourceInfo(SourceKinds.Jira, mode, SourceStatuses.Stale, ContextValidation.SourceTitle(settings),
                ContextValidation.SafeBaseUrl(settings.BaseUrl), null, null, NotFetchedYet, [.. settings.Keys()])
            : ToInfo(row, settings);
    }

    private static SourceInfo Info(WorkspaceSource? row, ScratchpadSettings settings)
    {
        var mode = SourceModes.Normalize(settings.Mode);
        if (mode == SourceModes.Off)
        {
            return new SourceInfo(SourceKinds.Scratchpad, mode, SourceStatuses.Disabled, null, null, null, null, null);
        }

        return row is null
            ? new SourceInfo(SourceKinds.Scratchpad, mode, SourceStatuses.Stale, settings.Title, null, null, null, NotFetchedYet)
            : ToInfo(row, settings);
    }

    private static SourceInfo ToInfo(WorkspaceSource row, JiraSettings settings) =>
        new(SourceKinds.Jira, row.Mode, row.Status, row.Title, row.Url, null, row.FetchedAt,
            row.Status == SourceStatuses.Ok ? null : row.Error ?? (row.FetchedAt is null && row.Status != SourceStatuses.Disabled ? NotFetchedYet : null),
            [.. settings.Keys()], row.ItemCount);

    private static SourceInfo ToInfo(WorkspaceSource row, ScratchpadSettings settings) =>
        new(SourceKinds.Scratchpad, row.Mode, row.Status, row.Title ?? settings.Title, row.Url, row.Version, row.FetchedAt,
            row.Status == SourceStatuses.Ok ? null : row.Error ?? (row.FetchedAt is null && row.Status != SourceStatuses.Disabled ? NotFetchedYet : null),
            ItemCount: row.ItemCount, Problems: row.Problems.Length == 0 ? null : row.Problems);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>Wakes the periodic refresher early (e.g. right after a workspace is created).</summary>
public sealed class ContextRefreshSignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);

    public void Signal()
    {
        try
        {
            if (_semaphore.CurrentCount == 0)
            {
                _semaphore.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _semaphore.WaitAsync(timeout, ct);

    public void Dispose() => _semaphore.Dispose();
}

/// <summary>Refreshes every configured source at start, when a workspace appears, and every SyncMinutes/RefreshMinutes.</summary>
public sealed class ContextRefreshService(WorkspaceContextService context, ContextRefreshSignal signal, ILogger<ContextRefreshService> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        context.LogConfigurationProblems();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await context.RefreshDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Database down or similar: sources are optional, try again on the next tick.
                logger.LogWarning("Context source refresh failed: {Reason}", ex.Message);
            }

            try
            {
                await signal.WaitAsync(Tick, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
