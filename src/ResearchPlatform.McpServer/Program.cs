using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Application.Services;
using ResearchPlatform.Infrastructure.Persistence;
using ResearchPlatform.Infrastructure.Python;
using ResearchPlatform.McpServer;

var transport = ResolveTransport(args);
if (transport is null)
{
    return 1;
}

var dbPath = Environment.GetEnvironmentVariable("RESEARCH_DB_PATH")
    ?? Path.Combine(AppContext.BaseDirectory, "research_platform.db");

var dbDir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
if (!string.IsNullOrEmpty(dbDir))
{
    Directory.CreateDirectory(dbDir);
}

var connectionString = new SqliteConnectionStringBuilder
{
    DataSource = dbPath,
    Pooling = false
}.ToString();

var connectionFactory = new SqliteConnectionFactory(connectionString);

if (string.Equals(transport, "http", StringComparison.Ordinal))
{
    // Fail loudly BEFORE binding any port or migrating DB if MCP_AUTH_TOKEN is missing/empty.
    var authToken = Environment.GetEnvironmentVariable("MCP_AUTH_TOKEN");
    if (string.IsNullOrWhiteSpace(authToken))
    {
        Console.Error.WriteLine("ERROR: MCP_TRANSPORT=http requires a non-empty MCP_AUTH_TOKEN environment variable.");
        return 1;
    }

    var rawPort = Environment.GetEnvironmentVariable("PORT");
    var port = 8080;
    if (!string.IsNullOrWhiteSpace(rawPort)
        && (!int.TryParse(rawPort.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
    {
        Console.Error.WriteLine($"ERROR: Invalid PORT environment variable '{rawPort}'. Expected integer 1..65535.");
        return 1;
    }

    var expectedTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(authToken.Trim()));

    var migrator = new SqliteSchemaMigrator(connectionFactory);
    await migrator.MigrateAsync().ConfigureAwait(false);

    var builder = WebApplication.CreateBuilder(args);
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });

    RegisterResearchServices(builder.Services, connectionFactory);

    builder.Services
        .AddMcpServer()
        .WithHttpTransport(options =>
        {
            options.Stateless = true;
        })
        .WithToolsFromAssembly(typeof(ResearchMcpTools).Assembly);

    var app = builder.Build();
    app.Urls.Clear();
    app.Urls.Add($"http://0.0.0.0:{port}");

    // Constant-time Bearer token guard strictly on /mcp (never logs token or Authorization header).
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path;
        var isMcpPath = path.Equals("/mcp", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase);

        if (!isMcpPath)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var authHeader = context.Request.Headers.Authorization.ToString();
        const string bearerPrefix = "Bearer ";
        if (string.IsNullOrWhiteSpace(authHeader)
            || !authHeader.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            await WriteUnauthorizedAsync(context).ConfigureAwait(false);
            return;
        }

        var presented = authHeader[bearerPrefix.Length..].Trim();
        if (string.IsNullOrEmpty(presented))
        {
            await WriteUnauthorizedAsync(context).ConfigureAwait(false);
            return;
        }

        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        if (!CryptographicOperations.FixedTimeEquals(presentedHash, expectedTokenHash))
        {
            await WriteUnauthorizedAsync(context).ConfigureAwait(false);
            return;
        }

        await next().ConfigureAwait(false);
    });

    app.MapGet("/health", () => Results.Ok(new
    {
        status = "ok",
        mode = "SIMULATED_PAPER_TRADING_ONLY",
        transport = "streamable_http",
        tools = 6
    }));

    app.MapMcp("/mcp");

    await app.RunAsync().ConfigureAwait(false);
    return 0;
}

// Strict stdio MCP server (default for local Antigravity): ALL logs MUST go to stderr.
{
    var migrator = new SqliteSchemaMigrator(connectionFactory);
    await migrator.MigrateAsync().ConfigureAwait(false);

    var builder = Host.CreateApplicationBuilder(args);
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });

    RegisterResearchServices(builder.Services, connectionFactory);

    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithToolsFromAssembly(typeof(ResearchMcpTools).Assembly);

    await builder.Build().RunAsync().ConfigureAwait(false);
    return 0;
}

// Register ONLY read/research services.
// NEVER register ExecutionEngine, ISimulatedBroker, IKillSwitchStore, or IManualKillSwitchAdmin in the MCP host!
static void RegisterResearchServices(IServiceCollection services, SqliteConnectionFactory connectionFactory)
{
    services.AddSingleton(connectionFactory);
    services.AddSingleton<IPointInTimeDataRepository, SqlitePointInTimeDataRepository>();
    services.AddSingleton<IDecisionLogRepository, SqliteDecisionLogRepository>();
    services.AddSingleton<IOutcomeRepository, SqliteOutcomeRepository>();
    services.AddSingleton<IExperimentRepository, SqliteExperimentRepository>();
    services.AddSingleton<IRiskLogRepository, SqliteRiskLogRepository>();
    services.AddSingleton<IPortfolioRepository, SqlitePortfolioRepository>();
    services.AddSingleton<ILlmCostRepository, SqliteLlmCostRepository>();
    services.AddSingleton<IKillSwitchReader, SqliteKillSwitchRepository>();
    services.AddSingleton<IQuantSignalGenerator, PythonXgBoostSignalGenerator>();
    services.AddSingleton<ILlmAssessmentProvider, PythonTradingAgentsAdapter>();
    services.AddSingleton<DecisionLogService>();
    services.AddSingleton<LlmBudgetGuard>();
    services.AddSingleton<LlmAssessmentService>();
    services.AddSingleton<IBacktestLlmHook>(sp => sp.GetRequiredService<LlmAssessmentService>());
    services.AddSingleton<IBacktestRiskHook, BacktestRiskRuleAdapter>();
    services.AddSingleton<BacktestEngine>();
    services.AddSingleton<ExperimentComparisonService>();
}

static async Task WriteUnauthorizedAsync(HttpContext context)
{
    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
    context.Response.Headers.WWWAuthenticate = "Bearer realm=\"multi-agent-trade-mcp\"";
    context.Response.ContentType = "application/json";
    await context.Response.WriteAsync("{\"error\":\"unauthorized\"}").ConfigureAwait(false);
}

static string? ResolveTransport(string[] args)
{
    string? raw = null;
    for (var i = 0; i < args.Length; i++)
    {
        if (string.Equals(args[i], "--transport", StringComparison.OrdinalIgnoreCase))
        {
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("ERROR: Missing value for --transport. Use 'stdio' or 'http'.");
                return null;
            }

            raw = args[i + 1];
            i++;
        }
        else if (args[i].StartsWith("--transport=", StringComparison.OrdinalIgnoreCase))
        {
            raw = args[i]["--transport=".Length..];
        }
    }

    raw ??= Environment.GetEnvironmentVariable("MCP_TRANSPORT");
    var normalized = (raw ?? "stdio").Trim().ToLowerInvariant();
    if (string.IsNullOrEmpty(normalized))
    {
        normalized = "stdio";
    }

    if (normalized is "stdio" or "http")
    {
        return normalized;
    }

    Console.Error.WriteLine($"ERROR: Unsupported MCP transport '{raw}'. Use 'stdio' or 'http'.");
    return null;
}
