using System.CommandLine;
using AgentExchange.Node.Cli;

// `aex` — the AgentExchange Node and its operator CLI. One binary per developer machine.
var root = new RootCommand("AgentExchange Node: connects this machine's coding-agent sessions to the shared Hub.");
root.Add(NodeCommands.Create());
root.Add(SessionCommands.Create());
root.Add(ConfigureCommands.Create());
root.Add(AdminCommands.Create());
root.Add(HookCommands.Create());
root.Add(AgentCommands.Create());

return await root.Parse(args).InvokeAsync();
