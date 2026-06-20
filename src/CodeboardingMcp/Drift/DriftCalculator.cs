namespace CodeboardingMcp.Drift;

public static class DriftCalculator
{
    /// <summary>
    /// Compares the last-mapped component hashes against the current ones and decides whether the
    /// architecture map is stale enough to be worth regenerating.
    /// </summary>
    public static DriftResult Compare(
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> current,
        double threshold,
        bool hadManifest)
    {
        if (!hadManifest || previous.Count == 0)
        {
            return new DriftResult(
                Stale: true, Score: 1.0, Threshold: threshold, NeverMapped: true,
                Added: current.Keys.ToList(), Removed: Array.Empty<string>(), Changed: Array.Empty<string>(),
                TotalComponents: current.Count,
                Reason: "No prior map — a full analysis is needed.");
        }

        var added = current.Keys.Where(k => !previous.ContainsKey(k)).OrderBy(k => k).ToList();
        var removed = previous.Keys.Where(k => !current.ContainsKey(k)).OrderBy(k => k).ToList();
        var changed = current.Keys
            .Where(k => previous.TryGetValue(k, out var h) && h != current[k])
            .OrderBy(k => k)
            .ToList();

        var union = new HashSet<string>(previous.Keys, StringComparer.Ordinal);
        union.UnionWith(current.Keys);

        var deltas = added.Count + removed.Count + changed.Count;
        var score = union.Count == 0 ? 0.0 : (double)deltas / union.Count;
        var stale = score >= threshold;

        var reason = stale
            ? $"Drift {score:P1} ≥ threshold {threshold:P1} ({deltas} of {union.Count} components changed)."
            : $"Drift {score:P1} < threshold {threshold:P1} — map is still fresh.";

        return new DriftResult(stale, score, threshold, false, added, removed, changed, union.Count, reason);
    }
}
