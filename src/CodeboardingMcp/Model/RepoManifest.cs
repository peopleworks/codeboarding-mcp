using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeboardingMcp.Model;

/// <summary>
/// State persisted per target repo at <c>&lt;repo&gt;/.codeboarding/.manifest.json</c>.
/// Holds the last architectural fingerprint (so drift can be detected cheaply, without an LLM)
/// plus the per-repo LLM choice and drift threshold.
/// </summary>
public sealed class RepoManifest
{
    public int Version { get; set; } = 1;

    /// <summary>When the map was last (re)generated.</summary>
    public DateTimeOffset? LastMappedUtc { get; set; }

    /// <summary>Overall fingerprint of the architectural surface at last map.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Per-component signature hashes (relative path → hash) used to compute a drift score.</summary>
    public Dictionary<string, string> ComponentHashes { get; set; } = new();

    public LlmProvider Llm { get; set; } = new();

    /// <summary>Fraction of components that must change before the map is considered stale (0..1).</summary>
    public double DriftThreshold { get; set; } = 0.15;

    /// <summary>CodeBoarding diagram depth (<c>--depth-level</c>).</summary>
    public int DepthLevel { get; set; } = 2;

    /// <summary>Optional glob includes for fingerprint scope. Empty = built-in source defaults.</summary>
    public List<string> Include { get; set; } = new();

    /// <summary>Optional extra directory/glob excludes on top of the built-in ignore list.</summary>
    public List<string> Exclude { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string ManifestPath(string repoPath) =>
        Path.Combine(repoPath, ".codeboarding", ".manifest.json");

    /// <summary>Loads the manifest for a repo, or returns a fresh default if none exists yet.</summary>
    public static RepoManifest Load(string repoPath)
    {
        var path = ManifestPath(repoPath);
        if (!File.Exists(path))
            return new RepoManifest();

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<RepoManifest>(json, JsonOptions) ?? new RepoManifest();
        }
        catch
        {
            // A corrupt manifest should not block a remap — treat as "never mapped".
            return new RepoManifest();
        }
    }

    public void Save(string repoPath)
    {
        var dir = Path.Combine(repoPath, ".codeboarding");
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(ManifestPath(repoPath), json);
    }
}
