using System.Text;
using System.Text.Json;

namespace CodeboardingMcp.CodeBoarding;

/// <summary>
/// Reads and renders CodeBoarding's <c>analysis.json</c> — the artifact the local CLI actually
/// emits (it does <b>not</b> write the markdown/mermaid that the hosted service / GitHub Action does).
/// Top-level keys: <c>metadata, description, files, methods_index, components, components_relations</c>.
/// Each component has <c>name</c> + <c>description</c>; each relation has
/// <c>src_name / dst_name / relation</c>. We rebuild a markdown summary + a mermaid graph from those.
/// </summary>
public static class AnalysisReader
{
    public static string AnalysisPath(string repoPath) =>
        Path.Combine(repoPath, ".codeboarding", "analysis.json");

    /// <summary>True when a parseable analysis.json with at least a description or components exists.</summary>
    public static bool HasAnalysis(string repoPath)
    {
        var path = AnalysisPath(repoPath);
        if (!File.Exists(path)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   (root.TryGetProperty("description", out _) ||
                    root.TryGetProperty("components", out _));
        }
        catch
        {
            return false;
        }
    }

    public sealed record Component(string Name, string Description);
    public sealed record Relation(string Src, string Dst, string Kind);

    public sealed record Analysis(string Description, IReadOnlyList<Component> Components, IReadOnlyList<Relation> Relations);

    public static Analysis Parse(string repoPath)
    {
        var path = AnalysisPath(repoPath);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;

        var description = Str(root, "description");

        var components = new List<Component>();
        if (root.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in comps.EnumerateArray())
            {
                var name = Str(c, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                components.Add(new Component(name, Str(c, "description")));
            }
        }

        var relations = new List<Relation>();
        if (root.TryGetProperty("components_relations", out var rels) && rels.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rels.EnumerateArray())
            {
                var src = Str(r, "src_name");
                var dst = Str(r, "dst_name");
                if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst)) continue;
                relations.Add(new Relation(src, dst, Str(r, "relation")));
            }
        }

        return new Analysis(description, components, relations);
    }

    /// <summary>Full overview: description + component list + a mermaid graph rebuilt from the relations.</summary>
    public static string RenderOverview(Analysis a)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# CodeBoarding architecture map");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(a.Description))
        {
            sb.AppendLine(a.Description.Trim());
            sb.AppendLine();
        }

        sb.AppendLine($"## Components ({a.Components.Count})");
        sb.AppendLine();
        if (a.Components.Count == 0)
            sb.AppendLine("_None found._");
        foreach (var c in a.Components)
        {
            sb.AppendLine($"### {c.Name}");
            sb.AppendLine(string.IsNullOrWhiteSpace(c.Description) ? "_(no description)_" : c.Description.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("## Relations");
        sb.AppendLine();
        if (a.Relations.Count == 0)
            sb.AppendLine("_None found._");
        else
        {
            sb.AppendLine("```mermaid");
            sb.Append(RenderMermaid(a));
            sb.AppendLine("```");
        }

        return sb.ToString();
    }

    /// <summary>A single component: its description plus the relations it participates in.</summary>
    public static string? RenderComponent(Analysis a, string section)
    {
        var c = a.Components.FirstOrDefault(x => x.Name.Equals(section, StringComparison.OrdinalIgnoreCase));
        if (c is null) return null;

        var sb = new StringBuilder();
        sb.AppendLine($"# {c.Name}");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(c.Description) ? "_(no description)_" : c.Description.Trim());
        sb.AppendLine();

        var outgoing = a.Relations.Where(r => r.Src.Equals(c.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var incoming = a.Relations.Where(r => r.Dst.Equals(c.Name, StringComparison.OrdinalIgnoreCase)).ToList();

        if (outgoing.Count > 0)
        {
            sb.AppendLine("## Outgoing");
            foreach (var r in outgoing)
                sb.AppendLine($"- {DescribeRelation(r)} **{r.Dst}**");
            sb.AppendLine();
        }
        if (incoming.Count > 0)
        {
            sb.AppendLine("## Incoming");
            foreach (var r in incoming)
                sb.AppendLine($"- **{r.Src}** {DescribeRelation(r)} this");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static IReadOnlyList<string> ComponentNames(Analysis a) =>
        a.Components.Select(c => c.Name).ToList();

    private static string RenderMermaid(Analysis a)
    {
        // Assign stable, mermaid-safe ids; component names can contain spaces/punctuation.
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string IdFor(string name)
        {
            if (!ids.TryGetValue(name, out var id))
            {
                id = "C" + ids.Count;
                ids[name] = id;
            }
            return id;
        }

        var sb = new StringBuilder();
        sb.AppendLine("graph LR");

        // Declare nodes for every component plus any name referenced only by a relation.
        foreach (var c in a.Components)
            sb.AppendLine($"    {IdFor(c.Name)}[\"{Escape(c.Name)}\"]");
        foreach (var r in a.Relations)
        {
            if (!ids.ContainsKey(r.Src)) sb.AppendLine($"    {IdFor(r.Src)}[\"{Escape(r.Src)}\"]");
            if (!ids.ContainsKey(r.Dst)) sb.AppendLine($"    {IdFor(r.Dst)}[\"{Escape(r.Dst)}\"]");
        }

        foreach (var r in a.Relations)
        {
            var label = string.IsNullOrWhiteSpace(r.Kind) ? "" : $"|\"{Escape(r.Kind)}\"|";
            sb.AppendLine($"    {IdFor(r.Src)} -->{label} {IdFor(r.Dst)}");
        }
        return sb.ToString();
    }

    private static string DescribeRelation(Relation r) =>
        string.IsNullOrWhiteSpace(r.Kind) ? "→" : $"{r.Kind} →";

    private static string Escape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "'").Replace("\n", " ").Trim();

    private static string Str(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;
}
