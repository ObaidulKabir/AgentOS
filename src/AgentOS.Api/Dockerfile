# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

ENV DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=true

COPY global.json Directory.Build.props ./
COPY src/AgentOS.Abstractions/AgentOS.Abstractions.csproj src/AgentOS.Abstractions/
COPY src/AgentOS.Language/AgentOS.Language.csproj src/AgentOS.Language/
COPY src/AgentOS.Kernel/AgentOS.Kernel.csproj src/AgentOS.Kernel/
COPY src/AgentOS.EventFabric/AgentOS.EventFabric.csproj src/AgentOS.EventFabric/
COPY src/AgentOS.Gateways/AgentOS.Gateways.csproj src/AgentOS.Gateways/
COPY src/AgentOS.Resources/AgentOS.Resources.csproj src/AgentOS.Resources/
COPY src/AgentOS.Agent/AgentOS.Agent.csproj src/AgentOS.Agent/
COPY src/AgentOS.Persistence/AgentOS.Persistence.csproj src/AgentOS.Persistence/
COPY src/AgentOS.Runtime.Services/AgentOS.Runtime.Services.csproj src/AgentOS.Runtime.Services/
COPY src/AgentOS.Api/AgentOS.Api.csproj src/AgentOS.Api/

RUN dotnet restore src/AgentOS.Api/AgentOS.Api.csproj

COPY db/migrations/ db/migrations/
COPY src/AgentOS.Abstractions/ src/AgentOS.Abstractions/
COPY src/AgentOS.Language/ src/AgentOS.Language/
COPY src/AgentOS.Kernel/ src/AgentOS.Kernel/
COPY src/AgentOS.EventFabric/ src/AgentOS.EventFabric/
COPY src/AgentOS.Gateways/ src/AgentOS.Gateways/
COPY src/AgentOS.Resources/ src/AgentOS.Resources/
COPY src/AgentOS.Agent/ src/AgentOS.Agent/
COPY src/AgentOS.Persistence/ src/AgentOS.Persistence/
COPY src/AgentOS.Runtime.Services/ src/AgentOS.Runtime.Services/
COPY src/AgentOS.Api/ src/AgentOS.Api/

RUN dotnet publish src/AgentOS.Api/AgentOS.Api.csproj \
    --no-restore \
    --configuration Release \
    --output /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# No telemetry, no phoning home, no secrets baked into the image.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=true \
    DOTNET_EnableDiagnostics=0

COPY --from=build /app/publish ./

# Run as the built-in non-root user provided by the .NET runtime image (UID 1654).
USER $APP_UID
EXPOSE 8080

ENTRYPOINT ["dotnet", "AgentOS.Api.dll"]
