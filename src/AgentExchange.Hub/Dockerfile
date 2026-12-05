# AgentExchange Hub image. Build from the repository root:
#   docker build -f src/AgentExchange.Hub/Dockerfile -t agentexchange-hub .
# Configuration comes from the environment (docs/CONFIGURATION.md); no secret is baked into the image.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Shared/ src/Shared/
COPY src/AgentExchange.Contracts/AgentExchange.Contracts.csproj src/AgentExchange.Contracts/
COPY src/AgentExchange.Hub/AgentExchange.Hub.csproj src/AgentExchange.Hub/
RUN dotnet restore src/AgentExchange.Hub
COPY src/AgentExchange.Contracts/ src/AgentExchange.Contracts/
COPY src/AgentExchange.Hub/ src/AgentExchange.Hub/
# Publishing the project copies appsettings*.json and wwwroot/ (static UI files), when present.
RUN dotnet publish src/AgentExchange.Hub -c Release -o /app --no-restore --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:7000 \
    DOTNET_NOLOGO=1
# Mount point for the chat-room cookie keys (Hub__UiKeysDirectory=/keys). Owned by `app` here so that an empty
# named volume mounted on it inherits that ownership; a volume created on a path the image lacks is root's.
RUN mkdir -p /keys && chown app:app /keys
USER app
EXPOSE 7000 7443
ENTRYPOINT ["dotnet", "AgentExchange.Hub.dll"]
