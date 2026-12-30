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
        bool threwAction = false;
        try
        {
            using (new CodexCompletionWatcher((Action)null))
            {
            }
        }
        catch (ArgumentNullException)
        {
            threwAction = true;
        }
        Assert(threwAction, "Expected ArgumentNullException for null Action callback");

        bool threwPreview = false;
        try
        {
            using (new CodexCompletionWatcher((Action<string, string>)null))
            {
            }
        }
        catch (ArgumentNullException)
        {
            threwPreview = true;
        }
        Assert(threwPreview, "Expected ArgumentNullException for null Action<string, string> callback");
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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

            watcher = new CodexCompletionWatcher(delegate()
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

        TestPreviewOverloadCleanTextAndNoReplay();
        Console.WriteLine("PASS: TestPreviewOverloadCleanTextAndNoReplay");

        TestPreviewOverloadBoundedLengthAndSplitUtf8();
        Console.WriteLine("PASS: TestPreviewOverloadBoundedLengthAndSplitUtf8");

        TestPreviewOverloadAvoidsSecretsAndNonCompletionMessages();
        Console.WriteLine("PASS: TestPreviewOverloadAvoidsSecretsAndNonCompletionMessages");

        Console.WriteLine("ALL CODEX COMPLETION WATCHER TESTS PASSED");
        return 0;
    }

    static void TestPreviewOverloadCleanTextAndNoReplay()
    {
        string home = CreateTempCodexHome();
        string prevCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-preview-clean.jsonl");

            AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"Old pre-existing completion\"}}");
            Environment.SetEnvironmentVariable("CODEX_HOME", home);

            object gate = new object();
            List<KeyValuePair<string, string>> received = new List<KeyValuePair<string, string>>();

            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate(string source, string preview)
            {
                lock (gate)
                {
                    received.Add(new KeyValuePair<string, string>(source, preview));
                }
            }))
            {
                Thread.Sleep(250);
                lock (gate)
                {
                    Assert(received.Count == 0, "Preview overload must not replay pre-existing task_complete lines");
                }

                // 1. Markdown, ANSI escapes, links, code fences, reversed key order
                string markdownMsg = "\\u001b[32m## Summary\\u001b[0m\\n- Fixed `CodexCompletionWatcher.cs`\\n- Updated [tests](file:///C:/repo/test.cs) with **clean** *preview*\\n```csharp\\nvar x = 1;\\n```";
                AppendLine(file, "{\"payload\":{\"last_agent_message\":\"" + markdownMsg + "\",\"type\":\"task_complete\"},\"type\":\"event_msg\"}");

                // 2. Missing last_agent_message -> ("Codex", "")
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}");

                // 3. Explicit null last_agent_message -> ("Codex", "")
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":null}}");

                // 4. Non-secret quoted status/error words remain intact
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"Reported \\\"status\\\":\\\"failed\\\" and \\\"error\\\":\\\"timeout\\\" in summary.\",\"error\":null,\"canceled\":false}}");

                Assert(WaitUntil(delegate
                {
                    lock (gate) { return received.Count == 4; }
                }, 4000), "Expected 4 preview callbacks");

                Thread.Sleep(150);
                lock (gate)
                {
                    Assert(received.Count == 4, "Expected exactly 4 preview callbacks, got " + received.Count);
                    for (int i = 0; i < received.Count; i++)
                    {
                        Assert(received[i].Key == "Codex", "Expected source 'Codex', got '" + received[i].Key + "'");
                        Assert(received[i].Value != null, "Preview must never be null");
                    }

                    Assert(received[0].Value == "Summary Fixed CodexCompletionWatcher.cs Updated tests with clean preview var x = 1;",
                        "Unexpected cleaned markdown preview: '" + received[0].Value + "'");
                    Assert(received[1].Value == "", "Expected empty preview when last_agent_message is absent, got '" + received[1].Value + "'");
                    Assert(received[2].Value == "", "Expected empty preview when last_agent_message is null, got '" + received[2].Value + "'");
                    Assert(received[3].Value == "Reported \"status\":\"failed\" and \"error\":\"timeout\" in summary.",
                        "Unexpected preview for quoted status/error text: '" + received[3].Value + "'");
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", prevCodexHome);
            DeleteDir(home);
        }
    }

    static void TestPreviewOverloadBoundedLengthAndSplitUtf8()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-preview-split.jsonl");

            object gate = new object();
            List<string> previews = new List<string>();

            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate(string source, string preview)
            {
                Assert(source == "Codex", "Expected source 'Codex'");
                lock (gate)
                {
                    previews.Add(preview);
                }
            }, home))
            {
                // Split write right in the middle of a multi-byte UTF-8 sequence (\xE2\x80\x94 = em-dash) and \u2026
                using (FileStream fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] part1 = Utf8NoBom.GetBytes("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"Done ");
                    byte[] emDash = new byte[] { 0xE2, 0x80 };
                    fs.Write(part1, 0, part1.Length);
                    fs.Write(emDash, 0, emDash.Length);
                    fs.Flush();
                    Thread.Sleep(150);

                    byte[] part2Tail = Utf8NoBom.GetBytes(" shipped\\u0020fix\"}}\n");
                    fs.WriteByte(0x94);
                    fs.Write(part2Tail, 0, part2Tail.Length);
                    fs.Flush();
                }

                // Very long message (> 50 KB) should remain bounded and truncate cleanly to <= 140 chars
                string hugeTail = new string('x', 50000);
                string longMsg = "Implemented streaming preview extraction across partial UTF-8 writes and sanitized secrets while keeping bounded memory reads for every rollout file in the watcher. " + hugeTail;
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"" + longMsg + "\"}}");

                Assert(WaitUntil(delegate
                {
                    lock (gate) { return previews.Count == 2; }
                }, 4000), "Expected 2 split/long preview callbacks");

                lock (gate)
                {
                    Assert(previews[0] == "Done \u2014 shipped fix",
                        "Unexpected split UTF-8 preview: '" + previews[0] + "'");
                    Assert(previews[1].Length <= 140 && previews[1].Length >= 100,
                        "Long preview must be bounded ~140 chars, got length " + previews[1].Length);
                    Assert(previews[1].EndsWith("..."),
                        "Truncated preview must end with '...', got '" + previews[1] + "'");
                    Assert(previews[1].StartsWith("Implemented streaming preview extraction"),
                        "Truncated preview lost prefix: '" + previews[1] + "'");
                }
            }
        }
        finally
        {
            DeleteDir(home);
        }
    }

    static void TestPreviewOverloadAvoidsSecretsAndNonCompletionMessages()
    {
        string home = CreateTempCodexHome();
        try
        {
            string day = EnsureDayDir(home, "2026", "12", "30");
            string file = Path.Combine(day, "rollout-preview-secrets.jsonl");

            object gate = new object();
            List<string> previews = new List<string>();

            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate(string source, string preview)
            {
                Assert(source == "Codex", "Expected source 'Codex'");
                lock (gate)
                {
                    previews.Add(preview);
                }
            }, home))
            {
                // User messages and tool outputs (including one containing a secret and last_agent_message) must NEVER trigger or leak
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"USER_SECRET_TOKEN=sk-proj-usersecret123456\"}}");
                AppendLine(file, "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call\",\"name\":\"shell\",\"arguments\":\"{\\\"cmd\\\":\\\"echo TOOL_SECRET\\\"}\"}}");
                AppendLine(file, "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call_output\",\"output\":\"TOOL_OUTPUT_SECRET\",\"last_agent_message\":\"SHOULD_NOT_LEAK\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"agent_message\",\"message\":\"INTERMEDIATE_AGENT_MESSAGE\"}}");

                // Failed task_complete with last_agent_message (both key orders) and non-task_complete with last_agent_message must NOT fire
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"status\":\"failed\",\"last_agent_message\":\"Failed turn\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"last_agent_message\":\"Failed turn reversed\",\"type\":\"task_complete\",\"status\":\"failed\"}}");
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"last_agent_message\":\"SHOULD_NOT_EMIT_NON_TASK_COMPLETE\",\"type\":\"task_started\"}}");

                // Real task_complete with embedded secrets (including past char 125 so truncation cannot cut off prefix detection)
                string paddedSafe = "Updated config and rotated credentials safely without exposing tokens in logs or previews after verification completed. ";
                string nearBoundarySecret = "sk-proj-AbCdEf1234567890GhIjKlMnOpQrStUvWxYz";
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"" + paddedSafe + nearBoundarySecret + "\"}}");

                // Real task_complete with multiple secret formats
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"Checked ghp_1234567890abcdefghij and AKIAIOSFODNN7EXAMPLE and Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.sig and https://alice:hunter2@host/cb?token=secret999 and api_key=mysecretval123 done.\"}}");

                // Real task_complete whose entire body is a secret -> empty preview
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"-----BEGIN PRIVATE KEY-----\\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcwggSjAgEAAoIBAQC\"}}");

                // Normal completion after all noisy/secret events
                AppendLine(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"All checks passed; token: none required.\"}}");

                Assert(WaitUntil(delegate
                {
                    lock (gate) { return previews.Count == 4; }
                }, 4000), "Expected 4 callbacks for real task_complete lines");

                Thread.Sleep(200);
                lock (gate)
                {
                    Assert(previews.Count == 4, "Expected exactly 4 callbacks, got " + previews.Count);

                    for (int i = 0; i < previews.Count; i++)
                    {
                        string p = previews[i];
                        Assert(!p.Contains("USER_SECRET"), "Leaked user message: " + p);
                        Assert(!p.Contains("TOOL_SECRET") && !p.Contains("TOOL_OUTPUT_SECRET") && !p.Contains("SHOULD_NOT_LEAK"), "Leaked tool output: " + p);
                        Assert(!p.Contains("INTERMEDIATE_AGENT_MESSAGE"), "Leaked non-completion agent message: " + p);
                        Assert(!p.Contains("Failed turn") && !p.Contains("SHOULD_NOT_EMIT_NON_TASK_COMPLETE"), "Leaked failed/non-task_complete message: " + p);
                        Assert(!p.Contains("sk-proj-"), "Leaked sk-proj secret: " + p);
                        Assert(!p.Contains("AbCdEf"), "Leaked partial boundary secret: " + p);
                        Assert(!p.Contains("ghp_"), "Leaked ghp_ secret: " + p);
                        Assert(!p.Contains("AKIAIOSFODNN7EXAMPLE"), "Leaked AWS key: " + p);
                        Assert(!p.Contains("eyJhbGci"), "Leaked JWT: " + p);
                        Assert(!p.Contains("hunter2"), "Leaked URL password: " + p);
                        Assert(!p.Contains("secret999"), "Leaked URL query token: " + p);
                        Assert(!p.Contains("mysecretval123"), "Leaked key=value secret: " + p);
                        Assert(!p.Contains("BEGIN PRIVATE KEY") && !p.Contains("MIIEvQIB"), "Leaked PEM key: " + p);
                    }

                    Assert(previews[0].Length <= 140, "Boundary secret preview exceeded 140 chars");
                    Assert(previews[1].StartsWith("Checked [redacted]"), "Expected redacted secret markers in preview 1, got: " + previews[1]);
                    Assert(previews[2] == "", "Expected empty preview for pure PEM secret, got: " + previews[2]);
                    Assert(previews[3] == "All checks passed; token: none required.", "Unexpected false redaction in preview 3: " + previews[3]);
                }
            }
        }
        finally
        {
            DeleteDir(home);
        }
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
                using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
            using (CodexCompletionWatcher watcher = new CodexCompletionWatcher(delegate()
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
