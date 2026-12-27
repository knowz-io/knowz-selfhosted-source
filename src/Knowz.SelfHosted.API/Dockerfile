# anydoc CLI (local document -> GFM conversion).
# character-identical to ANYDOC_VERSION in scripts/portable/ensure-host-tools.{sh,ps1} so the container
# path and the host path resolve the same tool; floating ranges (^, ~, latest) are forbidden.
# The final API carries this maintained Node LTS binary for native document conversion.
# Its Bookworm glibc ABI runs on the Noble .NET base. Pin the multi-architecture index.
FROM node:24-bookworm-slim@sha256:115c0283a4266dd3efe6c0cd3841738842d8fd66fb8b4fd2eebbaee2ff7d27b8 AS anydoc
RUN npm install -g --no-audit --no-fund @firecrawl/anydoc@0.2.4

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

# Copy project files for NuGet restore caching
COPY ["src/Knowz.Core/Knowz.Core.csproj", "src/Knowz.Core/"]
COPY ["src/Knowz.Core/packages.lock.json", "src/Knowz.Core/"]
COPY ["src/Knowz.SelfHosted.Infrastructure/Knowz.SelfHosted.Infrastructure.csproj", "src/Knowz.SelfHosted.Infrastructure/"]
COPY ["src/Knowz.SelfHosted.Infrastructure/packages.lock.json", "src/Knowz.SelfHosted.Infrastructure/"]
COPY ["src/Knowz.SelfHosted.Application/Knowz.SelfHosted.Application.csproj", "src/Knowz.SelfHosted.Application/"]
COPY ["src/Knowz.SelfHosted.Application/packages.lock.json", "src/Knowz.SelfHosted.Application/"]
COPY ["src/Knowz.SelfHosted.API/Knowz.SelfHosted.API.csproj", "src/Knowz.SelfHosted.API/"]
COPY ["src/Knowz.SelfHosted.API/packages.lock.json", "src/Knowz.SelfHosted.API/"]

# Restore NuGet packages
RUN dotnet restore "src/Knowz.SelfHosted.API/Knowz.SelfHosted.API.csproj" --locked-mode

# Copy all source code and publish
COPY . .
WORKDIR "/source/src/Knowz.SelfHosted.API"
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

# Install curl for healthcheck + create file storage directory
# The pinned .NET runtime may predate Noble security updates.
RUN apt-get update && apt-get upgrade -y --no-install-recommends \
    && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/files /data/keys && chown -R $APP_UID:$APP_UID /data/files /data/keys

# anydoc runtime assets (INFRA_AnydocImageBundling R5/R6). Only the `node` binary is copied, not the
# whole node distribution: the CLI is pure JS plus napi prebuilds that live under @firecrawl.
# /usr/local/bin/anydoc is a HARD CONTRACT - probe step 2 of the SVC_AnydocDocumentConverter locator -
# and must not be renamed. Same post-mortem motivation as the ffmpeg/ONNX blocks: a tool present in three
# images and missing from the fourth degrades silently. MUST stay before any USER directive (the RUN
# needs root, and the copied 0755 paths must remain readable by APP_UID).
COPY --from=anydoc /usr/local/bin/node /usr/local/bin/node
COPY --from=anydoc /usr/local/lib/node_modules/@firecrawl /opt/anydoc/node_modules/@firecrawl
RUN printf '#!/bin/sh\nexec /usr/local/bin/node /opt/anydoc/node_modules/@firecrawl/anydoc/cli.js "$@"\n' \
      > /usr/local/bin/anydoc && chmod +x /usr/local/bin/anydoc

# Switch to built-in non-root user (APP_UID=1654 in .NET 10 base image)
USER $APP_UID
RUN --network=none --mount=type=bind,source=scripts/check-noble-runtime.sh,target=/tmp/check-noble-runtime.sh \
    sh /tmp/check-noble-runtime.sh api

EXPOSE 8080

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --retries=3 \
    CMD curl -f http://localhost:8080/healthz || exit 1

ENTRYPOINT ["dotnet", "Knowz.SelfHosted.API.dll"]
