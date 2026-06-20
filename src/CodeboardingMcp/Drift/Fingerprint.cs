using System.Security.Cryptography;
using System.Text;
using CodeboardingMcp.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodeboardingMcp.Drift;

/// <summary>
/// Computes a per-component "architectural surface" fingerprint of a repo, cheaply and without
/// an LLM. Comparing two fingerprints yields a drift score that decides whether a re-map is worth
/// the expensive CodeBoarding run.
///
/// Signal per file:
/// <list type="bullet">
///   <item>C# (<c>.cs</c>): public/protected/internal type &amp; member signatures via Roslyn —
///   so comment/implementation edits do NOT count as drift, only API-surface changes.</item>
///   <item>Dependency manifests (csproj, package.json, requirements.txt, …): full content hash —
///   dependency changes are architectural.</item>
///   <item>Other source files: path-only hash — add/remove/rename counts, content edits do not.
///   (v1 limitation: true surface drift is C#-only.)</item>
/// </list>
/// </summary>
public static class Fingerprint
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", ".vscode", "bin", "obj", "node_modules", ".codeboarding",
        "dist", "build", "out", "target", "__pycache__", ".venv", "venv", "env",
        "packages", ".next", ".nuxt", "coverage", ".pytest_cache", ".mypy_cache",
    };

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".py", ".java", ".go",
        ".php", ".rs", ".rb", ".cpp", ".cc", ".cxx", ".h", ".hpp", ".kt", ".kts",
        ".swift", ".scala", ".m", ".mm", ".vb", ".fs",
    };

    private static readonly HashSet<string> DependencyFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "requirements.txt", "pyproject.toml", "go.mod", "Cargo.toml",
        "pom.xml", "build.gradle", "build.gradle.kts", "composer.json", "Gemfile",
        "Directory.Packages.props", "Directory.Build.props", "pnpm-workspace.yaml",
    };

    public static SortedDictionary<string, string> Compute(string repoPath, RepoManifest manifest)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in EnumerateFiles(repoPath, manifest))
        {
            var rel = Path.GetRelativePath(repoPath, file).Replace('\\', '/');
            var name = Path.GetFileName(file);
            var ext = Path.GetExtension(file);

            string sig;
            if (IsDependencyFile(name))
                sig = HashContent(file);
            else if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                sig = HashString(CSharpSurface(file));
            else
                sig = HashString(rel); // structural presence only

            result[rel] = sig;
        }
        return result;
    }

    /// <summary>Single combined hash over all component hashes (handy for a quick equality check).</summary>
    public static string Overall(IReadOnlyDictionary<string, string> components)
    {
        var sb = new StringBuilder();
        foreach (var kv in components.OrderBy(k => k.Key, StringComparer.Ordinal))
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
        return HashString(sb.ToString());
    }

    private static bool IsDependencyFile(string name) =>
        DependencyFiles.Contains(name)
        || name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumerateFiles(string root, RepoManifest manifest)
    {
        var ignored = new HashSet<string>(IgnoredDirs, StringComparer.OrdinalIgnoreCase);
        foreach (var ex in manifest.Exclude)
            ignored.Add(ex);

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch { continue; }
            foreach (var sd in subdirs)
            {
                if (!ignored.Contains(Path.GetFileName(sd)))
                    stack.Push(sd);
            }

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }
            foreach (var f in files)
            {
                var name = Path.GetFileName(f);
                if (IsDependencyFile(name) || CodeExtensions.Contains(Path.GetExtension(f)))
                    yield return f;
            }
        }
    }

    private static string CSharpSurface(string file)
    {
        try
        {
            var code = File.ReadAllText(file);
            var root = CSharpSyntaxTree.ParseText(code).GetRoot();
            var sb = new StringBuilder();

            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case TypeDeclarationSyntax t:
                        sb.Append("T:").Append(t.Keyword.Text).Append(' ').Append(t.Identifier.Text);
                        if (t.TypeParameterList is not null) sb.Append(t.TypeParameterList);
                        if (t.BaseList is not null) sb.Append(t.BaseList);
                        sb.Append(';');
                        break;
                    case EnumDeclarationSyntax e:
                        sb.Append("EN:").Append(e.Identifier.Text).Append(';');
                        break;
                    case MethodDeclarationSyntax m when NotPrivate(m.Modifiers):
                        sb.Append("M:").Append(m.ReturnType).Append(' ').Append(m.Identifier.Text)
                          .Append(Params(m.ParameterList)).Append(';');
                        break;
                    case ConstructorDeclarationSyntax c when NotPrivate(c.Modifiers):
                        sb.Append("C:").Append(c.Identifier.Text).Append(Params(c.ParameterList)).Append(';');
                        break;
                    case PropertyDeclarationSyntax p when NotPrivate(p.Modifiers):
                        sb.Append("P:").Append(p.Type).Append(' ').Append(p.Identifier.Text).Append(';');
                        break;
                    case EventDeclarationSyntax ev when NotPrivate(ev.Modifiers):
                        sb.Append("EV:").Append(ev.Type).Append(' ').Append(ev.Identifier.Text).Append(';');
                        break;
                    case EnumMemberDeclarationSyntax em:
                        sb.Append("EM:").Append(em.Identifier.Text).Append(';');
                        break;
                }
            }

            // A file with no captured surface still carries its path as a signal.
            return sb.Length == 0 ? file : sb.ToString();
        }
        catch
        {
            return file; // unparseable → fall back to path-only
        }
    }

    private static bool NotPrivate(SyntaxTokenList mods) =>
        mods.Any(m => m.IsKind(SyntaxKind.PublicKeyword)
                   || m.IsKind(SyntaxKind.ProtectedKeyword)
                   || m.IsKind(SyntaxKind.InternalKeyword));

    private static string Params(ParameterListSyntax list) =>
        "(" + string.Join(",", list.Parameters.Select(p => p.Type?.ToString() ?? "?")) + ")";

    private static string HashContent(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return HashString(file);
        }
    }

    private static string HashString(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
