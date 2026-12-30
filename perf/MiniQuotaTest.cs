using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

class MiniQuotaTest
{
    static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception("Assertion failed: " + message);
        }
    }

    static void AssertEqual(string expected, string actual, string context)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new Exception(context + ": expected '" + expected + "', got '" + actual + "'");
        }
    }

    static void ResetTestHooks()
    {
        MiniQuota.SkipDefaultInstallPathsForTest = false;
        MiniQuota.RunProcessOverride = null;
        MiniQuota.StartExternalProcessOverride = null;
    }

    static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "fb miniquota test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void DeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
        catch
        {
        }
    }

    static void TestUnsupportedProvidersAndCancellation()
    {
        ResetTestHooks();
        try
        {
            AssertEqual("unsupported", MiniQuota.GetAccountStateAsync("Claude", CancellationToken.None).GetAwaiter().GetResult(), "Claude state");
            AssertEqual("unsupported", MiniQuota.GetAccountStateAsync("Gemini", CancellationToken.None).GetAwaiter().GetResult(), "Gemini state");
            AssertEqual("unsupported", MiniQuota.GetAccountStateAsync("  claude  ", CancellationToken.None).GetAwaiter().GetResult(), "Trimmed Claude state");
            AssertEqual("unsupported", MiniQuota.GetAccountStateAsync(null, CancellationToken.None).GetAwaiter().GetResult(), "Null provider state");
            AssertEqual("unsupported", MiniQuota.GetAccountStateAsync("   ", CancellationToken.None).GetAwaiter().GetResult(), "Blank provider state");
            AssertEqual("unsupported", MiniQuota.GetAccountStateAsync("Other", CancellationToken.None).GetAwaiter().GetResult(), "Unknown provider state");

            AssertEqual("Usage unavailable", MiniQuota.ReadAsync("Claude", CancellationToken.None).GetAwaiter().GetResult(), "Claude ReadAsync");
            AssertEqual("Usage unavailable", MiniQuota.ReadAsync("Gemini", CancellationToken.None).GetAwaiter().GetResult(), "Gemini ReadAsync");

            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                cts.Cancel();
                AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Codex", cts.Token).GetAwaiter().GetResult(), "Cancelled Codex state");
                AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Antigravity", cts.Token).GetAwaiter().GetResult(), "Cancelled Antigravity state");
                AssertEqual("Usage unavailable", MiniQuota.ReadAsync("Codex", cts.Token).GetAwaiter().GetResult(), "Cancelled Codex ReadAsync");
            }
        }
        finally
        {
            ResetTestHooks();
        }
    }

    static void TestClassificationAndTransientFailures()
    {
        ResetTestHooks();
        string tempDir = CreateTempDir();
        string prevPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            // Empty PATH + SkipDefaultInstallPathsForTest -> missing
            MiniQuota.SkipDefaultInstallPathsForTest = true;
            Environment.SetEnvironmentVariable("PATH", tempDir);

            AssertEqual("missing", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Missing Codex");
            AssertEqual("missing", MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Missing Antigravity");
            AssertEqual("Usage unavailable", MiniQuota.ReadAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Missing Codex ReadAsync");
            AssertEqual("Usage unavailable", MiniQuota.ReadAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Missing Antigravity ReadAsync");

            // Create dummy executables on temp PATH so launcher resolves and RunProcessOverride executes
            File.WriteAllText(Path.Combine(tempDir, "codex.exe"), "");
            File.WriteAllText(Path.Combine(tempDir, "agy.exe"), "");

            string capturedFile = null;
            string capturedArgs = null;

            // Connected Codex on stderr (matches real CLI)
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                capturedFile = psi.FileName;
                capturedArgs = psi.Arguments;
                return Task.FromResult(new MiniQuota.CommandResult
                {
                    ExitCode = 0,
                    StdOut = "",
                    StdErr = "Logged in using ChatGPT"
                });
            };
            AssertEqual("connected", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Codex connected");
            Assert(capturedFile.EndsWith("codex.exe", StringComparison.OrdinalIgnoreCase), "Expected codex.exe launcher");
            AssertEqual("login status", capturedArgs, "Codex status arguments");

            // Connected Antigravity on exit 0
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                capturedFile = psi.FileName;
                capturedArgs = psi.Arguments;
                return Task.FromResult(new MiniQuota.CommandResult
                {
                    ExitCode = 0,
                    StdOut = "",
                    StdErr = ""
                });
            };
            AssertEqual("connected", MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Antigravity connected");
            Assert(capturedFile.EndsWith("agy.exe", StringComparison.OrdinalIgnoreCase), "Expected agy.exe launcher");
            AssertEqual("login --status", capturedArgs, "Antigravity status arguments");

            // Signed out Codex
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult
                {
                    ExitCode = 1,
                    StdOut = "",
                    StdErr = "Not logged in"
                });
            };
            AssertEqual("signed-out", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Codex signed-out");

            // Signed out Antigravity
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult
                {
                    ExitCode = 1,
                    StdOut = "",
                    StdErr = "Error: not signed in; run 'agy login' to sign in"
                });
            };
            AssertEqual("signed-out", MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Antigravity signed-out");

            // Transient failures must map to "unknown", never "signed-out"
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { TimedOut = true });
            };
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Codex timeout");
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Antigravity timeout");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { StartFailed = true });
            };
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Codex start failed");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { ExitCode = 1, StdOut = "", StdErr = "" });
            };
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Codex empty non-zero");
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Antigravity empty non-zero");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { ExitCode = 1, StdErr = "Error: connection timed out contacting auth server" });
            };
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Codex network error");
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Antigravity network error");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { FileMissing = true });
            };
            AssertEqual("missing", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "FileMissing result");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", prevPath);
            ResetTestHooks();
            DeleteDir(tempDir);
        }
    }

    static void TestFakeSubprocessCmdScripts()
    {
        ResetTestHooks();
        string tempDir = CreateTempDir();
        string prevPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            MiniQuota.SkipDefaultInstallPathsForTest = true;
            Environment.SetEnvironmentVariable("PATH", tempDir);

            // Real fake .cmd scripts (exercises real Process.Start + stdout/stderr capture)
            File.WriteAllText(
                Path.Combine(tempDir, "codex.cmd"),
                "@echo off\r\n" +
                "if \"%1 %2\"==\"login status\" (\r\n" +
                "  echo Not logged in 1>&2\r\n" +
                "  exit /b 1\r\n" +
                ")\r\n" +
                "echo unexpected args 1>&2\r\n" +
                "exit /b 2\r\n");

            File.WriteAllText(
                Path.Combine(tempDir, "agy.cmd"),
                "@echo off\r\n" +
                "if \"%1 %2\"==\"login --status\" (\r\n" +
                "  echo Error: transient 503 service unavailable 1>&2\r\n" +
                "  exit /b 1\r\n" +
                ")\r\n" +
                "exit /b 2\r\n");

            AssertEqual("signed-out", MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult(), "Fake codex.cmd signed-out");
            AssertEqual("unknown", MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult(), "Fake agy.cmd transient error");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", prevPath);
            ResetTestHooks();
            DeleteDir(tempDir);
        }
    }

    static void AssertThrows<TException>(Action action, string context) where TException : Exception
    {
        bool threw = false;
        try
        {
            action();
        }
        catch (TException)
        {
            threw = true;
        }
        Assert(threw, context + ": expected " + typeof(TException).Name);
    }

    static void TestFakeLaunchesAndErrors()
    {
        ResetTestHooks();
        string tempDir = CreateTempDir();
        string prevPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            List<ProcessStartInfo> launched = new List<ProcessStartInfo>();
            MiniQuota.StartExternalProcessOverride = delegate(ProcessStartInfo psi)
            {
                launched.Add(psi);
            };

            // Unsupported providers must throw NotSupportedException and never launch anything
            AssertThrows<NotSupportedException>(delegate { MiniQuota.LinkAccount("Claude"); }, "LinkAccount Claude");
            AssertThrows<NotSupportedException>(delegate { MiniQuota.LinkAccount("Gemini"); }, "LinkAccount Gemini");
            AssertThrows<NotSupportedException>(delegate { MiniQuota.LinkAccount(null); }, "LinkAccount null");
            AssertThrows<NotSupportedException>(delegate { MiniQuota.OpenInstallPage("Claude"); }, "OpenInstallPage Claude");
            AssertThrows<NotSupportedException>(delegate { MiniQuota.OpenInstallPage("Gemini"); }, "OpenInstallPage Gemini");
            AssertThrows<NotSupportedException>(delegate { MiniQuota.OpenInstallPage(""); }, "OpenInstallPage empty");
            Assert(launched.Count == 0, "Unsupported calls must not launch processes");

            // Missing CLI throws FileNotFoundException for LinkAccount, but OpenInstallPage still works
            MiniQuota.SkipDefaultInstallPathsForTest = true;
            Environment.SetEnvironmentVariable("PATH", tempDir);

            AssertThrows<FileNotFoundException>(delegate { MiniQuota.LinkAccount("Codex"); }, "LinkAccount missing Codex");
            AssertThrows<FileNotFoundException>(delegate { MiniQuota.LinkAccount("Antigravity"); }, "LinkAccount missing Antigravity");
            Assert(launched.Count == 0, "Missing CLI LinkAccount must not launch processes");

            MiniQuota.OpenInstallPage("Codex");
            MiniQuota.OpenInstallPage("Antigravity");
            Assert(launched.Count == 2, "Expected 2 install doc launches");
            Assert(launched[0].UseShellExecute, "Codex install page must use ShellExecute");
            AssertEqual("https://developers.openai.com/codex/cli", launched[0].FileName, "Codex install URL");
            Assert(launched[1].UseShellExecute, "Antigravity install page must use ShellExecute");
            AssertEqual("https://antigravity.google/docs/getting-started/?tab=cli", launched[1].FileName, "Antigravity install URL");

            launched.Clear();

            // Fake CLI binaries for LinkAccount launch verification (no real terminal/browser opened)
            File.WriteAllText(Path.Combine(tempDir, "codex.exe"), "");
            File.WriteAllText(Path.Combine(tempDir, "agy.exe"), "");

            MiniQuota.LinkAccount("codex");
            MiniQuota.LinkAccount("ANTIGRAVITY");
            Assert(launched.Count == 2, "Expected 2 login launches");

            Assert(launched[0].UseShellExecute, "Codex LinkAccount must use ShellExecute for visible terminal");
            Assert(launched[0].WindowStyle == ProcessWindowStyle.Normal, "Codex LinkAccount must show normal window");
            Assert(launched[0].FileName.EndsWith("codex.exe", StringComparison.OrdinalIgnoreCase), "Codex LinkAccount FileName");
            AssertEqual("login", launched[0].Arguments, "Codex LinkAccount Arguments");

            Assert(launched[1].UseShellExecute, "Antigravity LinkAccount must use ShellExecute for visible terminal");
            Assert(launched[1].WindowStyle == ProcessWindowStyle.Normal, "Antigravity LinkAccount must show normal window");
            Assert(launched[1].FileName.EndsWith("agy.exe", StringComparison.OrdinalIgnoreCase), "Antigravity LinkAccount FileName");
            AssertEqual("login", launched[1].Arguments, "Antigravity LinkAccount Arguments");

            // Launch failure must propagate exception to UI
            MiniQuota.StartExternalProcessOverride = delegate(ProcessStartInfo psi)
            {
                throw new InvalidOperationException("Simulated launch failure");
            };
            AssertThrows<InvalidOperationException>(delegate { MiniQuota.LinkAccount("Codex"); }, "LinkAccount launch error propagation");
            AssertThrows<InvalidOperationException>(delegate { MiniQuota.OpenInstallPage("Antigravity"); }, "OpenInstallPage launch error propagation");

            // Fake launch against real resolved CLI paths (intercepted, never starts process)
            MiniQuota.SkipDefaultInstallPathsForTest = false;
            Environment.SetEnvironmentVariable("PATH", prevPath);
            launched.Clear();
            MiniQuota.StartExternalProcessOverride = delegate(ProcessStartInfo psi)
            {
                launched.Add(psi);
            };
            MiniQuota.LinkAccount("Codex");
            MiniQuota.LinkAccount("Antigravity");
            Assert(launched.Count == 2, "Expected 2 intercepted real-path launches");
            Assert(launched[0].UseShellExecute && launched[0].WindowStyle == ProcessWindowStyle.Normal, "Real-path Codex launch flags");
            Assert(launched[0].Arguments.EndsWith("login", StringComparison.Ordinal), "Real-path Codex login args: " + launched[0].Arguments);
            Assert(launched[1].UseShellExecute && launched[1].WindowStyle == ProcessWindowStyle.Normal, "Real-path Antigravity launch flags");
            AssertEqual("login", launched[1].Arguments, "Real-path Antigravity login args");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", prevPath);
            ResetTestHooks();
            DeleteDir(tempDir);
        }
    }

    static void TestLiveReadOnlyStatus()
    {
        ResetTestHooks();
        string codexState = MiniQuota.GetAccountStateAsync("Codex", CancellationToken.None).GetAwaiter().GetResult();
        string agyState = MiniQuota.GetAccountStateAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult();

        HashSet<string> validStates = new HashSet<string>(StringComparer.Ordinal)
        {
            "connected",
            "signed-out",
            "missing",
            "unsupported",
            "unknown"
        };

        Assert(validStates.Contains(codexState), "Unexpected live Codex state: " + codexState);
        Assert(validStates.Contains(agyState), "Unexpected live Antigravity state: " + agyState);
        Assert(codexState != "unsupported" && codexState != "unknown", "Live Codex state should resolve cleanly, got: " + codexState);
        Assert(agyState != "unsupported" && agyState != "unknown", "Live Antigravity state should resolve cleanly, got: " + agyState);

        string codexUsage = MiniQuota.ReadAsync("Codex", CancellationToken.None).GetAwaiter().GetResult();
        string agyUsage = MiniQuota.ReadAsync("Antigravity", CancellationToken.None).GetAwaiter().GetResult();
        Assert(!string.IsNullOrWhiteSpace(codexUsage), "Live Codex ReadAsync must return non-empty text");
        Assert(!string.IsNullOrWhiteSpace(agyUsage), "Live Antigravity ReadAsync must return non-empty text");
        if (agyState == "signed-out")
        {
            AssertEqual("Usage unavailable", agyUsage, "Signed-out Antigravity ReadAsync");
        }

        Console.WriteLine("LIVE Codex=" + codexState + " (" + codexUsage + ") Antigravity=" + agyState + " (" + agyUsage + ")");

        MiniAccount[] t3Accounts = MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert(t3Accounts != null, "Live ListAccountsAsync must return non-null array");
        Dictionary<string, int> driverCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < t3Accounts.Length; i++)
        {
            MiniAccount acct = t3Accounts[i];
            Assert(acct != null, "Live account entry must be non-null");
            Assert(!string.IsNullOrWhiteSpace(acct.Id), "Live account Id must be non-empty");
            Assert(!string.IsNullOrWhiteSpace(acct.Name), "Live account Name must be non-empty");
            Assert(acct.Name.IndexOf('@') < 0, "Live account Name must not expose email");
            Assert(!string.IsNullOrWhiteSpace(acct.Provider), "Live account Provider must be non-empty");
            Assert(!string.IsNullOrWhiteSpace(acct.Usage), "Live account Usage must be non-empty");

            int count;
            driverCounts.TryGetValue(acct.Provider, out count);
            driverCounts[acct.Provider] = count + 1;
        }

        List<string> summaryParts = new List<string>();
        foreach (KeyValuePair<string, int> entry in driverCounts)
        {
            summaryParts.Add(entry.Key + ":" + entry.Value.ToString(CultureInfo.InvariantCulture));
        }
        summaryParts.Sort(StringComparer.Ordinal);
        Console.WriteLine("LIVE T3 accounts=" + t3Accounts.Length.ToString(CultureInfo.InvariantCulture) + " drivers=[" + string.Join(", ", summaryParts.ToArray()) + "]");
    }

    static void TestListAccountsSyntheticFixtures()
    {
        ResetTestHooks();
        string tempDir = CreateTempDir();
        string prevPath = Environment.GetEnvironmentVariable("PATH");
        string prevT3Cli = Environment.GetEnvironmentVariable("T3CODE_CLI_PATH");
        try
        {
            MiniQuota.SkipDefaultInstallPathsForTest = true;
            Environment.SetEnvironmentVariable("PATH", tempDir);
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", "");

            // 1. Missing CLI -> empty array, non-blocking
            MiniAccount[] missing = MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(missing != null && missing.Length == 0, "Missing T3 CLI must return empty array");

            // 2. Cancelled token -> empty array without spawning process
            string exePath = Path.Combine(tempDir, "t3.exe");
            File.WriteAllText(exePath, "");
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", exePath);
            bool overrideCalled = false;
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                overrideCalled = true;
                return Task.FromResult(new MiniQuota.CommandResult { ExitCode = 0, StdOut = "{}" });
            };
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                cts.Cancel();
                MiniAccount[] cancelled = MiniQuota.ListAccountsAsync(cts.Token).GetAwaiter().GetResult();
                Assert(cancelled != null && cancelled.Length == 0, "Cancelled ListAccountsAsync must return empty array");
                Assert(!overrideCalled, "Cancelled ListAccountsAsync must not launch process");
            }

            // 3. Reject unsafe T3CODE_CLI_PATH (relative or % expansion)
            Environment.SetEnvironmentVariable("PATH", tempDir);
            File.Delete(exePath);
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", "t3.exe");
            MiniAccount[] unsafeRelative = MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(unsafeRelative.Length == 0, "Relative T3CODE_CLI_PATH must be rejected");

            string pctPath = Path.Combine(tempDir, "%TEMP%_t3.exe");
            File.WriteAllText(pctPath, "");
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", pctPath);
            MiniAccount[] unsafePct = MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(unsafePct.Length == 0, "Percent-containing T3CODE_CLI_PATH must be rejected");

            // 4. T3CODE_CLI_PATH wins over PATH and passes static args "usage limits"
            File.WriteAllText(exePath, "");
            string pathCmd = Path.Combine(tempDir, "t3.cmd");
            File.WriteAllText(pathCmd, "");
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", exePath);

            DateTime now = DateTime.UtcNow;
            string reset4h = now.AddMinutes(247).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            string reset6d = now.AddHours(149).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            string resetPast = now.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

            string fixtureJson = "{"
                + "\"cached\":true,"
                + "\"accounts\":["
                + "  {\"id\":\"id-codex-1\",\"driver\":\"codex\",\"displayName\":\"Work Alpha\",\"email\":\"alpha@example.com\",\"limits\":{\"windows\":["
                + "    {\"id\":\"session\",\"kind\":\"session\",\"label\":\"Session\",\"usedPercent\":45,\"remainingPercent\":55,\"windowDurationMins\":300,\"resetsAt\":\"" + reset4h + "\"},"
                + "    {\"id\":\"weekly\",\"kind\":\"weekly\",\"label\":\"Weekly\",\"usedPercent\":14,\"remainingPercent\":86,\"windowDurationMins\":10080,\"resetsAt\":\"" + reset6d + "\"}"
                + "  ]}},"
                + "  {\"id\":\"id-codex-2\",\"driver\":\"openai-codex\",\"displayName\":\"user@example.com\",\"email\":\"user@example.com\",\"sourceLabel\":\"Secondary Codex\",\"limits\":{\"windows\":["
                + "    {\"kind\":\"session\",\"usedPercent\":60,\"windowDurationMins\":300}"
                + "  ]}},"
                + "  {\"id\":\"id-agy-1\",\"driver\":\"antigravity\",\"displayName\":\"Personal A\",\"email\":\"a@example.com\",\"limits\":{\"windows\":["
                + "    {\"label\":\"Gemini 3 Pro\",\"remainingPercent\":90,\"resetsAt\":\"" + resetPast + "\"},"
                + "    {\"label\":\"Flash\",\"remainingPercent\":80,\"resetInSeconds\":3600},"
                + "    {\"label\":\"Claude\",\"remainingPercent\":70},"
                + "    {\"label\":\"Tier: (Beta)\",\"remainingPercent\":60},"
                + "    {\"label\":\"Disabled\",\"remainingPercent\":10,\"disabled\":true}"
                + "  ]}},"
                + "  {\"id\":\"id-agy-2\",\"driver\":\"antigravity\",\"displayName\":\"\",\"email\":\"hidden@example.com\",\"limits\":null},"
                + "  {\"id\":\"\",\"driver\":\"claude-code\",\"displayName\":\"Claude Team\",\"email\":\"team@example.com\",\"limits\":{\"resetCredits\":{\"unlimited\":true}}},"
                + "  {\"id\":\"id-gem-1\",\"driver\":\"gemini-cli\",\"displayName\":\"hidden2@example.com\",\"limits\":{\"windows\":[{\"label\":\"Daily\",\"remainingFraction\":0.5}]}},"
                + "  {\"id\":\"id-cur-1\",\"driver\":\"cursor\",\"displayName\":\"Cursor Seat\",\"limits\":{\"windows\":[{\"label\":\"Bad\"}]}}"
                + "]}";

            string capturedFile = null;
            string capturedArgs = null;
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                capturedFile = psi.FileName;
                capturedArgs = psi.Arguments;
                return Task.FromResult(new MiniQuota.CommandResult
                {
                    ExitCode = 0,
                    StdOut = fixtureJson,
                    StdErr = ""
                });
            };

            MiniAccount[] accounts = MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult();
            AssertEqual(exePath, capturedFile, "T3CODE_CLI_PATH must resolve first");
            AssertEqual("usage limits", capturedArgs, "T3 static arguments");
            Assert(accounts.Length == 7, "Expected 7 accounts (including multiple same driver), got " + accounts.Length);

            // Codex #1
            AssertEqual("id-codex-1", accounts[0].Id, "Codex 1 Id");
            AssertEqual("Work Alpha", accounts[0].Name, "Codex 1 Name");
            AssertEqual("Codex", accounts[0].Provider, "Codex 1 Provider");
            Assert(accounts[0].Usage.StartsWith("5h 55% (", StringComparison.Ordinal) && accounts[0].Usage.Contains(", week 86% ("), "Codex 1 Usage: " + accounts[0].Usage);

            // Codex #2 (email displayName rejected -> sourceLabel used, usedPercent fallback without resetsAt)
            AssertEqual("id-codex-2", accounts[1].Id, "Codex 2 Id");
            AssertEqual("Secondary Codex", accounts[1].Name, "Codex 2 Name");
            AssertEqual("Codex", accounts[1].Provider, "Codex 2 Provider");
            AssertEqual("5h 40%", accounts[1].Usage, "Codex 2 Usage without fabricated reset");

            // Antigravity #1 (4 active windows, disabled skipped, custom label sanitized)
            AssertEqual("id-agy-1", accounts[2].Id, "Agy 1 Id");
            AssertEqual("Personal A", accounts[2].Name, "Agy 1 Name");
            AssertEqual("Antigravity", accounts[2].Provider, "Agy 1 Provider");
            Assert(accounts[2].Usage.Contains("Gemini 3 Pro 90% (now)"), "Agy 1 window 1: " + accounts[2].Usage);
            Assert(accounts[2].Usage.Contains("Flash 80% ("), "Agy 1 window 2: " + accounts[2].Usage);
            Assert(accounts[2].Usage.Contains("Claude 70%"), "Agy 1 window 3: " + accounts[2].Usage);
            Assert(accounts[2].Usage.Contains("Tier Beta 60%"), "Agy 1 window 4 sanitized: " + accounts[2].Usage);
            Assert(!accounts[2].Usage.Contains("Disabled"), "Disabled window must be excluded");

            // Antigravity #2 (blank displayName must NOT fall back to email; null limits -> Usage unavailable)
            AssertEqual("id-agy-2", accounts[3].Id, "Agy 2 Id");
            AssertEqual("Antigravity", accounts[3].Name, "Agy 2 Name fallback");
            Assert(accounts[3].Name.IndexOf('@') < 0, "Agy 2 Name must not contain email");
            AssertEqual("Antigravity", accounts[3].Provider, "Agy 2 Provider");
            AssertEqual("Usage unavailable", accounts[3].Usage, "Agy 2 Usage unavailable");

            // Claude (stable deterministic fallback id, unlimited)
            AssertEqual("claude-code:4", accounts[4].Id, "Claude deterministic fallback Id");
            AssertEqual("Claude Team", accounts[4].Name, "Claude Name");
            AssertEqual("Claude", accounts[4].Provider, "Claude Provider");
            AssertEqual("Unlimited", accounts[4].Usage, "Claude Unlimited");

            // Gemini (email-like displayName rejected even without email field -> Provider fallback)
            AssertEqual("id-gem-1", accounts[5].Id, "Gemini Id");
            AssertEqual("Gemini", accounts[5].Name, "Gemini Name email avoided");
            AssertEqual("Gemini", accounts[5].Provider, "Gemini Provider");
            AssertEqual("Daily 50%", accounts[5].Usage, "Gemini remainingFraction");

            // Unknown driver capitalized; window missing percent skipped -> Usage unavailable
            AssertEqual("id-cur-1", accounts[6].Id, "Cursor Id");
            AssertEqual("Cursor Seat", accounts[6].Name, "Cursor Name");
            AssertEqual("Cursor", accounts[6].Provider, "Cursor Provider");
            AssertEqual("Usage unavailable", accounts[6].Usage, "Cursor missing percent must not fabricate");

            // 5. Transient/error/bad-json outcomes return empty array
            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { TimedOut = true });
            };
            Assert(MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult().Length == 0, "TimedOut returns empty");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { StartFailed = true });
            };
            Assert(MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult().Length == 0, "StartFailed returns empty");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { FileMissing = true });
            };
            Assert(MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult().Length == 0, "FileMissing returns empty");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { ExitCode = 1, StdOut = fixtureJson, StdErr = "err" });
            };
            Assert(MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult().Length == 0, "Non-zero ExitCode returns empty");

            MiniQuota.RunProcessOverride = delegate(ProcessStartInfo psi, CancellationToken tok)
            {
                return Task.FromResult(new MiniQuota.CommandResult { ExitCode = 0, StdOut = "not json" });
            };
            Assert(MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult().Length == 0, "Invalid JSON returns empty");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", prevPath);
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", prevT3Cli);
            ResetTestHooks();
            DeleteDir(tempDir);
        }
    }

    static void TestListAccountsFakeSubprocessAndTimeout()
    {
        ResetTestHooks();
        string tempDir = CreateTempDir();
        string prevPath = Environment.GetEnvironmentVariable("PATH");
        string prevT3Cli = Environment.GetEnvironmentVariable("T3CODE_CLI_PATH");
        try
        {
            MiniQuota.SkipDefaultInstallPathsForTest = true;
            Environment.SetEnvironmentVariable("PATH", tempDir);

            string fakeT3Cmd = Path.Combine(tempDir, "t3.cmd");
            File.WriteAllText(
                fakeT3Cmd,
                "@echo off\r\n" +
                "if \"%1 %2\"==\"usage limits\" (\r\n" +
                "  echo {\"accounts\":[{\"id\":\"sub-1\",\"driver\":\"codex\",\"displayName\":\"Sub Codex\",\"limits\":{\"windows\":[{\"kind\":\"session\",\"windowDurationMins\":300,\"remainingPercent\":72}]}}]}\r\n" +
                "  exit /b 0\r\n" +
                ")\r\n" +
                "exit /b 2\r\n");

            // Resolve via PATH
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", "");
            MiniAccount[] pathAccounts = MiniQuota.ListAccountsAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert(pathAccounts.Length == 1, "Fake t3.cmd via PATH expected 1 account");
            AssertEqual("sub-1", pathAccounts[0].Id, "Fake t3.cmd Id");
            AssertEqual("Sub Codex", pathAccounts[0].Name, "Fake t3.cmd Name");
            AssertEqual("Codex", pathAccounts[0].Provider, "Fake t3.cmd Provider");
            AssertEqual("5h 72%", pathAccounts[0].Usage, "Fake t3.cmd Usage");

            // Resolve via T3CODE_CLI_PATH (hanging script cancelled quickly without blocking)
            string slowCmd = Path.Combine(tempDir, "slow_t3.cmd");
            File.WriteAllText(
                slowCmd,
                "@echo off\r\n" +
                "ping -n 15 127.0.0.1 >nul\r\n" +
                "echo {}\r\n");
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", slowCmd);

            Stopwatch sw = Stopwatch.StartNew();
            MiniAccount[] timedOut;
            using (CancellationTokenSource cts = new CancellationTokenSource(200))
            {
                timedOut = MiniQuota.ListAccountsAsync(cts.Token).GetAwaiter().GetResult();
            }
            sw.Stop();
            Assert(timedOut != null && timedOut.Length == 0, "Cancelled slow t3.cmd must return empty array");
            Assert(sw.ElapsedMilliseconds < 4000, "Slow t3.cmd cancellation should return promptly, took " + sw.ElapsedMilliseconds + "ms");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", prevPath);
            Environment.SetEnvironmentVariable("T3CODE_CLI_PATH", prevT3Cli);
            ResetTestHooks();
            DeleteDir(tempDir);
        }
    }

    static void Main()
    {
        TestUnsupportedProvidersAndCancellation();
        TestClassificationAndTransientFailures();
        TestFakeSubprocessCmdScripts();
        TestFakeLaunchesAndErrors();
        TestListAccountsSyntheticFixtures();
        TestListAccountsFakeSubprocessAndTimeout();
        TestLiveReadOnlyStatus();
        Console.WriteLine("ALL MINIQUOTA TESTS PASSED");
    }
}
