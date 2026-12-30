using System;
using System.Diagnostics;
using System.IO;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DockerfileVerificationTests
{
    static string FindRepoRoot() => TestPaths.FindRepoRoot("Dockerfile.decred");

    static (int ExitCode, string StdOut, string StdErr) Run(string fileName, string args)
    {
        var psi = new ProcessStartInfo(fileName, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        return (proc.ExitCode, stdout, stderr);
    }

    [UnitTest]
    public static void Dockerfile_VerifiesManifestSignatureAndSha256BeforeExtract()
    {
        var root = FindRepoRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.decred"));
        var keyPath = Path.Combine(root, "decred-release-key.asc");

        Assert.True(File.Exists(keyPath), "decred-release-key.asc must exist in repository root");
        Assert.Contains("COPY decred-release-key.asc", dockerfile);
        Assert.Contains("gpgv --keyring", dockerfile);
        Assert.Contains("sha256sum -c", dockerfile);

        var gpgvIdx = dockerfile.IndexOf("gpgv --keyring", StringComparison.Ordinal);
        var shaIdx = dockerfile.IndexOf("sha256sum -c", StringComparison.Ordinal);
        var tarIdx = dockerfile.IndexOf("tar -xzf", StringComparison.Ordinal);
        Assert.True(gpgvIdx >= 0 && shaIdx > gpgvIdx && tarIdx > shaIdx,
            "Dockerfile.decred must run gpgv before sha256sum -c before tar -xzf");

        // Confirm committed key matches Decred's official release key fingerprint.
        var (rc, stdout, stderr) = Run("gpg", $"--show-keys --with-colons \"{keyPath}\"");
        Assert.Equal(0, rc, $"gpg --show-keys failed: {stderr}");
        Assert.Contains("FD13B6835E248FAF4BD1838D6DF634AA7608AF04", stdout);
        Assert.Contains("F516ADB7A069852C7C28A02D6D897EDF518A031D", stdout);
        Assert.Contains("Decred Release <release@decred.org>", stdout);
    }

    [UnitTest]
    public static void Dockerfile_RuntimeStageOmitsCurlAndSetsNonRootUser()
    {
        var root = FindRepoRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile.decred"));

        var secondFromIdx = dockerfile.LastIndexOf("FROM ", StringComparison.Ordinal);
        Assert.True(secondFromIdx > 0, "Dockerfile.decred must have a multi-stage runtime FROM");
        var runtimeStage = dockerfile[secondFromIdx..];

        Assert.False(runtimeStage.Contains("curl", StringComparison.Ordinal),
            "Final runtime stage must not install unused curl");
        Assert.Contains("USER decred", runtimeStage);
        Assert.Contains("/home/decred/.dcrwallet", runtimeStage);
        Assert.False(runtimeStage.Contains("/root/.dcrwallet", StringComparison.Ordinal));

        // Both builder and runtime stages must pin base images to immutable @sha256 digests.
        foreach (var line in dockerfile.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("FROM ", StringComparison.Ordinal))
                Assert.Contains("@sha256:", trimmed, $"Dockerfile FROM must pin an immutable digest: {trimmed}");
        }
    }
}
