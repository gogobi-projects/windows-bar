using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal class MiniReply
{
    public string Text;
    public string SessionId;
    public string Usage;
}

internal static class MiniProvider
{
    internal static int DefaultTimeoutMs = 180000;
    const int ProcessTreeKillWaitMs = 2000;
    const int MaxShimBytes = 65536;

    enum ProviderKind
    {
        Codex,
        Claude,
        Gemini,
        Antigravity
    }

    sealed class ProviderSpec
    {
        public readonly ProviderKind Kind;
        public readonly string DisplayName;
        public readonly string CliName;

        public ProviderSpec(ProviderKind kind, string displayName, string cliName)
        {
            Kind = kind;
            DisplayName = displayName;
            CliName = cliName;
        }
    }

    sealed class LaunchTarget
    {
        public string FileName;
        public string Arguments;
        public string WorkingDirectory;
        public string StdinText;
    }

    sealed class ParsedOutcome
    {
        public readonly StringBuilder Text = new StringBuilder();
        public readonly StringBuilder DeltaText = new StringBuilder();
        public readonly StringBuilder FallbackText = new StringBuilder();
        public string SessionId;
        public string ErrorMessage;
        public bool IsError;

        public bool HasUsage;
        public long? InputTokens;
        public long? OutputTokens;
        public long? CachedTokens;
        public long? CacheWriteTokens;
        public long? ThinkingTokens;
        public long? TotalTokens;
        public double? CostUsd;
    }

    static readonly ProviderSpec[] Providers = new[]
    {
        new ProviderSpec(ProviderKind.Codex, "Codex", "codex"),
        new ProviderSpec(ProviderKind.Claude, "Claude", "claude"),
        new ProviderSpec(ProviderKind.Gemini, "Gemini", "gemini"),
        new ProviderSpec(ProviderKind.Antigravity, "Antigravity", "agy")
    };

    static readonly string[] CandidateExtensions = new[]
    {
        ".exe",
        ".cmd",
        ".bat",
        ".ps1",
        ""
    };

    static readonly string[] ScriptExtensions = new[]
    {
        ".js",
        ".mjs",
        ".cjs"
    };

    public static bool IsInstalled(string provider)
    {
        ProviderSpec spec;
        if (!TryGetProviderSpec(provider, out spec))
            return false;

        string fileName;
        string prefixArg;
        string reason;
        return TryResolveCli(spec.CliName, out fileName, out prefixArg, out reason);
    }

    public static async Task<MiniReply> AskAsync(
        string provider,
        string model,
        string folder,
        string prompt,
        string sessionId,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        ProviderSpec spec;
        if (!TryGetProviderSpec(provider, out spec))
            throw new NotSupportedException("Unsupported provider: " + (provider ?? "<null>") + ".");

        string cleanFolder = ValidateFolder(folder);
        string cleanPrompt = ValidatePrompt(prompt);
        string cleanModel = ValidateOptionalArg(model, "model");
        string cleanSessionId = ValidateOptionalArg(sessionId, "sessionId");

        string exePath;
        string scriptArg;
        string resolveError;
        if (!TryResolveCli(spec.CliName, out exePath, out scriptArg, out resolveError))
            throw new InvalidOperationException(resolveError);

        LaunchTarget target = BuildLaunchTarget(
            spec,
            exePath,
            scriptArg,
            cleanModel,
            cleanFolder,
            cleanPrompt,
            cleanSessionId);

        ProcessResult procResult = await RunProcessAsync(target, token).ConfigureAwait(false);
        ParsedOutcome outcome = ParseProviderOutput(spec.Kind, procResult.Stdout, cleanSessionId);

        if (outcome.IsError || !string.IsNullOrEmpty(outcome.ErrorMessage))
        {
            string msg = !string.IsNullOrEmpty(outcome.ErrorMessage)
                ? outcome.ErrorMessage
                : (!string.IsNullOrEmpty(procResult.Stderr) ? procResult.Stderr.Trim() : "Provider returned an error.");
            throw new InvalidOperationException(spec.DisplayName + " failed: " + msg);
        }

        string text = PickReplyText(outcome);
        if (procResult.ExitCode != 0)
        {
            string errDetail = !string.IsNullOrEmpty(procResult.Stderr)
                ? procResult.Stderr.Trim()
                : text;
            if (string.IsNullOrEmpty(errDetail))
                errDetail = "exit code " + procResult.ExitCode.ToString(CultureInfo.InvariantCulture);
            throw new InvalidOperationException(spec.DisplayName + " exited with code " +
                procResult.ExitCode.ToString(CultureInfo.InvariantCulture) + ": " + errDetail);
        }

        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException(spec.DisplayName + " returned no response text.");

        return new MiniReply
        {
            Text = text,
            SessionId = !string.IsNullOrWhiteSpace(outcome.SessionId) ? outcome.SessionId : cleanSessionId,
            Usage = FormatUsage(outcome)
        };
    }

    static bool TryGetProviderSpec(string provider, out ProviderSpec spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(provider))
            return false;

        string trimmed = provider.Trim();
        for (int i = 0; i < Providers.Length; i++)
        {
            if (string.Equals(Providers[i].DisplayName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                spec = Providers[i];
                return true;
            }
        }
        return false;
    }

    static string ValidateFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            throw new ArgumentException("Working folder is required.", "folder");

        string fullPath = Path.GetFullPath(folder.Trim());
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException("Working folder does not exist: " + fullPath);

