using System.Diagnostics;
using System.Text;
using CodeboardingMcp.Llm;
using CodeboardingMcp.Model;

namespace CodeboardingMcp.CodeBoarding;

public sealed record RunResult(bool Success, int ExitCode, string OutputTail, string ProviderSummary, string Cli);

/// <summary>
/// Shells out to the <c>codeboarding</c> CLI with a clean, single-provider environment.
/// </summary>
public static class CodeboardingRunner
{
    /// <summary>Resolves the CLI path: env override → pipx default (~/.local/bin) → PATH.</summary>
    public static string ResolveCli()
    {
        var overridePath = Environment.GetEnvironmentVariable("CODEBOARDING_CLI");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var exe = OperatingSystem.IsWindows() ? "codeboarding.exe" : "codeboarding";
        var local = Path.Combine(home, ".local", "bin", exe);
        if (File.Exists(local)) return local;

        return exe; // fall back to PATH resolution
    }

    public static async Task<RunResult> RunAsync(
        string repoPath, string mode, RepoManifest manifest, bool force, CancellationToken ct)
    {
        var cli = ResolveCli();
        var prov = ProviderEnvironment.Build(manifest.Llm);

        var psi = new ProcessStartInfo
        {
            FileName = cli,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = repoPath,
        };

        psi.ArgumentList.Add(mode); // "full" | "incremental"
        psi.ArgumentList.Add("--local");
        psi.ArgumentList.Add(repoPath);
        psi.ArgumentList.Add("--output-dir");
        psi.ArgumentList.Add(Path.Combine(repoPath, ".codeboarding"));
        psi.ArgumentList.Add("--depth-level");
        psi.ArgumentList.Add(manifest.DepthLevel.ToString());
        if (force && mode == "full")
            psi.ArgumentList.Add("--force");

        // Guarantee exactly one provider: scrub every selector, then set only ours.
        foreach (var v in ProviderEnvironment.SelectionVars)
            psi.Environment.Remove(v);
        foreach (var kv in prov.Set)
            psi.Environment[kv.Key] = kv.Value;

        var tail = new StringBuilder();
        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => AppendTail(tail, e.Data);
        proc.ErrorDataReceived += (_, e) => AppendTail(tail, e.Data);

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct);

        return new RunResult(proc.ExitCode == 0, proc.ExitCode, tail.ToString(), prov.Summary, cli);
    }

    private const int TailCap = 8000;

    private static void AppendTail(StringBuilder sb, string? line)
    {
        if (line is null) return;
        lock (sb)
        {
            sb.AppendLine(line);
            if (sb.Length > TailCap)
                sb.Remove(0, sb.Length - TailCap);
        }
    }
}
