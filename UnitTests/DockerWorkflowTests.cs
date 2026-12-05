using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DockerWorkflowTests
{
    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".github", "workflows", "docker.yml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        // Fallback: search upwards from current working directory
        dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".github", "workflows", "docker.yml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root containing .github/workflows/docker.yml");
    }

    static string ExtractResolveVersionRunBlock(string yaml)
    {
        var lines = yaml.Split('\n');
        int start = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains("name: Resolve Decred version"))
            {
                for (int j = i + 1; j < lines.Length; j++)
                {
                    if (lines[j].TrimStart().StartsWith("run: |"))
                    {
                        start = j + 1;
                        break;
                    }
                }
                break;
            }
        }
        Assert.True(start >= 0, "Could not find Resolve Decred version run block");

        var sb = new StringBuilder();
        int indent = -1;
        for (int i = start; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                sb.AppendLine();
                continue;
            }
            var curIndent = line.Length - line.TrimStart().Length;
            if (indent < 0) indent = curIndent;
            if (curIndent < indent) break;
            sb.AppendLine(line[indent..]);
        }
        return sb.ToString();
    }

    static (int ExitCode, string OutputFileContent) RunBashSnippet(string script, string inputVal, string defaultVal)
    {
        var outFile = Path.GetTempFileName();
        try
        {
            var psi = new ProcessStartInfo("bash", "-euo pipefail")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.Environment["GITHUB_OUTPUT"] = outFile;
            psi.Environment["INPUT_DECRED_VERSION"] = inputVal;
            psi.Environment["DECRED_VERSION"] = defaultVal;

            using var proc = Process.Start(psi)!;
            proc.StandardInput.Write(script);
            proc.StandardInput.Close();
            proc.WaitForExit(5000);
            return (proc.ExitCode, File.ReadAllText(outFile));
        }
        finally
        {
            File.Delete(outFile);
        }
    }

    [UnitTest]
    public static void DockerWorkflow_DoesNotInterpolateUserInputIntoShellAndRejectsInjection()
    {
        var yamlPath = Path.Combine(FindRepoRoot(), ".github", "workflows", "docker.yml");
        var yaml = File.ReadAllText(yamlPath);
        var script = ExtractResolveVersionRunBlock(yaml);

        Assert.False(script.Contains("${{"),
            "Resolve Decred version run block must not directly interpolate GitHub expressions (${{ ... }}) into shell");

        var (okCode, okOut) = RunBashSnippet(script, "2.1.6", "2.1.5");
        Assert.Equal(0, okCode, "Valid version override must succeed");
        Assert.Contains("version=2.1.6", okOut);

        var (defCode, defOut) = RunBashSnippet(script, "", "2.1.6");
        Assert.Equal(0, defCode, "Empty override must fall back to DECRED_VERSION");
        Assert.Contains("version=2.1.6", defOut);

        var (injCode, injOut) = RunBashSnippet(script, "2.1.6$(echo PWNED)", "2.1.6");
        Assert.True(injCode != 0, "Shell metacharacters in decred_version must be rejected");
        Assert.Equal("", injOut.Trim(), "Rejected input must not write GITHUB_OUTPUT");
    }

    [UnitTest]
    public static void DockerWorkflow_PinsAllActionsToCommitSha()
    {
        var root = FindRepoRoot();
        var usesRegex = new Regex(@"^\s*uses:\s*([^@\s]+)@([0-9a-f]{40})(\s+#.*)?$");
        int usesCount = 0;

        foreach (var workflow in Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml"))
        {
            foreach (var line in File.ReadAllLines(workflow))
            {
                if (line.TrimStart().StartsWith("uses:", StringComparison.Ordinal))
                {
                    usesCount++;
                    Assert.True(usesRegex.IsMatch(line),
                        $"GitHub Action in {Path.GetFileName(workflow)} must be pinned to a 40-char commit SHA: {line.Trim()}");
                }
            }
        }

        Assert.True(usesCount >= 5, $"Expected at least 5 uses: entries across workflows, found {usesCount}");
    }
}
