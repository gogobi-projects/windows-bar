using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

class CodexCompletionWatcherTest
{
    static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception("Assertion failed: " + message);
        }
    }

    static bool WaitUntil(Func<bool> predicate, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
            {
                return true;
            }
            Thread.Sleep(25);
        }
        return predicate();
    }

    static string CreateTempCodexHome()
    {
        string path = Path.Combine(Path.GetTempPath(), "fb_codex_watcher_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    static string EnsureDayDir(string codexHome, string yyyy, string mm, string dd)
    {
        string dir = Path.Combine(Path.Combine(Path.Combine(Path.Combine(codexHome, "sessions"), yyyy), mm), dd);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void AppendLine(string path, string line)
    {
        using (FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            byte[] bytes = Utf8NoBom.GetBytes(line + "\n");
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();
        }
    }

    static void DeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
        }
    }

    static void TestNullCallbackRejected()
    {
        bool threw = false;
        try
        {
            using (new CodexCompletionWatcher(null))
            {
            }
        }
        catch (ArgumentNullException)
        {
            threw = true;
        }
        Assert(threw, "Expected ArgumentNullException for null callback");
    }

    static void TestNoOldEventReplayAndPublicCodexHomeEnv()
    {
        string home = CreateTempCodexHome();
        string prevCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            string oldDay = EnsureDayDir(home, "2026", "12", "29");
            string today = EnsureDayDir(home, "2026", "12", "30");
            string oldFile = Path.Combine(oldDay, "rollout-old.jsonl");
            string existingFile = Path.Combine(today, "rollout-existing.jsonl");

            AppendLine(oldFile, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"old-1\"}}");
            AppendLine(existingFile, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"turn_id\":\"t1\"}}");
            AppendLine(existingFile, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"old-2\"}}");

            Environment.SetEnvironmentVariable("CODEX_HOME", home);

            int callerThreadId = Thread.CurrentThread.ManagedThreadId;
            int count = 0;
            int callbackThreadId = 0;
            bool callbackIsBackground = false;
            ManualResetEventSlim firstHit = new ManualResetEventSlim(false);

            Stopwatch ctorSw = Stopwatch.StartNew();
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                callbackThreadId = Thread.CurrentThread.ManagedThreadId;
                callbackIsBackground = Thread.CurrentThread.IsBackground;
                Interlocked.Increment(ref count);
                firstHit.Set();
            }))
            {
                ctorSw.Stop();
                Assert(ctorSw.ElapsedMilliseconds < 2000, "Constructor should be nonblocking, took " + ctorSw.ElapsedMilliseconds + "ms");

                Thread.Sleep(250);
                Assert(Volatile.Read(ref count) == 0, "Expected 0 callbacks at startup for pre-existing task_complete lines");

                AppendLine(existingFile, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"new-1\"}}");
                Assert(firstHit.Wait(4000), "Timed out waiting for new task_complete on existing file");
                Thread.Sleep(150);
                Assert(Volatile.Read(ref count) == 1, "Expected exactly 1 callback for single new task_complete, got " + count);
                Assert(callbackThreadId != callerThreadId, "Callback must run on a worker thread");
                Assert(callbackIsBackground, "Callback worker thread must be background");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", prevCodexHome);
            DeleteDir(home);
        }
    }

    static void TestNewSessionsAndDelayedSessionsDir()
    {
        string home = CreateTempCodexHome();
        try
        {
            int count = 0;
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
            }, home))
            {
                Thread.Sleep(150);
                Assert(Volatile.Read(ref count) == 0, "No alerts when sessions dir is absent");

                string day1 = EnsureDayDir(home, "2026", "12", "30");
                string newSession = Path.Combine(day1, "rollout-session-1.jsonl");
                AppendLine(newSession, "{\"type\":\"session_meta\",\"payload\":{\"id\":\"s1\"}}");
                AppendLine(newSession, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\"}}");
                AppendLine(newSession, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 1; }, 4000),
                    "Expected callback for new session created after startup");

                // Non-matching paths must be ignored
                string wrongName = Path.Combine(day1, "not-a-rollout.jsonl");
                AppendLine(wrongName, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");
                string wrongDepth = Path.Combine(Path.Combine(day1, "nested"), "rollout-nested.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(wrongDepth));
                AppendLine(wrongDepth, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");
                string wrongYear = Path.Combine(EnsureDayDir(home, "26", "12", "30"), "rollout-shortyear.jsonl");
                AppendLine(wrongYear, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");

                Thread.Sleep(250);
                Assert(Volatile.Read(ref count) == 1, "Non-matching rollout paths must not fire callbacks");

                string day2 = EnsureDayDir(home, "2026", "12", "31");
                string session2 = Path.Combine(day2, "rollout-session-2.jsonl");
                AppendLine(session2, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 2; }, 4000),
                    "Expected callback for second day directory");
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestSplitLinesAndPartialWrites()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-split.jsonl");

            int count = 0;
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
            }, home))
            {
                using (FileStream fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    // Start with UTF-8 BOM split + partial JSON line
                    byte[] part1 = new byte[] { 0xEF, 0xBB };
                    fs.Write(part1, 0, part1.Length);
                    fs.Flush();
                    Thread.Sleep(150);
                    Assert(Volatile.Read(ref count) == 0, "No callback on partial BOM");

                    byte[] part2Prefix = Encoding.ASCII.GetBytes("{\"type\":\"event_msg\",\"pay");
                    byte[] part2Fixed = new byte[1 + part2Prefix.Length];
                    part2Fixed[0] = 0xBF;
                    Buffer.BlockCopy(part2Prefix, 0, part2Fixed, 1, part2Prefix.Length);
                    fs.Write(part2Fixed, 0, part2Fixed.Length);
                    fs.Flush();
                    Thread.Sleep(150);
                    Assert(Volatile.Read(ref count) == 0, "No callback on incomplete JSON line");

                    byte[] part3 = Utf8NoBom.GetBytes("load\":{\"type\":\"task_complete\"}}\r");
                    fs.Write(part3, 0, part3.Length);
                    fs.Flush();
                    Thread.Sleep(180);
                    Assert(Volatile.Read(ref count) == 0, "No callback before newline terminator");

                    byte[] part4 = Utf8NoBom.GetBytes("\n");
                    fs.Write(part4, 0, part4.Length);
                    fs.Flush();
                }

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 1; }, 4000),
                    "Expected callback once split line completed with newline");

                // Split malformed line followed by valid line
                using (FileStream fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] bad1 = Utf8NoBom.GetBytes("not-json-prefix ");
                    fs.Write(bad1, 0, bad1.Length);
                    fs.Flush();
                    Thread.Sleep(150);

                    byte[] bad2AndGood = Utf8NoBom.GetBytes("still-bad\n{\"payload\":{\"type\":\"task_complete\"},\"type\":\"event_msg\"}\n");
                    fs.Write(bad2AndGood, 0, bad2AndGood.Length);
                    fs.Flush();
                }

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 2; }, 4000),
                    "Expected callback for reversed-key-order task_complete after malformed line");
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestNoFalsePositivesOnQuotedStringsOrFailedCanceledEvents()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-filters.jsonl");

            int count = 0;
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
            }, home))
            {
                // Quoted tool output containing exact task_complete JSON
                AppendLine(file, "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call_output\",\"output\":\"{\\\"type\\\":\\\"event_msg\\\",\\\"payload\\\":{\\\"type\\\":\\\"task_complete\\\"}}\"}}");

                // Agent/user message text containing quoted task_complete JSON
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"agent_message\",\"message\":\"Example: {\\\"type\\\":\\\"event_msg\\\",\\\"payload\\\":{\\\"type\\\":\\\"task_complete\\\"}}\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"\\\"type\\\":\\\"task_complete\\\"\"}}");

                // Nested object inside payload with type=task_complete, while payload.type != task_complete
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"nested\":{\"type\":\"task_complete\"},\"type\":\"exec_command_end\"}}");

                // Non-completion event_msg types
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"turn_aborted\",\"reason\":\"interrupted\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"error\",\"message\":\"failed\"}}");

                // Failed / canceled variants on task_complete
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"status\":\"failed\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"status\":\"canceled\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"status\":\"cancelled\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"canceled\":true}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"cancelled\":true}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"aborted\":true}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"error\":\"timeout\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"error\":{\"code\":500}}}");

                // Huge 160 KB tool output line containing quoted task_complete
                string bigNoise = new string('x', 160000);
                AppendLine(file, "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call_output\",\"output\":\"" + bigNoise + "\\\"type\\\":\\\"task_complete\\\"\"}}");

                Thread.Sleep(300);
                Assert(Volatile.Read(ref count) == 0, "Expected 0 callbacks for quoted strings and failed/canceled events, got " + count);

                // Real task_complete whose last_agent_message mentions "status":"failed" and "error":"none" inside message text
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"Reported \\\"status\\\":\\\"failed\\\" and \\\"error\\\":\\\"timeout\\\" in summary.\",\"error\":null,\"canceled\":false}}");

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 1; }, 4000),
                    "Expected 1 callback for valid task_complete with quoted failure words inside last_agent_message");
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestDuplicateFsEventsDedup()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-dedup.jsonl");

            int count = 0;
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
            }, home))
            {
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");
                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 1; }, 4000),
                    "Expected initial completion callback");

                // Trigger multiple FS metadata/Changed events with zero new bytes
                DateTime baseTime = DateTime.UtcNow;
                for (int i = 0; i < 15; i++)
                {
                    File.SetLastWriteTimeUtc(file, baseTime.AddMilliseconds(i * 10 + 10));
                    using (FileStream fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    {
                        fs.Flush();
                    }
                    Thread.Sleep(15);
                }

                Thread.Sleep(250);
                Assert(Volatile.Read(ref count) == 1, "Duplicate FS events must not replay completion, got " + count);
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestBurstAcrossMultipleSessionsAndBoundedReads()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            const int sessionCount = 8;
            const int completionsPerSession = 4;
            int expectedTotal = sessionCount * completionsPerSession;

            int count = 0;
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
            }, home))
            {
                string padding = new string('a', 4096);
                for (int s = 0; s < sessionCount; s++)
                {
                    string file = Path.Combine(day, "rollout-burst-" + s + ".jsonl");
                    StringBuilder sb = new StringBuilder();
                    for (int c = 0; c < completionsPerSession; c++)
                    {
                        // Write > 320 KB per session of non-completion lines to exercise MaxBytesPerFileTurn
                        for (int n = 0; n < 20; n++)
                        {
                            sb.Append("{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call_output\",\"output\":\"");
                            sb.Append(padding);
                            sb.Append("\"}}\n");
                        }
                        sb.Append("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"");
                        sb.Append(s).Append('-').Append(c);
                        sb.Append("\"}}\n");
                    }
                    File.WriteAllText(file, sb.ToString(), Utf8NoBom);
                }

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == expectedTotal; }, 10000),
                    "Expected " + expectedTotal + " burst completions, got " + Volatile.Read(ref count));
                Thread.Sleep(200);
                Assert(Volatile.Read(ref count) == expectedTotal,
                    "Unexpected extra burst callbacks: " + Volatile.Read(ref count));
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestDisposeIdempotentAndSafeFromCallback()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-dispose.jsonl");

            CodexCompletionWatcher watcher = null;
            int count = 0;
            ManualResetEventSlim disposedInsideCallback = new ManualResetEventSlim(false);

            watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
                watcher.Dispose();
                watcher.Dispose();
                disposedInsideCallback.Set();
            }, home);

            AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");
            AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");

            Assert(disposedInsideCallback.Wait(4000), "Dispose inside callback must complete without deadlock");
            Thread.Sleep(200);
            Assert(Volatile.Read(ref count) == 1, "Callbacks must stop after Dispose inside callback, got " + count);

            AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");
            Thread.Sleep(150);
            Assert(Volatile.Read(ref count) == 1, "Appends after Dispose must not fire callbacks");
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static int Main()
    {
        TestNullCallbackRejected();
        Console.WriteLine("PASS: TestNullCallbackRejected");

        TestNoOldEventReplayAndPublicCodexHomeEnv();
        Console.WriteLine("PASS: TestNoOldEventReplayAndPublicCodexHomeEnv");

        TestNewSessionsAndDelayedSessionsDir();
        Console.WriteLine("PASS: TestNewSessionsAndDelayedSessionsDir");

        TestSplitLinesAndPartialWrites();
        Console.WriteLine("PASS: TestSplitLinesAndPartialWrites");

        TestNoFalsePositivesOnQuotedStringsOrFailedCanceledEvents();
        Console.WriteLine("PASS: TestNoFalsePositivesOnQuotedStringsOrFailedCanceledEvents");

        TestDuplicateFsEventsDedup();
        Console.WriteLine("PASS: TestDuplicateFsEventsDedup");

        TestBurstAcrossMultipleSessionsAndBoundedReads();
        Console.WriteLine("PASS: TestBurstAcrossMultipleSessionsAndBoundedReads");

        TestDisposeIdempotentAndSafeFromCallback();
        Console.WriteLine("PASS: TestDisposeIdempotentAndSafeFromCallback");

        TestOpenHandleSequentialAppendsWithoutClose();
        Console.WriteLine("PASS: TestOpenHandleSequentialAppendsWithoutClose");

        TestPreExistingOpenHandleAppendWithoutClose();
        Console.WriteLine("PASS: TestPreExistingOpenHandleAppendWithoutClose");

        TestFileTruncationAndRewrite();
        Console.WriteLine("PASS: TestFileTruncationAndRewrite");

        Console.WriteLine("ALL CODEX COMPLETION WATCHER TESTS PASSED");
        return 0;
    }

    static void TestPreExistingOpenHandleAppendWithoutClose()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-preexisting-open.jsonl");

            using (FileStream fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] oldLine = Utf8NoBom.GetBytes("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"old\"}}\n");
                fs.Write(oldLine, 0, oldLine.Length);
                fs.Flush(false);

                int count = 0;
                using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
                {
                    Interlocked.Increment(ref count);
                }, home))
                {
                    Thread.Sleep(250);
                    Assert(Volatile.Read(ref count) == 0, "Expected 0 callbacks at startup for open pre-existing file");

                    byte[] newLine = Utf8NoBom.GetBytes("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"new\"}}\n");
                    fs.Write(newLine, 0, newLine.Length);
                    fs.Flush(false);

                    Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 1; }, 2500),
                        "Expected completion when pre-existing open handle appends with Flush(false)");
                }
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestFileTruncationAndRewrite()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-truncate.jsonl");

            int count = 0;
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
            }, home))
            {
                string longPrefix = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"note\":\"" + new string('z', 200) + "\"}}\n";
                File.WriteAllText(file, longPrefix + "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}\n", Utf8NoBom);
                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 1; }, 4000), "Expected initial completion before truncation");

                // Truncate to a shorter file containing a new completion
                File.WriteAllText(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}\n", Utf8NoBom);
                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == 2; }, 4000), "Expected completion after file truncation and shorter rewrite");
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestOpenHandleSequentialAppendsWithoutClose()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-openhandle.jsonl");

            int count = 0;
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate
            {
                Interlocked.Increment(ref count);
            }, home))
            {
                using (FileStream fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] line1 = Utf8NoBom.GetBytes("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\"}}\n");
                    fs.Write(line1, 0, line1.Length);
                    fs.Flush(false);

                    Thread.Sleep(250);
                    Assert(Volatile.Read(ref count) == 0, "No completion yet for task_started");

                    byte[] line2 = Utf8NoBom.GetBytes("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}\n");
                    fs.Write(line2, 0, line2.Length);
                    fs.Flush(false);

                    bool gotCompletion = WaitUntil(delegate { return Volatile.Read(ref count) == 1; }, 2500);
                    Assert(gotCompletion, "Expected completion while writer handle remained open after Flush(false)");
                }
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }
}
