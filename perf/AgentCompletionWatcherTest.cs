using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

class AgentCompletionWatcherTest
{
    static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    static readonly IntPtr SqliteTransient = new IntPtr(-1);

    sealed class SyntheticEvent
    {
        public string Provider;
        public string Preview;
        public long ObservedTicks;
    }

    sealed class SyntheticCodexWatcher : IDisposable
    {
        public readonly Action<string, string> Callback;
        public bool Disposed;

        public SyntheticCodexWatcher(Action<string, string> callback)
        {
            Callback = callback;
        }

        public void Emit(string provider, string preview)
        {
            if (!Disposed)
            {
                Callback(provider, preview);
            }
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }

    static class TestSqlite
    {
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open_v2(IntPtr filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_prepare_v2(IntPtr db, IntPtr zSql, int nByte, out IntPtr ppStmt, IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_step(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_finalize(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_bind_text(IntPtr pStmt, int index, IntPtr value, int nBytes, IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_bind_int64(IntPtr pStmt, int index, long value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_bind_null(IntPtr pStmt, int index);

        public static IntPtr OpenCreateWal(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            byte[] pBytes = Encoding.UTF8.GetBytes(path + "\0");
            GCHandle h = GCHandle.Alloc(pBytes, GCHandleType.Pinned);
            IntPtr db;
            try
            {
                int rc = sqlite3_open_v2(h.AddrOfPinnedObject(), out db, 2 | 4, IntPtr.Zero);
                if (rc != 0 || db == IntPtr.Zero)
                {
                    throw new Exception("sqlite3_open_v2 failed rc=" + rc);
                }
            }
            finally
            {
                h.Free();
            }
            sqlite3_busy_timeout(db, 2000);
            Exec(db, "PRAGMA journal_mode=WAL;");
            CreateSchema(db);
            return db;
        }

        public static void Close(IntPtr db)
        {
            if (db != IntPtr.Zero)
            {
                sqlite3_close_v2(db);
            }
        }

        public static void CreateSchema(IntPtr db)
        {
            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_threads (" +
                "  thread_id TEXT PRIMARY KEY," +
                "  project_id TEXT NOT NULL," +
                "  title TEXT NOT NULL," +
                "  default_provider TEXT NOT NULL," +
                "  runtime_mode TEXT NOT NULL," +
                "  interaction_mode TEXT NOT NULL," +
                "  active_provider_thread_id TEXT," +
                "  created_at TEXT NOT NULL," +
                "  updated_at TEXT NOT NULL," +
                "  archived_at TEXT," +
                "  deleted_at TEXT," +
                "  payload_json TEXT NOT NULL" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_provider_threads (" +
                "  provider_thread_id TEXT PRIMARY KEY," +
                "  thread_id TEXT," +
                "  owner_node_id TEXT," +
                "  provider TEXT NOT NULL," +
                "  provider_session_id TEXT," +
                "  status TEXT NOT NULL," +
                "  first_run_ordinal INTEGER," +
                "  last_run_ordinal INTEGER," +
                "  updated_at TEXT NOT NULL," +
                "  payload_json TEXT NOT NULL," +
                "  driver TEXT," +
                "  provider_instance_id TEXT" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_runs (" +
                "  run_id TEXT PRIMARY KEY," +
                "  thread_id TEXT NOT NULL," +
                "  ordinal INTEGER NOT NULL," +
                "  provider TEXT NOT NULL," +
                "  provider_thread_id TEXT," +
                "  status TEXT NOT NULL," +
                "  requested_at TEXT NOT NULL," +
                "  completed_at TEXT," +
                "  payload_json TEXT NOT NULL," +
                "  provider_instance_id TEXT" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_messages (" +
                "  message_id TEXT PRIMARY KEY," +
                "  thread_id TEXT NOT NULL," +
                "  run_id TEXT," +
                "  node_id TEXT," +
                "  role TEXT NOT NULL," +
                "  streaming INTEGER NOT NULL," +
                "  created_at TEXT NOT NULL," +
                "  updated_at TEXT NOT NULL," +
                "  payload_json TEXT NOT NULL" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_subagents (" +
                "  subagent_id TEXT PRIMARY KEY," +
                "  thread_id TEXT NOT NULL," +
                "  run_id TEXT," +
                "  parent_node_id TEXT NOT NULL," +
                "  provider TEXT NOT NULL," +
                "  provider_thread_id TEXT," +
                "  child_thread_id TEXT," +
                "  origin TEXT NOT NULL," +
                "  status TEXT NOT NULL," +
                "  started_at TEXT," +
                "  completed_at TEXT," +
                "  updated_at TEXT NOT NULL," +
                "  payload_json TEXT NOT NULL," +
                "  driver TEXT" +
                ");");
        }

        public static void Exec(IntPtr db, string sql, params object[] args)
        {
            byte[] sqlBytes = Encoding.UTF8.GetBytes(sql + "\0");
            GCHandle sqlHandle = GCHandle.Alloc(sqlBytes, GCHandleType.Pinned);
            IntPtr stmt = IntPtr.Zero;
            try
            {
                int rc = sqlite3_prepare_v2(db, sqlHandle.AddrOfPinnedObject(), sqlBytes.Length - 1, out stmt, IntPtr.Zero);
                if (rc != 0 || stmt == IntPtr.Zero)
                {
                    throw new Exception("prepare failed rc=" + rc + " sql=" + sql);
                }
                for (int i = 0; i < args.Length; i++)
                {
                    object val = args[i];
                    if (val == null)
                    {
                        sqlite3_bind_null(stmt, i + 1);
                    }
                    else if (val is int || val is long)
                    {
                        sqlite3_bind_int64(stmt, i + 1, Convert.ToInt64(val));
                    }
                    else
                    {
                        string s = val.ToString();
                        byte[] b = s.Length == 0 ? new byte[] { 0 } : Encoding.UTF8.GetBytes(s);
                        GCHandle bh = GCHandle.Alloc(b, GCHandleType.Pinned);
                        try
                        {
                            sqlite3_bind_text(stmt, i + 1, bh.AddrOfPinnedObject(), s.Length == 0 ? 0 : b.Length, SqliteTransient);
                        }
                        finally
                        {
                            bh.Free();
                        }
                    }
                }
                rc = sqlite3_step(stmt);
                if (rc != 101 && rc != 100)
                {
                    throw new Exception("step failed rc=" + rc + " sql=" + sql);
                }
            }
            finally
            {
                if (stmt != IntPtr.Zero) sqlite3_finalize(stmt);
                sqlHandle.Free();
            }
        }

        public static void InsertThread(IntPtr db, string threadId, string provider, string deletedAt)
        {
            string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_threads " +
                "(thread_id, project_id, title, default_provider, runtime_mode, interaction_mode, active_provider_thread_id, created_at, updated_at, archived_at, deleted_at, payload_json) " +
                "VALUES (?1, 'proj-1', 'synthetic', ?2, 'full-access', 'default', NULL, ?3, ?3, NULL, ?4, '{}');",
                threadId, provider, now, deletedAt);
        }

        public static void InsertProviderThread(IntPtr db, string ptId, string threadId, string provider, string driver)
        {
            string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_provider_threads " +
                "(provider_thread_id, thread_id, owner_node_id, provider, provider_session_id, status, first_run_ordinal, last_run_ordinal, updated_at, payload_json, driver, provider_instance_id) " +
                "VALUES (?1, ?2, NULL, ?3, NULL, 'idle', 1, 1, ?4, '{}', ?5, ?3);",
                ptId, threadId, provider, now, driver);
        }

        public static void UpsertRun(IntPtr db, string runId, string threadId, int ordinal, string provider, string ptId, string status, string completedAt)
        {
            string req = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_runs " +
                "(run_id, thread_id, ordinal, provider, provider_thread_id, status, requested_at, completed_at, payload_json, provider_instance_id) " +
                "VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, '{}', ?4);",
                runId, threadId, ordinal, provider, ptId, status, req, completedAt);
        }

        public static void UpsertMessage(IntPtr db, string msgId, string threadId, string runId, string role, int streaming, string createdAt, string text)
        {
            string payloadJson = "{\"id\":\"" + JsonEscape(msgId) + "\",\"role\":\"" + JsonEscape(role) + "\",\"text\":\"" + JsonEscape(text) + "\"}";
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_messages " +
                "(message_id, thread_id, run_id, node_id, role, streaming, created_at, updated_at, payload_json) " +
                "VALUES (?1, ?2, ?3, ?1, ?4, ?5, ?6, ?6, ?7);",
                msgId, threadId, runId, role, streaming, createdAt, payloadJson);
        }

        public static void UpsertSubagent(IntPtr db, string subId, string parentThreadId, string runId, string provider, string driver, string childThreadId, string origin, string status, string completedAt, string resultText)
        {
            string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            string payloadJson = resultText == null
                ? "{\"id\":\"" + JsonEscape(subId) + "\"}"
                : "{\"id\":\"" + JsonEscape(subId) + "\",\"result\":\"" + JsonEscape(resultText) + "\"}";
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_subagents " +
                "(subagent_id, thread_id, run_id, parent_node_id, provider, provider_thread_id, child_thread_id, origin, status, started_at, completed_at, updated_at, payload_json, driver) " +
                "VALUES (?1, ?2, ?3, 'node-1', ?4, NULL, ?5, ?6, ?7, ?8, ?9, ?8, ?10, ?11);",
                subId, parentThreadId, runId, provider, childThreadId, origin, status, now, completedAt, payloadJson, driver);
        }

        static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }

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

    static string CreateTempRoot()
    {
        string path = Path.Combine(Path.GetTempPath(), "fb_agent_watcher_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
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

    static string EnsureDayDir(string codexHome, string yyyy, string mm, string dd)
    {
        string dir = Path.Combine(Path.Combine(Path.Combine(Path.Combine(codexHome, "sessions"), yyyy), mm), dd);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void AppendCodexLine(string path, string line)
    {
        using (FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            byte[] bytes = Utf8NoBom.GetBytes(line + "\n");
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();
        }
    }

    static void TestNullCallbackRejected()
    {
        bool threw = false;
        try
        {
            using (new AgentCompletionWatcher(null))
            {
            }
        }
        catch (ArgumentNullException)
        {
            threw = true;
        }
        Assert(threw, "Expected ArgumentNullException for null callback");
    }

    static void TestNoHistoricalReplayAndAllProvidersAndDelegatedThreads()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            // Seed pre-existing completed runs across providers + native subagent
            string oldTs = "2026-12-29T10:00:00.000Z";
            TestSqlite.InsertThread(db, "th-old-1", "codex", null);
            TestSqlite.InsertProviderThread(db, "pt-old-1", "th-old-1", "codex", "codex");
            TestSqlite.UpsertRun(db, "run-old-1", "th-old-1", 1, "codex", "pt-old-1", "completed", oldTs);
            TestSqlite.UpsertMessage(db, "msg-old-1", "th-old-1", "run-old-1", "assistant", 0, oldTs, "Old codex completion");

            TestSqlite.InsertThread(db, "th-old-sub", "codex", null);
            TestSqlite.UpsertSubagent(db, "sub-old-1", "th-old-1", "run-old-1", "codex", "codex", "th-old-sub", "provider_native", "idle", oldTs, "Old subagent");
            TestSqlite.UpsertMessage(db, "msg-old-sub", "th-old-sub", null, "assistant", 0, oldTs, "Old subagent output");

            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            Stopwatch ctorSw = Stopwatch.StartNew();
            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview, ObservedTicks = DateTime.UtcNow.Ticks });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                ctorSw.Stop();
                Assert(ctorSw.ElapsedMilliseconds < 2000, "Constructor should not block");

                Thread.Sleep(350);
                lock (evLock)
                {
                    Assert(events.Count == 0, "Must not replay pre-existing completions, got " + events.Count);
                }

                TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
                DateTime baseTs = DateTime.UtcNow;
                string t1 = baseTs.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-codex", "codex", null);
                TestSqlite.InsertProviderThread(db, "pt-codex", "th-codex", "codex", "codex");
                TestSqlite.UpsertRun(db, "run-codex", "th-codex", 1, "codex", "pt-codex", "completed", t1);
                TestSqlite.UpsertMessage(db, "msg-codex", "th-codex", "run-codex", "assistant", 0, t1, "Codex shipped the fix.");

                string t2 = baseTs.AddMilliseconds(5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-agy", "antigravity_2", null);
                TestSqlite.InsertProviderThread(db, "pt-agy", "th-agy", "antigravity_2", "antigravity");
                TestSqlite.UpsertRun(db, "run-agy", "th-agy", 1, "antigravity_2", "pt-agy", "completed", t2);
                TestSqlite.UpsertMessage(db, "msg-agy", "th-agy", "run-agy", "assistant", 0, t2, "Antigravity finished refactoring.");

                string t3 = baseTs.AddMilliseconds(10).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-claude", "claudeAgent", null);
                TestSqlite.InsertProviderThread(db, "pt-claude", "th-claude", "claudeAgent", "claudeAgent");
                TestSqlite.UpsertRun(db, "run-claude", "th-claude", 1, "claudeAgent", "pt-claude", "completed", t3);
                TestSqlite.UpsertMessage(db, "msg-claude", "th-claude", "run-claude", "assistant", 0, t3, "Claude verified the diff.");

                string t4 = baseTs.AddMilliseconds(15).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-gemini", "gemini", null);
                TestSqlite.InsertProviderThread(db, "pt-gemini", "th-gemini", "gemini", "gemini");
                TestSqlite.UpsertRun(db, "run-gemini", "th-gemini", 1, "gemini", "pt-gemini", "completed", t4);
                TestSqlite.UpsertMessage(db, "msg-gemini", "th-gemini", "run-gemini", "assistant", 0, t4, "Gemini updated the tests.");

                // Delegated app_owned child thread run
                string t5 = baseTs.AddMilliseconds(20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-delegated-child", "claude", null);
                TestSqlite.InsertProviderThread(db, "pt-delegated-child", "th-delegated-child", "claude", "claudeAgent");
                TestSqlite.UpsertSubagent(db, "sub-app-1", "th-agy", "run-agy", "claude", "claudeAgent", "th-delegated-child", "app_owned", "completed", t5, "Delegated summary");
                TestSqlite.UpsertRun(db, "run-delegated-1", "th-delegated-child", 1, "claude", "pt-delegated-child", "completed", t5);
                TestSqlite.UpsertMessage(db, "msg-delegated-1", "th-delegated-child", "run-delegated-1", "assistant", 0, t5, "Delegated worker completed analysis.");

                // Native subagent without child run
                string t6 = baseTs.AddMilliseconds(25).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-native-sub", "gemini-cli", null);
                TestSqlite.UpsertSubagent(db, "sub-native-1", "th-gemini", "run-gemini", "gemini-cli", "gemini", "th-native-sub", "provider_native", "idle", t6, "Fallback result");
                TestSqlite.UpsertMessage(db, "msg-native-sub", "th-native-sub", null, "assistant", 0, t6, "Native subagent final answer.");
                TestSqlite.Exec(db, "COMMIT;");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 6; } }, 4000),
                    "Expected 6 completions across providers and delegated threads");
                Thread.Sleep(250);
                lock (evLock)
                {
                    Assert(events.Count == 6, "Expected exactly 6 completions (app_owned must not double-fire), got " + events.Count);
                    Assert(events[0].Provider == "Codex" && events[0].Preview == "Codex shipped the fix.", "Codex mismatch");
                    Assert(events[1].Provider == "Antigravity" && events[1].Preview == "Antigravity finished refactoring.", "Antigravity mismatch");
                    Assert(events[2].Provider == "Claude" && events[2].Preview == "Claude verified the diff.", "Claude mismatch");
                    Assert(events[3].Provider == "Gemini" && events[3].Preview == "Gemini updated the tests.", "Gemini mismatch");
                    Assert(events[4].Provider == "Claude" && events[4].Preview == "Delegated worker completed analysis.", "Delegated child mismatch");
                    Assert(events[5].Provider == "Gemini" && events[5].Preview == "Native subagent final answer.", "Native subagent mismatch");
                }

                // Resume the same provider_native subagent for a second turn with a newer completed_at
                TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
                string t7 = baseTs.AddMilliseconds(50).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.UpsertMessage(db, "msg-native-sub-2", "th-native-sub", null, "assistant", 0, t7, "Native subagent second turn.");
                TestSqlite.UpsertSubagent(db, "sub-native-1", "th-gemini", "run-gemini", "gemini-cli", "gemini", "th-native-sub", "provider_native", "completed", t7, "Second turn");
                TestSqlite.Exec(db, "COMMIT;");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 7; } }, 4000),
                    "Expected 7th completion on resumed provider_native subagent");
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestFiltersFailuresStreamingUserPromptsAndSelectsFinalMessage()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-filter", "claude", null);
                TestSqlite.InsertThread(db, "th-deleted", "claude", ts);

