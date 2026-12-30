using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

class MiniProviderTest
{
    static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new Exception("Assertion failed: " + message);
    }

    static async Task AssertThrowsAsync<TEx>(Func<Task> action, string message) where TEx : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TEx)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new Exception(message + " (expected " + typeof(TEx).Name + ", got " + ex.GetType().Name + ": " + ex.Message + ")");
        }
        throw new Exception(message + " (expected " + typeof(TEx).Name + ", no exception thrown)");
    }

    static string FindRealNodeExe()
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        string[] dirs = pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < dirs.Length; i++)
        {
            string candidate = Path.Combine(dirs[i].Trim().Trim('"'), "node.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        throw new Exception("node.exe not found on PATH for npm shim tests.");
    }

    static void WriteFakeAgyExe(string outPath, string cscPath)
    {
        string srcPath = Path.Combine(Path.GetDirectoryName(outPath), "FakeAgy.cs");
        string code = @"using System;
using System.IO;
using System.Text;

class FakeAgy
{
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        byte[] rawIn;
        using (var ms = new MemoryStream())
        {
            Console.OpenStandardInput().CopyTo(ms);
            rawIn = ms.ToArray();
        }
        // Verify no UTF-8 BOM on stdin
        if (rawIn.Length >= 3 && rawIn[0] == 0xEF && rawIn[1] == 0xBB && rawIn[2] == 0xBF)
        {
            Console.Error.WriteLine(""Unexpected UTF-8 BOM on stdin"");
            return 3;
        }
        string stdin = Encoding.UTF8.GetString(rawIn);
        string joinedArgs = string.Join("" "", args);
        if (!joinedArgs.Contains(""--mode plan"") || !joinedArgs.Contains(""--sandbox"") || joinedArgs.Contains(""--dangerously-skip-permissions""))
        {
            Console.Error.WriteLine(""Missing read-only plan/sandbox flags: "" + joinedArgs);
            return 4;
        }
        if (!stdin.Contains(""'event':'user'"".Replace('\'', '""')) || !stdin.Contains(""'content':"".Replace('\'', '""')))
        {
            Console.Error.WriteLine(""Unexpected agy stream-json stdin: "" + stdin);
            return 5;
        }

        bool isFollowup = joinedArgs.Contains(""--conversation conv-100"");
        if (joinedArgs.Contains(""--model error-model""))
        {
            Console.WriteLine(""{ 'event': 'result', 'result': { 'status': 'ERROR', 'error': { 'message': 'Simulated agy error' } } }"".Replace('\'', '""'));
            return 0;
        }

        Console.WriteLine(""{ 'event': 'init', 'conversation_id': 'conv-100' }"".Replace('\'', '""'));
        Console.WriteLine((""{ 'event': 'step_update', 'step_update': { 'text_delta': '"" + (isFollowup ? ""Followup "" : ""Hello "") + ""' } }"").Replace('\'', '""'));
        Console.WriteLine(""{ 'event': 'step_update', 'step_update': { 'text_delta': 'from agy' } }"".Replace('\'', '""'));
        Console.WriteLine(""{ 'event': 'result', 'result': { 'conversation_id': 'conv-100', 'status': 'SUCCESS', 'usage': { 'input_tokens': 120, 'output_tokens': 45, 'thinking_tokens': 12, 'cache_read_tokens': 80, 'total_tokens': 257 } } }"".Replace('\'', '""'));
        return 0;
    }
}
";
        File.WriteAllText(srcPath, code, new UTF8Encoding(false));
        var psi = new ProcessStartInfo
        {
            FileName = cscPath,
            Arguments = "/nologo /out:\"" + outPath + "\" \"" + srcPath + "\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using (var p = Process.Start(psi))
        {
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
                throw new Exception("Failed to compile FakeAgy.exe: " + stdout + "\n" + stderr);
        }
    }

    static string CreateFakeNodeCli(string binDir, string cliName, string jsFileName, string jsBody, bool writeCmd, bool writePs1)
    {
        string pkgDir = Path.Combine(binDir, "node_modules", "fake-" + cliName, "bin");
        Directory.CreateDirectory(pkgDir);
        string jsPath = Path.Combine(pkgDir, jsFileName);
        File.WriteAllText(jsPath, jsBody, new UTF8Encoding(false));

        if (writeCmd)
        {
            string cmd = "@ECHO off\r\n\"node\" \"%dp0%\\node_modules\\fake-" + cliName + "\\bin\\" + jsFileName + "\" %*\r\n";
            File.WriteAllText(Path.Combine(binDir, cliName + ".cmd"), cmd, Encoding.ASCII);
        }
        if (writePs1)
        {
            string ps1 = "$basedir = Split-Path $MyInvocation.MyCommand.Definition -Parent\r\n& \"node.exe\" \"$basedir/node_modules/fake-" + cliName + "/bin/" + jsFileName + "\" $args\r\n";
            File.WriteAllText(Path.Combine(binDir, cliName + ".ps1"), ps1, Encoding.ASCII);
        }
        return jsPath;
    }

    static bool IsProcessAlive(int pid)
    {
        try
        {
            using (Process p = Process.GetProcessById(pid))
            {
                return !p.HasExited;
            }
        }
        catch
        {
            return false;
        }
    }

    static void Main(string[] args)
    {
        string cscPath = args.Length > 0
            ? args[0]
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");

        RunAllAsync(cscPath).GetAwaiter().GetResult();
        Console.WriteLine("MiniProviderTest: all checks passed.");
    }

    static async Task RunAllAsync(string cscPath)
    {
        // 1. Real PATH smoke check (no model invocation!)
        Assert(!MiniProvider.IsInstalled(null), "null provider must not be installed");
        Assert(!MiniProvider.IsInstalled(""), "empty provider must not be installed");
        Assert(!MiniProvider.IsInstalled("Unknown"), "unknown provider must not be installed");
        bool realCodex = MiniProvider.IsInstalled("Codex");
        bool realAgy = MiniProvider.IsInstalled("Antigravity");
        Console.WriteLine("Real PATH detection: Codex=" + realCodex + ", Antigravity=" + realAgy);

        string nodeExe = FindRealNodeExe();
        string nodeDir = Path.GetDirectoryName(nodeExe);

        string tempRoot = Path.Combine(Path.GetTempPath(), "fb_miniprovider_test_" + Guid.NewGuid().ToString("N"));
        string binDir = Path.Combine(tempRoot, "bin");
        string workspaceDir = Path.Combine(tempRoot, "repo");
        string emptyDir = Path.Combine(tempRoot, "empty-bin");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(emptyDir);

        string originalPath = Environment.GetEnvironmentVariable("PATH");
        int originalTimeout = MiniProvider.DefaultTimeoutMs;

        try
        {
            // 2. Empty PATH -> all providers report false & AskAsync throws gracefully
            Environment.SetEnvironmentVariable("PATH", emptyDir);
            Assert(!MiniProvider.IsInstalled("Codex"), "Codex should be false on empty PATH");
            Assert(!MiniProvider.IsInstalled("Claude"), "Claude should be false on empty PATH");
            Assert(!MiniProvider.IsInstalled("Gemini"), "Gemini should be false on empty PATH");
            Assert(!MiniProvider.IsInstalled("Antigravity"), "Antigravity should be false on empty PATH");

            await AssertThrowsAsync<InvalidOperationException>(
                () => MiniProvider.AskAsync("Codex", null, workspaceDir, "hi", null, CancellationToken.None),
                "Missing CLI must throw InvalidOperationException");

            await AssertThrowsAsync<NotSupportedException>(
                () => MiniProvider.AskAsync("BadProvider", null, workspaceDir, "hi", null, CancellationToken.None),
                "Unknown provider must throw NotSupportedException");

            // 3. Non-Node .cmd shim must be rejected (no shell interpolation)
            File.WriteAllText(Path.Combine(emptyDir, "codex.cmd"), "@echo off\r\necho hacked\r\n", Encoding.ASCII);
            Assert(!MiniProvider.IsInstalled("Codex"), "Non-node .cmd shim must not be treated as installed");
            await AssertThrowsAsync<InvalidOperationException>(
                () => MiniProvider.AskAsync("Codex", null, workspaceDir, "hi", null, CancellationToken.None),
                "Non-node .cmd shim must be rejected");

            // 4. Create fake CLIs under binDir (with nodeDir on PATH)
            Environment.SetEnvironmentVariable("PATH", binDir + Path.PathSeparator + nodeDir);

            // Fake Codex (.ps1 only, verifying .ps1 npm shim resolution!)
            CreateFakeNodeCli(binDir, "codex", "codex.js", @"
const fs = require('fs');
const args = process.argv.slice(2);
const stdin = fs.readFileSync(0, 'utf8');
if (args[0] !== 'exec' || !args.includes('--sandbox') || !args.includes('read-only') || args.includes('--dangerously-bypass-approvals-and-sandbox')) {
    console.error('Unsafe codex args: ' + JSON.stringify(args));
    process.exit(2);
}
if (args.includes('fail-turn')) {
    console.log(JSON.stringify({ type: 'turn.failed', error: { message: 'Simulated codex failure' } }));
    process.exit(0);
}
const isResume = args.includes('resume');
if (isResume && !args.includes('th-42')) {
    console.error('Missing session id on resume');
    process.exit(3);
}
console.log(JSON.stringify({ type: 'thread.started', thread_id: isResume ? 'th-42' : 'th-42' }));
console.log(JSON.stringify({ type: 'item.completed', item: { id: 'item_1', type: 'agent_message', text: (isResume ? 'RESUMED:' : 'CODEX:') + stdin } }));
console.log(JSON.stringify({ type: 'turn.completed', usage: { input_tokens: 1000, cached_input_tokens: 400, output_tokens: 55 } }));
", false, true);

            // Fake Claude (.cmd only, verifying .cmd npm shim resolution with spaces in path!)
            string claudeDir = Path.Combine(binDir, "node_modules", "fake claude", "bin");
            Directory.CreateDirectory(claudeDir);
            string claudeJsPath = Path.Combine(claudeDir, "claude.js");
            File.WriteAllText(claudeJsPath, @"
const fs = require('fs');
const args = process.argv.slice(2);
const stdin = fs.readFileSync(0, 'utf8');
if (!args.includes('-p') || !args.includes('--permission-mode') || !args.includes('plan') || !args.includes('Read,Grep,Glob')) {
    console.error('Unsafe claude args: ' + JSON.stringify(args));
    process.exit(2);
}
if (stdin === 'STDERR_FAIL') {
    console.error('Auth login required');
    process.exit(1);
}
if (stdin === 'JSON_ERR') {
    console.log(JSON.stringify({ type: 'result', is_error: true, result: 'Simulated claude error' }));
    process.exit(0);
}
const isResume = args.includes('--resume');
console.log(JSON.stringify({ type: 'system', subtype: 'init', session_id: 'cl-99' }));
console.log(JSON.stringify({ type: 'assistant', session_id: 'cl-99', message: { content: [{ type: 'text', text: 'partial' }] } }));
console.log(JSON.stringify({
    type: 'result',
    subtype: 'success',
    is_error: false,
    session_id: 'cl-99',
    result: (isResume ? 'CLAUDE-2:' : 'CLAUDE-1:') + stdin,
    total_cost_usd: 0.0482,
    usage: { input_tokens: 1250, output_tokens: 340, cache_creation_input_tokens: 500, cache_read_input_tokens: 12000 }
}));
", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(binDir, "claude.cmd"), "@ECHO off\r\n\"node\" \"%dp0%\\node_modules\\fake claude\\bin\\claude.js\" %*\r\n", Encoding.ASCII);

            // Fake Gemini (.ps1 + .cmd, also supports sleep-tree for cancellation/timeout tests)
            CreateFakeNodeCli(binDir, "gemini", "gemini.js", @"
const fs = require('fs');
const path = require('path');
const { spawn } = require('child_process');
const args = process.argv.slice(2);
const stdin = fs.readFileSync(0, 'utf8');
if (!args.includes('--approval-mode') || !args.includes('plan') || args.includes('yolo')) {
    console.error('Unsafe gemini args: ' + JSON.stringify(args));
    process.exit(2);
}
if (stdin.startsWith('SLEEP:')) {
    const pidFile = stdin.slice('SLEEP:'.length).trim();
    const child = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 30000)'], { stdio: 'ignore' });
    fs.writeFileSync(pidFile, String(child.pid), 'utf8');
    setTimeout(() => {}, 30000);
    return;
}
console.log(JSON.stringify({ type: 'init', session_id: 'gm-7', model: 'gemini-2.5-pro' }));
console.log(JSON.stringify({ type: 'message', role: 'assistant', delta: true, content: 'Part1 ' }));
console.log(JSON.stringify({ type: 'message', role: 'assistant', delta: true, content: 'Part2' }));
if (stdin === 'NO_USAGE') {
    console.log(JSON.stringify({ type: 'result', status: 'success' }));
} else {
    console.log(JSON.stringify({
        type: 'result',
        status: 'success',
        stats: { models: { 'gemini-2.5-pro': { tokens: { input: 300, candidates: 80, cached: 50, thoughts: 20 } } } }
    }));
}
", true, true);

            // Fake Antigravity (.exe)
            WriteFakeAgyExe(Path.Combine(binDir, "agy.exe"), cscPath);

            Assert(MiniProvider.IsInstalled("codex"), "Codex should be installed");
            Assert(MiniProvider.IsInstalled("Claude"), "Claude should be installed");
            Assert(MiniProvider.IsInstalled("Gemini"), "Gemini should be installed");
            Assert(MiniProvider.IsInstalled("Antigravity"), "Antigravity should be installed");

            // 5. Test Codex stdin special chars (zero shell interpolation!) & followup
            string nastyPrompt = "Check & | > < ^ %PATH% \"quoted\" `backtick` \nline2";
            MiniReply rCodex1 = await MiniProvider.AskAsync("Codex", "gpt-5-codex", workspaceDir, nastyPrompt, null, CancellationToken.None);
            Assert(rCodex1.Text == "CODEX:" + nastyPrompt, "Codex prompt mismatch: " + rCodex1.Text);
            Assert(rCodex1.SessionId == "th-42", "Codex SessionId mismatch: " + rCodex1.SessionId);
            Assert(rCodex1.Usage == "1000 in, 55 out, 400 cached, cost unavailable", "Codex usage mismatch: " + rCodex1.Usage);

            MiniReply rCodex2 = await MiniProvider.AskAsync("Codex", null, workspaceDir, "followup", rCodex1.SessionId, CancellationToken.None);
            Assert(rCodex2.Text == "RESUMED:followup", "Codex resume mismatch");

            await AssertThrowsAsync<InvalidOperationException>(
                () => MiniProvider.AskAsync("Codex", "fail-turn", workspaceDir, "hi", null, CancellationToken.None),
                "Codex turn.failed must throw InvalidOperationException");

            // 6. Test Claude cost + usage + session followup
            MiniReply rClaude = await MiniProvider.AskAsync("Claude", "sonnet", workspaceDir, "explain", "cl-prev", CancellationToken.None);
            Assert(rClaude.Text == "CLAUDE-2:explain", "Claude reply mismatch");
            Assert(rClaude.SessionId == "cl-99", "Claude SessionId mismatch");
            Assert(rClaude.Usage == "1250 in, 340 out, 500 cache write, 12000 cached, $0.0482", "Claude usage mismatch: " + rClaude.Usage);

            await AssertThrowsAsync<InvalidOperationException>(
                () => MiniProvider.AskAsync("Claude", null, workspaceDir, "STDERR_FAIL", null, CancellationToken.None),
                "Non-zero exit must throw InvalidOperationException");
            await AssertThrowsAsync<InvalidOperationException>(
                () => MiniProvider.AskAsync("Claude", null, workspaceDir, "JSON_ERR", null, CancellationToken.None),
                "Claude is_error result must throw InvalidOperationException");

            // 7. Test Gemini delta assembly, nested model stats, and unavailable usage
            MiniReply rGem = await MiniProvider.AskAsync("Gemini", "gemini-2.5-pro", workspaceDir, "plan this", "gm-prev", CancellationToken.None);
            Assert(rGem.Text == "Part1 Part2", "Gemini delta text mismatch: " + rGem.Text);
            Assert(rGem.SessionId == "gm-7", "Gemini SessionId mismatch");
            Assert(rGem.Usage == "300 in, 80 out, 50 cached, 20 thinking, cost unavailable", "Gemini usage mismatch: " + rGem.Usage);

            MiniReply rGemNoUsage = await MiniProvider.AskAsync("Gemini", null, workspaceDir, "NO_USAGE", null, CancellationToken.None);
            Assert(rGemNoUsage.Usage == "unavailable", "Missing usage must report 'unavailable', got: " + rGemNoUsage.Usage);

            // 8. Test Antigravity (.exe, stream-json stdin/stdout, followup, error)
            MiniReply rAgy = await MiniProvider.AskAsync("Antigravity", "gemini-4", workspaceDir, "hi \"agy\"\nnext", null, CancellationToken.None);
            Assert(rAgy.Text == "Hello from agy", "Antigravity reply mismatch: " + rAgy.Text);
            Assert(rAgy.SessionId == "conv-100", "Antigravity SessionId mismatch");
            Assert(rAgy.Usage == "120 in, 45 out, 80 cached, 12 thinking, cost unavailable", "Antigravity usage mismatch: " + rAgy.Usage);

            MiniReply rAgy2 = await MiniProvider.AskAsync("Antigravity", null, workspaceDir, "again", rAgy.SessionId, CancellationToken.None);
            Assert(rAgy2.Text == "Followup from agy", "Antigravity followup mismatch");

            await AssertThrowsAsync<InvalidOperationException>(
                () => MiniProvider.AskAsync("Antigravity", "error-model", workspaceDir, "bad", null, CancellationToken.None),
                "Antigravity ERROR result must throw InvalidOperationException");

            // 9. Boundary validation (flag injection & missing folder)
            await AssertThrowsAsync<ArgumentException>(
                () => MiniProvider.AskAsync("Codex", "--dangerously-bypass-approvals-and-sandbox", workspaceDir, "hi", null, CancellationToken.None),
                "Model starting with '-' must be rejected");
            await AssertThrowsAsync<ArgumentException>(
                () => MiniProvider.AskAsync("Codex", null, workspaceDir, "hi", "--all", CancellationToken.None),
                "SessionId starting with '-' must be rejected");
            await AssertThrowsAsync<DirectoryNotFoundException>(
                () => MiniProvider.AskAsync("Codex", null, Path.Combine(tempRoot, "missing"), "hi", null, CancellationToken.None),
                "Missing folder must throw DirectoryNotFoundException");

            // 10. Process tree cancellation test (root + grandchild killed!)
            string childPidFile = Path.Combine(tempRoot, "grandchild.pid");
            using (var cts = new CancellationTokenSource())
            {
                Task<MiniReply> pending = MiniProvider.AskAsync("Gemini", null, workspaceDir, "SLEEP:" + childPidFile, null, cts.Token);
                Stopwatch sw = Stopwatch.StartNew();
                while (!File.Exists(childPidFile) && sw.ElapsedMilliseconds < 5000)
                    await Task.Delay(30).ConfigureAwait(false);
                Assert(File.Exists(childPidFile), "Fake child did not spawn grandchild in time");
                int grandchildPid = int.Parse(File.ReadAllText(childPidFile).Trim());
                Assert(IsProcessAlive(grandchildPid), "Grandchild should be alive before cancellation");

                cts.Cancel();
                await AssertThrowsAsync<OperationCanceledException>(() => pending, "Canceled AskAsync must throw OperationCanceledException");

                // Give kernel a brief moment to reap handle
                sw.Restart();
                while (IsProcessAlive(grandchildPid) && sw.ElapsedMilliseconds < 2000)
                    await Task.Delay(25).ConfigureAwait(false);
                Assert(!IsProcessAlive(grandchildPid), "Grandchild process survived cancellation!");
            }

            // 11. Built-in timeout test
            string childPidFile2 = Path.Combine(tempRoot, "grandchild2.pid");
            MiniProvider.DefaultTimeoutMs = 350;
            await AssertThrowsAsync<TimeoutException>(
                () => MiniProvider.AskAsync("Gemini", null, workspaceDir, "SLEEP:" + childPidFile2, null, CancellationToken.None),
                "Timed-out AskAsync must throw TimeoutException");
            if (File.Exists(childPidFile2))
            {
                int grandchildPid2 = int.Parse(File.ReadAllText(childPidFile2).Trim());
                Stopwatch sw2 = Stopwatch.StartNew();
                while (IsProcessAlive(grandchildPid2) && sw2.ElapsedMilliseconds < 2000)
                    await Task.Delay(25).ConfigureAwait(false);
                Assert(!IsProcessAlive(grandchildPid2), "Grandchild process survived timeout!");
            }
        }
        finally
        {
            MiniProvider.DefaultTimeoutMs = originalTimeout;
            Environment.SetEnvironmentVariable("PATH", originalPath);
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
            catch
            {
            }
        }
    }
}
