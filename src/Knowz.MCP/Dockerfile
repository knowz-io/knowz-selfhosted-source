# Base stage: ASP.NET 10.0 runtime
# Base images pinned by digest (multi-arch manifest-list digests, supply-chain integrity).
# Refresh: docker buildx imagetools inspect <image>:<tag>  (update tag + digest together).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7 AS base
WORKDIR /app

# Build stage: .NET SDK for compilation
# Compiles on the build machine's own processor type. The output is the same for amd64 and arm64
# (UseAppHost=false, no runtime identifier), and compiling arm64 under emulation takes ten times longer.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /source

# The reviewed public export contains source projects, not private package binaries.
# Keep an empty first-party feed so nuget.config still blocks dependency confusion.
COPY ["nuget.config", "."]
RUN mkdir -p local-packages

# Copy csproj files and restore dependencies (layer caching)
COPY ["src/Knowz.Core/Knowz.Core.csproj", "src/Knowz.Core/"]
COPY ["src/Knowz.Core/packages.lock.json", "src/Knowz.Core/"]
COPY ["src/Knowz.MCP/Knowz.MCP.csproj", "src/Knowz.MCP/"]
COPY ["src/Knowz.MCP/packages.lock.json", "src/Knowz.MCP/"]
COPY ["src/Knowz.MCP/McpDependencies.props", "src/Knowz.MCP/"]
RUN dotnet restore "src/Knowz.MCP/Knowz.MCP.csproj" --locked-mode

# Copy all source code and publish
COPY . .
WORKDIR /source/src/Knowz.MCP
RUN dotnet publish -c Release -o /app/publish --no-restore /p:UseAppHost=false /p:DebugType=none /p:DebugSymbols=false && \
    find /app/publish -name '*.pdb' -delete

# Final stage: Minimal runtime image
FROM base AS final
WORKDIR /app

# Copy published output
COPY --from=build /app/publish .

# Set ASP.NET Core environment variables
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_EnableDiagnostics=0

# Install curl for healthcheck
# The pinned .NET runtime may predate Noble security updates.
RUN apt-get update && apt-get upgrade -y --no-install-recommends \
    && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*

# Switch to built-in non-root user (APP_UID=1654 in .NET 10 base image)
USER $APP_UID
RUN --network=none --mount=type=bind,source=scripts/check-noble-runtime.sh,target=/tmp/check-noble-runtime.sh \
    sh /tmp/check-noble-runtime.sh mcp

EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=10s --start-period=15s --retries=3 \
  CMD curl -f http://localhost:8080/.well-known/oauth-authorization-server || exit 1

ENTRYPOINT ["dotnet", "Knowz.MCP.dll"]
