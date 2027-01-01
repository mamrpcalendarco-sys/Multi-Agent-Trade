using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Domain.Entities;
using ResearchPlatform.Infrastructure.Persistence;
using ResearchPlatform.McpServer;

namespace ResearchPlatform.McpServer.Tests;

public sealed class McpServerTests
{
    private static readonly string[] ExpectedTools =
    [
        "compare_experiments",
        "get_decision_log",
        "get_portfolio",
        "get_quant_signal",
        "run_backtest",
        "run_llm_assessment"
    ];

    [Fact]
    public void McpServer_ExposesExactlySixTddSection12ToolsAndZeroMutationInterfaces()
    {
        var toolMethods = typeof(ResearchMcpTools).Assembly
            .GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a is not null)
            .Select(a => a!.Name!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(ExpectedTools, toolMethods);

        // Constructor dependencies MUST NOT include ExecutionEngine, ISimulatedBroker, or IManualKillSwitchAdmin.
        var ctorParams = typeof(ResearchMcpTools)
            .GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .ToArray();

        Assert.DoesNotContain(ctorParams, t => t == typeof(ISimulatedBroker));
        Assert.DoesNotContain(ctorParams, t => t == typeof(IManualKillSwitchAdmin));
        Assert.DoesNotContain(ctorParams, t => t == typeof(IKillSwitchStore));
        Assert.DoesNotContain(ctorParams, t => t.Name.Contains("ExecutionEngine", StringComparison.Ordinal));
    }

