using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ResearchPlatform.Application.Ports;
using ResearchPlatform.Domain.Common;
using ResearchPlatform.Domain.Contracts;
using ResearchPlatform.Domain.Entities;

namespace ResearchPlatform.Infrastructure.Python;

/// <summary>
/// Invokes the isolated Python TradingAgents v0.7.1 service over JSON stdin/stdout.
/// Defaults provider to <c>openai_compatible</c> configured via <c>LLM_BASE_URL</c>,
/// <c>LLM_API_KEY</c>, <c>LLM_MODEL</c>, <c>LLM_INPUT_USD_PER_1M</c>, and <c>LLM_OUTPUT_USD_PER_1M</c>.
/// Falls back cleanly to stub mode inside Python when unconfigured, and degrades safely
/// to TIMEOUT / INVALID on failure (never throwing unlogged errors or leaking secrets).
/// </summary>
public sealed class PythonTradingAgentsAdapter : ILlmAssessmentProvider
{
    public const string DefaultProvider = "openai_compatible";

    private readonly string _pythonExecutable;
    private readonly string _scriptPath;
    private readonly TimeSpan _timeout;
    private readonly bool _forceStub;
    private readonly bool _requireLive;
    private readonly IReadOnlyDictionary<string, string?>? _environmentOverrides;

    public PythonTradingAgentsAdapter(
        string? pythonExecutable = null,
        string? scriptPath = null,
        TimeSpan? timeout = null,
        bool forceStub = false,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null,
        bool requireLive = false)
    {
        var repoRoot = PythonXgBoostSignalGenerator.FindRepoRoot();
        _pythonExecutable = pythonExecutable ?? Path.Combine(repoRoot, "python", ".venv", "bin", "python");
        _scriptPath = scriptPath ?? Path.Combine(repoRoot, "python", "trading_agents_service", "cli.py");
        _timeout = timeout ?? TimeSpan.FromMinutes(2);
        _forceStub = forceStub;
        _requireLive = requireLive;
        _environmentOverrides = environmentOverrides;
    }

    public async Task<LlmAssessmentResult> AssessAsync(
        Guid runId,
        string symbol,
        DateTimeOffset asOfUtc,
        IReadOnlyList<NewsItem> newsItemsAsOf,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(newsItemsAsOf);
        var normalizedAsOf = UtcTimestamp.NormalizeUtc(asOfUtc);
        var asOfText = UtcTimestamp.FormatCanonicalUtc(normalizedAsOf);
        var normalizedSym = symbol.Trim().ToUpperInvariant();
        var provider = NormalizeProvider(GetEnv("LLM_PROVIDER"));
        var baseUrl = GetEnv("LLM_BASE_URL");
        var model = GetEnv("LLM_MODEL");
        var endpointHost = ExtractEndpointHost(provider, baseUrl);
        var (inPrice, outPrice) = TryReadPricing();
        var knownSecrets = CollectConfiguredSecrets();

        var payload = new
        {
            run_id = runId.ToString("D"),
            symbol = normalizedSym,
            as_of = asOfText,
            trade_date = normalizedAsOf.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            force_stub = _forceStub,
            require_live = _requireLive,
            news_items = newsItemsAsOf.Select(n => new
            {
                id = n.Id,
                published_at = UtcTimestamp.FormatCanonicalUtc(n.PublishedAtUtc),
                available_at = UtcTimestamp.FormatCanonicalUtc(n.AvailableAtUtc),
                source = n.Source,
                symbols = n.Symbols,
                title = n.Title,
                content = n.Content
            }).ToArray()
        };

        try
        {
            var psi = BuildProcessStartInfo();
            psi.ArgumentList.Add(_scriptPath);

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start Python TradingAgents process '{_pythonExecutable}'.");

            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(payload)).ConfigureAwait(false);
            process.StandardInput.Close();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            string stdout;
            string stderr;
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                stdout = await stdoutTask.ConfigureAwait(false);
                stderr = SecretRedactor.Redact(await stderrTask.ConfigureAwait(false), knownSecrets);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                var msg = $"TradingAgents timed out after {_timeout.TotalSeconds:F0}s.";
                return BuildDegraded(runId, normalizedSym, asOfText, provider, endpointHost, model, inPrice, outPrice, "TIMEOUT", msg, newsItemsAsOf);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                throw;
            }

