# Multi-stage Dockerfile for Multi-Agent-Trade (CLI + stdio MCP server + Python services)
# Note: This app is a CLI tool and stdio MCP server (no HTTP web server / PORT listener).
# By default it prints CLI help and exits cleanly. Override the command for Railway Cron Jobs
# (e.g. `dotnet /app/cli/ResearchPlatform.Cli.dll forward-run --db /data/research_platform.db ...`)
# or stdio MCP (`dotnet /app/mcp/ResearchPlatform.McpServer.dll`).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet-build
WORKDIR /src

# Restore dependencies using project files first for better layer caching.
COPY Directory.Build.props MultiAgentTrade.sln ./
COPY src/ResearchPlatform.Domain/ResearchPlatform.Domain.csproj src/ResearchPlatform.Domain/
COPY src/ResearchPlatform.Application/ResearchPlatform.Application.csproj src/ResearchPlatform.Application/
COPY src/ResearchPlatform.Infrastructure/ResearchPlatform.Infrastructure.csproj src/ResearchPlatform.Infrastructure/
COPY src/ResearchPlatform.Cli/ResearchPlatform.Cli.csproj src/ResearchPlatform.Cli/
COPY src/ResearchPlatform.McpServer/ResearchPlatform.McpServer.csproj src/ResearchPlatform.McpServer/

RUN dotnet restore src/ResearchPlatform.Cli/ResearchPlatform.Cli.csproj \
    && dotnet restore src/ResearchPlatform.McpServer/ResearchPlatform.McpServer.csproj

# Copy source code and publish both executables in Release mode.
COPY src/ src/
RUN dotnet publish src/ResearchPlatform.Cli/ResearchPlatform.Cli.csproj \
        -c Release --no-restore -o /out/cli \
    && dotnet publish src/ResearchPlatform.McpServer/ResearchPlatform.McpServer.csproj \
        -c Release --no-restore -o /out/mcp

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app

# Install Python 3 + venv, git (for pinned TradingAgents commit), and libgomp1 (for XGBoost).
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        ca-certificates \
        git \
        libgomp1 \
        python3 \
        python3-pip \
        python3-venv \
        tzdata \
    && rm -rf /var/lib/apt/lists/*

# Install pinned Python dependencies into /app/python/.venv (matches .NET bridge lookup).
COPY python/xgboost_service/requirements.txt python/xgboost_service/requirements.txt
COPY python/trading_agents_service/requirements.txt python/trading_agents_service/requirements.txt

RUN python3 -m venv /app/python/.venv \
    && /app/python/.venv/bin/pip install --no-cache-dir --upgrade pip \
    && /app/python/.venv/bin/pip install --no-cache-dir -r python/trading_agents_service/requirements.txt \
    && /app/python/.venv/bin/pip install --no-cache-dir -r python/xgboost_service/requirements.txt

# Copy Python service scripts, forward-run entrypoint script, and sample CSV fixtures.
COPY python/xgboost_service/*.py python/xgboost_service/
COPY python/trading_agents_service/*.py python/trading_agents_service/
COPY python/ingestion_service/*.py python/ingestion_service/
COPY scripts/ scripts/
COPY fixtures/ fixtures/
RUN chmod +x /app/scripts/daily_forward_cycle.sh

# Copy published .NET CLI and stdio MCP server binaries.
COPY --from=dotnet-build /out/cli /app/cli
COPY --from=dotnet-build /out/mcp /app/mcp

# Mount a persistent Railway Volume at /data so the SQLite database survives redeploys.
RUN mkdir -p /data

ENV RESEARCH_REPO_ROOT=/app \
    RESEARCH_DB_PATH=/data/research_platform.db \
    RESEARCH_CLI_DLL=/app/cli/ResearchPlatform.Cli.dll \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

# Print CLI help and exit cleanly (no web server / PORT listener).
CMD ["dotnet", "/app/cli/ResearchPlatform.Cli.dll", "--help"]
