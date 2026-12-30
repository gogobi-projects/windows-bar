using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class MiniAccount
{
    public string Id;
    public string Name;
    public string Provider;
    public string Usage;
}

internal static class MiniQuota
{
    internal const string StateConnected = "connected";
    internal const string StateSignedOut = "signed-out";
    internal const string StateMissing = "missing";
    internal const string StateUnsupported = "unsupported";
    internal const string StateUnknown = "unknown";

    const string UnavailableText = "Usage unavailable";
    const string T3UsageLimitsArgs = "usage limits";
    const string CodexInstallDocsUrl = "https://developers.openai.com/codex/cli";
    const string AntigravityInstallDocsUrl = "https://antigravity.google/docs/getting-started/?tab=cli";
    const int ProcessTimeoutMs = 8000;
    const int GracefulExitWaitMs = 350;
    const int MaxStdoutChars = 262144;
    static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    static readonly Dictionary<string, string> DriverProviderMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { "codex", "Codex" },
        { "openai-codex", "Codex" },
        { "antigravity", "Antigravity" },
        { "agy", "Antigravity" },
        { "claude", "Claude" },
        { "claude-code", "Claude" },
        { "claude_code", "Claude" },
        { "anthropic", "Claude" },
        { "gemini", "Gemini" },
        { "gemini-cli", "Gemini" },
        { "gemini_cli", "Gemini" }
    };

    internal static bool SkipDefaultInstallPathsForTest = false;
    internal static Func<ProcessStartInfo, CancellationToken, Task<CommandResult>> RunProcessOverride = null;
    internal static Action<ProcessStartInfo> StartExternalProcessOverride = null;

    internal enum ProviderKind
    {
        Unsupported,
        Codex,
        Antigravity
    }

    sealed class ProviderSpec
    {
        public ProviderKind Kind;
        public string Name;
        public string StatusArguments;
        public string LoginArguments;
        public string InstallUrl;
        public string MissingCliMessage;
    }

    internal sealed class CommandResult
    {
        public int ExitCode;
        public string StdOut;
        public string StdErr;
        public bool TimedOut;
        public bool FileMissing;
        public bool StartFailed;
    }

    static readonly ProviderSpec CodexSpec = new ProviderSpec
    {
        Kind = ProviderKind.Codex,
        Name = "Codex",
        StatusArguments = "login status",
        LoginArguments = "login",
        InstallUrl = CodexInstallDocsUrl,
        MissingCliMessage = "Codex CLI was not found. Install Codex CLI and try again."
    };

    static readonly ProviderSpec AntigravitySpec = new ProviderSpec
    {
        Kind = ProviderKind.Antigravity,
        Name = "Antigravity",
        StatusArguments = "login --status",
        LoginArguments = "login",
        InstallUrl = AntigravityInstallDocsUrl,
        MissingCliMessage = "Antigravity CLI (agy) was not found. Install Antigravity CLI and try again."
    };

    struct QuotaWindow
    {
        public string Label;
        public int RemainingPercent;
        public string ResetText;
    }

    sealed class ProcessLauncher
    {
        public string FileName;
        public string Arguments;
    }

    static ProviderSpec ResolveProvider(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return null;
        }

        string normalized = provider.Trim();
        if (string.Equals(normalized, "Codex", StringComparison.OrdinalIgnoreCase))
        {
            return CodexSpec;
        }
        if (string.Equals(normalized, "Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return AntigravitySpec;
        }
        return null;
    }

    public static async Task<MiniAccount[]> ListAccountsAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return new MiniAccount[0];
        }

        try
        {
            ProcessLauncher launcher = ResolveT3Command(T3UsageLimitsArgs);
            if (launcher == null)
            {
                return new MiniAccount[0];
            }

            CommandResult result = await RunStatusCommandAsync(launcher, token).ConfigureAwait(false);
            if (result == null || result.FileMissing || result.TimedOut || result.StartFailed || result.ExitCode != 0)
            {
                return new MiniAccount[0];
            }

            return ParseT3AccountsOutput(result.StdOut, DateTime.UtcNow);
        }
        catch
        {
            return new MiniAccount[0];
        }
    }

    public static async Task<string> ReadAsync(string provider, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return UnavailableText;
        }

        ProviderSpec spec = ResolveProvider(provider);
        if (spec == null)
        {
            return UnavailableText;
        }

        try
        {
            if (spec.Kind == ProviderKind.Codex)
            {
                return await ReadCodexAsync(token).ConfigureAwait(false);
            }
            if (spec.Kind == ProviderKind.Antigravity)
            {
                return await ReadAntigravityAsync(token).ConfigureAwait(false);
            }
        }
        catch
        {
            return UnavailableText;
        }

        return UnavailableText;
    }

    public static async Task<string> GetAccountStateAsync(string provider, CancellationToken token)
    {
        ProviderSpec spec = ResolveProvider(provider);
        if (spec == null)
        {
            return StateUnsupported;
        }

        if (token.IsCancellationRequested)
        {
            return StateUnknown;
        }

        try
        {
            ProcessLauncher launcher = ResolveProviderCommand(spec, spec.StatusArguments, false);
            if (launcher == null)
            {
                return StateMissing;
            }

            CommandResult result = await RunStatusCommandAsync(launcher, token).ConfigureAwait(false);
            return ClassifyAccountState(spec.Kind, result);
        }
        catch
        {
            return StateUnknown;
        }
    }

    public static void LinkAccount(string provider)
    {
        ProviderSpec spec = ResolveProvider(provider);
        if (spec == null)
        {
            throw new NotSupportedException("Account linking is only supported for Codex and Antigravity.");
        }

        ProcessLauncher launcher = ResolveProviderCommand(spec, spec.LoginArguments, true);
        if (launcher == null)
        {
            throw new FileNotFoundException(spec.MissingCliMessage);
        }

        ProcessStartInfo psi = new ProcessStartInfo
        {
            FileName = launcher.FileName,
            Arguments = launcher.Arguments,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal
        };

        StartExternalProcess(psi, "Unable to launch the interactive sign-in terminal for " + spec.Name + ".");
    }

    public static void OpenInstallPage(string provider)
    {
        ProviderSpec spec = ResolveProvider(provider);
        if (spec == null)
        {
            throw new NotSupportedException("Install documentation is only available for Codex and Antigravity.");
        }

        ProcessStartInfo psi = new ProcessStartInfo
        {
            FileName = spec.InstallUrl,
            UseShellExecute = true
        };

        StartExternalProcess(psi, "Unable to open the install documentation page for " + spec.Name + ".");
    }

    static async Task<string> ReadCodexAsync(CancellationToken outerToken)
    {
        ProcessLauncher launcher = ResolveCodexCommand("app-server --stdio", false);
        if (launcher == null)
        {
            return UnavailableText;
        }

        using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken))
        {
            cts.CancelAfter(ProcessTimeoutMs);
            Process process = StartProcess(launcher.FileName, launcher.Arguments);
            if (process == null)
            {
                return UnavailableText;
            }

            object sync = new object();
            bool disposed = false;
            using (cts.Token.Register(delegate
            {
                lock (sync)
                {
                    if (!disposed)
                    {
                        KillProcessTree(process);
                    }
                }
            }))
            {
                try
                {
                    process.ErrorDataReceived += delegate { };
                    process.BeginErrorReadLine();

                    await WriteLineAsync(
                        process.StandardInput,
                        "{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"windows-bar-mini-quota\",\"version\":\"1.0.0\"}}}").ConfigureAwait(false);

                    bool initializedSent = false;
                    while (!cts.IsCancellationRequested)
                    {
                        string line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                        if (line == null)
                        {
                            break;
                        }

                        IDictionary<string, object> msg = TryParseJsonObject(line);
                        if (msg == null)
                        {
                            continue;
                        }

                        long id;
                        if (!TryGetLong(TryGetValue(msg, "id"), out id))
                        {
                            continue;
                        }

                        if (TryGetValue(msg, "error") != null)
                        {
                            return UnavailableText;
                        }

                        if (id == 1 && !initializedSent)
                        {
                            initializedSent = true;
                            await WriteLineAsync(process.StandardInput, "{\"method\":\"initialized\"}").ConfigureAwait(false);
                            await WriteLineAsync(
                                process.StandardInput,
                                "{\"id\":2,\"method\":\"account/rateLimits/read\",\"params\":{\"excludeResetCreditDetails\":true}}").ConfigureAwait(false);
                        }
                        else if (id == 2)
                        {
                            IDictionary<string, object> result = AsDict(TryGetValue(msg, "result"));
                            return FormatCodexResult(result, DateTime.UtcNow);
                        }
                    }
                }
                catch
                {
                    return UnavailableText;
                }
                finally
                {
                    CleanupProcess(process, sync, ref disposed);
                }
            }
        }

        return UnavailableText;
    }

    static async Task<string> ReadAntigravityAsync(CancellationToken outerToken)
    {
        ProcessLauncher launcher = ResolveAgyCommand("usage --json", false);
        if (launcher == null)
        {
            return UnavailableText;
        }

        using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken))
        {
            cts.CancelAfter(ProcessTimeoutMs);
            Process process = StartProcess(launcher.FileName, launcher.Arguments);
            if (process == null)
            {
                return UnavailableText;
            }

            object sync = new object();
            bool disposed = false;
            using (cts.Token.Register(delegate
            {
                lock (sync)
                {
                    if (!disposed)
                    {
                        KillProcessTree(process);
                    }
                }
            }))
            {
                try
                {
                    try
                    {
                        process.StandardInput.Close();
                    }
                    catch
                    {
                    }

                    process.ErrorDataReceived += delegate { };
                    process.BeginErrorReadLine();

                    string stdout = await ReadBoundedTextAsync(process.StandardOutput, MaxStdoutChars, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested || string.IsNullOrWhiteSpace(stdout))
                    {
                        return UnavailableText;
                    }

                    if (!WaitForExitBounded(process, 1000) || process.ExitCode != 0)
                    {
                        return UnavailableText;
                    }

                    return FormatAntigravityOutput(stdout, DateTime.UtcNow);
                }
                catch
                {
                    return UnavailableText;
                }
                finally
                {
                    CleanupProcess(process, sync, ref disposed);
                }
            }
        }
    }

    static string FormatCodexResult(IDictionary<string, object> result, DateTime nowUtc)
    {
        if (result == null)
        {
            return UnavailableText;
        }

        IDictionary<string, object> snapshot = SelectCodexSnapshot(result);
        if (snapshot == null)
        {
            return UnavailableText;
        }

        List<QuotaWindow> windows = new List<QuotaWindow>(2);
        AddCodexWindow(windows, AsDict(TryGetValue(snapshot, "primary")), "5h", nowUtc);
        AddCodexWindow(windows, AsDict(TryGetValue(snapshot, "secondary")), "week", nowUtc);

        if (windows.Count > 0)
        {
            return JoinWindows(windows);
        }

        IDictionary<string, object> credits = AsDict(TryGetValue(snapshot, "credits"));
        bool unlimited;
        if (credits != null && TryGetBool(TryGetValue(credits, "unlimited"), out unlimited) && unlimited)
        {
            return "Unlimited";
        }

        return UnavailableText;
    }

    static IDictionary<string, object> SelectCodexSnapshot(IDictionary<string, object> result)
    {
        IDictionary<string, object> primarySnapshot = AsDict(TryGetValue(result, "rateLimits"));
        if (HasCodexWindow(primarySnapshot))
        {
            return primarySnapshot;
        }

        IDictionary<string, object> byId = AsDict(TryGetValue(result, "rateLimitsByLimitId"));
        if (byId != null)
        {
            IDictionary<string, object> codexSnapshot = AsDict(TryGetValue(byId, "codex"));
            if (HasCodexWindow(codexSnapshot))
            {
                return codexSnapshot;
            }

            foreach (KeyValuePair<string, object> entry in byId)
            {
                IDictionary<string, object> candidate = AsDict(entry.Value);
                if (HasCodexWindow(candidate))
                {
                    return candidate;
                }
            }
        }

        return primarySnapshot;
    }

    static bool HasCodexWindow(IDictionary<string, object> snapshot)
    {
        if (snapshot == null)
        {
            return false;
        }
        return AsDict(TryGetValue(snapshot, "primary")) != null || AsDict(TryGetValue(snapshot, "secondary")) != null;
    }

    static void AddCodexWindow(List<QuotaWindow> windows, IDictionary<string, object> rawWindow, string fallbackLabel, DateTime nowUtc)
    {
        if (rawWindow == null)
        {
            return;
        }

        double usedPercent;
        if (!TryGetDouble(TryGetValue(rawWindow, "usedPercent"), out usedPercent))
        {
            return;
        }

        long durationMins;
        string label = TryGetLong(TryGetValue(rawWindow, "windowDurationMins"), out durationMins)
            ? FormatDurationLabel(durationMins, fallbackLabel)
            : fallbackLabel;

        string resetText = null;
        long resetsAtEpoch;
        if (TryGetLong(TryGetValue(rawWindow, "resetsAt"), out resetsAtEpoch) && resetsAtEpoch > 0)
        {
            DateTime resetUtc = UnixEpochUtc.AddSeconds(resetsAtEpoch);
            resetText = FormatCountdown(resetUtc, nowUtc);
        }

        windows.Add(new QuotaWindow
        {
            Label = label,
            RemainingPercent = ClampPercent(100.0 - usedPercent),
            ResetText = resetText
        });
    }

    static string FormatAntigravityOutput(string stdout, DateTime nowUtc)
    {
        IDictionary<string, object> root = TryParseJsonRoot(stdout);
        if (root == null)
        {
            return UnavailableText;
        }

        IDictionary<string, object> command = AsDict(TryGetValue(root, "command"));
        IDictionary<string, object> data = AsDict(TryGetValue(command ?? root, "data"));
        IDictionary<string, object> container = data ?? command ?? root;

        List<string> groupSummaries = new List<string>();
        object groupsRaw = TryGetValue(container, "groups");
        IList groupsList = AsList(groupsRaw);
        if (groupsList != null)
        {
            CollectGroupSummaries(groupsList, nowUtc, groupSummaries);
        }
        else
        {
            IDictionary<string, object> groupsDict = AsDict(groupsRaw);
            if (groupsDict != null)
            {
                foreach (KeyValuePair<string, object> entry in groupsDict)
                {
                    IDictionary<string, object> groupObj = AsDict(entry.Value);
                    if (groupObj != null)
                    {
                        AddGroupSummary(groupObj, entry.Key, nowUtc, groupSummaries);
                    }
                }
            }
        }

        if (groupSummaries.Count == 1)
        {
            return groupSummaries[0];
        }
        if (groupSummaries.Count > 1)
        {
            int limit = Math.Min(groupSummaries.Count, 2);
            return string.Join(" | ", groupSummaries.GetRange(0, limit).ToArray());
        }

        List<QuotaWindow> directWindows = new List<QuotaWindow>();
        object bucketsRaw = TryGetValue(container, "buckets") ?? TryGetValue(container, "quota");
        CollectBuckets(bucketsRaw, nowUtc, directWindows);
        return directWindows.Count > 0 ? JoinWindows(directWindows) : UnavailableText;
    }

    static void CollectGroupSummaries(IList groupsList, DateTime nowUtc, List<string> groupSummaries)
    {
        bool multipleGroups = groupsList.Count > 1;
        foreach (object item in groupsList)
        {
            IDictionary<string, object> groupObj = AsDict(item);
            if (groupObj == null)
            {
                continue;
            }
            string groupLabel = multipleGroups ? ShortGroupLabel(TryGetString(TryGetValue(groupObj, "name", "id", "label"))) : null;
            AddGroupSummary(groupObj, groupLabel, nowUtc, groupSummaries);
        }
    }

    static void AddGroupSummary(IDictionary<string, object> groupObj, string groupLabel, DateTime nowUtc, List<string> groupSummaries)
    {
        List<QuotaWindow> windows = new List<QuotaWindow>();
        CollectBuckets(TryGetValue(groupObj, "buckets"), nowUtc, windows);
        if (windows.Count == 0)
        {
            return;
        }

        string joined = JoinWindows(windows);
        groupSummaries.Add(string.IsNullOrEmpty(groupLabel) ? joined : (groupLabel + ": " + joined));
    }

    static void CollectBuckets(object bucketsRaw, DateTime nowUtc, List<QuotaWindow> windows)
    {
        IList list = AsList(bucketsRaw);
        if (list != null)
        {
            foreach (object item in list)
            {
                AddAgyBucket(AsDict(item), null, nowUtc, windows);
            }
            return;
        }

        IDictionary<string, object> dict = AsDict(bucketsRaw);
        if (dict != null)
        {
            foreach (KeyValuePair<string, object> entry in dict)
            {
                AddAgyBucket(AsDict(entry.Value), entry.Key, nowUtc, windows);
            }
        }
    }

    static void AddAgyBucket(IDictionary<string, object> bucket, string fallbackKey, DateTime nowUtc, List<QuotaWindow> windows)
    {
        if (bucket == null)
        {
            return;
        }

        bool disabled;
        if (TryGetBool(TryGetValue(bucket, "disabled"), out disabled) && disabled)
        {
            return;
        }

        double remainingPercent;
        double remainingFraction;
        if (TryGetDouble(TryGetValue(bucket, "remaining_fraction", "remainingFraction"), out remainingFraction))
        {
            remainingPercent = remainingFraction * 100.0;
        }
        else if (!TryGetDouble(TryGetValue(bucket, "remaining_percent", "remainingPercent", "remaining_percentage"), out remainingPercent))
        {
            return;
        }

        string rawLabel = TryGetString(TryGetValue(bucket, "window", "name", "label", "id")) ?? fallbackKey;
        string label = NormalizeWindowLabel(rawLabel);
        string resetText = ResolveResetText(bucket, nowUtc);

        windows.Add(new QuotaWindow
        {
            Label = label,
            RemainingPercent = ClampPercent(remainingPercent),
            ResetText = resetText
        });
    }

    static MiniAccount[] ParseT3AccountsOutput(string stdout, DateTime nowUtc)
    {
        IDictionary<string, object> root = TryParseJsonRoot(stdout);
        if (root == null)
        {
            return new MiniAccount[0];
        }

        IList rawAccounts = AsList(TryGetValue(root, "accounts"));
        if (rawAccounts == null || rawAccounts.Count == 0)
        {
            return new MiniAccount[0];
        }

        List<MiniAccount> accounts = new List<MiniAccount>(rawAccounts.Count);
        for (int i = 0; i < rawAccounts.Count; i++)
        {
            IDictionary<string, object> acct = AsDict(rawAccounts[i]);
            if (acct == null)
            {
                continue;
            }

            string rawDriver = TryGetString(TryGetValue(acct, "driver", "provider"));
            string provider = MapDriverToProvider(rawDriver);
            string rawId = TryGetString(TryGetValue(acct, "id", "accountId"));
            string id = !string.IsNullOrWhiteSpace(rawId)
                ? rawId.Trim()
                : (NormalizeDriverKey(rawDriver) + ":" + i.ToString(CultureInfo.InvariantCulture));
            string name = PickAccountDisplayName(acct, provider);
            string usage = FormatT3AccountLimits(AsDict(TryGetValue(acct, "limits")), nowUtc);

            accounts.Add(new MiniAccount
            {
                Id = id,
                Name = name,
                Provider = provider,
                Usage = usage
            });
        }

        return accounts.ToArray();
    }

    static string MapDriverToProvider(string driver)
    {
        if (string.IsNullOrWhiteSpace(driver))
        {
            return "Unknown";
        }

        string trimmed = driver.Trim();
        string mapped;
        if (DriverProviderMap.TryGetValue(trimmed, out mapped))
        {
            return mapped;
        }

        string hyphenated = trimmed.Replace('_', '-');
        if (DriverProviderMap.TryGetValue(hyphenated, out mapped))
        {
            return mapped;
        }

        if (trimmed.Length == 1)
        {
            return trimmed.ToUpperInvariant();
        }
        return char.ToUpperInvariant(trimmed[0]) + trimmed.Substring(1);
    }

    static string NormalizeDriverKey(string driver)
    {
        if (string.IsNullOrWhiteSpace(driver))
        {
            return "account";
        }
        return driver.Trim().ToLowerInvariant();
    }

    static string PickAccountDisplayName(IDictionary<string, object> acct, string provider)
    {
        string email = TryGetString(TryGetValue(acct, "email"));
        string displayName = TryGetString(TryGetValue(acct, "displayName", "display_name", "name"));
        if (!string.IsNullOrWhiteSpace(displayName) && !LooksLikeEmail(displayName, email))
        {
            return displayName.Trim();
        }

        string sourceLabel = TryGetString(TryGetValue(acct, "sourceLabel", "source_label"));
        if (!string.IsNullOrWhiteSpace(sourceLabel) && !LooksLikeEmail(sourceLabel, email))
        {
            return sourceLabel.Trim();
        }

        return !string.IsNullOrWhiteSpace(provider) ? provider : "Account";
    }

    static bool LooksLikeEmail(string value, string emailField)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (!string.IsNullOrWhiteSpace(emailField) &&
            string.Equals(trimmed, emailField.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int at = trimmed.IndexOf('@');
        if (at <= 0 || trimmed.IndexOf(' ') >= 0 || at != trimmed.LastIndexOf('@'))
        {
            return false;
        }

        int dot = trimmed.IndexOf('.', at + 1);
        return dot > at + 1 && dot < trimmed.Length - 1;
    }

    static string FormatT3AccountLimits(IDictionary<string, object> limits, DateTime nowUtc)
    {
        if (limits == null)
        {
            return UnavailableText;
        }

        List<QuotaWindow> windows = new List<QuotaWindow>();
        IList rawWindows = AsList(TryGetValue(limits, "windows"));
        if (rawWindows != null)
        {
            for (int i = 0; i < rawWindows.Count; i++)
            {
                AddT3Window(windows, AsDict(rawWindows[i]), nowUtc);
            }
        }

        if (windows.Count > 0)
        {
            return JoinWindows(windows);
        }

        if (IsUnlimitedLimits(limits))
        {
            return "Unlimited";
        }

        return UnavailableText;
    }

    static bool IsUnlimitedLimits(IDictionary<string, object> limits)
    {
        bool unlimited;
        if (TryGetBool(TryGetValue(limits, "unlimited"), out unlimited) && unlimited)
        {
            return true;
        }

        IDictionary<string, object> credits = AsDict(TryGetValue(limits, "credits"));
        if (credits != null && TryGetBool(TryGetValue(credits, "unlimited"), out unlimited) && unlimited)
        {
            return true;
        }

        IDictionary<string, object> resetCredits = AsDict(TryGetValue(limits, "resetCredits", "reset_credits"));
        if (resetCredits != null && TryGetBool(TryGetValue(resetCredits, "unlimited"), out unlimited) && unlimited)
        {
            return true;
        }

        return false;
    }

    static void AddT3Window(List<QuotaWindow> windows, IDictionary<string, object> rawWindow, DateTime nowUtc)
    {
        if (rawWindow == null)
        {
            return;
        }

        bool disabled;
        if (TryGetBool(TryGetValue(rawWindow, "disabled"), out disabled) && disabled)
        {
            return;
        }

        double remainingPercent;
        double remainingFraction;
        double usedPercent;
        if (TryGetDouble(TryGetValue(rawWindow, "remainingPercent", "remaining_percent", "remaining_percentage"), out remainingPercent))
        {
        }
        else if (TryGetDouble(TryGetValue(rawWindow, "remainingFraction", "remaining_fraction"), out remainingFraction))
        {
            remainingPercent = remainingFraction * 100.0;
        }
        else if (TryGetDouble(TryGetValue(rawWindow, "usedPercent", "used_percent"), out usedPercent))
        {
            remainingPercent = 100.0 - usedPercent;
        }
        else
        {
            return;
        }

        if (double.IsNaN(remainingPercent) || double.IsInfinity(remainingPercent))
        {
            return;
        }

        windows.Add(new QuotaWindow
        {
            Label = ResolveT3WindowLabel(rawWindow),
            RemainingPercent = ClampPercent(remainingPercent),
            ResetText = ResolveResetText(rawWindow, nowUtc)
        });
    }

    static string ResolveT3WindowLabel(IDictionary<string, object> rawWindow)
    {
        string rawLabel = TryGetString(TryGetValue(rawWindow, "label", "name", "window"));
        string kind = TryGetString(TryGetValue(rawWindow, "kind"));
        string winId = TryGetString(TryGetValue(rawWindow, "id"));
        long durationMins;
        bool hasDuration = TryGetLong(TryGetValue(rawWindow, "windowDurationMins", "window_duration_mins"), out durationMins) && durationMins > 0;

        if (string.Equals(rawLabel, "Session", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(rawLabel) && string.Equals(kind, "session", StringComparison.OrdinalIgnoreCase)))
        {
            return hasDuration ? FormatDurationLabel(durationMins, "Session") : "Session";
        }

        if (string.Equals(rawLabel, "Weekly", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawLabel, "Week", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(rawLabel) && string.Equals(kind, "weekly", StringComparison.OrdinalIgnoreCase)))
        {
            return FormatDurationLabel(hasDuration ? durationMins : 10080, "week");
        }

        if (!string.IsNullOrWhiteSpace(rawLabel))
        {
            return SanitizeWireLabel(NormalizeWindowLabel(rawLabel));
        }
        if (hasDuration)
        {
            return FormatDurationLabel(durationMins, string.Empty);
        }
        if (!string.IsNullOrWhiteSpace(kind))
        {
            return SanitizeWireLabel(NormalizeWindowLabel(kind));
        }
        if (!string.IsNullOrWhiteSpace(winId))
        {
            return SanitizeWireLabel(NormalizeWindowLabel(winId));
        }
        return string.Empty;
    }

    static string SanitizeWireLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return string.Empty;
        }

        StringBuilder sb = new StringBuilder(label.Length);
        bool prevSpace = false;
        for (int i = 0; i < label.Length; i++)
        {
            char c = label[i];
            if (c == '|' || c == ':' || c == ',' || c == '%' || c == '(' || c == ')' || char.IsControl(c) || char.IsWhiteSpace(c))
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    static string ResolveResetText(IDictionary<string, object> obj, DateTime nowUtc)
    {
        object resetVal = TryGetValue(obj, "resetsAt", "resetAt", "reset_at", "resetTime", "reset_time");
        DateTime resetUtc;
        if (TryParseTimestamp(resetVal, out resetUtc))
        {
            return FormatCountdown(resetUtc, nowUtc);
        }

        long resetInSecs;
        if (TryGetLong(TryGetValue(obj, "resetInSeconds", "reset_in_seconds"), out resetInSecs) && resetInSecs >= 0)
        {
            return FormatCountdown(nowUtc.AddSeconds(resetInSecs), nowUtc);
        }

        return null;
    }

    static string JoinWindows(List<QuotaWindow> windows)
    {
        int count = Math.Min(windows.Count, 4);
        string[] parts = new string[count];
        for (int i = 0; i < count; i++)
        {
            QuotaWindow w = windows[i];
            string pct = w.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "%";
            string prefix = string.IsNullOrEmpty(w.Label) ? pct : (w.Label + " " + pct);
            parts[i] = string.IsNullOrEmpty(w.ResetText) ? prefix : (prefix + " (" + w.ResetText + ")");
        }
        return string.Join(", ", parts);
    }

    static string ShortGroupLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string lower = raw.Trim().ToLowerInvariant();
        if (lower.Contains("gemini"))
        {
            return "Gemini";
        }
        if (lower.Contains("claude") || lower.Contains("3p") || lower.Contains("third") || lower.Contains("partner"))
        {
            return "3P";
        }
        return raw.Trim();
    }

    static string NormalizeWindowLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string lower = raw.Trim().ToLowerInvariant();
        if (lower.Contains("5h") || lower.Contains("5 hour") || lower.Contains("5-hour"))
        {
            return "5h";
        }
        if (lower.Contains("week") || lower.Contains("7d") || lower.Contains("7 day") || lower.Contains("7-day"))
        {
            return "week";
        }
        return raw.Trim();
    }

    static string FormatDurationLabel(long minutes, string fallback)
    {
        if (minutes <= 0)
        {
            return fallback;
        }
        if (minutes == 10080)
        {
            return "week";
        }
        if (minutes % 1440 == 0)
        {
            return (minutes / 1440).ToString(CultureInfo.InvariantCulture) + "d";
        }
        if (minutes % 60 == 0)
        {
            return (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h";
        }
        return minutes.ToString(CultureInfo.InvariantCulture) + "m";
    }

    static string FormatCountdown(DateTime resetUtc, DateTime nowUtc)
    {
        TimeSpan delta = resetUtc - nowUtc;
        if (delta.TotalSeconds <= 0)
        {
            return "now";
        }
        if (delta.TotalMinutes < 60)
        {
            int mins = Math.Max(1, (int)Math.Round(delta.TotalMinutes));
            return mins.ToString(CultureInfo.InvariantCulture) + "m";
        }
        if (delta.TotalHours < 24)
        {
            int totalMins = Math.Max(60, (int)Math.Round(delta.TotalMinutes));
            int hours = totalMins / 60;
            int mins = totalMins % 60;
            return mins > 0
                ? (hours.ToString(CultureInfo.InvariantCulture) + "h" + mins.ToString(CultureInfo.InvariantCulture) + "m")
                : (hours.ToString(CultureInfo.InvariantCulture) + "h");
        }

        int totalHours = Math.Max(24, (int)Math.Round(delta.TotalHours));
        int days = totalHours / 24;
        int remHours = totalHours % 24;
        return remHours > 0
            ? (days.ToString(CultureInfo.InvariantCulture) + "d" + remHours.ToString(CultureInfo.InvariantCulture) + "h")
            : (days.ToString(CultureInfo.InvariantCulture) + "d");
    }

    static int ClampPercent(double value)
    {
        int rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        if (rounded < 0)
        {
            return 0;
        }
        if (rounded > 100)
        {
            return 100;
        }
        return rounded;
    }

    static ProcessLauncher ResolveProviderCommand(ProviderSpec spec, string arguments, bool forShellExecute)
    {
        if (spec.Kind == ProviderKind.Codex)
        {
            return ResolveCodexCommand(arguments, forShellExecute);
        }
        if (spec.Kind == ProviderKind.Antigravity)
        {
            return ResolveAgyCommand(arguments, forShellExecute);
        }
        return null;
    }

    static ProcessLauncher ResolveCodexCommand(string arguments, bool forShellExecute)
    {
        string onPath = FindFirstOnPath("codex.exe", "codex.cmd");
        if (onPath != null)
        {
            return BuildCodexLauncherFromPath(onPath, arguments, forShellExecute);
        }

        if (!SkipDefaultInstallPathsForTest)
        {
            string fallbackCmd = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "npm",
                "codex.cmd");
            if (File.Exists(fallbackCmd))
            {
                return BuildCodexLauncherFromPath(fallbackCmd, arguments, forShellExecute);
            }
        }

        return null;
    }

    static ProcessLauncher BuildCodexLauncherFromPath(string resolvedPath, string arguments, bool forShellExecute)
    {
        if (resolvedPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            string npmDir = Path.GetDirectoryName(resolvedPath);
            string codexJs = Path.Combine(npmDir, "node_modules", "@openai", "codex", "bin", "codex.js");
            if (File.Exists(codexJs))
            {
                string nodeExe = ResolveNodePath(npmDir);
                if (nodeExe != null)
                {
                    return new ProcessLauncher
                    {
                        FileName = nodeExe,
                        Arguments = QuoteArg(codexJs) + " " + arguments
                    };
                }
            }

            if (!forShellExecute)
            {
                return BuildCmdExeShimLauncher(resolvedPath, arguments);
            }
        }

        return new ProcessLauncher
        {
            FileName = resolvedPath,
            Arguments = arguments
        };
    }

    static string ResolveNodePath(string npmDir)
    {
        if (!string.IsNullOrEmpty(npmDir))
        {
            string localNode = Path.Combine(npmDir, "node.exe");
            if (File.Exists(localNode))
            {
                return localNode;
            }
        }

        string onPath = FindExecutable("node.exe", null);
        if (onPath != null)
        {
            return onPath;
        }

        if (!SkipDefaultInstallPathsForTest)
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pfNode = Path.Combine(pf, "nodejs", "node.exe");
            if (File.Exists(pfNode))
            {
                return pfNode;
            }

            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrEmpty(pf86))
            {
                string pf86Node = Path.Combine(pf86, "nodejs", "node.exe");
                if (File.Exists(pf86Node))
                {
                    return pf86Node;
                }
            }
        }

        return null;
    }

    static ProcessLauncher ResolveAgyCommand(string arguments, bool forShellExecute)
    {
        string onPath = FindFirstOnPath("agy.exe", "agy.cmd");
        if (onPath != null)
        {
            return BuildDirectOrCmdLauncher(onPath, arguments, forShellExecute);
        }

        if (!SkipDefaultInstallPathsForTest)
        {
            string fallbackExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "agy",
                "bin",
                "agy.exe");
            if (File.Exists(fallbackExe))
            {
                return BuildDirectOrCmdLauncher(fallbackExe, arguments, forShellExecute);
            }
        }

        return null;
    }

    static ProcessLauncher ResolveT3Command(string arguments)
    {
        string envPath = Environment.GetEnvironmentVariable("T3CODE_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            string candidate = envPath.Trim().Trim('"');
            if (IsSafeExistingCommandPath(candidate, true))
            {
                return BuildDirectOrCmdLauncher(candidate, arguments, false);
            }
        }

        if (!SkipDefaultInstallPathsForTest)
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(userProfile))
            {
                userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            }
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                string defaultCmd = Path.Combine(userProfile, ".t3", "bin", "t3.cmd");
                if (IsSafeExistingCommandPath(defaultCmd, true))
                {
                    return BuildDirectOrCmdLauncher(defaultCmd, arguments, false);
                }
            }
        }

        string onPath = FindFirstOnPath("t3.exe", "t3.cmd");
        if (onPath != null && IsSafeExistingCommandPath(onPath, true))
        {
            return BuildDirectOrCmdLauncher(onPath, arguments, false);
        }

        return null;
    }

    static bool IsSafeExistingCommandPath(string path, bool requireRooted)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        if (path.IndexOf('"') >= 0 || path.IndexOf('%') >= 0 || path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0)
        {
            return false;
        }
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }
        if (requireRooted && !Path.IsPathRooted(path))
        {
            return false;
        }
        return File.Exists(path);
    }

    static ProcessLauncher BuildDirectOrCmdLauncher(string resolvedPath, string arguments, bool forShellExecute)
    {
        if (!forShellExecute &&
            (resolvedPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             resolvedPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            return BuildCmdExeShimLauncher(resolvedPath, arguments);
        }

        return new ProcessLauncher
        {
            FileName = resolvedPath,
            Arguments = arguments
        };
    }

    static ProcessLauncher BuildCmdExeShimLauncher(string cmdPath, string arguments)
    {
        return new ProcessLauncher
        {
            FileName = GetCmdExePath(),
            Arguments = "/d /s /c \"" + QuoteArg(cmdPath) + " " + arguments + "\""
        };
    }

    static string GetCmdExePath()
    {
        string sysDir = Environment.SystemDirectory;
        if (!string.IsNullOrEmpty(sysDir))
        {
            string cmd = Path.Combine(sysDir, "cmd.exe");
            if (File.Exists(cmd))
            {
                return cmd;
            }
        }
        return "cmd.exe";
    }

    static string FindFirstOnPath(params string[] fileNames)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv) || fileNames == null || fileNames.Length == 0)
        {
            return null;
        }

        string[] dirs = pathEnv.Split(';');
        for (int i = 0; i < dirs.Length; i++)
        {
            string dir = dirs[i].Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            for (int j = 0; j < fileNames.Length; j++)
            {
                try
                {
                    string candidate = Path.Combine(dir, fileNames[j]);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                }
            }
        }

        return null;
    }

    static string FindExecutable(string fileName, string fallbackPath)
    {
        string onPath = FindFirstOnPath(fileName);
        if (onPath != null)
        {
            return onPath;
        }

        if (!SkipDefaultInstallPathsForTest && !string.IsNullOrEmpty(fallbackPath) && File.Exists(fallbackPath))
        {
            return fallbackPath;
        }

        return null;
    }

    internal static string ClassifyAccountState(ProviderKind kind, CommandResult result)
    {
        if (kind == ProviderKind.Unsupported)
        {
            return StateUnsupported;
        }
        if (result == null)
        {
            return StateUnknown;
        }
        if (result.FileMissing)
        {
            return StateMissing;
        }
        if (result.TimedOut || result.StartFailed)
        {
            return StateUnknown;
        }

        string combined = ((result.StdOut ?? string.Empty) + "\n" + (result.StdErr ?? string.Empty)).Trim();
        string lower = combined.ToLowerInvariant();

        bool hasSignedOutSignal = ContainsAny(
            lower,
            "not logged in",
            "not signed in",
            "logged out",
            "signed out",
            "please sign in",
            "no credentials",
            "not authenticated",
            "unauthenticated",
            "authentication required",
            "login required");

        if (result.ExitCode == 0)
        {
            return hasSignedOutSignal ? StateSignedOut : StateConnected;
        }

        if (hasSignedOutSignal)
        {
            return StateSignedOut;
        }

        return StateUnknown;
    }

    static bool ContainsAny(string haystack, params string[] needles)
    {
        if (string.IsNullOrEmpty(haystack) || needles == null)
        {
            return false;
        }
        for (int i = 0; i < needles.Length; i++)
        {
            if (haystack.IndexOf(needles[i], StringComparison.Ordinal) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    static async Task<CommandResult> RunStatusCommandAsync(ProcessLauncher launcher, CancellationToken outerToken)
    {
        ProcessStartInfo psi = new ProcessStartInfo
        {
            FileName = launcher.FileName,
            Arguments = launcher.Arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (RunProcessOverride != null)
        {
            return await RunProcessOverride(psi, outerToken).ConfigureAwait(false);
        }

        using (CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken))
        {
            cts.CancelAfter(ProcessTimeoutMs);
            Process process;
            try
            {
                process = Process.Start(psi);
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 2 || ex.NativeErrorCode == 3)
                {
                    return new CommandResult { FileMissing = true };
                }
                return new CommandResult { StartFailed = true };
            }
            catch (FileNotFoundException)
            {
                return new CommandResult { FileMissing = true };
            }
            catch
            {
                return new CommandResult { StartFailed = true };
            }

            if (process == null)
            {
                return new CommandResult { StartFailed = true };
            }

            object sync = new object();
            bool disposed = false;
            using (cts.Token.Register(delegate
            {
                lock (sync)
                {
                    if (!disposed)
                    {
                        KillProcessTree(process);
                    }
                }
            }))
            {
                try
                {
                    try
                    {
                        process.StandardInput.Close();
                    }
                    catch
                    {
                    }

                    Task<string> stdoutTask = ReadBoundedTextAsync(process.StandardOutput, MaxStdoutChars, cts.Token);
                    Task<string> stderrTask = ReadBoundedTextAsync(process.StandardError, MaxStdoutChars, cts.Token);
                    await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

                    if (cts.IsCancellationRequested || !WaitForExitBounded(process, 1000))
                    {
                        return new CommandResult { TimedOut = true };
                    }

                    return new CommandResult
                    {
                        ExitCode = process.ExitCode,
                        StdOut = stdoutTask.Result,
                        StdErr = stderrTask.Result
                    };
                }
                catch
                {
                    return new CommandResult { StartFailed = true };
                }
                finally
                {
                    CleanupProcess(process, sync, ref disposed);
                }
            }
        }
    }

    static void StartExternalProcess(ProcessStartInfo psi, string fallbackErrorMessage)
    {
        if (StartExternalProcessOverride != null)
        {
            StartExternalProcessOverride(psi);
            return;
        }

        Process process = Process.Start(psi);
        if (process == null)
        {
            throw new InvalidOperationException(fallbackErrorMessage);
        }
        process.Dispose();
    }

    static Process StartProcess(string fileName, string arguments)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            return Process.Start(psi);
        }
        catch
        {
            return null;
        }
    }

    static async Task WriteLineAsync(StreamWriter writer, string line)
    {
        await writer.WriteLineAsync(line).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    static async Task<string> ReadBoundedTextAsync(StreamReader reader, int maxChars, CancellationToken token)
    {
        StringBuilder sb = new StringBuilder();
        char[] buffer = new char[4096];
        while (!token.IsCancellationRequested && sb.Length < maxChars)
        {
            int toRead = Math.Min(buffer.Length, maxChars - sb.Length);
            int read = await reader.ReadAsync(buffer, 0, toRead).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }

    static bool WaitForExitBounded(Process process, int timeoutMs)
    {
        try
        {
            return process.WaitForExit(timeoutMs);
        }
        catch
        {
            return false;
        }
    }

    static void CleanupProcess(Process process, object sync, ref bool disposed)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch
        {
        }

        bool exited = WaitForExitBounded(process, GracefulExitWaitMs);
        lock (sync)
        {
            if (!exited)
            {
                KillProcessTree(process);
            }
            disposed = true;
            try
            {
                process.Dispose();
            }
            catch
            {
            }
        }
    }

    static void KillProcessTree(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return;
            }

            int pid = process.Id;
            try
            {
                ProcessStartInfo tk = new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = "/T /F /PID " + pid.ToString(CultureInfo.InvariantCulture),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process killer = Process.Start(tk))
                {
                    if (killer != null)
                    {
                        killer.WaitForExit(1500);
                    }
                }
            }
            catch
            {
            }

            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch
        {
        }
    }

    static string QuoteArg(string arg)
    {
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }

    static IDictionary<string, object> TryParseJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        string trimmed = text.Trim();
        if (!trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            return serializer.DeserializeObject(trimmed) as IDictionary<string, object>;
        }
        catch
        {
            return null;
        }
    }

    static IDictionary<string, object> AsDict(object value)
    {
        return value as IDictionary<string, object>;
    }

    static IList AsList(object value)
    {
        return value as IList;
    }

    static object TryGetValue(IDictionary<string, object> dict, params string[] keys)
    {
        if (dict == null)
        {
            return null;
        }
        for (int i = 0; i < keys.Length; i++)
        {
            object val;
            if (dict.TryGetValue(keys[i], out val) && val != null)
            {
                return val;
            }
        }
        return null;
    }

    static string TryGetString(object value)
    {
        return value as string;
    }

    static bool TryGetBool(object value, out bool result)
    {
        if (value is bool)
        {
            result = (bool)value;
            return true;
        }
        result = false;
        return false;
    }

    static bool TryGetLong(object value, out long result)
    {
        if (value is int)
        {
            result = (int)value;
            return true;
        }
        if (value is long)
        {
            result = (long)value;
            return true;
        }
        if (value is decimal)
        {
            result = (long)(decimal)value;
            return true;
        }
        if (value is double)
        {
            result = (long)(double)value;
            return true;
        }
        string s = value as string;
        if (s != null && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
        {
            return true;
        }
        result = 0;
        return false;
    }

    static bool TryGetDouble(object value, out double result)
    {
        if (value is double)
        {
            result = (double)value;
            return true;
        }
        if (value is decimal)
        {
            result = (double)(decimal)value;
            return true;
        }
        if (value is int)
        {
            result = (int)value;
            return true;
        }
        if (value is long)
        {
            result = (long)value;
            return true;
        }
        string s = value as string;
        if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
        {
            return true;
        }
        result = 0;
        return false;
    }

    static IDictionary<string, object> TryParseJsonRoot(string text)
    {
        IDictionary<string, object> root = TryParseJsonObject(text);
        if (root != null || string.IsNullOrWhiteSpace(text))
        {
            return root;
        }

        string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            root = TryParseJsonObject(lines[i]);
            if (root != null)
            {
                return root;
            }
        }
        return null;
    }

    static bool TryParseTimestamp(object value, out DateTime utcTime)
    {
        long epoch;
        if (TryGetLong(value, out epoch) && epoch > 0)
        {
            try
            {
                utcTime = epoch > 100000000000L
                    ? UnixEpochUtc.AddMilliseconds(epoch)
                    : UnixEpochUtc.AddSeconds(epoch);
                return true;
            }
            catch
            {
                utcTime = DateTime.MinValue;
                return false;
            }
        }

        string s = value as string;
        DateTimeOffset dto;
        if (!string.IsNullOrWhiteSpace(s) && DateTimeOffset.TryParse(
            s,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out dto))
        {
            utcTime = dto.UtcDateTime;
            return true;
        }

        utcTime = DateTime.MinValue;
        return false;
    }
}
