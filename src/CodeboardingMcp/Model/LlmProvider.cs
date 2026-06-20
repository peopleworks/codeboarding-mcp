using System.Text.Json.Serialization;

namespace CodeboardingMcp.Model;

/// <summary>
/// Which LLM backend CodeBoarding should use for a given repo.
/// Designed as a generic provider so adding DeepSeek / any OpenAI-compatible
/// endpoint is just configuration — no code change.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LlmKind>))]
public enum LlmKind
{
    /// <summary>Fully local via Ollama — nothing leaves the machine. Safe for private/client repos.</summary>
    Ollama,

    /// <summary>Anthropic Claude — higher quality, but sends code to the cloud. Public repos only.</summary>
    Anthropic,

    /// <summary>Any OpenAI-compatible endpoint (DeepSeek, OpenRouter, LiteLLM, …) via base URL + key.</summary>
    OpenAiCompatible,
}

/// <summary>
/// Per-repo LLM configuration, persisted in the repo's <c>.codeboarding/.manifest.json</c>.
/// </summary>
public sealed class LlmProvider
{
    public LlmKind Kind { get; set; } = LlmKind.Ollama;

    /// <summary>Model name, e.g. <c>qwen2.5-coder:7b</c>, <c>claude-...</c>, <c>deepseek-chat</c>. Maps to CodeBoarding's AGENT_MODEL.</summary>
    public string Model { get; set; } = "qwen2.5-coder:7b";

    /// <summary>Optional cheaper model for parsing/extraction (CodeBoarding's PARSING_MODEL). Falls back to <see cref="Model"/> when null.</summary>
    public string? ParsingModel { get; set; }

    /// <summary>Endpoint base URL. Ollama default is <c>http://localhost:11434</c>; required for OpenAI-compatible.</summary>
    public string? BaseUrl { get; set; } = "http://localhost:11434";

    /// <summary>
    /// Name of the environment variable that holds the API key (e.g. <c>ANTHROPIC_API_KEY</c>,
    /// <c>DEEPSEEK_API_KEY</c>). The key value itself is never written to the manifest.
    /// </summary>
    public string? ApiKeyEnv { get; set; }
}
