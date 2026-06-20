using CodeboardingMcp.Model;

namespace CodeboardingMcp.Llm;

/// <summary>
/// Translates a repo's <see cref="LlmProvider"/> into the exact environment variables
/// CodeBoarding reads (see its <c>agents/llm_config.py</c>).
///
/// CodeBoarding selects a provider purely by which env var is present, and ERRORS if more
/// than one provider is selected. So callers must scrub <see cref="SelectionVars"/> from the
/// child process first, then apply only <see cref="Resolved.Set"/> — guaranteeing exactly one
/// provider is active regardless of what the host shell has exported.
/// </summary>
public static class ProviderEnvironment
{
    /// <summary>Every env var CodeBoarding inspects to select a provider or pick a model.</summary>
    public static readonly string[] SelectionVars =
    {
        "OPENAI_API_KEY", "OPENAI_BASE_URL",
        "VERCEL_API_KEY", "VERCEL_BASE_URL",
        "ANTHROPIC_API_KEY",
        "GOOGLE_API_KEY",
        "AWS_BEARER_TOKEN_BEDROCK",
        "CEREBRAS_API_KEY",
        "OLLAMA_BASE_URL", "OLLAMA_HOST", "OLLAMA_API_KEY",
        "DEEPSEEK_API_KEY", "DEEPSEEK_BASE_URL",
        "GLM_API_KEY", "GLM_BASE_URL",
        "KIMI_API_KEY", "KIMI_BASE_URL",
        "OPENROUTER_API_KEY", "OPENROUTER_BASE_URL",
        "LITELLM_BASE_URL", "LITELLM_API_KEY",
        "AGENT_MODEL", "PARSING_MODEL",
    };

    public sealed record Resolved(Dictionary<string, string> Set, string Summary);

    public static Resolved Build(LlmProvider llm)
    {
        var set = new Dictionary<string, string>(StringComparer.Ordinal);
        var agentModel = llm.Model;
        var parsingModel = string.IsNullOrWhiteSpace(llm.ParsingModel) ? llm.Model : llm.ParsingModel!;
        string? endpoint = null;

        switch (llm.Kind)
        {
            case LlmKind.Ollama:
                endpoint = string.IsNullOrWhiteSpace(llm.BaseUrl) ? "http://localhost:11434" : llm.BaseUrl!;
                set["OLLAMA_BASE_URL"] = endpoint;
                // OLLAMA_API_KEY only matters for Ollama Cloud; honor it if the user named a key env.
                var ollamaKey = ReadKey(llm.ApiKeyEnv);
                if (ollamaKey is not null) set["OLLAMA_API_KEY"] = ollamaKey;
                break;

            case LlmKind.Anthropic:
                var anthKeyEnv = string.IsNullOrWhiteSpace(llm.ApiKeyEnv) ? "ANTHROPIC_API_KEY" : llm.ApiKeyEnv!;
                var anthKey = ReadKey(anthKeyEnv)
                    ?? throw new InvalidOperationException(
                        $"Anthropic selected but env var '{anthKeyEnv}' holds no API key.");
                set["ANTHROPIC_API_KEY"] = anthKey;
                break;

            case LlmKind.OpenAiCompatible:
                if (string.IsNullOrWhiteSpace(llm.BaseUrl))
                    throw new InvalidOperationException("OpenAI-compatible provider requires a baseUrl (e.g. https://api.deepseek.com/v1).");
                endpoint = llm.BaseUrl!;
                set["OPENAI_BASE_URL"] = endpoint;
                // Keyless local endpoints are valid; CodeBoarding falls back to a placeholder.
                set["OPENAI_API_KEY"] = ReadKey(llm.ApiKeyEnv) ?? "no-key-required";
                break;
        }

        set["AGENT_MODEL"] = agentModel;
        set["PARSING_MODEL"] = parsingModel;

        var summary = endpoint is null
            ? $"{llm.Kind} · model={agentModel}"
            : $"{llm.Kind} · model={agentModel} · endpoint={endpoint}";
        return new Resolved(set, summary);
    }

    private static string? ReadKey(string? envName)
    {
        if (string.IsNullOrWhiteSpace(envName)) return null;
        var v = Environment.GetEnvironmentVariable(envName);
        return string.IsNullOrEmpty(v) ? null : v;
    }
}
