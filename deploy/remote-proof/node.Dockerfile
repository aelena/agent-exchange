# A "remote machine" for the scripted M3-REM-1 proof: the Node (aex), the MCP bridge (aex-mcp) and the
# simulator (aex-sim), and nothing else. It holds no token and no Hub data; it is enrolled at run time with
# a single-use code and reaches the Hub only over HTTPS on its own network (deploy/remote-proof/compose.yaml).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
RUN dotnet publish src/AgentExchange.Node -c Release -o /opt/aex/aex \
 && dotnet publish src/AgentExchange.McpBridge -c Release -o /opt/aex/aex-mcp \
 && dotnet publish src/AgentExchange.Simulator -c Release -o /opt/aex/sim

FROM mcr.microsoft.com/dotnet/aspnet:10.0
COPY --from=build /opt/aex /opt/aex
ENV DOTNET_NOLOGO=1
USER app
WORKDIR /home/app
# Idle until the proof enrolls and starts the Node with `docker compose exec`.
ENTRYPOINT ["sleep", "infinity"]
