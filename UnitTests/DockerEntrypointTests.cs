using System;
using System.Diagnostics;
using System.IO;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DockerEntrypointTests
{
    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "docker-entrypoint.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root containing docker-entrypoint.sh");
    }

    [UnitTest]
    public static void Entrypoint_Writes0600ConfigAndKeepsSecretsOutOfArgvAndChildEnv()
    {
        var root = FindRepoRoot();
        var entrypoint = Path.Combine(root, "docker-entrypoint.sh");
        var tempDir = Path.Combine(Path.GetTempPath(), $"dcr-ep-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stubBin = Path.Combine(tempDir, "dcrwallet");
            var argvOut = Path.Combine(tempDir, "argv.txt");
            var envOut = Path.Combine(tempDir, "env.txt");
            var modeOut = Path.Combine(tempDir, "mode.txt");
            var confCopy = Path.Combine(tempDir, "conf-copy.txt");
            var runtimeConf = Path.Combine(tempDir, "runtime.conf");

            File.WriteAllText(stubBin, $"""
                #!/bin/sh
                printf '%s\n' "$@" > "{argvOut}"
                env > "{envOut}"
                stat -c '%a' "{runtimeConf}" > "{modeOut}" 2>/dev/null || true
                cp "{runtimeConf}" "{confCopy}" 2>/dev/null || true
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stubBin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var psi = new ProcessStartInfo("/bin/sh", $"\"{entrypoint}\" dcrwallet --spv --gaplimit=200")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.Environment["PATH"] = $"{tempDir}:{Environment.GetEnvironmentVariable("PATH")}";
            psi.Environment["DCRWALLET_CONFIG_FILE"] = Path.Combine(tempDir, "nonexistent.conf");
            psi.Environment["DCRWALLET_RUNTIME_CONF"] = runtimeConf;
            psi.Environment["BTCPAY_DCR_RPC_USERNAME"] = "customuser";
            psi.Environment["BTCPAY_DCR_RPC_PASSWORD"] = "s3cr3t-rpc-pass";
            psi.Environment["BTCPAY_DCR_WALLET_PASSPHRASE"] = "wallet-unlock-secret";

            using var proc = Process.Start(psi)!;
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode, $"Entrypoint failed: {stderr}");

            var argv = File.ReadAllText(argvOut);
            Assert.Contains($"--configfile={runtimeConf}", argv);
            Assert.Contains("--spv", argv);
            Assert.Contains("--gaplimit=200", argv);
            Assert.False(argv.Contains("wallet-unlock-secret"), "Wallet passphrase must not appear in argv");
            Assert.False(argv.Contains("s3cr3t-rpc-pass"), "RPC password must not appear in argv");

            var childEnv = File.ReadAllText(envOut);
            Assert.False(childEnv.Contains("BTCPAY_DCR_WALLET_PASSPHRASE="),
                "BTCPAY_DCR_WALLET_PASSPHRASE must be unset before exec");
            Assert.False(childEnv.Contains("BTCPAY_DCR_RPC_PASSWORD="),
                "BTCPAY_DCR_RPC_PASSWORD must be unset before exec");

            Assert.Equal("600", File.ReadAllText(modeOut).Trim(), "Runtime config must have 0600 permissions");
            var conf = File.ReadAllText(confCopy);
            Assert.Contains("username=customuser", conf);
            Assert.Contains("password=s3cr3t-rpc-pass", conf);
            Assert.Contains("pass=wallet-unlock-secret", conf);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [UnitTest]
    public static void Entrypoint_PassesCreateModeThroughUnchanged()
    {
        var root = FindRepoRoot();
        var entrypoint = Path.Combine(root, "docker-entrypoint.sh");
        var tempDir = Path.Combine(Path.GetTempPath(), $"dcr-ep-create-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stubBin = Path.Combine(tempDir, "dcrwallet");
            var argvOut = Path.Combine(tempDir, "argv.txt");
            var runtimeConf = Path.Combine(tempDir, "runtime.conf");

            File.WriteAllText(stubBin, $"""
                #!/bin/sh
                printf '%s\n' "$@" > "{argvOut}"
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stubBin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var psi = new ProcessStartInfo("/bin/sh", $"\"{entrypoint}\" dcrwallet --create")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.Environment["PATH"] = $"{tempDir}:{Environment.GetEnvironmentVariable("PATH")}";
            psi.Environment["DCRWALLET_RUNTIME_CONF"] = runtimeConf;
            psi.Environment["BTCPAY_DCR_WALLET_PASSPHRASE"] = "secret";

            using var proc = Process.Start(psi)!;
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
            Assert.Equal("--create", File.ReadAllText(argvOut).Trim());
            Assert.False(File.Exists(runtimeConf), "dcrwallet --create must not synthesize a runtime config");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [UnitTest]
    public static void ComposeFragment_DoesNotPassSecretsInCliArgsAndParameterizesRpcCredentials()
    {
        var root = FindRepoRoot();
        var compose = File.ReadAllText(Path.Combine(root, "docker-fragment", "decred.yml"));

        Assert.False(compose.Contains("--pass="), "Compose command must not pass --pass= in CLI argv");
        Assert.False(compose.Contains("--password="), "Compose command must not pass --password= in CLI argv");
        Assert.Contains("BTCPAY_DCR_RPC_USERNAME: ${BTCPAY_DCR_RPC_USERNAME:-btcpay}", compose);
        Assert.Contains("BTCPAY_DCR_RPC_PASSWORD: ${BTCPAY_DCR_RPC_PASSWORD:?set BTCPAY_DCR_RPC_PASSWORD in .env}", compose);
        Assert.False(compose.Contains("BTCPAY_DCR_RPC_PASSWORD:-btcpay"),
            "Compose fragment must not provide a weak default RPC password");
    }
}
