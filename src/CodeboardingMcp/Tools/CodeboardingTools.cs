using System.ComponentModel;
using System.Text.Json;
using CodeboardingMcp.CodeBoarding;
using CodeboardingMcp.Drift;
using CodeboardingMcp.Model;
using ModelContextProtocol.Server;

namespace CodeboardingMcp.Tools;

/// <summary>
/// MCP tools that wrap the CodeBoarding CLI as "living architecture docs": cheap drift detection,
/// on-demand (re)mapping, and reading the generated map back for a RAG/agent.
/// </summary>
[McpServerToolType]
public class CodeboardingTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private const int SampleCap = 25;

    [McpServerTool(Name = "codeboarding_status")]
    [Description("Cheaply check (no LLM) whether a repo's CodeBoarding architecture map is stale. " +
                 "Compares the current code's architectural surface against the last map and returns a drift " +
                 "score plus a recommendation. Call this before codeboarding_map to avoid needless expensive runs.")]
    public static string Status(
        [Description("Absolute path to the local repository to inspect.")] string repoPath)
    {
        if (!TryValidateRepo(repoPath, out var error))
            return Err(error);

        var manifest = RepoManifest.Load(repoPath);
        var hadManifest = File.Exists(RepoManifest.ManifestPath(repoPath));
        var current = Fingerprint.Compute(repoPath, manifest);
        var drift = DriftCalculator.Compare(manifest.ComponentHashes, current, manifest.DriftThreshold, hadManifest);

        var recommendation = drift.NeverMapped
            ? "Run codeboarding_map with mode=\"full\"."
            : drift.Stale
                ? "Run codeboarding_map with mode=\"incremental\"."
                : "Up to date — no remap needed.";

        return Ok(new
        {
            repoPath,
            stale = drift.Stale,
            neverMapped = drift.NeverMapped,
            driftScore = Math.Round(drift.Score, 4),
            threshold = drift.Threshold,
            reason = drift.Reason,
            recommendation,
            lastMappedUtc = manifest.LastMappedUtc,
            provider = $"{manifest.Llm.Kind} · {manifest.Llm.Model}",
            totalComponents = drift.TotalComponents,
            added = Sample(drift.Added),
            removed = Sample(drift.Removed),
            changed = Sample(drift.Changed),
        });
    }

    [McpServerTool(Name = "codeboarding_map")]
    [Description("Generate or update the CodeBoarding architecture map for a repo (writes analysis.json " +
                 "to <repo>/.codeboarding/). Expensive: invokes an LLM. mode=\"auto\" (default) picks " +
                 "full when never mapped, otherwise incremental. The repo's LLM provider comes from its manifest " +
                 "(set via codeboarding_configure). On success the drift baseline is updated.")]
    public static async Task<string> Map(
        [Description("Absolute path to the local repository to map.")] string repoPath,
        [Description("\"auto\" (default), \"full\", or \"incremental\".")] string mode = "auto",
        [Description("Force full reanalysis, skipping cached static analysis (only with full).")] bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryValidateRepo(repoPath, out var error))
            return Err(error);

        var manifest = RepoManifest.Load(repoPath);
        var hadManifest = File.Exists(RepoManifest.ManifestPath(repoPath));

        // Compute the fresh fingerprint now; persist it only after a successful run so the next
        // status compares against what we actually mapped.
        var current = Fingerprint.Compute(repoPath, manifest);
        var drift = DriftCalculator.Compare(manifest.ComponentHashes, current, manifest.DriftThreshold, hadManifest);

        var resolvedMode = mode.ToLowerInvariant() switch
        {
            "full" => "full",
            "incremental" => "incremental",
            "auto" => drift.NeverMapped ? "full" : "incremental",
            _ => null!,
        };
        if (resolvedMode is null)
            return Err($"Invalid mode '{mode}'. Use auto, full, or incremental.");

        RunResult run;
        try
        {
            run = await CodeboardingRunner.RunAsync(repoPath, resolvedMode, manifest, force, cancellationToken);
        }
        catch (Exception ex)
        {
            return Err($"Failed to launch CodeBoarding: {ex.Message}");
        }

        // The local CLI exits 0 but the real artifact is analysis.json — only treat the run as a
        // success (and move the drift baseline) when that file was actually written.
        var producedAnalysis = AnalysisReader.HasAnalysis(repoPath);
        var success = run.Success && producedAnalysis;

        if (success)
        {
            manifest.ComponentHashes = new Dictionary<string, string>(current, StringComparer.Ordinal);
            manifest.Fingerprint = Fingerprint.Overall(current);
            manifest.LastMappedUtc = DateTimeOffset.UtcNow;
            manifest.Save(repoPath);
        }

        return Ok(new
        {
            repoPath,
            success,
            mode = resolvedMode,
            exitCode = run.ExitCode,
            producedAnalysis,
            analysisJson = AnalysisReader.AnalysisPath(repoPath),
            provider = run.ProviderSummary,
            cli = run.Cli,
            driftThatTriggered = Math.Round(drift.Score, 4),
            outputDir = Path.Combine(repoPath, ".codeboarding"),
            baselineUpdated = success,
            note = run.Success && !producedAnalysis
                ? "CLI exited 0 but no analysis.json was produced — baseline not updated."
                : null,
            log = Tail(run.OutputTail),
        });
    }

    [McpServerTool(Name = "codeboarding_get")]
    [Description("Read the generated CodeBoarding map back as markdown (for a RAG or to answer questions). " +
                 "Parses <repo>/.codeboarding/analysis.json — the artifact the local CLI emits. With no section, " +
                 "returns the overview (description + component list + a rebuilt mermaid graph); with a component " +
                 "name, returns just that component's description and its relations.")]
    public static string Get(
        [Description("Absolute path to the local repository.")] string repoPath,
        [Description("Optional component name to drill into (case-insensitive). Omit for the full overview.")] string? section = null)
    {
        if (!TryValidateRepo(repoPath, out var error))
            return Err(error);

        var dir = Path.Combine(repoPath, ".codeboarding");
        if (!Directory.Exists(dir))
            return Err("No .codeboarding/ directory yet — run codeboarding_map first.");

        if (!AnalysisReader.HasAnalysis(repoPath))
            return Err("No analysis.json found in .codeboarding/ — run codeboarding_map first.");

        AnalysisReader.Analysis analysis;
        try
        {
            analysis = AnalysisReader.Parse(repoPath);
        }
        catch (Exception ex)
        {
            return Err($"Could not parse analysis.json: {ex.Message}");
        }

        if (!string.IsNullOrWhiteSpace(section))
        {
            var doc = AnalysisReader.RenderComponent(analysis, section);
            if (doc is null)
            {
                var names = AnalysisReader.ComponentNames(analysis);
                return Err($"Component '{section}' not found. Available: {string.Join(", ", names)}");
            }
            return Cap(doc);
        }

        return Cap(AnalysisReader.RenderOverview(analysis));
    }

    [McpServerTool(Name = "codeboarding_configure")]
    [Description("Set a repo's LLM provider for mapping, persisted in its manifest. Use kind=\"ollama\" " +
                 "(local, private/client repos), \"anthropic\" (cloud, public repos), or \"openai-compatible\" " +
                 "(DeepSeek/OpenRouter/LiteLLM via baseUrl + apiKeyEnv). API keys are read from the named env var, " +
                 "never stored.")]
    public static string Configure(
        [Description("Absolute path to the local repository.")] string repoPath,
        [Description("Provider kind: \"ollama\", \"anthropic\", or \"openai-compatible\".")] string kind,
        [Description("Model name, e.g. qwen2.5-coder:7b, claude-sonnet-4-6, deepseek-chat.")] string model,
        [Description("Endpoint base URL (required for ollama and openai-compatible).")] string? baseUrl = null,
        [Description("Name of the env var holding the API key (e.g. ANTHROPIC_API_KEY, DEEPSEEK_API_KEY).")] string? apiKeyEnv = null,
        [Description("Optional drift threshold 0..1 (fraction of components that must change to trigger a remap).")] double? driftThreshold = null,
        [Description("Optional CodeBoarding diagram depth level.")] int? depthLevel = null)
    {
        if (!TryValidateRepo(repoPath, out var error))
            return Err(error);

        LlmKind parsedKind = kind.Replace("-", "").Replace("_", "").ToLowerInvariant() switch
        {
            "ollama" => LlmKind.Ollama,
            "anthropic" => LlmKind.Anthropic,
            "openaicompatible" or "openai" or "deepseek" => LlmKind.OpenAiCompatible,
            _ => (LlmKind)(-1),
        };
        if ((int)parsedKind == -1)
            return Err($"Invalid kind '{kind}'. Use ollama, anthropic, or openai-compatible.");

        var manifest = RepoManifest.Load(repoPath);
        manifest.Llm.Kind = parsedKind;
        manifest.Llm.Model = model;
        if (baseUrl is not null) manifest.Llm.BaseUrl = baseUrl;
        if (apiKeyEnv is not null) manifest.Llm.ApiKeyEnv = apiKeyEnv;
        if (driftThreshold is { } dt) manifest.DriftThreshold = Math.Clamp(dt, 0, 1);
        if (depthLevel is { } dl) manifest.DepthLevel = dl;
        manifest.Save(repoPath);

        return Ok(new
        {
            repoPath,
            configured = true,
            provider = new { kind = parsedKind.ToString(), model = manifest.Llm.Model, baseUrl = manifest.Llm.BaseUrl, apiKeyEnv = manifest.Llm.ApiKeyEnv },
            driftThreshold = manifest.DriftThreshold,
            depthLevel = manifest.DepthLevel,
            manifest = RepoManifest.ManifestPath(repoPath),
        });
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static bool TryValidateRepo(string repoPath, out string error)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            error = "repoPath is required.";
            return false;
        }
        if (!Path.IsPathRooted(repoPath))
        {
            error = $"repoPath must be an absolute path (got '{repoPath}').";
            return false;
        }
        if (!Directory.Exists(repoPath))
        {
            error = $"Directory not found: {repoPath}";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static IReadOnlyList<string> Sample(IReadOnlyList<string> items) =>
        items.Count <= SampleCap ? items : items.Take(SampleCap).Append($"… (+{items.Count - SampleCap} more)").ToList();

    private const int DocCap = 60_000;

    private static string Cap(string text) =>
        text.Length <= DocCap ? text : text[..DocCap] + "\n\n… (truncated)";

    private static string Tail(string log)
    {
        if (string.IsNullOrWhiteSpace(log)) return string.Empty;
        var lines = log.Split('\n');
        return lines.Length <= 40 ? log : string.Join('\n', lines[^40..]);
    }

    private static string Ok(object payload) => JsonSerializer.Serialize(payload, Json);

    private static string Err(string message) => JsonSerializer.Serialize(new { error = message }, Json);
}
