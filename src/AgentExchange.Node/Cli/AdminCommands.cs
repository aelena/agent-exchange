using System.CommandLine;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.Cli;

/// <summary>Operator commands that talk to the Hub with the admin token (never available to agents).</summary>
public static class AdminCommands
{
    public static Command Create()
    {
        var admin = new Command("admin", "Operator actions against the Hub (requires AEX_ADMIN_TOKEN).");
        admin.Add(Seed());
        admin.Add(Human());
        admin.Add(Reload());
        admin.Add(EnrollCommands.AdminEnroll());
        return admin;
    }

    /// <summary><c>aex admin human add</c>: create a human chat-room participant and print their UI token once.</summary>
    private static Command Human()
    {
        var hubUrl = new Option<string>("--hub-url") { Description = "Hub base URL.", DefaultValueFactory = _ => "http://127.0.0.1:7000" };
        var handle = new Option<string>("--handle") { Description = "The human's handle; their agent id becomes human/<handle>.", Required = true };
        var workspaces = new Option<string[]>("--workspace")
        {
            Description = "Workspace(s) the human joins (repeatable).",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var displayName = new Option<string?>("--display-name") { Description = "Name shown in the chat room." };
        var rotate = new Option<bool>("--rotate") { Description = "Issue a new UI token for an existing human (revokes the old one and ends their logins)." };

        var add = new Command("add", "Create a human participant (agent human/<handle> on the hub-ui node) and print their UI token once.")
        {
            hubUrl, handle, workspaces, displayName, rotate,
        };
        add.SetAction(async (parse, ct) =>
        {
            var token = Environment.GetEnvironmentVariable("AEX_ADMIN_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                await Console.Error.WriteLineAsync("AEX_ADMIN_TOKEN is not set (the scripts generate one into .local/hub/admin.token).");
                return ExitCodes.InvalidConfig;
            }

            var hub = parse.GetValue(hubUrl)!.TrimEnd('/');
            using var http = new HttpClient { BaseAddress = new Uri(hub), Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var request = new CreateHumanRequest(parse.GetValue(handle)!, parse.GetValue(displayName), parse.GetValue(workspaces) ?? [], parse.GetValue(rotate));
            using var response = await http.PostAsJsonAsync(M3Routes.AdminHumans, request, AexProtocol.Json, ct);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var error = await HubException.FromResponseAsync(response, ct);
                if (error.Code == ErrorCodes.AlreadyEnrolled)
                {
                    Console.WriteLine($"human      {request.Handle} already exists (workspaces updated; existing UI token kept). Use --rotate for a new token.");
                    return ExitCodes.Ok;
                }

                await Console.Error.WriteLineAsync($"{error.Code}: {error.Message}");
                return ExitCodes.Failed;
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = await HubException.FromResponseAsync(response, ct);
                await Console.Error.WriteLineAsync($"{error.Code}: {error.Message}");
                return ExitCodes.Failed;
            }

            var created = (await response.Content.ReadFromJsonAsync<CreateHumanResponse>(AexProtocol.Json, ct))!;
            foreach (var agent in created.Agents)
            {
                Console.WriteLine($"agent      {agent.Workspace}:{agent.AgentId} (on node {SystemNodes.HubUi})");
            }

            Console.WriteLine($"ui token   {created.UiToken}");
            Console.WriteLine($"chat room  {hub}{M3Routes.UiPage}");
            await Console.Error.WriteLineAsync(
                "WARNING: the UI token is shown only once and lets anyone post as this human. Hand it over privately, like a password; " +
                "serve the Hub over HTTPS when the chat room is used from another machine.");
            return ExitCodes.Ok;
        });

        var human = new Command("human", "Human participants of the chat room.");
        human.Add(add);
        human.Add(RevokeHuman());
        return human;
    }

    /// <summary>
    /// <c>aex admin human revoke --handle h</c>: revoke the human's UI token(s) and end their chat-room logins now.
    /// The human stays; <c>add --rotate</c> issues a new token.
    /// </summary>
    private static Command RevokeHuman()
    {
        var hubUrl = new Option<string>("--hub-url") { Description = "Hub base URL.", DefaultValueFactory = _ => "http://127.0.0.1:7000" };
        var handle = new Option<string>("--handle") { Description = "The human's handle (agent human/<handle>).", Required = true };
        var cmd = new Command("revoke", "Revoke a human's UI token(s) and end their chat-room logins; the human and their history stay.")
        {
            hubUrl, handle,
        };
        cmd.SetAction(async (parse, ct) =>
        {
            var token = Environment.GetEnvironmentVariable("AEX_ADMIN_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                await Console.Error.WriteLineAsync("AEX_ADMIN_TOKEN is not set (the scripts generate one into .local/hub/admin.token).");
                return ExitCodes.InvalidConfig;
            }

            var hub = parse.GetValue(hubUrl)!.TrimEnd('/');
            using var http = new HttpClient { BaseAddress = new Uri(hub), Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var route = HubRoutes.Format(M3Routes.AdminHumanRevoke, ("handle", parse.GetValue(handle)!));
            using var response = await http.PostAsync(route, content: null, ct);
            if (!response.IsSuccessStatusCode)
            {
                var error = await HubException.FromResponseAsync(response, ct);
                await Console.Error.WriteLineAsync($"{error.Code}: {error.Message}");
                return ExitCodes.Failed;
            }

            var revoked = (await response.Content.ReadFromJsonAsync<RevokeHumanResponse>(AexProtocol.Json, ct))!;
            Console.WriteLine($"human      {revoked.Handle}: {revoked.RevokedTokens} UI token(s) revoked, {revoked.EndedLogins} chat-room login(s) ended");
            Console.WriteLine($"           the human and their messages stay; issue a new token with: aex admin human add --handle {revoked.Handle} --workspace <ws> --rotate");
            return ExitCodes.Ok;
        });
        return cmd;
    }

    /// <summary>
    /// <c>aex admin reload --workspace ws</c>: the Hub re-reads its settings, syncs Jira, refreshes the scratchpad and
    /// notifies the workspace's Nodes (ADR-0005). Prints each source's status; never content.
    /// </summary>
    private static Command Reload()
    {
        var hubUrl = new Option<string>("--hub-url") { Description = "Hub base URL.", DefaultValueFactory = _ => "http://127.0.0.1:7000" };
        var workspace = new Option<string>("--workspace") { Description = "Workspace slug, e.g. demo-engineering.", Required = true };
        var cmd = new Command("reload", "Reload a workspace's context sources (Jira, scratchpad) on the Hub and notify its Nodes.")
        {
            hubUrl, workspace,
        };
        cmd.SetAction(async (parse, ct) =>
        {
            var token = Environment.GetEnvironmentVariable("AEX_ADMIN_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                await Console.Error.WriteLineAsync("AEX_ADMIN_TOKEN is not set (the scripts generate one into .local/hub/admin.token).");
                return ExitCodes.InvalidConfig;
            }

            using var http = new HttpClient { BaseAddress = new Uri(parse.GetValue(hubUrl)!), Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var route = HubRoutes.Format(M3Routes.AdminReload, ("workspace", parse.GetValue(workspace)!));
            using var response = await http.PostAsync(route, content: null, ct);
            await EnsureSuccessAsync(response, ct);
            var reload = (await response.Content.ReadFromJsonAsync<ReloadResponse>(AexProtocol.Json, ct))!;
            Console.WriteLine($"workspace  {reload.Workspace} reloaded; nodes notified");
            foreach (var source in reload.Sources)
            {
                Console.WriteLine(DescribeSource(source));
            }

            return reload.Sources.Any(s => s.Status == SourceStatuses.Error) ? ExitCodes.Failed : ExitCodes.Ok;
        });
        return cmd;
    }

    internal static string DescribeSource(SourceInfo source)
    {
        var detail = source.Kind == SourceKinds.Jira
            ? $"{source.ItemCount ?? 0} issue(s){(source.ProjectKeys is { Count: > 0 } keys ? " in " + string.Join(", ", keys) : string.Empty)}"
            : source.Version is null ? "no snapshot" : $"\"{source.Title}\" version {source.Version}";
        var line = $"{source.Kind,-10} {source.Status,-8} ({source.Mode}) {detail}";
        if (source.FetchedAt is { } fetched)
        {
            line += $", fetched {fetched.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        }

        return source.Error is { } error && source.Status != SourceStatuses.Ok
            ? line + Environment.NewLine + "           " + error
            : line;
    }

    private static Command Seed()
    {
        var hubUrl = new Option<string>("--hub-url") { Description = "Hub base URL.", DefaultValueFactory = _ => "http://127.0.0.1:7000" };
        var fixture = new Option<FileInfo>("--fixture") { Description = "Seed fixture JSON (workspace, agents, nodes, work items).", Required = true };
        var nodeConfigs = new Option<FileInfo[]>("--node-config")
        {
            Description = "Node settings file(s); enrolled node tokens are written into their state dirs.",
            AllowMultipleArgumentsPerToken = true,
        };
        var rotate = new Option<bool>("--rotate") { Description = "Issue new node tokens even for already-enrolled nodes." };

        var cmd = new Command("seed", "Idempotently create the workspace, agents, work items and enroll nodes from a fixture.")
        {
            hubUrl, fixture, nodeConfigs, rotate,
        };
        cmd.SetAction(async (parse, ct) =>
        {
            var token = Environment.GetEnvironmentVariable("AEX_ADMIN_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                await Console.Error.WriteLineAsync("AEX_ADMIN_TOKEN is not set (the scripts generate one into .local/hub/admin.token).");
                return ExitCodes.InvalidConfig;
            }

            var seed = JsonSerializer.Deserialize<SeedFixture>(await File.ReadAllTextAsync(parse.GetValue(fixture)!.FullName, ct), AexProtocol.Json)
                ?? throw new ConfigException("Empty fixture.");
            var configs = (parse.GetValue(nodeConfigs) ?? []).Select(f => NodeConfig.Load(f.FullName)).ToDictionary(c => c.NodeId, StringComparer.Ordinal);

            using var http = new HttpClient { BaseAddress = new Uri(parse.GetValue(hubUrl)!), Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            await PostAsync(http, HubRoutes.AdminWorkspaces, seed.Workspace, ct);
            Console.WriteLine($"workspace  {seed.Workspace.Slug}");
            foreach (var agent in seed.Agents)
            {
                await PostAsync(http, HubRoutes.AdminAgents, agent, ct);
                Console.WriteLine($"agent      {agent.Workspace}:{agent.AgentId}");
            }

            foreach (var item in seed.WorkItems)
            {
                await PostAsync(http, HubRoutes.AdminWorkItems, item, ct);
                Console.WriteLine($"work item  {item.Workspace}:{item.Key}");
            }

            var failed = false;
            foreach (var node in seed.Nodes)
            {
                configs.TryGetValue(node.NodeId, out var cfg);
                var state = cfg is null ? null : new NodeStateStore(cfg.StateDir);
                var rotateThis = parse.GetValue(rotate) || (state is not null && !state.HasNodeToken);
                var request = new EnrollNodeRequest(node.NodeId, node.Owner, node.DeviceAlias, node.AllowedAgents, rotateThis);
                using var response = await http.PostAsJsonAsync(HubRoutes.AdminEnrollNode, request, AexProtocol.Json, ct);
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    Console.WriteLine($"node       {node.NodeId} already enrolled (allowed agents refreshed; existing token kept)");
                    continue;
                }

                await EnsureSuccessAsync(response, ct);
                var enrolled = (await response.Content.ReadFromJsonAsync<EnrollNodeResponse>(AexProtocol.Json, ct))!;
                if (state is null)
                {
                    // Never print secrets; without a target config the token is unusable, so say so loudly.
                    await Console.Error.WriteLineAsync($"node       {node.NodeId} enrolled but no --node-config given for it: token discarded; re-run with --node-config and --rotate.");
                    failed = true;
                    continue;
                }

                state.WriteNodeToken(enrolled.NodeToken);
                Console.WriteLine($"node       {node.NodeId} enrolled; token written to {state.NodeTokenPath}");
            }

            return failed ? ExitCodes.Failed : ExitCodes.Ok;
        });
        return cmd;
    }

    private static async Task PostAsync<T>(HttpClient http, string route, T body, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(route, body, AexProtocol.Json, ct);
        await EnsureSuccessAsync(response, ct);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await HubException.FromResponseAsync(response, ct);
        }
    }
}