            if (process.ExitCode != 0)
            {
                var errMsg = $"TradingAgents exited with code {process.ExitCode}: {stderr.Trim()}";
                return BuildDegraded(runId, normalizedSym, asOfText, provider, endpointHost, model, inPrice, outPrice, "INVALID", errMsg, newsItemsAsOf);
            }

            var dto = JsonSerializer.Deserialize<AdapterResponseDto>(stdout);
            if (dto is null || string.IsNullOrWhiteSpace(dto.Stance) || string.IsNullOrWhiteSpace(dto.Status))
            {
                return BuildDegraded(runId, normalizedSym, asOfText, provider, endpointHost, model, inPrice, outPrice, "INVALID", "TradingAgents returned malformed JSON.", newsItemsAsOf);
            }

            var rawOutput = dto.RawOutput is null ? null : SecretRedactor.Redact(dto.RawOutput, knownSecrets);
            var effectiveProvider = !string.IsNullOrWhiteSpace(dto.Provider)
                ? dto.Provider.Trim()
                : (dto.IsStub ? "stub" : provider);
            var effectiveHost = !string.IsNullOrWhiteSpace(dto.EndpointHost)
                ? dto.EndpointHost.Trim()
                : (dto.IsStub ? "stub" : endpointHost);
            var effectiveInPrice = dto.InputUsdPer1M ?? (dto.IsStub ? 0m : inPrice);
            var effectiveOutPrice = dto.OutputUsdPer1M ?? (dto.IsStub ? 0m : outPrice);

            var assessment = new LlmAssessment(
                RunId: runId,
                Symbol: normalizedSym,
                AsOf: asOfText,
                Stance: dto.Stance,
                Reasons: (dto.Reasons ?? Array.Empty<string>()).Select(r => SecretRedactor.Redact(r, knownSecrets)).ToArray(),
                SourceIds: dto.SourceIds ?? Array.Empty<string>(),
                Model: dto.Model ?? model ?? "unknown",
                PromptVersion: dto.PromptVersion ?? "ta-v0.7.1",
                CostUsd: Math.Max(0m, dto.CostUsd),
                Status: dto.Status,
                EndpointHost: effectiveHost,
                InputUsdPer1M: effectiveInPrice,
                OutputUsdPer1M: effectiveOutPrice);

