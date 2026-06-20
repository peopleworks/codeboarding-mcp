namespace CodeboardingMcp.Drift;

/// <summary>
/// Outcome of a cheap, no-LLM comparison between the repo's current architectural
/// fingerprint and the one stored at the last map.
/// </summary>
public sealed record DriftResult(
    bool Stale,
    double Score,
    double Threshold,
    bool NeverMapped,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Changed,
    int TotalComponents,
    string Reason);
