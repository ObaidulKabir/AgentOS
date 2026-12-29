# syntax=docker/dockerfile:1
# The Agent OS server (ADR-0054). Build: docker build -t agentos-api .
# Run "migrate" once against AGENTOS_POSTGRES before starting a new version; see infra/compose.yaml.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/AgentOS.Api/AgentOS.Api.csproj --configuration Release --output /app /p:UseAppHost=false /p:RestoreLockedMode=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# The base image's non-root user; the server needs no write access to /app.
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 8080
ENTRYPOINT ["dotnet", "AgentOS.Api.dll"]