            return new LlmAssessmentResult(assessment, dto.IsStub, effectiveProvider, rawOutput);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var redacted = SecretRedactor.Redact($"{ex.GetType().Name}: {ex.Message}", knownSecrets);
            return BuildDegraded(runId, normalizedSym, asOfText, provider, endpointHost, model, inPrice, outPrice, "INVALID", redacted, newsItemsAsOf);
        }
    }

    public async Task<LlmSmokeTestResult> RunSmokeTestAsync(CancellationToken ct = default)
    {
        var provider = NormalizeProvider(GetEnv("LLM_PROVIDER"));
        var baseUrl = GetEnv("LLM_BASE_URL");
        var model = GetEnv("LLM_MODEL");
        var endpointHost = ExtractEndpointHost(provider, baseUrl);
        var (inPrice, outPrice) = TryReadPricing();
        var knownSecrets = CollectConfiguredSecrets();

        try
        {
            var psi = BuildProcessStartInfo();
            psi.ArgumentList.Add(_scriptPath);
            psi.ArgumentList.Add("--smoke-test");

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start Python TradingAgents process '{_pythonExecutable}'.");
            process.StandardInput.Close();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            string stdout;
            string stderr;
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                stdout = await stdoutTask.ConfigureAwait(false);
                stderr = SecretRedactor.Redact(await stderrTask.ConfigureAwait(false), knownSecrets);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return BuildFailedSmokeTest(provider, endpointHost, model, inPrice, outPrice, $"Smoke test timed out after {_timeout.TotalSeconds:F0}s.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                throw;
            }

            if (string.IsNullOrWhiteSpace(stdout))
            {
                return BuildFailedSmokeTest(provider, endpointHost, model, inPrice, outPrice, $"Smoke test produced no JSON output (exit {process.ExitCode}): {stderr.Trim()}");
            }

            var dto = JsonSerializer.Deserialize<SmokeTestResponseDto>(stdout);
            if (dto is null)
            {
                return BuildFailedSmokeTest(provider, endpointHost, model, inPrice, outPrice, "Smoke test returned malformed JSON.");
            }

            return new LlmSmokeTestResult(
                Ok: dto.Ok && process.ExitCode == 0,
                Provider: dto.Provider ?? provider,
                EndpointHost: dto.EndpointHost ?? endpointHost,
                Model: dto.Model ?? model ?? "unset",
                InputUsdPer1M: dto.InputUsdPer1M ?? inPrice,
                OutputUsdPer1M: dto.OutputUsdPer1M ?? outPrice,
                QuickBaseUrlVerified: dto.QuickBaseUrlVerified,
                DeepBaseUrlVerified: dto.DeepBaseUrlVerified,
                ToolCallingOk: dto.ToolCallingOk,
                ToolCallingDetail: SecretRedactor.Redact(dto.ToolCallingDetail ?? string.Empty, knownSecrets),
                StructuredOutputOk: dto.StructuredOutputOk,
                StructuredOutputDetail: SecretRedactor.Redact(dto.StructuredOutputDetail ?? string.Empty, knownSecrets),
                InputTokens: dto.InputTokens,
                OutputTokens: dto.OutputTokens,
                CostUsd: Math.Max(0m, dto.CostUsd),
                Errors: (dto.Errors ?? Array.Empty<string>()).Select(e => SecretRedactor.Redact(e, knownSecrets)).ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var redacted = SecretRedactor.Redact($"{ex.GetType().Name}: {ex.Message}", knownSecrets);
            return BuildFailedSmokeTest(provider, endpointHost, model, inPrice, outPrice, redacted);
        }
    }

    private ProcessStartInfo BuildProcessStartInfo()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _pythonExecutable,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (_environmentOverrides is not null)
        {
            foreach (var (key, value) in _environmentOverrides)
            {
                if (value is null)
                {
                    psi.Environment.Remove(key);
                }
                else
                {
                    psi.Environment[key] = value;
                }
            }
        }

        return psi;
    }

    private string? GetEnv(string key)
    {
        if (_environmentOverrides is not null && _environmentOverrides.TryGetValue(key, out var overrideValue))
        {
            return overrideValue;
        }

        return Environment.GetEnvironmentVariable(key);
    }

    private static string NormalizeProvider(string? raw)
    {
        var norm = (raw ?? string.Empty).Trim().ToLowerInvariant().Replace("-", "_", StringComparison.Ordinal);
        return string.IsNullOrEmpty(norm) ? DefaultProvider : norm;
    }

    public static string ExtractEndpointHost(string provider, string? baseUrl)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.Host.Contains(':', StringComparison.Ordinal) && !uri.Host.StartsWith('[')
                ? $"[{uri.Host}]"
                : uri.Host;
            return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
        }

        return provider switch
        {
            "openai" => "api.openai.com",
            "anthropic" => "api.anthropic.com",
            "google" => "generativelanguage.googleapis.com",
            _ => provider
        };
    }

    private (decimal? InputUsdPer1M, decimal? OutputUsdPer1M) TryReadPricing() =>
        (TryParseNonNegativeDecimal(GetEnv("LLM_INPUT_USD_PER_1M")), TryParseNonNegativeDecimal(GetEnv("LLM_OUTPUT_USD_PER_1M")));

    private static decimal? TryParseNonNegativeDecimal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (decimal.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0m)
        {
            return value;
        }

        return null;
    }

    private static LlmAssessmentResult BuildDegraded(
        Guid runId,
        string symbol,
        string asOfText,
        string provider,
        string endpointHost,
        string? model,
        decimal? inPrice,
        decimal? outPrice,
        string status,
        string reason,
        IReadOnlyList<NewsItem> news)
    {
        var assessment = new LlmAssessment(
            runId,
            symbol,
            asOfText,
            Stance: "OPPOSE",
            Reasons: [reason],
            SourceIds: news.Select(n => n.Id).ToArray(),
            Model: string.IsNullOrWhiteSpace(model) ? "degraded" : model.Trim(),
            PromptVersion: "ta-v0.7.1-error",
            CostUsd: 0m,
            Status: status,
            EndpointHost: endpointHost,
            InputUsdPer1M: inPrice,
            OutputUsdPer1M: outPrice);

        return new LlmAssessmentResult(assessment, IsStub: false, provider, $"[{status}] {reason}");
    }

    private static LlmSmokeTestResult BuildFailedSmokeTest(
        string provider,
        string endpointHost,
        string? model,
        decimal? inPrice,
        decimal? outPrice,
        string error) =>
        new(
            Ok: false,
            Provider: provider,
            EndpointHost: endpointHost,
            Model: string.IsNullOrWhiteSpace(model) ? "unset" : model.Trim(),
            InputUsdPer1M: inPrice,
            OutputUsdPer1M: outPrice,
            QuickBaseUrlVerified: false,
            DeepBaseUrlVerified: false,
            ToolCallingOk: false,
            ToolCallingDetail: string.Empty,
            StructuredOutputOk: false,
            StructuredOutputDetail: string.Empty,
            InputTokens: 0,
            OutputTokens: 0,
            CostUsd: 0m,
            Errors: [error]);

    private string?[] CollectConfiguredSecrets()
    {
        var secrets = new List<string?>
        {
            GetEnv("LLM_API_KEY"),
            GetEnv("OPENAI_COMPATIBLE_API_KEY"),
            GetEnv("OPENAI_API_KEY"),
            GetEnv("ANTHROPIC_API_KEY"),
            GetEnv("GOOGLE_API_KEY")
        };

        var baseUrl = GetEnv("LLM_BASE_URL");
        if (!string.IsNullOrWhiteSpace(baseUrl)
            && Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                foreach (var part in uri.UserInfo.Split(':', StringSplitOptions.RemoveEmptyEntries))
                {
                    secrets.Add(part);
                    var decoded = Uri.UnescapeDataString(part);
                    if (!string.Equals(decoded, part, StringComparison.Ordinal))
                    {
                        secrets.Add(decoded);
                    }
                }
            }

            if (!string.IsNullOrEmpty(uri.Query) && uri.Query.Length > 1)
            {
                var q = uri.Query[1..];
                secrets.Add(q);
                var decodedQ = Uri.UnescapeDataString(q);
                if (!string.Equals(decodedQ, q, StringComparison.Ordinal))
                {
                    secrets.Add(decodedQ);
                }
            }
        }

        return secrets.ToArray();
    }

    private sealed class AdapterResponseDto
    {
        [JsonPropertyName("stance")]
        public string? Stance { get; set; }

        [JsonPropertyName("reasons")]
        public string[]? Reasons { get; set; }

        [JsonPropertyName("source_ids")]
        public string[]? SourceIds { get; set; }

        [JsonPropertyName("provider")]
        public string? Provider { get; set; }

        [JsonPropertyName("endpoint_host")]
        public string? EndpointHost { get; set; }

        [JsonPropertyName("model")]
        public string? Model { get; set; }

        [JsonPropertyName("prompt_version")]
        public string? PromptVersion { get; set; }

        [JsonPropertyName("input_usd_per_1m")]
        public decimal? InputUsdPer1M { get; set; }

        [JsonPropertyName("output_usd_per_1m")]
        public decimal? OutputUsdPer1M { get; set; }

        [JsonPropertyName("cost_usd")]
        public decimal CostUsd { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("is_stub")]
        public bool IsStub { get; set; }

        [JsonPropertyName("raw_output")]
        public string? RawOutput { get; set; }
    }

    private sealed class SmokeTestResponseDto
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("provider")]
        public string? Provider { get; set; }

        [JsonPropertyName("endpoint_host")]
        public string? EndpointHost { get; set; }

        [JsonPropertyName("model")]
        public string? Model { get; set; }

        [JsonPropertyName("input_usd_per_1m")]
        public decimal? InputUsdPer1M { get; set; }

        [JsonPropertyName("output_usd_per_1m")]
        public decimal? OutputUsdPer1M { get; set; }

        [JsonPropertyName("quick_base_url_verified")]
        public bool QuickBaseUrlVerified { get; set; }

        [JsonPropertyName("deep_base_url_verified")]
        public bool DeepBaseUrlVerified { get; set; }

        [JsonPropertyName("tool_calling_ok")]
        public bool ToolCallingOk { get; set; }

        [JsonPropertyName("tool_calling_detail")]
        public string? ToolCallingDetail { get; set; }

        [JsonPropertyName("structured_output_ok")]
        public bool StructuredOutputOk { get; set; }

        [JsonPropertyName("structured_output_detail")]
        public string? StructuredOutputDetail { get; set; }

        [JsonPropertyName("input_tokens")]
        public int InputTokens { get; set; }

        [JsonPropertyName("output_tokens")]
        public int OutputTokens { get; set; }

        [JsonPropertyName("cost_usd")]
        public decimal CostUsd { get; set; }

        [JsonPropertyName("errors")]
        public string[]? Errors { get; set; }
    }
}