                // Failed / interrupted / cancelled / running runs must NEVER fire
                TestSqlite.UpsertRun(db, "run-fail", "th-filter", 1, "claude", null, "failed", ts);
                TestSqlite.UpsertMessage(db, "m-fail", "th-filter", "run-fail", "assistant", 0, ts, "Failed output");

                TestSqlite.UpsertRun(db, "run-int", "th-filter", 2, "claude", null, "interrupted", ts);
                TestSqlite.UpsertMessage(db, "m-int", "th-filter", "run-int", "assistant", 0, ts, "Interrupted output");

                TestSqlite.UpsertRun(db, "run-cancel", "th-filter", 3, "claude", null, "cancelled", ts);
                TestSqlite.UpsertMessage(db, "m-cancel", "th-filter", "run-cancel", "assistant", 0, ts, "Cancelled output");

                TestSqlite.UpsertRun(db, "run-running", "th-filter", 4, "claude", null, "running", null);
                TestSqlite.UpsertMessage(db, "m-running", "th-filter", "run-running", "assistant", 1, ts, "Still streaming");

                // Deleted thread completed run must NEVER fire
                TestSqlite.UpsertRun(db, "run-deleted", "th-deleted", 1, "claude", null, "completed", ts);
                TestSqlite.UpsertMessage(db, "m-deleted", "th-deleted", "run-deleted", "assistant", 0, ts, "Deleted thread output");