    [Fact]
    public async Task McpServer_LiveStdioJsonRpc_ListsSixToolsAndInvokesAllReadResearchTools()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mat_mcp_test_{Guid.NewGuid():N}.db");
        try
        {
            var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            var factory = new SqliteConnectionFactory(connStr);
            await new SqliteSchemaMigrator(factory).MigrateAsync();
            var dataRepo = new SqlitePointInTimeDataRepository(factory);

            var bars = new List<MarketBar>();
            var start = new DateOnly(2025, 1, 2);
            decimal p = 500m;
            for (var i = 0; i < 150; i++)
            {
                var d = start.AddDays(i);
                if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                bars.Add(new MarketBar("SPY", d, p, p + 2m, p - 2m, p + 1m, 1_000_000, p + 1m, new DateTimeOffset(d.ToDateTime(new TimeOnly(22, 0)), TimeSpan.Zero), "synthetic_test_only"));
                p += 0.25m;
            }
            await dataRepo.IngestMarketBarsAsync(bars);

            var serverDll = typeof(ResearchMcpTools).Assembly.Location;
            var transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "MultiAgentTradeTest",
                Command = "dotnet",
                Arguments = [serverDll],
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["RESEARCH_DB_PATH"] = dbPath,
                    ["LLM_BASE_URL"] = "",
                    ["LLM_API_KEY"] = "",
                    ["OPENAI_API_KEY"] = "",
                    ["ANTHROPIC_API_KEY"] = "",
                    ["GOOGLE_API_KEY"] = ""
                }
            });

            await using var client = await McpClient.CreateAsync(transport);
            var tools = await client.ListToolsAsync();
            Assert.Equal(ExpectedTools, tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

            // 1. get_portfolio
            var portfolioRes = await client.CallToolAsync("get_portfolio");
            var portfolioText = ExtractText(portfolioRes);
            Assert.Contains("SIMULATED_PAPER_TRADING_ONLY", portfolioText);

            // 2. get_decision_log
            var logRes = await client.CallToolAsync("get_decision_log", new Dictionary<string, object?> { ["limit"] = 5 });
            Assert.Contains("\"runs\"", ExtractText(logRes));

            // 3. get_quant_signal (A1)
            var lastDate = bars[^1].Date;
            var sigRes = await client.CallToolAsync("get_quant_signal", new Dictionary<string, object?>
            {
                ["symbol"] = "SPY",
                ["as_of"] = $"{lastDate:yyyy-MM-dd}T22:00:00Z",
                ["arm"] = "A1"
            });
            Assert.Contains("\"action\"", ExtractText(sigRes));

            // 4. run_llm_assessment (stub mode — no API key!)
            var llmRes = await client.CallToolAsync("run_llm_assessment", new Dictionary<string, object?>
            {
                ["symbol"] = "SPY",
                ["as_of"] = $"{lastDate:yyyy-MM-dd}T22:00:00Z"
            });
            Assert.Contains("\"IsStub\":true", ExtractText(llmRes));

            // 5. run_backtest (A0_SPY)
            var btRes = await client.CallToolAsync("run_backtest", new Dictionary<string, object?>
            {
                ["arm"] = "A0_SPY",
                ["from_date"] = bars[^20].Date.ToString("yyyy-MM-dd"),
                ["to_date"] = lastDate.ToString("yyyy-MM-dd")
            });
            using (var doc = JsonDocument.Parse(ExtractText(btRes)))
            {
                Assert.True(doc.RootElement.GetProperty("IsSyntheticData").GetBoolean());
            }

            // 6. compare_experiments
            var cmpRes = await client.CallToolAsync("compare_experiments", new Dictionary<string, object?>
            {
                ["from_date"] = bars[^20].Date.ToString("yyyy-MM-dd"),
                ["to_date"] = lastDate.ToString("yyyy-MM-dd"),
                ["include_a2"] = false
            });
            Assert.Contains("LlmVerdict", ExtractText(cmpRes));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task McpServer_HttpMode_FailsLoudlyOnStartupWhenAuthTokenMissing()
    {
        var serverDll = typeof(ResearchMcpTools).Assembly.Location;
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(serverDll);
        psi.ArgumentList.Add("--transport");
        psi.ArgumentList.Add("http");
        psi.Environment["MCP_AUTH_TOKEN"] = "";
        psi.Environment["PORT"] = GetFreePort().ToString();

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP server.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        _ = await stdoutTask;
        var stderr = await stderrTask;

        Assert.Equal(1, proc.ExitCode);
        Assert.Contains("MCP_AUTH_TOKEN", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_StreamableHttp_HealthUnauthenticated_AuthRequiredOnMcp_AndListsSixTools()
    {
        const string authToken = "test-bearer-token-12345";
        var dbPath = Path.Combine(Path.GetTempPath(), $"mat_mcp_http_test_{Guid.NewGuid():N}.db");
        var port = GetFreePort();
        var baseUrl = $"http://127.0.0.1:{port}";
        var serverDll = typeof(ResearchMcpTools).Assembly.Location;

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(serverDll);
        psi.ArgumentList.Add("--transport");
        psi.ArgumentList.Add("http");
        psi.Environment["PORT"] = port.ToString();
        psi.Environment["RESEARCH_DB_PATH"] = dbPath;
        psi.Environment["MCP_AUTH_TOKEN"] = authToken;
        psi.Environment["LLM_BASE_URL"] = "";
        psi.Environment["LLM_API_KEY"] = "";
        psi.Environment["OPENAI_API_KEY"] = "";
        psi.Environment["ANTHROPIC_API_KEY"] = "";
        psi.Environment["GOOGLE_API_KEY"] = "";

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start HTTP MCP server.");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        try
        {
            // 1. Poll unauthenticated /health until 200 OK.
            HttpResponseMessage? healthResp = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (proc.HasExited)
                {
                    var err = await proc.StandardError.ReadToEndAsync();
                    Assert.Fail($"HTTP MCP server exited prematurely (code {proc.ExitCode}): {err}");
                }

                try
                {
                    healthResp = await http.GetAsync($"{baseUrl}/health");
                    if (healthResp.StatusCode == HttpStatusCode.OK)
                    {
                        break;
                    }
                }
                catch (HttpRequestException)
                {
                    // Server still starting up.
                }

                await Task.Delay(150);
            }

            Assert.NotNull(healthResp);
            Assert.Equal(HttpStatusCode.OK, healthResp!.StatusCode);
            var healthBody = await healthResp.Content.ReadAsStringAsync();
            Assert.Contains("\"status\":\"ok\"", healthBody, StringComparison.Ordinal);
            Assert.Contains("SIMULATED_PAPER_TRADING_ONLY", healthBody, StringComparison.Ordinal);

            // 2. /mcp MUST reject missing Bearer token with 401.
            using (var unauthReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/mcp")
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")
            })
            {
                var unauthResp = await http.SendAsync(unauthReq);
                Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
            }

            // 3. /mcp MUST reject wrong Bearer token with 401.
            using (var badAuthReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/mcp")
            {
                Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")
            })
            {
                badAuthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
                var badAuthResp = await http.SendAsync(badAuthReq);
                Assert.Equal(HttpStatusCode.Unauthorized, badAuthResp.StatusCode);
            }

            // 4. Authenticated official MCP Streamable HTTP client lists exact 6 tools and invokes get_portfolio.
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Name = "MultiAgentTradeHttpTest",
                Endpoint = new Uri($"{baseUrl}/mcp"),
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = $"Bearer {authToken}"
                }
            });

            await using var client = await McpClient.CreateAsync(transport);
            var tools = await client.ListToolsAsync();
            Assert.Equal(ExpectedTools, tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

            var portfolioRes = await client.CallToolAsync("get_portfolio");
            Assert.Contains("SIMULATED_PAPER_TRADING_ONLY", ExtractText(portfolioRes), StringComparison.Ordinal);

            // 5. Verify SQLite file is in WAL mode for safe concurrent read + daily write.
            var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            await using var conn = await new SqliteConnectionFactory(connStr).CreateOpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            var journalMode = Convert.ToString(await cmd.ExecuteScalarAsync());
            Assert.Equal("wal", journalMode, ignoreCase: true);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync();
                }
            }
            catch
            {
                // ignore cleanup errors
            }

            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal");
            if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm");
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string ExtractText(CallToolResult result)
    {
        var block = result.Content.OfType<TextContentBlock>().FirstOrDefault();
        Assert.NotNull(block);
        return block.Text;
    }
}
