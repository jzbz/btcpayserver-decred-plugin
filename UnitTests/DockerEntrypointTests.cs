using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DockerEntrypointTests
{
    static string FindRepoRoot() => TestPaths.FindRepoRoot("docker-entrypoint.sh");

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
            Assert.Contains("[Application Options]", conf);
            Assert.Contains("username=\"customuser\"", conf);
            Assert.Contains("password=\"s3cr3t-rpc-pass\"", conf);
            Assert.Contains("pass=\"wallet-unlock-secret\"", conf);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [UnitTest]
    public static void Entrypoint_EscapesSpecialCharactersAndResetsIniSection()
    {
        var root = FindRepoRoot();
        var entrypoint = Path.Combine(root, "docker-entrypoint.sh");
        var tempDir = Path.Combine(Path.GetTempPath(), $"dcr-ep-esc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stubBin = Path.Combine(tempDir, "dcrwallet");
            var confCopy = Path.Combine(tempDir, "conf-copy.txt");
            var runtimeConf = Path.Combine(tempDir, "runtime.conf");
            var baseConf = Path.Combine(tempDir, "dcrwallet.conf");

            File.WriteAllText(stubBin, $"""
                #!/bin/sh
                cp "{runtimeConf}" "{confCopy}" 2>/dev/null || true
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stubBin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // End base config inside a different section without a trailing newline.
            File.WriteAllText(baseConf, "[Other Section]\ndebuglevel=warn");

            var trickyValues = new[]
            {
                "ordinary",
                " leading and trailing ",
                "\"quoted\"",
                "back\\slash",
                "$dollar; `not a command`",
                "line one\nline two\n",
                "tabs\tand\rreturns",
                "fmt%s%%-n",
                "pässwörd-€"
            };

            foreach (var secret in trickyValues)
            {
                var psi = new ProcessStartInfo("/bin/sh", $"\"{entrypoint}\" dcrwallet --spv")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.Environment["PATH"] = $"{tempDir}:{Environment.GetEnvironmentVariable("PATH")}";
                psi.Environment["DCRWALLET_CONFIG_FILE"] = baseConf;
                psi.Environment["DCRWALLET_RUNTIME_CONF"] = runtimeConf;
                psi.Environment["BTCPAY_DCR_RPC_USERNAME"] = secret;
                psi.Environment["BTCPAY_DCR_RPC_PASSWORD"] = secret;
                psi.Environment["BTCPAY_DCR_WALLET_PASSPHRASE"] = secret;

                using var proc = Process.Start(psi)!;
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);
                Assert.Equal(0, proc.ExitCode, $"Entrypoint failed for secret <{secret}>: {stderr}");

                var lines = File.ReadAllLines(confCopy);
                Assert.Equal("[Other Section]", lines[0]);
                Assert.Equal("debuglevel=warn", lines[1]);

                var sectionIdx = Array.IndexOf(lines, "[Application Options]");
                Assert.True(sectionIdx >= 2, "Entrypoint must emit [Application Options] on its own line after base config");

                var emitted = lines.Skip(sectionIdx + 1).Where(l => !string.IsNullOrEmpty(l)).ToArray();
                Assert.Equal(3, emitted.Length, "Must emit exactly username, password, and pass lines (no INI injection)");

                Assert.True(emitted[0].StartsWith("username=", StringComparison.Ordinal));
                Assert.True(emitted[1].StartsWith("password=", StringComparison.Ordinal));
                Assert.True(emitted[2].StartsWith("pass=", StringComparison.Ordinal));

                Assert.Equal(secret, JsonSerializer.Deserialize<string>(emitted[0]["username=".Length..]));
                Assert.Equal(secret, JsonSerializer.Deserialize<string>(emitted[1]["password=".Length..]));
                Assert.Equal(secret, JsonSerializer.Deserialize<string>(emitted[2]["pass=".Length..]));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [UnitTest]
    public static void Entrypoint_RejectsPartialRpcCredentials()
    {
        var root = FindRepoRoot();
        var entrypoint = Path.Combine(root, "docker-entrypoint.sh");
        var tempDir = Path.Combine(Path.GetTempPath(), $"dcr-ep-partial-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stubBin = Path.Combine(tempDir, "dcrwallet");
            File.WriteAllText(stubBin, "#!/bin/sh\nexit 0\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stubBin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            foreach (var (user, pass) in new[] { ("btcpay", ""), ("", "secret") })
            {
                var psi = new ProcessStartInfo("/bin/sh", $"\"{entrypoint}\" dcrwallet --spv")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.Environment["PATH"] = $"{tempDir}:{Environment.GetEnvironmentVariable("PATH")}";
                psi.Environment["DCRWALLET_RUNTIME_CONF"] = Path.Combine(tempDir, "runtime.conf");
                psi.Environment["BTCPAY_DCR_RPC_USERNAME"] = user;
                psi.Environment["BTCPAY_DCR_RPC_PASSWORD"] = pass;
                psi.Environment["BTCPAY_DCR_WALLET_PASSPHRASE"] = "wallet-pass";

                using var proc = Process.Start(psi)!;
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);
                Assert.True(proc.ExitCode != 0,
                    $"Partial RPC credentials (user='{user}', pass='{pass}') must fail");
                Assert.Contains("must be set", stderr);
            }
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

            foreach (var flag in new[] { "--create", "--createwatchingonly" })
            {
                if (File.Exists(runtimeConf))
                    File.Delete(runtimeConf);

                var psi = new ProcessStartInfo("/bin/sh", $"\"{entrypoint}\" dcrwallet {flag}")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.Environment["PATH"] = $"{tempDir}:{Environment.GetEnvironmentVariable("PATH")}";
                psi.Environment["DCRWALLET_RUNTIME_CONF"] = runtimeConf;
                psi.Environment["BTCPAY_DCR_RPC_USERNAME"] = "btcpay";
                psi.Environment["BTCPAY_DCR_RPC_PASSWORD"] = "rpc-secret";
                psi.Environment["BTCPAY_DCR_WALLET_PASSPHRASE"] = "secret";

                using var proc = Process.Start(psi)!;
                proc.WaitForExit(5000);
                Assert.Equal(0, proc.ExitCode);
                Assert.Equal(flag, File.ReadAllText(argvOut).Trim());
                Assert.False(File.Exists(runtimeConf), $"dcrwallet {flag} must not synthesize a runtime config");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [UnitTest]
    public static void ComposeFragment_DoesNotPassSecretsInCliArgsAndSeparatesEnvFiles()
    {
        var root = FindRepoRoot();
        var compose = File.ReadAllText(Path.Combine(root, "docker-fragment", "decred.yml"));

        Assert.False(compose.Contains("--pass="), "Compose command must not pass --pass= in CLI argv");
        Assert.False(compose.Contains("--password="), "Compose command must not pass --password= in CLI argv");
        Assert.False(compose.Contains("BTCPAY_DCR_RPC_PASSWORD:-btcpay"),
            "Compose fragment must not provide a weak default RPC password");
        Assert.False(compose.Contains("ghcr.io/decred/decred"),
            "Compose fragment must point at the published fork image, not the unpublished decred org image");
        Assert.Contains("image: ${BTCPAY_DCR_IMAGE:-ghcr.io/jzbz/decred:2.1.7}", compose);
        Assert.Contains("--gaplimit=200", compose);
        Assert.Contains("dcr_wallet:/home/decred/.dcrwallet", compose);
        Assert.False(compose.Contains("/root/.dcrwallet"),
            "Compose fragment must mount the wallet volume under the non-root user's home directory");

        var btcpayIdx = compose.IndexOf("  btcpayserver:", StringComparison.Ordinal);
        Assert.True(btcpayIdx > 0, "Compose fragment must configure the btcpayserver service");
        var dcrwalletSection = compose[..btcpayIdx];
        var btcpaySection = compose[btcpayIdx..];

        Assert.Contains("../../.env.decred-rpc", dcrwalletSection);
        Assert.Contains("../../.env.decred-wallet", dcrwalletSection);
        Assert.Contains("../../.env.decred-rpc", btcpaySection);
        Assert.False(btcpaySection.Contains(".env.decred-wallet"),
            "btcpayserver must not receive the wallet unlock passphrase env file");
        Assert.False(btcpaySection.Contains("BTCPAY_DCR_WALLET_PASSPHRASE"),
            "btcpayserver must not receive BTCPAY_DCR_WALLET_PASSPHRASE");

        var tlsPinPath = Path.Combine(root, "docker-fragment", "opt-decred-tls-pin.yml");
        Assert.True(File.Exists(tlsPinPath), "opt-decred-tls-pin.yml must exist for opt-in cert-only TLS pinning");
        var tlsPin = File.ReadAllText(tlsPinPath);
        Assert.Contains("DCRWALLET_RPC_CERT: /rpc-cert/rpc.cert", tlsPin);
        Assert.Contains("BTCPAY_DCR_RPC_CERT: /etc/dcrwallet/rpc.cert", tlsPin);
        Assert.Contains("dcr_rpc_cert:/etc/dcrwallet:ro", tlsPin);
        Assert.Contains("condition: service_healthy", tlsPin);
        Assert.Contains("test -s /rpc-cert/rpc.cert", tlsPin);
        Assert.False(tlsPin.Contains("dcr_wallet:"),
            "opt-decred-tls-pin.yml must share only a cert-only volume, never dcr_wallet");
    }

    [UnitTest]
    public static void Entrypoint_ReplacesPreexistingWorldReadableOrSymlinkRuntimeConfWith0600()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = FindRepoRoot();
        var entrypoint = Path.Combine(root, "docker-entrypoint.sh");
        var tempDir = Path.Combine(Path.GetTempPath(), $"dcr-ep-perm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stubBin = Path.Combine(tempDir, "dcrwallet");
            var modeOut = Path.Combine(tempDir, "mode.txt");
            var runtimeConf = Path.Combine(tempDir, "runtime.conf");
            var decoyTarget = Path.Combine(tempDir, "decoy.txt");

            File.WriteAllText(stubBin, $"""
                #!/bin/sh
                stat -c '%a' "{runtimeConf}" > "{modeOut}" 2>/dev/null || true
                """);
            File.SetUnixFileMode(stubBin,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // Case 1: pre-existing 0644 file must be replaced with 0600.
            File.WriteAllText(runtimeConf, "stale");
            File.SetUnixFileMode(runtimeConf,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            var psi = new ProcessStartInfo("/bin/sh", $"\"{entrypoint}\" dcrwallet --spv")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.Environment["PATH"] = $"{tempDir}:{Environment.GetEnvironmentVariable("PATH")}";
            psi.Environment["DCRWALLET_CONFIG_FILE"] = Path.Combine(tempDir, "nonexistent.conf");
            psi.Environment["DCRWALLET_RUNTIME_CONF"] = runtimeConf;
            psi.Environment["BTCPAY_DCR_WALLET_PASSPHRASE"] = "secret-pass";

            using (var proc = Process.Start(psi)!)
            {
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);
                Assert.Equal(0, proc.ExitCode, $"Entrypoint failed on 0644 runtime_conf: {stderr}");
            }
            Assert.Equal("600", File.ReadAllText(modeOut).Trim(), "Pre-existing 0644 runtime_conf must be replaced with 0600");

            // Case 2: pre-existing symlink must be unlinked, leaving decoy untouched.
            File.Delete(runtimeConf);
            File.WriteAllText(decoyTarget, "untouched");
            File.CreateSymbolicLink(runtimeConf, decoyTarget);

            using (var proc = Process.Start(psi)!)
            {
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(5000);
                Assert.Equal(0, proc.ExitCode, $"Entrypoint failed on symlink runtime_conf: {stderr}");
            }
            Assert.Equal("untouched", File.ReadAllText(decoyTarget), "Symlink target must not be overwritten");
            Assert.Null(new FileInfo(runtimeConf).LinkTarget, "runtime_conf must be a regular file, not a symlink");
            Assert.Equal("600", File.ReadAllText(modeOut).Trim());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [UnitTest]
    public static void Entrypoint_ExportsExistingRpcCertAndEmitsRpccertDirective()
    {
        var root = FindRepoRoot();
        var entrypoint = Path.Combine(root, "docker-entrypoint.sh");
        var tempDir = Path.Combine(Path.GetTempPath(), $"dcr-ep-cert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeHome = Path.Combine(tempDir, "home");
            var walletDir = Path.Combine(fakeHome, ".dcrwallet");
            var certDir = Path.Combine(tempDir, "rpc-cert");
            Directory.CreateDirectory(walletDir);
            Directory.CreateDirectory(certDir);

            File.WriteAllText(Path.Combine(walletDir, "rpc.cert"), "PUBLIC-CERT-PEM");
            File.WriteAllText(Path.Combine(walletDir, "rpc.key"), "PRIVATE-KEY-SECRET");

            var exportedCert = Path.Combine(certDir, "rpc.cert");
            var runtimeConf = Path.Combine(tempDir, "runtime.conf");
            var confCopy = Path.Combine(tempDir, "conf-copy.txt");
            var stubBin = Path.Combine(tempDir, "dcrwallet");
            File.WriteAllText(stubBin, $"""
                #!/bin/sh
                cp "{runtimeConf}" "{confCopy}" 2>/dev/null || true
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stubBin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var psi = new ProcessStartInfo("/bin/sh", $"\"{entrypoint}\" dcrwallet --spv")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.Environment["PATH"] = $"{tempDir}:{Environment.GetEnvironmentVariable("PATH")}";
            psi.Environment["HOME"] = fakeHome;
            psi.Environment["DCRWALLET_RUNTIME_CONF"] = runtimeConf;
            psi.Environment["DCRWALLET_RPC_CERT"] = exportedCert;

            using var proc = Process.Start(psi)!;
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode, $"Entrypoint failed with DCRWALLET_RPC_CERT: {stderr}");

            Assert.True(File.Exists(exportedCert), "Existing rpc.cert must be copied to DCRWALLET_RPC_CERT");
            Assert.Equal("PUBLIC-CERT-PEM", File.ReadAllText(exportedCert));
            Assert.False(File.Exists(Path.Combine(certDir, "rpc.key")), "Private rpc.key must never be copied into cert dir");
            var conf = File.ReadAllText(confCopy);
            Assert.Contains($"rpccert=\"{exportedCert}\"", conf);

            // Dangling symlink at DCRWALLET_RPC_CERT must not be followed.
            if (!OperatingSystem.IsWindows())
            {
                var symlinkCert = Path.Combine(certDir, "dangling.cert");
                var target = Path.Combine(tempDir, "must-not-be-created.txt");
                File.CreateSymbolicLink(symlinkCert, target);
                psi.Environment["DCRWALLET_RPC_CERT"] = symlinkCert;
                using var symProc = Process.Start(psi)!;
                var symErr = symProc.StandardError.ReadToEnd();
                symProc.WaitForExit(5000);
                Assert.Equal(0, symProc.ExitCode, $"Entrypoint failed with dangling cert symlink: {symErr}");
                Assert.False(File.Exists(target), "Entrypoint must not follow dangling symlink at DCRWALLET_RPC_CERT");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [UnitTest]
    public static void Entrypoint_WatchOnlyStartupOmitsPassDirectiveWhenPassphraseUnset()
    {
        var root = FindRepoRoot();
        var entrypoint = Path.Combine(root, "docker-entrypoint.sh");
        var tempDir = Path.Combine(Path.GetTempPath(), $"dcr-ep-wo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stubBin = Path.Combine(tempDir, "dcrwallet");
            var confCopy = Path.Combine(tempDir, "conf-copy.txt");
            var runtimeConf = Path.Combine(tempDir, "runtime.conf");

            File.WriteAllText(stubBin, $"""
                #!/bin/sh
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
            psi.Environment["BTCPAY_DCR_RPC_USERNAME"] = "btcpay";
            psi.Environment["BTCPAY_DCR_RPC_PASSWORD"] = "strong-rpc-pass";
            psi.Environment.Remove("BTCPAY_DCR_WALLET_PASSPHRASE");

            using var proc = Process.Start(psi)!;
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode, $"Watch-only startup failed: {stderr}");

            var conf = File.ReadAllText(confCopy);
            Assert.Contains("username=\"btcpay\"", conf);
            Assert.Contains("password=\"strong-rpc-pass\"", conf);
            Assert.False(conf.Contains("pass=", StringComparison.Ordinal),
                "Watch-only startup without BTCPAY_DCR_WALLET_PASSPHRASE must not emit pass= (dcrwallet exits if pass is set on a watching-only wallet)");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