                // Completed run with ONLY a user prompt (no assistant message) must NEVER fire
                TestSqlite.UpsertRun(db, "run-user-only", "th-filter", 5, "claude", null, "completed", ts);
                TestSqlite.UpsertMessage(db, "m-user-only", "th-filter", "run-user-only", "user", 0, ts, "Secret user prompt");

                // Completed run with streaming=1 assistant message must wait until streaming=0
                string tsStream = DateTime.UtcNow.AddMilliseconds(10).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.UpsertRun(db, "run-stream", "th-filter", 6, "claude", null, "completed", tsStream);
                TestSqlite.UpsertMessage(db, "m-stream", "th-filter", "run-stream", "assistant", 1, tsStream, "Partial draft");

                Thread.Sleep(450);
                lock (evLock)
                {
                    Assert(events.Count == 0, "Expected 0 callbacks before streaming finishes, got " + events.Count);
                }

                // Finish streaming and also add an earlier intermediate assistant message to prove final message wins
                TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
                TestSqlite.UpsertMessage(db, "m-early", "th-filter", "run-stream", "assistant", 0, DateTime.UtcNow.AddMilliseconds(5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), "Let me check that tool first.");
                TestSqlite.UpsertMessage(db, "m-stream", "th-filter", "run-stream", "assistant", 0, DateTime.UtcNow.AddMilliseconds(20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), "Final verified answer.");
                TestSqlite.Exec(db, "COMMIT;");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 4000),
                    "Expected 1 callback once streaming flipped to 0, got " + events.Count + (events.Count > 0 ? " first=" + events[0].Provider + ":" + events[0].Preview : ""));
                Thread.Sleep(250);
                lock (evLock)
                {
                    Assert(events.Count == 1, "Expected exactly 1 callback total, got " + events.Count);
                    Assert(events[0].Provider == "Claude", "Expected Claude provider");
                    Assert(events[0].Preview == "Final verified answer.", "Expected final assistant text, got: " + events[0].Preview);
                }
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestPreviewSanitizationAndTruncation()
    {
        string rawThinkAndSecret =
            "<thinking>internal chain of thought</thinking>\n" +
            "Deployed with token sk-proj-abc1234567890XYZ and https://admin:supersecret@example.com/hook and api_key=mysecretvalue99.\n" +
            "All checks passed.";
        string sanitized = AgentCompletionWatcher.FormatSafePreview(rawThinkAndSecret);
        Assert(!sanitized.Contains("internal chain of thought"), "Thinking block leaked: " + sanitized);
        Assert(!sanitized.Contains("sk-proj-abc1234567890XYZ"), "API key leaked: " + sanitized);
        Assert(!sanitized.Contains("supersecret"), "URL password leaked: " + sanitized);
        Assert(!sanitized.Contains("mysecretvalue99"), "Key-value secret leaked: " + sanitized);
        Assert(sanitized.Contains("[REDACTED]"), "Expected redaction marker: " + sanitized);
        Assert(sanitized.Contains("All checks passed."), "Expected real summary text: " + sanitized);
        Assert(sanitized.Length <= 140, "Expected preview <= 140 chars, got " + sanitized.Length);

        string bearerAndPem = "Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature123 -----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAK";
        string sanitized2 = AgentCompletionWatcher.FormatSafePreview(bearerAndPem);
        Assert(!sanitized2.Contains("signature123"), "JWT leaked: " + sanitized2);
        Assert(!sanitized2.Contains("MIIEowIBAAK"), "PEM key leaked: " + sanitized2);

        string longOutput = "Completed refactoring the scheduler pipeline to avoid duplicate database scans across multiple concurrent background agent completions and verified every single edge case.";
        string truncated = AgentCompletionWatcher.FormatSafePreview(longOutput);
        Assert(truncated.Length <= 140, "Truncated length exceeded 140: " + truncated.Length);
        Assert(truncated.EndsWith("..."), "Expected ellipsis on truncated preview: " + truncated);
    }

    static void TestWorksWithoutT3AndDelayedT3Creation()
    {
        string root = CreateTempRoot();
        string missingDbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = IntPtr.Zero;
        try
        {
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();
            SyntheticCodexWatcher fakeCodex = null;

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                missingDbPath,
                codexHome,
                delegate(Action<string, string> cb)
                {
                    fakeCodex = new SyntheticCodexWatcher(cb);
                    return fakeCodex;
                }))
            {
                // Standalone Codex must work immediately with no T3 installed
                fakeCodex.Emit("Codex", "Standalone Codex finished without T3.");
                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 2000),
                    "Standalone Codex should fire when T3 is absent");

                // Now create T3 statev2.sqlite after startup with 1 old run + 1 new run
                db = TestSqlite.OpenCreateWal(missingDbPath);
                TestSqlite.InsertThread(db, "th-delayed", "gemini", null);
                TestSqlite.UpsertRun(db, "run-very-old", "th-delayed", 1, "gemini", null, "completed", "2024-01-01T00:00:00.000Z");
                TestSqlite.UpsertMessage(db, "msg-very-old", "th-delayed", "run-very-old", "assistant", 0, "2024-01-01T00:00:00.000Z", "Ancient historical run");

                string nowTs = DateTime.UtcNow.AddSeconds(1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.UpsertRun(db, "run-delayed-new", "th-delayed", 2, "gemini", null, "completed", nowTs);
                TestSqlite.UpsertMessage(db, "msg-delayed-new", "th-delayed", "run-delayed-new", "assistant", 0, nowTs, "Delayed T3 Gemini completion.");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 2; } }, 4000),
                    "Expected delayed T3 DB new completion to fire");
                Thread.Sleep(250);
                lock (evLock)
                {
                    Assert(events.Count == 2, "Expected 2 total events (no ancient replay), got " + events.Count);
                    Assert(events[1].Provider == "Gemini" && events[1].Preview == "Delayed T3 Gemini completion.", "Delayed T3 event mismatch");
                }
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestDedupWithCodexWatcherInBothOrders()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();
            SyntheticCodexWatcher fakeCodex = null;

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview, ObservedTicks = DateTime.UtcNow.Ticks });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb)
                {
                    fakeCodex = new SyntheticCodexWatcher(cb);
                    return fakeCodex;
                }))
            {
                // Case 1: T3 Codex completes first, then CodexCompletionWatcher fires with matching preview
                string t1 = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-d1", "codex", null);
                TestSqlite.InsertProviderThread(db, "pt-d1", "th-d1", "codex", "codex");
                TestSqlite.UpsertRun(db, "run-d1", "th-d1", 1, "codex", "pt-d1", "completed", t1);
                TestSqlite.UpsertMessage(db, "msg-d1", "th-d1", "run-d1", "assistant", 0, t1, "Implemented auth middleware.");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 3000), "Expected Case 1 T3 completion");
                fakeCodex.Emit("Codex", "Implemented auth middleware.");
                Thread.Sleep(300);
                lock (evLock)
                {
                    Assert(events.Count == 1, "Case 1 must dedup CodexCompletionWatcher duplicate, got " + events.Count);
                }

                // Case 2: CodexCompletionWatcher fires FIRST while T3 Codex run is 'running', then T3 commits 'completed' 80ms later
                TestSqlite.InsertThread(db, "th-d2", "codex", null);
                TestSqlite.InsertProviderThread(db, "pt-d2", "th-d2", "codex", "codex");
                TestSqlite.UpsertRun(db, "run-d2", "th-d2", 1, "codex", "pt-d2", "running", null);
                Thread.Sleep(150);

                fakeCodex.Emit("Codex", "Fixed WAL polling race condition.");
                Thread.Sleep(80);
                string t2 = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.UpsertRun(db, "run-d2", "th-d2", 1, "codex", "pt-d2", "completed", t2);
                TestSqlite.UpsertMessage(db, "msg-d2", "th-d2", "run-d2", "assistant", 0, t2, "Fixed WAL polling race condition.");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 2; } }, 3000), "Expected Case 2 single merged completion");
                Thread.Sleep(850);
                lock (evLock)
                {
                    Assert(events.Count == 2, "Case 2 must emit ONLY ONCE when CodexWatcher precedes T3 commit, got " + events.Count);
                    Assert(events[1].Preview == "Fixed WAL polling race condition.", "Case 2 preview mismatch");
                }

                // Case 3: Concurrent standalone Codex finishes WHILE a DIFFERENT T3 Codex run stays 'running'
                TestSqlite.InsertThread(db, "th-d3", "codex", null);
                TestSqlite.InsertProviderThread(db, "pt-d3", "th-d3", "codex", "codex");
                TestSqlite.UpsertRun(db, "run-d3", "th-d3", 1, "codex", "pt-d3", "running", null);
                Thread.Sleep(150);

                fakeCodex.Emit("Codex", "Standalone CLI turn while T3 is still busy.");
                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 3; } }, 2500),
                    "Case 3 standalone Codex must NOT be dropped when T3 stays running");

                string t3 = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.UpsertRun(db, "run-d3", "th-d3", 1, "codex", "pt-d3", "completed", t3);
                TestSqlite.UpsertMessage(db, "msg-d3", "th-d3", "run-d3", "assistant", 0, t3, "Separate T3 Codex turn finished.");
                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 4; } }, 3000),
                    "Case 3 T3 Codex turn must also emit cleanly");
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestRealCodexCompletionWatcherIntegration()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        string dayDir = EnsureDayDir(codexHome, "2026", "12", "30");
        string rollout = Path.Combine(dayDir, "rollout-integration.jsonl");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            AppendCodexLine(rollout, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"Old rollout\"}}");

            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            // Uses default null factory -> discovers real CodexCompletionWatcher from assembly
            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                dbPath,
                codexHome))
            {
                Thread.Sleep(250);
                lock (evLock)
                {
                    Assert(events.Count == 0, "Expected 0 events at startup in real Codex integration");
                }

                // Simulate T3 Codex run producing both a rollout line and a T3 DB completion
                TestSqlite.InsertThread(db, "th-real-1", "codex", null);
                TestSqlite.InsertProviderThread(db, "pt-real-1", "th-real-1", "codex", "codex");
                TestSqlite.UpsertRun(db, "run-real-1", "th-real-1", 1, "codex", "pt-real-1", "running", null);
                Thread.Sleep(100);

                string t1 = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.UpsertRun(db, "run-real-1", "th-real-1", 1, "codex", "pt-real-1", "completed", t1);
                TestSqlite.UpsertMessage(db, "msg-real-1", "th-real-1", "run-real-1", "assistant", 0, t1, "T3 Codex integrated output.");
                AppendCodexLine(rollout, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"T3 Codex integrated output.\"}}");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 4000),
                    "Expected T3 Codex + real CodexCompletionWatcher integration event");
                Thread.Sleep(900);
                lock (evLock)
                {
                    Assert(events.Count == 1, "Real CodexCompletionWatcher + T3 Codex must NOT double-alert, got " + events.Count);
                    Assert(events[0].Provider == "Codex", "Expected Codex provider");
                }

                // Now simulate a purely standalone Codex rollout line (no T3 run)
                AppendCodexLine(rollout, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"last_agent_message\":\"Standalone rollout output.\"}}");
                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 2; } }, 4000),
                    "Expected standalone Codex rollout event via real CodexCompletionWatcher");
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestBurstExceedingBatchLimitAndDisposeFromCallback()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            const int totalRuns = 150;
            int count = 0;
            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    Interlocked.Increment(ref count);
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                TestSqlite.InsertThread(db, "th-burst", "antigravity", null);
                TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
                DateTime baseTime = DateTime.UtcNow;
                for (int i = 0; i < totalRuns; i++)
                {
                    string ts = baseTime.AddMilliseconds(i).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                    string runId = "run-burst-" + i;
                    string msgId = "msg-burst-" + i;
                    TestSqlite.UpsertRun(db, runId, "th-burst", i + 1, "antigravity", null, "completed", ts);
                    TestSqlite.UpsertMessage(db, msgId, "th-burst", runId, "assistant", 0, ts, "Burst completion #" + i);
                }
                TestSqlite.Exec(db, "COMMIT;");

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == totalRuns; }, 8000),
                    "Expected all " + totalRuns + " burst completions across batch boundaries, got " + Volatile.Read(ref count));
            }

            // Dispose inside callback must be safe and idempotent
            AgentCompletionWatcher selfDisposeWatcher = null;
            int disposeTestCount = 0;
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            selfDisposeWatcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    Interlocked.Increment(ref disposeTestCount);
                    selfDisposeWatcher.Dispose();
                    selfDisposeWatcher.Dispose();
                    done.Set();
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); });

            string tLate1 = DateTime.UtcNow.AddSeconds(5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            string tLate2 = DateTime.UtcNow.AddSeconds(6).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            TestSqlite.UpsertRun(db, "run-disp-1", "th-burst", 2001, "claude", null, "completed", tLate1);
            TestSqlite.UpsertMessage(db, "msg-disp-1", "th-burst", "run-disp-1", "assistant", 0, tLate1, "First after reopen");
            TestSqlite.UpsertRun(db, "run-disp-2", "th-burst", 2002, "claude", null, "completed", tLate2);
            TestSqlite.UpsertMessage(db, "msg-disp-2", "th-burst", "run-disp-2", "assistant", 0, tLate2, "Second should not fire");

            Assert(done.Wait(4000), "Dispose inside callback must complete without deadlock");
            Thread.Sleep(250);
            Assert(Volatile.Read(ref disposeTestCount) == 1, "Callbacks must stop after Dispose inside callback, got " + disposeTestCount);
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static int Main()
    {
        TestNullCallbackRejected();
        Console.WriteLine("PASS: TestNullCallbackRejected");

        TestNoHistoricalReplayAndAllProvidersAndDelegatedThreads();
        Console.WriteLine("PASS: TestNoHistoricalReplayAndAllProvidersAndDelegatedThreads");

        TestFiltersFailuresStreamingUserPromptsAndSelectsFinalMessage();
        Console.WriteLine("PASS: TestFiltersFailuresStreamingUserPromptsAndSelectsFinalMessage");

        TestPreviewSanitizationAndTruncation();
        Console.WriteLine("PASS: TestPreviewSanitizationAndTruncation");

        TestWorksWithoutT3AndDelayedT3Creation();
        Console.WriteLine("PASS: TestWorksWithoutT3AndDelayedT3Creation");

        TestDedupWithCodexWatcherInBothOrders();
        Console.WriteLine("PASS: TestDedupWithCodexWatcherInBothOrders");

        TestRealCodexCompletionWatcherIntegration();
        Console.WriteLine("PASS: TestRealCodexCompletionWatcherIntegration");

        TestBurstExceedingBatchLimitAndDisposeFromCallback();
        Console.WriteLine("PASS: TestBurstExceedingBatchLimitAndDisposeFromCallback");

        TestSplitTransactionCompletionRecovery();
        Console.WriteLine("PASS: TestSplitTransactionCompletionRecovery");

        TestDelayedAssistantMessageBeyond350Ms();
        Console.WriteLine("PASS: TestDelayedAssistantMessageBeyond350Ms");

        TestStuckStreamingDoesNotStarveNewerRuns();
        Console.WriteLine("PASS: TestStuckStreamingDoesNotStarveNewerRuns");

        TestIdenticalTimestampBurstExceedingBatchLimit();
        Console.WriteLine("PASS: TestIdenticalTimestampBurstExceedingBatchLimit");

        TestBaselineTieDoesNotReplayHistory();
        Console.WriteLine("PASS: TestBaselineTieDoesNotReplayHistory");

        TestProviderNativeSubagentWithoutChildThread();
        Console.WriteLine("PASS: TestProviderNativeSubagentWithoutChildThread");

        TestTransientExclusiveLockDoesNotPoisonDataVersion();
        Console.WriteLine("PASS: TestTransientExclusiveLockDoesNotPoisonDataVersion");

        Console.WriteLine("ALL AGENT COMPLETION WATCHER TESTS PASSED");
        return 0;
    }

    static void TestSplitTransactionCompletionRecovery()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-split-tx", "antigravity", null);
                TestSqlite.UpsertRun(db, "run-split-tx", "th-split-tx", 1, "antigravity", null, "completed", ts);
                Thread.Sleep(120);
                TestSqlite.UpsertMessage(db, "msg-split-tx", "th-split-tx", "run-split-tx", "assistant", 0, ts, "Recovered after split transaction.");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 3000),
                    "Expected completion after assistant message arrived 120ms after completed run");
                lock (evLock)
                {
                    Assert(events[0].Provider == "Antigravity" && events[0].Preview == "Recovered after split transaction.",
                        "Split transaction payload mismatch");
                }
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestDelayedAssistantMessageBeyond350Ms()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                Thread.Sleep(200);
                string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-slow-msg", "codex", null);
                TestSqlite.UpsertRun(db, "run-slow-msg", "th-slow-msg", 1, "codex", null, "completed", ts);
                Thread.Sleep(1100);
                TestSqlite.UpsertMessage(db, "msg-slow-msg", "th-slow-msg", "run-slow-msg", "assistant", 0, ts, "Assistant message committed 1100ms later.");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 3000),
                    "Expected completion when assistant message commits 1100ms after run completed");
                lock (evLock)
                {
                    Assert(events[0].Provider == "Codex" && events[0].Preview == "Assistant message committed 1100ms later.",
                        "Delayed assistant payload mismatch");
                }
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestStuckStreamingDoesNotStarveNewerRuns()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                Thread.Sleep(200);
                TestSqlite.InsertThread(db, "th-starve", "antigravity", null);
                DateTime baseTime = DateTime.UtcNow;

                TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
                string stuckTs = baseTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.UpsertRun(db, "run-stuck-stream", "th-starve", 1, "antigravity", null, "completed", stuckTs);
                TestSqlite.UpsertMessage(db, "msg-stuck-stream", "th-starve", "run-stuck-stream", "assistant", 1, stuckTs, "Still streaming forever");

                const int newerCount = 80;
                for (int i = 0; i < newerCount; i++)
                {
                    string ts = baseTime.AddMilliseconds(i + 10).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                    string runId = "run-after-stuck-" + i;
                    TestSqlite.UpsertRun(db, runId, "th-starve", i + 2, "antigravity", null, "completed", ts);
                    TestSqlite.UpsertMessage(db, "msg-after-stuck-" + i, "th-starve", runId, "assistant", 0, ts, "Ready completion #" + i);
                }
                TestSqlite.Exec(db, "COMMIT;");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count >= newerCount; } }, 5000),
                    "Expected all " + newerCount + " newer completions without starvation behind a streaming run, got " + events.Count);
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestIdenticalTimestampBurstExceedingBatchLimit()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            const int totalRuns = 90;
            int count = 0;
            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    Interlocked.Increment(ref count);
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                Thread.Sleep(200);
                string sameTs = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-same-ts", "claude", null);
                TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
                for (int i = 0; i < totalRuns; i++)
                {
                    string runId = "run-same-" + i;
                    TestSqlite.UpsertRun(db, runId, "th-same-ts", i + 1, "claude", null, "completed", sameTs);
                    TestSqlite.UpsertMessage(db, "msg-same-" + i, "th-same-ts", runId, "assistant", 0, sameTs, "Same timestamp completion #" + i);
                }
                TestSqlite.Exec(db, "COMMIT;");

                Assert(WaitUntil(delegate { return Volatile.Read(ref count) == totalRuns; }, 5000),
                    "Expected all " + totalRuns + " completions with identical timestamps, got " + Volatile.Read(ref count));
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestBaselineTieDoesNotReplayHistory()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            string tiedTs = "2026-12-29T12:00:00.000Z";
            TestSqlite.InsertThread(db, "th-tie-base", "gemini", null);
            TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
            for (int i = 0; i < 140; i++)
            {
                string runId = "run-tie-hist-" + i;
                TestSqlite.UpsertRun(db, runId, "th-tie-base", i + 1, "gemini", null, "completed", tiedTs);
                TestSqlite.UpsertMessage(db, "msg-tie-hist-" + i, "th-tie-base", runId, "assistant", 0, tiedTs, "Historical tied run #" + i);
            }
            TestSqlite.Exec(db, "COMMIT;");

            int count = 0;
            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    Interlocked.Increment(ref count);
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                Thread.Sleep(700);
                Assert(Volatile.Read(ref count) == 0,
                    "Expected 0 historical replays when >128 baseline runs share one timestamp, got " + Volatile.Read(ref count));
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestProviderNativeSubagentWithoutChildThread()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                Thread.Sleep(200);
                string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.InsertThread(db, "th-sub-parent", "codex", null);
                TestSqlite.UpsertSubagent(db, "sub-no-child-1", "th-sub-parent", null, "codex", "codex", null, "provider_native", "completed", ts, "Native subagent without child thread.");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 3000),
                    "Expected provider_native subagent without child_thread_id to emit");
                lock (evLock)
                {
                    Assert(events[0].Provider == "Codex" && events[0].Preview == "Native subagent without child thread.",
                        "Subagent without child_thread_id mismatch");
                }
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestTransientExclusiveLockDoesNotPoisonDataVersion()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "userdata\\statev2.sqlite");
        string codexHome = Path.Combine(root, "codex");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath);
        try
        {
            TestSqlite.Exec(db, "PRAGMA journal_mode=DELETE;");
            List<SyntheticEvent> events = new List<SyntheticEvent>();
            object evLock = new object();

            using (AgentCompletionWatcher watcher = new AgentCompletionWatcher(
                delegate(string provider, string preview)
                {
                    lock (evLock)
                    {
                        events.Add(new SyntheticEvent { Provider = provider, Preview = preview });
                    }
                },
                dbPath,
                codexHome,
                delegate(Action<string, string> cb) { return new SyntheticCodexWatcher(cb); }))
            {
                Thread.Sleep(250);
                string ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                TestSqlite.Exec(db, "BEGIN EXCLUSIVE;");
                TestSqlite.InsertThread(db, "th-busy", "gemini", null);
                TestSqlite.UpsertRun(db, "run-busy", "th-busy", 1, "gemini", null, "completed", ts);
                TestSqlite.UpsertMessage(db, "msg-busy", "th-busy", "run-busy", "assistant", 0, ts, "Recovered after exclusive lock.");
                Thread.Sleep(750);
                TestSqlite.Exec(db, "COMMIT;");

                Assert(WaitUntil(delegate { lock (evLock) { return events.Count == 1; } }, 4000),
                    "Expected completion to fire after transient exclusive lock released");
                lock (evLock)
                {
                    Assert(events[0].Provider == "Gemini" && events[0].Preview == "Recovered after exclusive lock.",
                        "Busy lock recovery mismatch");
                }
            }
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }
}