        return fullPath;
    }

    static string ValidatePrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Prompt must not be empty.", "prompt");
        if (prompt.IndexOf('\0') >= 0)
            throw new ArgumentException("Prompt contains null characters.", "prompt");
        return prompt;
    }

    static string ValidateOptionalArg(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string trimmed = value.Trim();
        if (trimmed.IndexOf('\0') >= 0 || trimmed.IndexOf('\r') >= 0 || trimmed.IndexOf('\n') >= 0)
            throw new ArgumentException("Argument contains invalid control characters.", paramName);
        if (trimmed.StartsWith("-", StringComparison.Ordinal))
            throw new ArgumentException("Argument must not begin with '-'.", paramName);

        return trimmed;
    }

    static bool TryResolveCli(string cliName, out string fileName, out string scriptArg, out string error)
    {
        fileName = null;
        scriptArg = null;
        error = null;

        string pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            error = "CLI '" + cliName + "' was not found because PATH is empty.";
            return false;
        }

        string unsupportedShim = null;
        string[] dirs = pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
        for (int d = 0; d < dirs.Length; d++)
        {
            string dir = dirs[d].Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
                continue;

            for (int e = 0; e < CandidateExtensions.Length; e++)
            {
                string ext = CandidateExtensions[e];
                string candidate;
                try
                {
                    candidate = Path.Combine(dir, cliName + ext);
                }
                catch
                {
                    continue;
                }

                if (!File.Exists(candidate))
                    continue;

                if (string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase) || ext.Length == 0)
                {
                    fileName = candidate;
                    return true;
                }

                string nodeExe;
                string jsEntry;
                if (TryResolveNodeShim(candidate, out nodeExe, out jsEntry))
                {
                    fileName = nodeExe;
                    scriptArg = jsEntry;
                    return true;
                }

                if (unsupportedShim == null)
                    unsupportedShim = candidate;
            }
        }

        if (unsupportedShim != null)
            error = "Found '" + unsupportedShim + "', which is not a direct executable or supported Node npm shim.";
        else
            error = "CLI '" + cliName + "' was not found on PATH.";
        return false;
    }

    static bool TryResolveNodeShim(string shimPath, out string nodeExe, out string jsEntry)
    {
        nodeExe = null;
        jsEntry = null;

        try
        {
            FileInfo info = new FileInfo(shimPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxShimBytes)
                return false;

            string text = File.ReadAllText(shimPath, Encoding.UTF8);
            if (text.IndexOf("node", StringComparison.OrdinalIgnoreCase) < 0 &&
                text.IndexOf("_prog", StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            string shimDir = Path.GetDirectoryName(shimPath);
            if (string.IsNullOrEmpty(shimDir))
                return false;

            string candidateScript = ExtractNodeScriptFromShim(text, shimDir);
            if (string.IsNullOrEmpty(candidateScript) || !File.Exists(candidateScript))
                return false;

            string localNode = Path.Combine(shimDir, "node.exe");
            if (File.Exists(localNode))
                nodeExe = localNode;
            else if (!TryFindExecutableOnPath("node.exe", out nodeExe))
                return false;

            jsEntry = candidateScript;
            return true;
        }
        catch
        {
            return false;
        }
    }

    static string ExtractNodeScriptFromShim(string shimText, string shimDir)
    {
        var candidates = new List<string>();
        int i = 0;
        while (i < shimText.Length)
        {
            char c = shimText[i];
            if (c == '"' || c == '\'')
            {
                char quote = c;
                int start = i + 1;
                int end = shimText.IndexOf(quote, start);
                if (end < 0)
                    break;
                candidates.Add(shimText.Substring(start, end - start));
                i = end + 1;
            }
            else if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else
            {
                int start = i;
                while (i < shimText.Length && !char.IsWhiteSpace(shimText[i]) && shimText[i] != '"' && shimText[i] != '\'')
                    i++;
                candidates.Add(shimText.Substring(start, i - start));
            }
        }

        for (int k = 0; k < candidates.Count; k++)
        {
            string tok = candidates[k];
            if (!EndsWithScriptExtension(tok))
                continue;

            string expanded = tok;
            bool hasBase = false;
            if (expanded.IndexOf("%dp0%", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                expanded = ReplaceOrdinalIgnoreCase(expanded, "%dp0%", shimDir + "\\");
                hasBase = true;
            }
            if (expanded.IndexOf("%~dp0", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                expanded = ReplaceOrdinalIgnoreCase(expanded, "%~dp0", shimDir + "\\");
                hasBase = true;
            }
            if (expanded.IndexOf("$basedir", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                expanded = ReplaceOrdinalIgnoreCase(expanded, "$basedir", shimDir);
                hasBase = true;
            }

            if (!hasBase && !Path.IsPathRooted(expanded))
                continue;

            expanded = expanded.Replace('/', '\\');
            try
            {
                string full = Path.GetFullPath(expanded);
                if (File.Exists(full))
                    return full;
            }
            catch
            {
            }
        }
        return null;
    }

    static bool EndsWithScriptExtension(string path)
    {
        for (int i = 0; i < ScriptExtensions.Length; i++)
        {
            if (path.EndsWith(ScriptExtensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static string ReplaceOrdinalIgnoreCase(string input, string target, string replacement)
    {
        int idx = input.IndexOf(target, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return input;

        StringBuilder sb = new StringBuilder(input.Length);
        int pos = 0;
        while (idx >= 0)
        {
            sb.Append(input, pos, idx - pos);
            sb.Append(replacement);
            pos = idx + target.Length;
            idx = input.IndexOf(target, pos, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(input, pos, input.Length - pos);
        return sb.ToString();
    }

    static bool TryFindExecutableOnPath(string exeName, out string resolved)
    {
        resolved = null;
        string pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return false;

        string[] dirs = pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < dirs.Length; i++)
        {
            string dir = dirs[i].Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
                continue;
            try
            {
                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                {
                    resolved = candidate;
                    return true;
                }
            }
            catch
            {
            }
        }
        return false;
    }

    static LaunchTarget BuildLaunchTarget(
        ProviderSpec spec,
        string exePath,
        string scriptArg,
        string model,
        string folder,
        string prompt,
        string sessionId)
    {
        var args = new List<string>();
        if (!string.IsNullOrEmpty(scriptArg))
            args.Add(scriptArg);

        string stdinText = prompt;

        switch (spec.Kind)
        {
            case ProviderKind.Codex:
                args.Add("exec");
                args.Add("--sandbox");
                args.Add("read-only");
                args.Add("--skip-git-repo-check");
                args.Add("--color");
                args.Add("never");
                args.Add("-C");
                args.Add(folder);
                if (!string.IsNullOrEmpty(sessionId))
                    args.Add("resume");
                args.Add("--json");
                if (!string.IsNullOrEmpty(model))
                {
                    args.Add("-m");
                    args.Add(model);
                }
                if (!string.IsNullOrEmpty(sessionId))
                    args.Add(sessionId);
                args.Add("-");
                break;

            case ProviderKind.Claude:
                args.Add("-p");
                args.Add("--output-format");
                args.Add("stream-json");
                args.Add("--verbose");
                args.Add("--permission-mode");
                args.Add("plan");
                args.Add("--tools");
                args.Add("Read,Grep,Glob");
                if (!string.IsNullOrEmpty(model))
                {
                    args.Add("--model");
                    args.Add(model);
                }
                if (!string.IsNullOrEmpty(sessionId))
                {
                    args.Add("--resume");
                    args.Add(sessionId);
                }
                break;

            case ProviderKind.Gemini:
                args.Add("--approval-mode");
                args.Add("plan");
                args.Add("--output-format");
                args.Add("stream-json");
                if (!string.IsNullOrEmpty(model))
                {
                    args.Add("--model");
                    args.Add(model);
                }
                if (!string.IsNullOrEmpty(sessionId))
                {
                    args.Add("--resume");
                    args.Add(sessionId);
                    args.Add("-p");
                    args.Add("");
                }
                break;

            case ProviderKind.Antigravity:
                args.Add("--print");
                args.Add("--mode");
                args.Add("plan");
                args.Add("--sandbox");
                args.Add("--disable-slash-commands");
                args.Add("--input-format");
                args.Add("stream-json");
                args.Add("--output-format");
                args.Add("stream-json");
                if (!string.IsNullOrEmpty(model))
                {
                    args.Add("--model");
                    args.Add(model);
                }
                if (!string.IsNullOrEmpty(sessionId))
                {
                    args.Add("--conversation");
                    args.Add(sessionId);
                }
                stdinText = "{\"event\":\"user\",\"message\":{\"content\":" + MiniJson.SerializeString(prompt) + "}}\n";
                break;

            default:
                throw new NotSupportedException("Unsupported provider: " + spec.DisplayName);
        }

        return new LaunchTarget
        {
            FileName = exePath,
            Arguments = BuildCommandLineArguments(args),
            WorkingDirectory = folder,
            StdinText = stdinText
        };
    }

    static string BuildCommandLineArguments(List<string> args)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0)
                sb.Append(' ');
            sb.Append(QuoteWin32Arg(args[i]));
        }
        return sb.ToString();
    }

    static string QuoteWin32Arg(string arg)
    {
        if (arg == null)
            return "\"\"";
        if (arg.Length == 0)
            return "\"\"";

        bool needsQuotes = false;
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }
        if (!needsQuotes)
            return arg;

        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    sealed class ProcessResult
    {
        public int ExitCode;
        public string Stdout;
        public string Stderr;
    }

    static async Task<ProcessResult> RunProcessAsync(LaunchTarget target, CancellationToken token)
    {
        int timeoutMs = DefaultTimeoutMs > 0 ? DefaultTimeoutMs : 180000;
        using (var timeoutCts = new CancellationTokenSource(timeoutMs))
        using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token))
        using (var job = ProcessJob.Create())
        {
            var psi = new ProcessStartInfo
            {
                FileName = target.FileName,
                Arguments = target.Arguments,
                WorkingDirectory = target.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using (var process = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                var exitTcs = new TaskCompletionSource<bool>();
                process.Exited += delegate { exitTcs.TrySetResult(true); };

                if (!process.Start())
                    throw new InvalidOperationException("Failed to start process: " + target.FileName);

                int pid = process.Id;
                bool inJob = job != null && job.TryAssign(process);

                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();

                CancellationTokenRegistration cancelReg = linkedCts.Token.Register(delegate
                {
                    KillProcessTree(process, pid, inJob ? job : null);
                    exitTcs.TrySetCanceled();
                });

                bool canceled = false;
                try
                {
                    try
                    {
                        using (var stdinWriter = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), 4096, false))
                        {
                            await stdinWriter.WriteAsync(target.StdinText).ConfigureAwait(false);
                            await stdinWriter.FlushAsync().ConfigureAwait(false);
                        }
                    }
                    catch (IOException)
                    {
                        if (linkedCts.IsCancellationRequested)
                            throw new OperationCanceledException(linkedCts.Token);
                    }
                    catch (ObjectDisposedException)
                    {
                        if (linkedCts.IsCancellationRequested)
                            throw new OperationCanceledException(linkedCts.Token);
                    }

                    if (process.HasExited)
                        exitTcs.TrySetResult(true);

                    await exitTcs.Task.ConfigureAwait(false);
                    await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

                    return new ProcessResult
                    {
                        ExitCode = process.ExitCode,
                        Stdout = stdoutTask.Result ?? "",
                        Stderr = stderrTask.Result ?? ""
                    };
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                    KillProcessTree(process, pid, inJob ? job : null);
                }
                finally
                {
                    cancelReg.Dispose();
                }

                if (canceled)
                {
                    try
                    {
                        await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(1000)).ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    if (token.IsCancellationRequested)
                        throw new OperationCanceledException(token);
                    throw new TimeoutException("Provider CLI timed out after " + timeoutMs.ToString(CultureInfo.InvariantCulture) + " ms.");
                }
                throw new InvalidOperationException("Unexpected process termination state.");
            }
        }
    }

    static void KillProcessTree(Process process, int pid, ProcessJob job)
    {
        if (job != null && job.TryTerminate())
            return;

        try
        {
            var killer = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe"),
                Arguments = "/PID " + pid.ToString(CultureInfo.InvariantCulture) + " /T /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (Process tk = Process.Start(killer))
            {
                if (tk != null)
                    tk.WaitForExit(ProcessTreeKillWaitMs);
            }
        }
        catch
        {
        }

        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch
        {
        }
    }

    static ParsedOutcome ParseProviderOutput(ProviderKind kind, string stdout, string fallbackSessionId)
    {
        var outcome = new ParsedOutcome();
        outcome.SessionId = fallbackSessionId;

        if (string.IsNullOrWhiteSpace(stdout))
            return outcome;

        int parsedLines = 0;
        string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line[0] != '{')
                continue;

            object parsed;
            if (!MiniJson.TryParse(line, out parsed))
                continue;

            var obj = parsed as Dictionary<string, object>;
            if (obj == null)
                continue;

            parsedLines++;
            ApplyEvent(kind, obj, outcome);
        }

        if (parsedLines == 0)
        {
            object single;
            if (MiniJson.TryParse(stdout.Trim(), out single))
            {
                var obj = single as Dictionary<string, object>;
                if (obj != null)
                    ApplyEvent(kind, obj, outcome);
            }
        }

        return outcome;
    }

    static void ApplyEvent(ProviderKind kind, Dictionary<string, object> obj, ParsedOutcome outcome)
    {
        switch (kind)
        {
            case ProviderKind.Codex:
                ApplyCodexEvent(obj, outcome);
                break;
            case ProviderKind.Claude:
                ApplyClaudeEvent(obj, outcome);
                break;
            case ProviderKind.Gemini:
                ApplyGeminiEvent(obj, outcome);
                break;
            case ProviderKind.Antigravity:
                ApplyAntigravityEvent(obj, outcome);
                break;
        }
    }

    static void ApplyCodexEvent(Dictionary<string, object> obj, ParsedOutcome outcome)
    {
        string type = GetString(obj, "type");
        if (string.Equals(type, "thread.started", StringComparison.Ordinal))
        {
            string threadId = GetString(obj, "thread_id");
            if (!string.IsNullOrEmpty(threadId))
                outcome.SessionId = threadId;
            return;
        }

        if (string.Equals(type, "item.completed", StringComparison.Ordinal))
        {
            Dictionary<string, object> item = GetObject(obj, "item");
            if (item == null)
                return;

            string itemType = GetString(item, "type");
            if (string.Equals(itemType, "agent_message", StringComparison.Ordinal) ||
                string.Equals(itemType, "message", StringComparison.Ordinal))
            {
                string msgText = GetString(item, "text");
                if (string.IsNullOrEmpty(msgText))
                    msgText = ExtractContentText(GetValue(item, "content"));
                AppendParagraph(outcome.Text, msgText);
            }
            return;
        }

        if (string.Equals(type, "turn.completed", StringComparison.Ordinal))
        {
            ApplyUsageMap(GetObject(obj, "usage"), outcome);
            return;
        }

        if (string.Equals(type, "turn.failed", StringComparison.Ordinal) ||
            string.Equals(type, "error", StringComparison.Ordinal))
        {
            outcome.IsError = true;
            Dictionary<string, object> errObj = GetObject(obj, "error");
            string errMsg = errObj != null ? GetString(errObj, "message") : null;
            if (string.IsNullOrEmpty(errMsg))
                errMsg = GetString(obj, "message");
            if (!string.IsNullOrEmpty(errMsg))
                outcome.ErrorMessage = errMsg;
        }
    }

    static void ApplyClaudeEvent(Dictionary<string, object> obj, ParsedOutcome outcome)
    {
        string sid = GetString(obj, "session_id");
        if (!string.IsNullOrEmpty(sid))
            outcome.SessionId = sid;

        string type = GetString(obj, "type");
        if (string.Equals(type, "assistant", StringComparison.Ordinal))
        {
            Dictionary<string, object> message = GetObject(obj, "message");
            if (message != null)
            {
                string msgText = ExtractContentText(GetValue(message, "content"));
                AppendParagraph(outcome.FallbackText, msgText);
                ApplyUsageMap(GetObject(message, "usage"), outcome);
            }
            return;
        }

        if (string.Equals(type, "result", StringComparison.Ordinal))
        {
            bool isErr;
            if (TryGetBool(obj, "is_error", out isErr) && isErr)
                outcome.IsError = true;

            string resultText = GetString(obj, "result");
            if (outcome.IsError)
            {
                if (!string.IsNullOrEmpty(resultText))
                    outcome.ErrorMessage = resultText;
                else
                    outcome.ErrorMessage = ExtractErrorsArray(obj);
            }
            else if (!string.IsNullOrEmpty(resultText))
            {
                outcome.Text.Length = 0;
                outcome.Text.Append(resultText);
            }

            ApplyUsageMap(GetObject(obj, "usage"), outcome);
            double cost;
            if (TryGetDouble(obj, "total_cost_usd", out cost) || TryGetDouble(obj, "cost_usd", out cost))
                outcome.CostUsd = cost;
            return;
        }

        if (string.Equals(type, "error", StringComparison.Ordinal))
        {
            outcome.IsError = true;
            Dictionary<string, object> errObj = GetObject(obj, "error");
            string errMsg = errObj != null ? GetString(errObj, "message") : GetString(obj, "message");
            if (!string.IsNullOrEmpty(errMsg))
                outcome.ErrorMessage = errMsg;
        }
    }

    static void ApplyGeminiEvent(Dictionary<string, object> obj, ParsedOutcome outcome)
    {
        string sid = GetString(obj, "session_id");
        if (!string.IsNullOrEmpty(sid))
            outcome.SessionId = sid;

        string type = GetString(obj, "type");
        if (string.Equals(type, "message", StringComparison.Ordinal))
        {
            string role = GetString(obj, "role");
            if (!string.IsNullOrEmpty(role) && !string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                return;

            string content = ExtractContentText(GetValue(obj, "content"));
            if (string.IsNullOrEmpty(content))
                return;

            bool isDelta;
            if (TryGetBool(obj, "delta", out isDelta) && isDelta)
                outcome.DeltaText.Append(content);
            else
                AppendParagraph(outcome.FallbackText, content);
            return;
        }

        if (string.Equals(type, "error", StringComparison.Ordinal))
        {
            outcome.IsError = true;
            Dictionary<string, object> errObj = GetObject(obj, "error");
            string errMsg = errObj != null ? GetString(errObj, "message") : GetString(obj, "message");
            if (!string.IsNullOrEmpty(errMsg))
                outcome.ErrorMessage = errMsg;
            return;
        }

        if (string.Equals(type, "result", StringComparison.Ordinal))
        {
            string status = GetString(obj, "status");
            if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                outcome.IsError = true;
                Dictionary<string, object> errObj = GetObject(obj, "error");
                string errMsg = errObj != null ? GetString(errObj, "message") : GetString(obj, "message");
                if (!string.IsNullOrEmpty(errMsg))
                    outcome.ErrorMessage = errMsg;
            }

            string responseText = GetString(obj, "response");
            if (!string.IsNullOrEmpty(responseText))
                AppendParagraph(outcome.FallbackText, responseText);

            Dictionary<string, object> stats = GetObject(obj, "stats");
            if (stats == null)
                stats = GetObject(obj, "usage");
            ApplyUsageMap(stats, outcome);
            if (stats != null)
            {
                if (!outcome.HasUsage)
                    ApplyGeminiModelStats(GetObject(stats, "models"), outcome);
                double cost;
                if (TryGetDouble(stats, "total_cost_usd", out cost) || TryGetDouble(stats, "cost_usd", out cost))
                    outcome.CostUsd = cost;
            }
        }
    }

    static void ApplyAntigravityEvent(Dictionary<string, object> obj, ParsedOutcome outcome)
    {
        string convId = GetString(obj, "conversation_id");
        if (string.IsNullOrEmpty(convId))
            convId = GetString(obj, "session_id");
        if (!string.IsNullOrEmpty(convId))
            outcome.SessionId = convId;

        string ev = GetString(obj, "event");
        if (string.IsNullOrEmpty(ev))
            ev = GetString(obj, "type");

        if (string.Equals(ev, "step_update", StringComparison.Ordinal))
        {
            Dictionary<string, object> su = GetObject(obj, "step_update");
            if (su == null)
                su = obj;
            string delta = GetString(su, "text_delta");
            if (!string.IsNullOrEmpty(delta))
                outcome.DeltaText.Append(delta);
            string text = GetString(su, "text");
            if (string.IsNullOrEmpty(delta) && !string.IsNullOrEmpty(text))
                AppendParagraph(outcome.FallbackText, text);
            return;
        }

        if (string.Equals(ev, "result", StringComparison.Ordinal) ||
            (string.IsNullOrEmpty(ev) && (obj.ContainsKey("response") || obj.ContainsKey("status"))))
        {
            Dictionary<string, object> res = GetObject(obj, "result");
            if (res == null)
                res = obj;

            string resConvId = GetString(res, "conversation_id");
            if (string.IsNullOrEmpty(resConvId))
                resConvId = GetString(res, "session_id");
            if (!string.IsNullOrEmpty(resConvId))
                outcome.SessionId = resConvId;

            string status = GetString(res, "status");
            if (string.Equals(status, "ERROR", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase))
            {
                outcome.IsError = true;
                Dictionary<string, object> errObj = GetObject(res, "error");
                string errMsg = errObj != null ? GetString(errObj, "message") : GetString(res, "error");
                if (string.IsNullOrEmpty(errMsg))
                    errMsg = GetString(res, "message");
                if (!string.IsNullOrEmpty(errMsg))
                    outcome.ErrorMessage = errMsg;
            }

            string response = GetString(res, "response");
            if (string.IsNullOrEmpty(response))
                response = GetString(res, "text");
            if (!string.IsNullOrEmpty(response))
            {
                outcome.Text.Length = 0;
                outcome.Text.Append(response);
            }

            Dictionary<string, object> usage = GetObject(res, "usage");
            if (usage == null)
                usage = GetObject(obj, "usage");
            ApplyUsageMap(usage, outcome);

            double cost;
            if (TryGetDouble(res, "total_cost_usd", out cost) ||
                (usage != null && TryGetDouble(usage, "total_cost_usd", out cost)))
                outcome.CostUsd = cost;
            return;
        }

        if (string.Equals(ev, "assistant", StringComparison.Ordinal))
        {
            Dictionary<string, object> message = GetObject(obj, "message");
            string text = message != null
                ? ExtractContentText(GetValue(message, "content"))
                : ExtractContentText(GetValue(obj, "content"));
            AppendParagraph(outcome.FallbackText, text);
            return;
        }

        if (string.Equals(ev, "error", StringComparison.Ordinal))
        {
            outcome.IsError = true;
            Dictionary<string, object> errObj = GetObject(obj, "error");
            string errMsg = errObj != null ? GetString(errObj, "message") : GetString(obj, "message");
            if (!string.IsNullOrEmpty(errMsg))
                outcome.ErrorMessage = errMsg;
        }
    }

    static string PickReplyText(ParsedOutcome outcome)
    {
        if (outcome.Text.Length > 0)
            return outcome.Text.ToString().Trim();
        if (outcome.DeltaText.Length > 0)
            return outcome.DeltaText.ToString().Trim();
        if (outcome.FallbackText.Length > 0)
            return outcome.FallbackText.ToString().Trim();
        return string.Empty;
    }

    static void ApplyUsageMap(Dictionary<string, object> usage, ParsedOutcome outcome)
    {
        if (usage == null)
            return;

        long v;
        if (TryGetLong(usage, "input_tokens", out v))
        {
            outcome.InputTokens = v;
            outcome.HasUsage = true;
        }
        if (TryGetLong(usage, "output_tokens", out v))
        {
            outcome.OutputTokens = v;
            outcome.HasUsage = true;
        }
        if (TryGetLong(usage, "cached_input_tokens", out v) ||
            TryGetLong(usage, "cache_read_input_tokens", out v) ||
            TryGetLong(usage, "cache_read_tokens", out v) ||
            TryGetLong(usage, "cached", out v))
        {
            outcome.CachedTokens = v;
            outcome.HasUsage = true;
        }
        if (TryGetLong(usage, "cache_creation_input_tokens", out v))
        {
            outcome.CacheWriteTokens = v;
            outcome.HasUsage = true;
        }
        if (TryGetLong(usage, "thinking_tokens", out v))
        {
            outcome.ThinkingTokens = v;
            outcome.HasUsage = true;
        }
        if (TryGetLong(usage, "total_tokens", out v))
        {
            outcome.TotalTokens = v;
            outcome.HasUsage = true;
        }

        double cost;
        if (TryGetDouble(usage, "total_cost_usd", out cost) || TryGetDouble(usage, "cost_usd", out cost))
            outcome.CostUsd = cost;
    }

    static void ApplyGeminiModelStats(Dictionary<string, object> models, ParsedOutcome outcome)
    {
        if (models == null)
            return;

        long inSum = 0, outSum = 0, cachedSum = 0, thoughtSum = 0, totalSum = 0;
        bool hasIn = false, hasOut = false, hasCached = false, hasThought = false, hasTotal = false;

        foreach (KeyValuePair<string, object> kv in models)
        {
            var modelObj = kv.Value as Dictionary<string, object>;
            if (modelObj == null)
                continue;
            Dictionary<string, object> tokens = GetObject(modelObj, "tokens");
            if (tokens == null)
                tokens = modelObj;

            long v;
            if (TryGetLong(tokens, "input", out v) || TryGetLong(tokens, "prompt", out v) || TryGetLong(tokens, "input_tokens", out v))
            {
                inSum += v;
                hasIn = true;
            }
            if (TryGetLong(tokens, "candidates", out v) || TryGetLong(tokens, "output", out v) || TryGetLong(tokens, "output_tokens", out v))
            {
                outSum += v;
                hasOut = true;
            }
            if (TryGetLong(tokens, "cached", out v) || TryGetLong(tokens, "cached_tokens", out v))
            {
                cachedSum += v;
                hasCached = true;
            }
            if (TryGetLong(tokens, "thoughts", out v) || TryGetLong(tokens, "thinking_tokens", out v))
            {
                thoughtSum += v;
                hasThought = true;
            }
            if (TryGetLong(tokens, "total", out v) || TryGetLong(tokens, "total_tokens", out v))
            {
                totalSum += v;
                hasTotal = true;
            }
        }

        if (hasIn) { outcome.InputTokens = inSum; outcome.HasUsage = true; }
        if (hasOut) { outcome.OutputTokens = outSum; outcome.HasUsage = true; }
        if (hasCached) { outcome.CachedTokens = cachedSum; outcome.HasUsage = true; }
        if (hasThought) { outcome.ThinkingTokens = thoughtSum; outcome.HasUsage = true; }
        if (hasTotal) { outcome.TotalTokens = totalSum; outcome.HasUsage = true; }
    }

    static string FormatUsage(ParsedOutcome outcome)
    {
        var parts = new List<string>();
        if (outcome.InputTokens.HasValue)
            parts.Add(outcome.InputTokens.Value.ToString(CultureInfo.InvariantCulture) + " in");
        if (outcome.OutputTokens.HasValue)
            parts.Add(outcome.OutputTokens.Value.ToString(CultureInfo.InvariantCulture) + " out");
        if (outcome.CacheWriteTokens.HasValue && outcome.CacheWriteTokens.Value > 0)
            parts.Add(outcome.CacheWriteTokens.Value.ToString(CultureInfo.InvariantCulture) + " cache write");
        if (outcome.CachedTokens.HasValue && outcome.CachedTokens.Value > 0)
            parts.Add(outcome.CachedTokens.Value.ToString(CultureInfo.InvariantCulture) + " cached");
        if (outcome.ThinkingTokens.HasValue && outcome.ThinkingTokens.Value > 0)
            parts.Add(outcome.ThinkingTokens.Value.ToString(CultureInfo.InvariantCulture) + " thinking");
        if (outcome.TotalTokens.HasValue && !outcome.InputTokens.HasValue && !outcome.OutputTokens.HasValue)
            parts.Add(outcome.TotalTokens.Value.ToString(CultureInfo.InvariantCulture) + " total");

        if (outcome.CostUsd.HasValue)
        {
            if (parts.Count == 0)
                parts.Add("tokens unavailable");
            parts.Add("$" + outcome.CostUsd.Value.ToString("0.0000", CultureInfo.InvariantCulture));
            return string.Join(", ", parts.ToArray());
        }

        if (parts.Count > 0)
        {
            parts.Add("cost unavailable");
            return string.Join(", ", parts.ToArray());
        }

        return "unavailable";
    }

    static void AppendParagraph(StringBuilder sb, string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        if (sb.Length > 0)
            sb.Append("\n\n");
        sb.Append(text);
    }

    static string ExtractContentText(object content)
    {
        var s = content as string;
        if (s != null)
            return s;

        var list = content as List<object>;
        if (list == null)
            return null;

        var sb = new StringBuilder();
        for (int i = 0; i < list.Count; i++)
        {
            var block = list[i] as Dictionary<string, object>;
            if (block == null)
                continue;
            string blockType = GetString(block, "type");
            if (!string.IsNullOrEmpty(blockType) && !string.Equals(blockType, "text", StringComparison.Ordinal))
                continue;
            string text = GetString(block, "text");
            if (!string.IsNullOrEmpty(text))
                sb.Append(text);
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    static string ExtractErrorsArray(Dictionary<string, object> obj)
    {
        object raw;
        if (!obj.TryGetValue("errors", out raw))
            return null;
        var list = raw as List<object>;
        if (list == null || list.Count == 0)
            return null;
        var sb = new StringBuilder();
        for (int i = 0; i < list.Count; i++)
        {
            string item = list[i] as string;
            if (string.IsNullOrEmpty(item))
            {
                var errDict = list[i] as Dictionary<string, object>;
                if (errDict != null)
                    item = GetString(errDict, "message");
            }
            if (!string.IsNullOrEmpty(item))
            {
                if (sb.Length > 0)
                    sb.Append("; ");
                sb.Append(item);
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    static object GetValue(Dictionary<string, object> obj, string key)
    {
        object val;
        return obj != null && obj.TryGetValue(key, out val) ? val : null;
    }

    static Dictionary<string, object> GetObject(Dictionary<string, object> obj, string key)
    {
        return GetValue(obj, key) as Dictionary<string, object>;
    }

    static string GetString(Dictionary<string, object> obj, string key)
    {
        return GetValue(obj, key) as string;
    }

    static bool TryGetBool(Dictionary<string, object> obj, string key, out bool value)
    {
        object raw = GetValue(obj, key);
        if (raw is bool)
        {
            value = (bool)raw;
            return true;
        }
        value = false;
        return false;
    }

    static bool TryGetLong(Dictionary<string, object> obj, string key, out long value)
    {
        object raw = GetValue(obj, key);
        if (raw is long)
        {
            value = (long)raw;
            return true;
        }
        if (raw is double)
        {
            value = (long)(double)raw;
            return true;
        }
        value = 0;
        return false;
    }

    static bool TryGetDouble(Dictionary<string, object> obj, string key, out double value)
    {
        object raw = GetValue(obj, key);
        if (raw is double)
        {
            value = (double)raw;
            return true;
        }
        if (raw is long)
        {
            value = (double)(long)raw;
            return true;
        }
        value = 0;
        return false;
    }

    sealed class ProcessJob : IDisposable
    {
        const int JobObjectExtendedLimitInformation = 9;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr hObject);

        IntPtr handle;

        ProcessJob(IntPtr handle)
        {
            this.handle = handle;
        }

        public static ProcessJob Create()
        {
            IntPtr hJob = CreateJobObject(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero)
                return null;

            try
            {
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ptr, (uint)size))
                    {
                        CloseHandle(hJob);
                        return null;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                return new ProcessJob(hJob);
            }
            catch
            {
                CloseHandle(hJob);
                return null;
            }
        }

        public bool TryAssign(Process process)
        {
            if (handle == IntPtr.Zero || process == null)
                return false;
            try
            {
                return AssignProcessToJobObject(handle, process.Handle);
            }
            catch
            {
                return false;
            }
        }

        public bool TryTerminate()
        {
            if (handle == IntPtr.Zero)
                return false;
            try
            {
                return TerminateJobObject(handle, 1);
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
                handle = IntPtr.Zero;
            }
        }
    }

    static class MiniJson
    {
        public static bool TryParse(string text, out object value)
        {
            value = null;
            if (string.IsNullOrEmpty(text))
                return false;
            int pos = 0;
            if (!TryParseValue(text, ref pos, out value))
                return false;
            SkipWhitespace(text, ref pos);
            return pos == text.Length;
        }

        public static string SerializeString(string value)
        {
            if (value == null)
                return "null";

            var sb = new StringBuilder(value.Length + 8);
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c != ' ' && c != '\t' && c != '\r' && c != '\n')
                    break;
                pos++;
            }
        }

        static bool TryParseValue(string s, ref int pos, out object value)
        {
            value = null;
            SkipWhitespace(s, ref pos);
            if (pos >= s.Length)
                return false;

            char c = s[pos];
            if (c == '{')
            {
                Dictionary<string, object> dict;
                if (!TryParseObject(s, ref pos, out dict))
                    return false;
                value = dict;
                return true;
            }
            if (c == '[')
            {
                List<object> list;
                if (!TryParseArray(s, ref pos, out list))
                    return false;
                value = list;
                return true;
            }
            if (c == '"')
            {
                string str;
                if (!TryParseString(s, ref pos, out str))
                    return false;
                value = str;
                return true;
            }
            if (c == 't' && pos + 4 <= s.Length && string.Compare(s, pos, "true", 0, 4, StringComparison.Ordinal) == 0)
            {
                pos += 4;
                value = true;
                return true;
            }
            if (c == 'f' && pos + 5 <= s.Length && string.Compare(s, pos, "false", 0, 5, StringComparison.Ordinal) == 0)
            {
                pos += 5;
                value = false;
                return true;
            }
            if (c == 'n' && pos + 4 <= s.Length && string.Compare(s, pos, "null", 0, 4, StringComparison.Ordinal) == 0)
            {
                pos += 4;
                value = null;
                return true;
            }
            if (c == '-' || (c >= '0' && c <= '9'))
                return TryParseNumber(s, ref pos, out value);

            return false;
        }

        static bool TryParseObject(string s, ref int pos, out Dictionary<string, object> dict)
        {
            dict = new Dictionary<string, object>(StringComparer.Ordinal);
            pos++;
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == '}')
            {
                pos++;
                return true;
            }

            while (pos < s.Length)
            {
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != '"')
                    return false;

                string key;
                if (!TryParseString(s, ref pos, out key))
                    return false;

                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != ':')
                    return false;
                pos++;

                object val;
                if (!TryParseValue(s, ref pos, out val))
                    return false;

                dict[key] = val;

                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                    return false;
                if (s[pos] == '}')
                {
                    pos++;
                    return true;
                }
                if (s[pos] != ',')
                    return false;
                pos++;
            }
            return false;
        }

        static bool TryParseArray(string s, ref int pos, out List<object> list)
        {
            list = new List<object>();
            pos++;
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                return true;
            }

            while (pos < s.Length)
            {
                object val;
                if (!TryParseValue(s, ref pos, out val))
                    return false;
                list.Add(val);

                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                    return false;
                if (s[pos] == ']')
                {
                    pos++;
                    return true;
                }
                if (s[pos] != ',')
                    return false;
                pos++;
            }
            return false;
        }

        static bool TryParseString(string s, ref int pos, out string str)
        {
            str = null;
            if (pos >= s.Length || s[pos] != '"')
                return false;
            pos++;

            var sb = new StringBuilder();
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"')
                {
                    str = sb.ToString();
                    return true;
                }
                if (c < ' ')
                    return false;
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (pos >= s.Length)
                    return false;

                char esc = s[pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (pos + 4 > s.Length)
                            return false;
                        int code;
                        if (!int.TryParse(s.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            return false;
                        pos += 4;
                        sb.Append((char)code);
                        break;
                    default:
                        return false;
                }
            }
            return false;
        }

        static bool TryParseNumber(string s, ref int pos, out object value)
        {
            value = null;
            int start = pos;
            if (s[pos] == '-')
                pos++;
            if (pos >= s.Length)
                return false;

            if (s[pos] == '0')
            {
                pos++;
            }
            else if (s[pos] >= '1' && s[pos] <= '9')
            {
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9')
                    pos++;
            }
            else
            {
                return false;
            }

            bool isFloat = false;
            if (pos < s.Length && s[pos] == '.')
            {
                isFloat = true;
                pos++;
                if (pos >= s.Length || s[pos] < '0' || s[pos] > '9')
                    return false;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9')
                    pos++;
            }
            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                isFloat = true;
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-'))
                    pos++;
                if (pos >= s.Length || s[pos] < '0' || s[pos] > '9')
                    return false;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9')
                    pos++;
            }

            string numStr = s.Substring(start, pos - start);
            if (!isFloat)
            {
                long l;
                if (long.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                {
                    value = l;
                    return true;
                }
            }

            double d;
            if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
            {
                value = d;
                return true;
            }
            return false;
        }
    }
}
