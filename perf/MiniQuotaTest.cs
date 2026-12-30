using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    }

    static void Main()
    {
        TestUnsupportedProvidersAndCancellation();
        TestClassificationAndTransientFailures();
        TestFakeSubprocessCmdScripts();
        TestFakeLaunchesAndErrors();
        TestLiveReadOnlyStatus();
        Console.WriteLine("ALL MINIQUOTA TESTS PASSED");
    }
}
