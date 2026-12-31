using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

class TaskUsageTest
{
    static readonly IntPtr SqliteTransient = new IntPtr(-1);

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

        public static IntPtr OpenCreateWal(string path, bool createT3Schema)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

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
            if (createT3Schema)
            {
                CreateT3Schema(db);
            }
            return db;
        }

        public static void Close(IntPtr db)
        {
            if (db != IntPtr.Zero)
            {
                sqlite3_close_v2(db);
            }
        }

        public static void CreateT3Schema(IntPtr db)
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
                "  payload_json TEXT NOT NULL," +
                "  provider_instance_id TEXT," +
                "  fork_run_ids_json TEXT" +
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
                "  provider_instance_id TEXT," +
                "  model_anchor INTEGER NOT NULL" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_run_attempts (" +
                "  attempt_id TEXT PRIMARY KEY," +
                "  thread_id TEXT NOT NULL," +
                "  run_id TEXT NOT NULL," +
                "  attempt_ordinal INTEGER NOT NULL," +
                "  root_node_id TEXT NOT NULL," +
                "  provider TEXT NOT NULL," +
                "  provider_thread_id TEXT NOT NULL," +
                "  provider_turn_id TEXT," +
                "  status TEXT NOT NULL," +
                "  payload_json TEXT NOT NULL," +
                "  provider_instance_id TEXT" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_provider_turns (" +
                "  provider_turn_id TEXT PRIMARY KEY," +
                "  thread_id TEXT NOT NULL," +
                "  provider_thread_id TEXT NOT NULL," +
                "  node_id TEXT NOT NULL," +
                "  run_attempt_id TEXT," +
                "  ordinal INTEGER NOT NULL," +
                "  status TEXT NOT NULL," +
                "  started_at TEXT," +
                "  completed_at TEXT," +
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
                "  driver TEXT," +
                "  provider_instance_id TEXT," +
                "  completion_delivery_state TEXT" +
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
                "  payload_json TEXT NOT NULL," +
                "  search_text TEXT," +
                "  cjk_bigrams TEXT" +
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
                        sqlite3_bind_int64(stmt, i + 1, Convert.ToInt64(val, CultureInfo.InvariantCulture));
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
                if (stmt != IntPtr.Zero)
                {
                    sqlite3_finalize(stmt);
                }
                sqlHandle.Free();
            }
        }

        public static void InsertThread(IntPtr db, string threadId, string title, string defaultProvider, string instanceId, string modelSelectionModel, string deletedAt)
        {
            string now = "2026-12-30T00:00:00.000Z";
            string payloadJson = string.IsNullOrEmpty(modelSelectionModel)
                ? "{}"
                : "{\"modelSelection\":{\"provider\":\"" + JsonEscape(defaultProvider) + "\",\"model\":\"" + JsonEscape(modelSelectionModel) + "\"}}";
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_threads " +
                "(thread_id, project_id, title, default_provider, runtime_mode, interaction_mode, active_provider_thread_id, created_at, updated_at, archived_at, deleted_at, payload_json, provider_instance_id, fork_run_ids_json) " +
                "VALUES (?1, 'proj-1', ?2, ?3, 'full-access', 'default', NULL, ?4, ?4, NULL, ?5, ?6, ?7, NULL);",
                threadId, title, defaultProvider, now, deletedAt, payloadJson, instanceId);
        }

        public static void InsertProviderThread(IntPtr db, string ptId, string threadId, string provider, string driver, string instanceId)
        {
            string now = "2026-12-30T00:00:00.000Z";
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_provider_threads " +
                "(provider_thread_id, thread_id, owner_node_id, provider, provider_session_id, status, first_run_ordinal, last_run_ordinal, updated_at, payload_json, driver, provider_instance_id) " +
                "VALUES (?1, ?2, NULL, ?3, NULL, 'idle', 1, 1, ?4, '{}', ?5, ?6);",
                ptId, threadId, provider, now, driver, instanceId);
        }

        public static void InsertRun(IntPtr db, string runId, string threadId, int ordinal, string provider, string ptId, string status, string requestedAt, string completedAt, string instanceId, string payloadJson)
        {
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_runs " +
                "(run_id, thread_id, ordinal, provider, provider_thread_id, status, requested_at, completed_at, payload_json, provider_instance_id, model_anchor) " +
                "VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, 0);",
                runId, threadId, ordinal, provider, ptId, status, requestedAt, completedAt, payloadJson ?? "{}", instanceId);
        }

        public static void InsertRunAttempt(IntPtr db, string attemptId, string threadId, string runId, int attemptOrdinal, string provider, string ptId, string turnId, string status, string instanceId)
        {
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_run_attempts " +
                "(attempt_id, thread_id, run_id, attempt_ordinal, root_node_id, provider, provider_thread_id, provider_turn_id, status, payload_json, provider_instance_id) " +
                "VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, '{}', ?10);",
                attemptId, threadId, runId, attemptOrdinal, "node-" + attemptId, provider, ptId, turnId, status, instanceId);
        }

        public static void InsertProviderTurn(IntPtr db, string turnId, string threadId, string ptId, string runAttemptId, int ordinal, string status, string startedAt, string completedAt, string payloadJson)
        {
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_provider_turns " +
                "(provider_turn_id, thread_id, provider_thread_id, node_id, run_attempt_id, ordinal, status, started_at, completed_at, payload_json) " +
                "VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10);",
                turnId, threadId, ptId, "node-" + turnId, runAttemptId, ordinal, status, startedAt, completedAt, payloadJson ?? "{}");
        }

        public static void InsertMessage(IntPtr db, string msgId, string threadId, string runId, string role, string text)
        {
            string now = "2026-12-30T00:00:00.000Z";
            string payloadJson = "{\"id\":\"" + JsonEscape(msgId) + "\",\"role\":\"" + JsonEscape(role) + "\",\"text\":\"" + JsonEscape(text) + "\"}";
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_messages " +
                "(message_id, thread_id, run_id, node_id, role, streaming, created_at, updated_at, payload_json, search_text, cjk_bigrams) " +
                "VALUES (?1, ?2, ?3, ?1, ?4, 0, ?5, ?5, ?6, NULL, NULL);",
                msgId, threadId, runId, role, now, payloadJson);
        }

        public static void CreateMinimalRequiredSchema(IntPtr db)
        {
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
                "  provider_instance_id TEXT," +
                "  model_anchor INTEGER NOT NULL" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_run_attempts (" +
                "  attempt_id TEXT PRIMARY KEY," +
                "  thread_id TEXT NOT NULL," +
                "  run_id TEXT NOT NULL," +
                "  attempt_ordinal INTEGER NOT NULL," +
                "  root_node_id TEXT NOT NULL," +
                "  provider TEXT NOT NULL," +
                "  provider_thread_id TEXT NOT NULL," +
                "  provider_turn_id TEXT," +
                "  status TEXT NOT NULL," +
                "  payload_json TEXT NOT NULL," +
                "  provider_instance_id TEXT" +
                ");");

            Exec(db,
                "CREATE TABLE IF NOT EXISTS orchestration_v2_projection_provider_turns (" +
                "  provider_turn_id TEXT PRIMARY KEY," +
                "  thread_id TEXT NOT NULL," +
                "  provider_thread_id TEXT NOT NULL," +
                "  node_id TEXT NOT NULL," +
                "  run_attempt_id TEXT," +
                "  ordinal INTEGER NOT NULL," +
                "  status TEXT NOT NULL," +
                "  started_at TEXT," +
                "  completed_at TEXT," +
                "  payload_json TEXT NOT NULL" +
                ");");
        }

        public static void InsertSubagent(IntPtr db, string subId, string parentThreadId, string parentRunId, string provider, string driver, string instanceId, string childThreadId, string origin, string status, string completedAt)
        {
            string now = completedAt ?? "2026-12-30T00:00:00.000Z";
            Exec(db,
                "INSERT OR REPLACE INTO orchestration_v2_projection_subagents " +
                "(subagent_id, thread_id, run_id, parent_node_id, provider, provider_thread_id, child_thread_id, origin, status, started_at, completed_at, updated_at, payload_json, driver, provider_instance_id, completion_delivery_state) " +
                "VALUES (?1, ?2, ?3, 'node-parent', ?4, NULL, ?5, ?6, ?7, ?8, ?9, ?8, '{}', ?10, ?11, NULL);",
                subId, parentThreadId, parentRunId, provider, childThreadId, origin, status, now, completedAt, driver, instanceId);
        }

        public static string BuildTurnPayload(
            string turnUsageJson,
            string contextUsageJson,
            string model)
        {
            List<string> parts = new List<string>();
            if (!string.IsNullOrEmpty(model))
            {
                parts.Add("\"model\":\"" + JsonEscape(model) + "\"");
            }
            if (!string.IsNullOrEmpty(contextUsageJson))
            {
                parts.Add("\"tokenUsage\":" + contextUsageJson);
            }
            if (!string.IsNullOrEmpty(turnUsageJson))
            {
                parts.Add("\"turnTokenUsage\":" + turnUsageJson);
            }
            return "{" + string.Join(",", parts.ToArray()) + "}";
        }

        public static string BuildTurnTokenUsageJson(
            string usageStatus,
            long inputTokens,
            long? cachedInputTokens,
            long? cacheCreationTokens,
            long outputTokens,
            long? reasoningTokens,
            string model)
        {
            List<string> parts = new List<string>();
            parts.Add("\"usageScope\":\"main_agent\"");
            parts.Add("\"usageStatus\":\"" + JsonEscape(usageStatus) + "\"");
            parts.Add("\"inputTokens\":" + inputTokens.ToString(CultureInfo.InvariantCulture));
            if (cachedInputTokens.HasValue)
            {
                parts.Add("\"cachedInputTokens\":" + cachedInputTokens.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (cacheCreationTokens.HasValue)
            {
                parts.Add("\"cacheCreationTokens\":" + cacheCreationTokens.Value.ToString(CultureInfo.InvariantCulture));
            }
            parts.Add("\"outputTokens\":" + outputTokens.ToString(CultureInfo.InvariantCulture));
            if (reasoningTokens.HasValue)
            {
                parts.Add("\"reasoningTokens\":" + reasoningTokens.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrEmpty(model))
            {
                parts.Add("\"models\":[\"" + JsonEscape(model) + "\"]");
            }
            return "{" + string.Join(",", parts.ToArray()) + "}";
        }

        public static string BuildContextTokenUsageJson(long usedTokens, long inputTokens, long cachedInputTokens, long outputTokens, long reasoningOutputTokens)
        {
            return "{" +
                "\"usedTokens\":" + usedTokens.ToString(CultureInfo.InvariantCulture) + "," +
                "\"totalTokens\":" + usedTokens.ToString(CultureInfo.InvariantCulture) + "," +
                "\"inputTokens\":" + inputTokens.ToString(CultureInfo.InvariantCulture) + "," +
                "\"cachedInputTokens\":" + cachedInputTokens.ToString(CultureInfo.InvariantCulture) + "," +
                "\"outputTokens\":" + outputTokens.ToString(CultureInfo.InvariantCulture) + "," +
                "\"reasoningOutputTokens\":" + reasoningOutputTokens.ToString(CultureInfo.InvariantCulture) +
                "}";
        }

        static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }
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

    static void AssertEqualLong(long expected, long actual, string context)
    {
        if (expected != actual)
        {
            throw new Exception(context + ": expected " + expected + ", got " + actual);
        }
    }

    static void AssertEqualStr(string expected, string actual, string context)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new Exception(context + ": expected '" + expected + "', got '" + actual + "'");
        }
    }

    static string CreateTempRoot()
    {
        string path = Path.Combine(Path.GetTempPath(), "fb_task_usage_test_" + Guid.NewGuid().ToString("N"));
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

    static Dictionary<string, TaskUsageRow> IndexById(TaskUsageRow[] rows)
    {
        Dictionary<string, TaskUsageRow> map = new Dictionary<string, TaskUsageRow>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Length; i++)
        {
            TaskUsageRow row = rows[i];
            Assert(row != null, "Returned TaskUsageRow entry must not be null");
            Assert(!string.IsNullOrEmpty(row.Id), "TaskUsageRow.Id must not be empty");
            Assert(!map.ContainsKey(row.Id), "Duplicate TaskUsageRow.Id returned: " + row.Id);
            map[row.Id] = row;
        }
        return map;
    }

    static void AssertDerivedTokenInvariants(TaskUsageRow row, string context)
    {
        AssertEqualLong(row.Input - row.Cached + row.Output, row.Fresh, context + " Fresh invariant");
        AssertEqualLong(row.Input + row.Output, row.Total, context + " Total invariant");
    }

    static void TestOrderingAndLast200Limit()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "statev2.sqlite");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath, true);
        try
        {
            TestSqlite.InsertThread(db, "th-order", "Ordering Thread", "codex", "codex-main", "gpt-5.4", null);
            TestSqlite.InsertProviderThread(db, "pt-order", "th-order", "codex", "codex", "codex-main");

            DateTime baseUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

            // Seed 215 finished runs (run-000 .. run-214), including identical completed_at timestamps on run-213 and run-214
            TestSqlite.Exec(db, "BEGIN IMMEDIATE;");
            for (int i = 0; i < 215; i++)
            {
                DateTime ts = baseUtc.AddMinutes(i == 214 ? 213 : i);
                string iso = ts.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                string reqIso = ts.AddSeconds(-10).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                string runId = "run-" + i.ToString("D3", CultureInfo.InvariantCulture);
                string attId = "att-" + i.ToString("D3", CultureInfo.InvariantCulture);
                string turnId = "turn-" + i.ToString("D3", CultureInfo.InvariantCulture);
                string usageJson = TestSqlite.BuildTurnTokenUsageJson("complete", 100 + i, 20, null, 30 + i, 5, "gpt-5.4");
                string turnPayload = TestSqlite.BuildTurnPayload(usageJson, null, "gpt-5.4");

                TestSqlite.InsertRun(db, runId, "th-order", i + 1, "codex", "pt-order", "completed", reqIso, iso, "codex-main", "{}");
                TestSqlite.InsertRunAttempt(db, attId, "th-order", runId, 1, "codex", "pt-order", turnId, "completed", "codex-main");
                TestSqlite.InsertProviderTurn(db, turnId, "th-order", "pt-order", attId, 1, "completed", reqIso, iso, turnPayload);
            }

            // Unfinished runs must NEVER be included even with newer requested_at
            string futureReq = baseUtc.AddDays(5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            TestSqlite.InsertRun(db, "run-running", "th-order", 300, "codex", "pt-order", "running", futureReq, null, "codex-main", "{}");
            TestSqlite.InsertRun(db, "run-queued", "th-order", 301, "codex", "pt-order", "queued", futureReq, null, "codex-main", "{}");
            TestSqlite.InsertRun(db, "run-waiting", "th-order", 302, "codex", "pt-order", "waiting", futureReq, null, "codex-main", "{}");
            TestSqlite.InsertRun(db, "run-held-cancel", "th-order", 303, "codex", "pt-order", "cancelled", futureReq, null, "codex-main", "{}");
            TestSqlite.Exec(db, "COMMIT;");

            TaskUsageRow[] rows = TaskUsage.ReadFrom(dbPath, CancellationToken.None);
            Assert(rows != null, "ReadFrom must return non-null array");
            AssertEqualLong(200, rows.Length, "Last 200 finished runs limit");

            Dictionary<string, TaskUsageRow> byId = IndexById(rows);
            Assert(!byId.ContainsKey("run-running"), "Running run must not be included");
            Assert(!byId.ContainsKey("run-queued"), "Queued run must not be included");
            Assert(!byId.ContainsKey("run-waiting"), "Waiting run must not be included");
            Assert(!byId.ContainsKey("run-held-cancel"), "Uncompleted cancelled run without completed_at must not be included");

            for (int i = 0; i < 15; i++)
            {
                string oldId = "run-" + i.ToString("D3", CultureInfo.InvariantCulture);
                Assert(!byId.ContainsKey(oldId), "Old run outside last 200 should be excluded: " + oldId);
            }
            for (int i = 15; i < 215; i++)
            {
                string expectedId = "run-" + i.ToString("D3", CultureInfo.InvariantCulture);
                Assert(byId.ContainsKey(expectedId), "Recent run within last 200 missing: " + expectedId);
            }

            // Descending CompletedUtc ordering (newest first, with tied latest rowid winning)
            AssertEqualStr("run-214", rows[0].Id, "Newest run must be first");
            AssertEqualStr("run-213", rows[1].Id, "Tied second-newest run must be second");
            AssertEqualStr("run-015", rows[199].Id, "200th-newest run must be last");
            Assert(rows[0].CompletedUtc.Kind == DateTimeKind.Utc, "CompletedUtc must be UTC");
            Assert(rows[0].CompletedUtc == baseUtc.AddMinutes(213), "Newest CompletedUtc timestamp mismatch");
            for (int i = 0; i < rows.Length - 1; i++)
            {
                Assert(rows[i].CompletedUtc >= rows[i + 1].CompletedUtc,
                    "Rows must be ordered newest-first at index " + i);
                AssertDerivedTokenInvariants(rows[i], rows[i].Id);
            }
            AssertDerivedTokenInvariants(rows[rows.Length - 1], rows[rows.Length - 1].Id);
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestTurnTokenUsageNoContextConfusionAndMath()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "statev2.sqlite");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath, true);
        try
        {
            TestSqlite.InsertThread(db, "th-ctx", "Context Isolation", "codex", "codex-work", "gpt-5.4", null);
            TestSqlite.InsertProviderThread(db, "pt-ctx", "th-ctx", "codex", "codex", "codex-work");

            string t1 = "2026-12-30T10:00:00.000Z";
            string t2 = "2026-12-30T10:01:00.000Z";

            // Orphan provider_turn on same thread without any run_attempt link must NOT bleed into runs
            string orphanUsage = TestSqlite.BuildTurnTokenUsageJson("complete", 70000, 50000, null, 9000, 1000, "gpt-5.4");
            TestSqlite.InsertProviderTurn(db, "turn-orphan", "th-ctx", "pt-ctx", null, 99, "completed", t1, t1, TestSqlite.BuildTurnPayload(orphanUsage, null, "gpt-5.4"));

            // Run 1: Both huge context tokenUsage AND true turnTokenUsage; input includes cached, output includes reasoning
            string trueTurnUsage = TestSqlite.BuildTurnTokenUsageJson("complete", 1500, 600, 200, 450, 150, "gpt-5.4");
            string hugeContextUsage = TestSqlite.BuildContextTokenUsageJson(180000, 999999, 888888, 77777, 44444);
            TestSqlite.InsertRun(db, "run-true", "th-ctx", 1, "codex", "pt-ctx", "completed", t1, t1, "codex-work", "{}");
            TestSqlite.InsertRunAttempt(db, "att-true", "th-ctx", "run-true", 1, "codex", "pt-ctx", "turn-true", "completed", "codex-work");
            TestSqlite.InsertProviderTurn(db, "turn-true", "th-ctx", "pt-ctx", "att-true", 1, "completed", t1, t1, TestSqlite.BuildTurnPayload(trueTurnUsage, hugeContextUsage, "gpt-5.4"));

            // Run 2: ONLY context tokenUsage, NO turnTokenUsage -> must NOT treat tokenUsage as turn usage
            string contextOnly = TestSqlite.BuildContextTokenUsageJson(95000, 90000, 80000, 5000, 1200);
            TestSqlite.InsertRun(db, "run-ctx-only", "th-ctx", 2, "codex", "pt-ctx", "completed", t2, t2, "codex-work", "{}");
            TestSqlite.InsertRunAttempt(db, "att-ctx-only", "th-ctx", "run-ctx-only", 1, "codex", "pt-ctx", "turn-ctx-only", "completed", "codex-work");
            TestSqlite.InsertProviderTurn(db, "turn-ctx-only", "th-ctx", "pt-ctx", "att-ctx-only", 2, "completed", t2, t2, TestSqlite.BuildTurnPayload(null, contextOnly, "gpt-5.4"));

            TaskUsageRow[] rows = TaskUsage.ReadFrom(dbPath, CancellationToken.None);
            Dictionary<string, TaskUsageRow> byId = IndexById(rows);
            AssertEqualLong(2, rows.Length, "Expected 2 finished runs");

            TaskUsageRow rTrue = byId["run-true"];
            AssertEqualStr("Context Isolation", rTrue.Title, "Title");
            Assert(rTrue.Provider != null && rTrue.Provider.IndexOf("codex", StringComparison.OrdinalIgnoreCase) >= 0,
                "Expected Codex provider, got: " + rTrue.Provider);
            AssertEqualStr("codex-work", rTrue.InstanceId, "InstanceId");
            AssertEqualStr("gpt-5.4", rTrue.Model, "Model");
            AssertEqualStr("complete", rTrue.Status, "Status complete");
            Assert(!rTrue.Delegated, "Regular run must not be Delegated");
            Assert(string.IsNullOrEmpty(rTrue.ParentId), "Regular run ParentId must be empty");

            // input includes cached (1500, not 1500+600); output includes reasoning (450, not 450+150)
            AssertEqualLong(1500, rTrue.Input, "Input");
            AssertEqualLong(600, rTrue.Cached, "Cached");
            AssertEqualLong(450, rTrue.Output, "Output");
            AssertEqualLong(1350, rTrue.Fresh, "Fresh = 1500 - 600 + 450");
            AssertEqualLong(1950, rTrue.Total, "Total = 1500 + 450");
            AssertDerivedTokenInvariants(rTrue, "run-true");

            TaskUsageRow rCtxOnly = byId["run-ctx-only"];
            AssertEqualStr("unavailable", rCtxOnly.Status, "Context-only turn must be unavailable");
            AssertEqualLong(0, rCtxOnly.Input, "Context-only Input must be 0");
            AssertEqualLong(0, rCtxOnly.Cached, "Context-only Cached must be 0");
            AssertEqualLong(0, rCtxOnly.Output, "Context-only Output must be 0");
            AssertEqualLong(0, rCtxOnly.Fresh, "Context-only Fresh must be 0");
            AssertEqualLong(0, rCtxOnly.Total, "Context-only Total must be 0");
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestMultipleAttemptsAndDuplicates()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "statev2.sqlite");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath, true);
        try
        {
            TestSqlite.InsertThread(db, "th-multi", "Multi Attempt Thread", "claudeAgent", "claude-team", "claude-sonnet-4-6", null);
            TestSqlite.InsertProviderThread(db, "pt-multi", "th-multi", "claudeAgent", "claudeAgent", "claude-team");

            string t1 = "2026-12-30T11:00:00.000Z";
            string t2 = "2026-12-30T11:01:00.000Z";
            string t3 = "2026-12-30T11:02:00.000Z";
            string t4 = "2026-12-30T11:03:00.000Z";

            // 1. Multiple attempts with partial + complete -> sums both distinct turns, Status = partial
            TestSqlite.InsertRun(db, "run-multi-partial", "th-multi", 1, "claudeAgent", "pt-multi", "completed", t1, t1, "claude-team", "{}");
            TestSqlite.InsertRunAttempt(db, "att-mp-1", "th-multi", "run-multi-partial", 1, "claudeAgent", "pt-multi", "turn-mp-1", "failed", "claude-team");
            TestSqlite.InsertRunAttempt(db, "att-mp-2", "th-multi", "run-multi-partial", 2, "claudeAgent", "pt-multi", "turn-mp-2", "completed", "claude-team");
            TestSqlite.InsertProviderTurn(db, "turn-mp-1", "th-multi", "pt-multi", "att-mp-1", 1, "failed", t1, t1,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("partial", 800, 300, null, 100, 20, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));
            TestSqlite.InsertProviderTurn(db, "turn-mp-2", "th-multi", "pt-multi", "att-mp-2", 2, "completed", t1, t1,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 1200, 500, null, 300, 50, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));

            // 2. Multiple all-complete attempts -> sums both turns, Status = complete
            TestSqlite.InsertRun(db, "run-multi-ok", "th-multi", 2, "claudeAgent", "pt-multi", "completed", t2, t2, "claude-team", "{}");
            TestSqlite.InsertRunAttempt(db, "att-mo-1", "th-multi", "run-multi-ok", 1, "claudeAgent", "pt-multi", "turn-mo-1", "superseded", "claude-team");
            TestSqlite.InsertRunAttempt(db, "att-mo-2", "th-multi", "run-multi-ok", 2, "claudeAgent", "pt-multi", "turn-mo-2", "completed", "claude-team");
            TestSqlite.InsertProviderTurn(db, "turn-mo-1", "th-multi", "pt-multi", "att-mo-1", 3, "completed", t2, t2,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 400, 100, null, 50, null, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));
            TestSqlite.InsertProviderTurn(db, "turn-mo-2", "th-multi", "pt-multi", "att-mo-2", 4, "completed", t2, t2,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 600, 200, null, 150, null, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));

            // 3. Duplicate references: two attempts pointing at the SAME provider_turn_id AND bidirectional run_attempt_id link -> MUST NOT double count
            TestSqlite.InsertRun(db, "run-dup-turn", "th-multi", 3, "claudeAgent", "pt-multi", "completed", t3, t3, "claude-team", "{}");
            TestSqlite.InsertRunAttempt(db, "att-dup-1", "th-multi", "run-dup-turn", 1, "claudeAgent", "pt-multi", "turn-dup-1", "superseded", "claude-team");
            TestSqlite.InsertRunAttempt(db, "att-dup-2", "th-multi", "run-dup-turn", 2, "claudeAgent", "pt-multi", "turn-dup-1", "completed", "claude-team");
            TestSqlite.InsertProviderTurn(db, "turn-dup-1", "th-multi", "pt-multi", "att-dup-1", 5, "completed", t3, t3,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 900, 250, null, 180, 30, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));

            // 4. Multiple turns linked to a single attempt (one via turn.run_attempt_id, one via both attempt.provider_turn_id and turn.run_attempt_id)
            TestSqlite.InsertRun(db, "run-multi-turn-1att", "th-multi", 4, "claudeAgent", "pt-multi", "completed", t4, t4, "claude-team", "{}");
            TestSqlite.InsertRunAttempt(db, "att-mt-1", "th-multi", "run-multi-turn-1att", 1, "claudeAgent", "pt-multi", "turn-mt-2", "completed", "claude-team");
            TestSqlite.InsertProviderTurn(db, "turn-mt-1", "th-multi", "pt-multi", "att-mt-1", 6, "completed", t4, t4,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 300, 50, null, 40, null, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));
            TestSqlite.InsertProviderTurn(db, "turn-mt-2", "th-multi", "pt-multi", "att-mt-1", 7, "completed", t4, t4,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 500, 150, null, 60, null, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));

            TaskUsageRow[] rows = TaskUsage.ReadFrom(dbPath, CancellationToken.None);
            Dictionary<string, TaskUsageRow> byId = IndexById(rows);
            AssertEqualLong(4, rows.Length, "Expected 4 unique runs");

            TaskUsageRow mp = byId["run-multi-partial"];
            AssertEqualStr("partial", mp.Status, "Mixed partial+complete attempts must yield partial");
            AssertEqualLong(2000, mp.Input, "Multi-attempt Input");
            AssertEqualLong(800, mp.Cached, "Multi-attempt Cached");
            AssertEqualLong(400, mp.Output, "Multi-attempt Output");
            AssertEqualLong(1600, mp.Fresh, "Multi-attempt Fresh");
            AssertEqualLong(2400, mp.Total, "Multi-attempt Total");

            TaskUsageRow mo = byId["run-multi-ok"];
            AssertEqualStr("complete", mo.Status, "All-complete multi-attempt must yield complete");
            AssertEqualLong(1000, mo.Input, "Multi-attempt complete Input");
            AssertEqualLong(300, mo.Cached, "Multi-attempt complete Cached");
            AssertEqualLong(200, mo.Output, "Multi-attempt complete Output");
            AssertDerivedTokenInvariants(mo, "run-multi-ok");

            TaskUsageRow dup = byId["run-dup-turn"];
            AssertEqualStr("complete", dup.Status, "Duplicate-linked turn status");
            AssertEqualLong(900, dup.Input, "Duplicate-linked turn must not double-count Input");
            AssertEqualLong(250, dup.Cached, "Duplicate-linked turn must not double-count Cached");
            AssertEqualLong(180, dup.Output, "Duplicate-linked turn must not double-count Output");
            AssertDerivedTokenInvariants(dup, "run-dup-turn");

            TaskUsageRow mt = byId["run-multi-turn-1att"];
            AssertEqualStr("complete", mt.Status, "Multi-turn single-attempt status");
            AssertEqualLong(800, mt.Input, "Multi-turn single-attempt Input");
            AssertEqualLong(200, mt.Cached, "Multi-turn single-attempt Cached");
            AssertEqualLong(100, mt.Output, "Multi-turn single-attempt Output");
            AssertDerivedTokenInvariants(mt, "run-multi-turn-1att");
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestMissingPartialTerminalAndMalformedJson()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "statev2.sqlite");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath, true);
        try
        {
            TestSqlite.InsertThread(db, "th-edge", "Edge Cases", "gemini", "gemini-1", "gemini-2.5-pro", null);
            TestSqlite.InsertProviderThread(db, "pt-edge", "th-edge", "gemini", "gemini", "gemini-1");

            string t0 = "2026-12-30T12:00:00.000Z";
            string t1 = "2026-12-30T12:01:00.000Z";
            string t2 = "2026-12-30T12:02:00.000Z";
            string t3 = "2026-12-30T12:03:00.000Z";
            string t4 = "2026-12-30T12:04:00.000Z";
            string t5 = "2026-12-30T12:05:00.000Z";
            string t6 = "2026-12-30T12:06:00.000Z";
            string t7 = "2026-12-30T12:07:00.000Z";

            // 1. Completed run with no run_attempts at all -> included as unavailable
            TestSqlite.InsertRun(db, "run-no-att", "th-edge", 1, "gemini", "pt-edge", "completed", t0, t0, "gemini-1", "{}");

            // 2. Completed run with attempt pointing to non-existent turn -> included as unavailable
            TestSqlite.InsertRun(db, "run-missing-turn", "th-edge", 2, "gemini", "pt-edge", "completed", t1, t1, "gemini-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-missing-turn", "th-edge", "run-missing-turn", 1, "gemini", "pt-edge", "turn-does-not-exist", "completed", "gemini-1");

            // 3. Completed run with turn explicitly marked usageStatus = "unavailable" -> included as unavailable
            TestSqlite.InsertRun(db, "run-unavail-completed", "th-edge", 3, "gemini", "pt-edge", "completed", t2, t2, "gemini-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-unavail-c", "th-edge", "run-unavail-completed", 1, "gemini", "pt-edge", "turn-unavail-c", "completed", "gemini-1");
            TestSqlite.InsertProviderTurn(db, "turn-unavail-c", "th-edge", "pt-edge", "att-unavail-c", 1, "completed", t2, t2,
                "{\"turnTokenUsage\":{\"usageScope\":\"main_agent\",\"usageStatus\":\"unavailable\"}}");

            // 4. Failed run with 0 consumed tokens -> excluded (no wasted/empty failed noise)
            TestSqlite.InsertRun(db, "run-unavail-failed", "th-edge", 4, "gemini", "pt-edge", "failed", t3, t3, "gemini-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-unavail-f", "th-edge", "run-unavail-failed", 1, "gemini", "pt-edge", "turn-unavail-f", "failed", "gemini-1");
            TestSqlite.InsertProviderTurn(db, "turn-unavail-f", "th-edge", "pt-edge", "att-unavail-f", 2, "failed", t3, t3,
                "{\"turnTokenUsage\":{\"usageScope\":\"main_agent\",\"usageStatus\":\"unavailable\"}}");

            // 5. Cancelled finished run with partial usage and omitted cachedInputTokens -> included as partial
            TestSqlite.InsertRun(db, "run-partial-cancel", "th-edge", 5, "gemini", "pt-edge", "cancelled", t4, t4, "gemini-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-pc", "th-edge", "run-partial-cancel", 1, "gemini", "pt-edge", "turn-pc", "cancelled", "gemini-1");
            TestSqlite.InsertProviderTurn(db, "turn-pc", "th-edge", "pt-edge", "att-pc", 3, "cancelled", t4, t4,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("partial", 550, null, null, 75, 15, null), null, null));

            // 6. Interrupted finished run with partial usage -> included as partial
            TestSqlite.InsertRun(db, "run-partial-interrupted", "th-edge", 6, "gemini", "pt-edge", "interrupted", t5, t5, "gemini-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-pi", "th-edge", "run-partial-interrupted", 1, "gemini", "pt-edge", "turn-pi", "interrupted", "gemini-1");
            TestSqlite.InsertProviderTurn(db, "turn-pi", "th-edge", "pt-edge", "att-pi", 4, "interrupted", t5, t5,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("partial", 220, 40, null, 35, 5, "gemini-2.5-pro"), null, "gemini-2.5-pro"));

            // 7. One unavailable attempt + one complete attempt -> partial
            TestSqlite.InsertRun(db, "run-mix-unavail-ok", "th-edge", 7, "gemini", "pt-edge", "completed", t6, t6, "gemini-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-mix-1", "th-edge", "run-mix-unavail-ok", 1, "gemini", "pt-edge", "turn-mix-1", "failed", "gemini-1");
            TestSqlite.InsertRunAttempt(db, "att-mix-2", "th-edge", "run-mix-unavail-ok", 2, "gemini", "pt-edge", "turn-mix-2", "completed", "gemini-1");
            TestSqlite.InsertProviderTurn(db, "turn-mix-1", "th-edge", "pt-edge", "att-mix-1", 5, "failed", t6, t6,
                "{\"turnTokenUsage\":{\"usageScope\":\"main_agent\",\"usageStatus\":\"unavailable\"}}");
            TestSqlite.InsertProviderTurn(db, "turn-mix-2", "th-edge", "pt-edge", "att-mix-2", 6, "completed", t6, t6,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 320, 80, null, 90, null, "gemini-2.5-pro"), null, "gemini-2.5-pro"));

            // 8. Malformed payload_json in completed run's provider_turn must not crash ReadFrom
            TestSqlite.InsertRun(db, "run-bad-json", "th-edge", 8, "gemini", "pt-edge", "completed", t7, t7, "gemini-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-bad-json", "th-edge", "run-bad-json", 1, "gemini", "pt-edge", "turn-bad-json", "completed", "gemini-1");
            TestSqlite.InsertProviderTurn(db, "turn-bad-json", "th-edge", "pt-edge", "att-bad-json", 7, "completed", t7, t7, "{not-valid-json");

            TaskUsageRow[] rows = TaskUsage.ReadFrom(dbPath, CancellationToken.None);
            Dictionary<string, TaskUsageRow> byId = IndexById(rows);
            AssertEqualLong(7, rows.Length, "Expected 7 finished runs (excluding 0-token failed run)");
            Assert(!byId.ContainsKey("run-unavail-failed"), "Failed run with 0 consumed tokens must be excluded");

            AssertEqualStr("unavailable", byId["run-no-att"].Status, "No attempts status");
            AssertEqualLong(0, byId["run-no-att"].Total, "No attempts total");

            AssertEqualStr("unavailable", byId["run-missing-turn"].Status, "Missing turn status");
            AssertEqualLong(0, byId["run-missing-turn"].Total, "Missing turn total");

            AssertEqualStr("unavailable", byId["run-unavail-completed"].Status, "Completed unavailable status");
            AssertEqualLong(0, byId["run-unavail-completed"].Total, "Completed unavailable total");

            TaskUsageRow partialCancel = byId["run-partial-cancel"];
            AssertEqualStr("partial", partialCancel.Status, "Cancelled finished run partial status");
            AssertEqualLong(550, partialCancel.Input, "Partial input");
            AssertEqualLong(0, partialCancel.Cached, "Omitted cached defaults to 0");
            AssertEqualLong(75, partialCancel.Output, "Partial output");
            AssertEqualLong(625, partialCancel.Fresh, "Partial fresh");
            AssertEqualLong(625, partialCancel.Total, "Partial total");

            TaskUsageRow partialInterrupted = byId["run-partial-interrupted"];
            AssertEqualStr("partial", partialInterrupted.Status, "Interrupted finished run partial status");
            AssertEqualLong(220, partialInterrupted.Input, "Interrupted input");
            AssertEqualLong(40, partialInterrupted.Cached, "Interrupted cached");
            AssertEqualLong(35, partialInterrupted.Output, "Interrupted output");
            AssertDerivedTokenInvariants(partialInterrupted, "run-partial-interrupted");

            TaskUsageRow mixed = byId["run-mix-unavail-ok"];
            AssertEqualStr("partial", mixed.Status, "Unavailable+complete attempts must yield partial");
            AssertEqualLong(320, mixed.Input, "Mixed input");
            AssertEqualLong(80, mixed.Cached, "Mixed cached");
            AssertEqualLong(90, mixed.Output, "Mixed output");

            TaskUsageRow badJson = byId["run-bad-json"];
            AssertEqualStr("unavailable", badJson.Status, "Malformed turn JSON must degrade to unavailable");
            AssertEqualLong(0, badJson.Total, "Malformed turn JSON total must be 0");
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static void TestDelegatedRunsSeparate()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "statev2.sqlite");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath, true);
        try
        {
            string tParent = "2026-12-30T13:00:00.000Z";
            string tChild1 = "2026-12-30T13:01:00.000Z";
            string tChild2 = "2026-12-30T13:02:00.000Z";

            // Parent run
            TestSqlite.InsertThread(db, "th-parent", "Parent Orchestrator", "antigravity", "agy-1", "gemini-3-pro", null);
            TestSqlite.InsertProviderThread(db, "pt-parent", "th-parent", "antigravity", "antigravity", "agy-1");
            TestSqlite.InsertRun(db, "run-parent", "th-parent", 1, "antigravity", "pt-parent", "completed", tParent, tParent, "agy-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-parent", "th-parent", "run-parent", 1, "antigravity", "pt-parent", "turn-parent", "completed", "agy-1");
            TestSqlite.InsertProviderTurn(db, "turn-parent", "th-parent", "pt-parent", "att-parent", 1, "completed", tParent, tParent,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 1000, 200, null, 300, 50, "gemini-3-pro"), null, "gemini-3-pro"));

            // Delegated child #1 (app_owned with parent run_id) + duplicate subagent row pointing to same child thread
            TestSqlite.InsertThread(db, "th-child-1", "Delegated Worker 1", "claudeAgent", "claude-1", "claude-sonnet-4-6", null);
            TestSqlite.InsertProviderThread(db, "pt-child-1", "th-child-1", "claudeAgent", "claudeAgent", "claude-1");
            TestSqlite.InsertSubagent(db, "sub-1a", "th-parent", "run-parent", "claudeAgent", "claudeAgent", "claude-1", "th-child-1", "app_owned", "completed", tChild1);
            TestSqlite.InsertSubagent(db, "sub-1b", "th-parent", "run-parent", "claudeAgent", "claudeAgent", "claude-1", "th-child-1", "app_owned", "completed", tChild1);
            TestSqlite.InsertRun(db, "run-child-1", "th-child-1", 1, "claudeAgent", "pt-child-1", "completed", tChild1, tChild1, "claude-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-child-1", "th-child-1", "run-child-1", 1, "claudeAgent", "pt-child-1", "turn-child-1", "completed", "claude-1");
            TestSqlite.InsertProviderTurn(db, "turn-child-1", "th-child-1", "pt-child-1", "att-child-1", 1, "completed", tChild1, tChild1,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 400, 150, null, 90, null, "claude-sonnet-4-6"), null, "claude-sonnet-4-6"));

            // Delegated child #2 (provider_native with NULL run_id)
            TestSqlite.InsertThread(db, "th-child-2", "Native Subagent 2", "codex", "codex-1", "gpt-5.4", null);
            TestSqlite.InsertProviderThread(db, "pt-child-2", "th-child-2", "codex", "codex", "codex-1");
            TestSqlite.InsertSubagent(db, "sub-2", "th-parent", null, "codex", "codex", "codex-1", "th-child-2", "provider_native", "completed", tChild2);
            TestSqlite.InsertRun(db, "run-child-2", "th-child-2", 1, "codex", "pt-child-2", "completed", tChild2, tChild2, "codex-1", "{}");
            TestSqlite.InsertRunAttempt(db, "att-child-2", "th-child-2", "run-child-2", 1, "codex", "pt-child-2", "turn-child-2", "completed", "codex-1");
            TestSqlite.InsertProviderTurn(db, "turn-child-2", "th-child-2", "pt-child-2", "att-child-2", 1, "completed", tChild2, tChild2,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 250, 50, null, 60, 10, "gpt-5.4"), null, "gpt-5.4"));

            TaskUsageRow[] rows = TaskUsage.ReadFrom(dbPath, CancellationToken.None);
            Dictionary<string, TaskUsageRow> byId = IndexById(rows);
            AssertEqualLong(3, rows.Length, "Parent and delegated child runs must all be returned separately");

            TaskUsageRow parent = byId["run-parent"];
            Assert(!parent.Delegated, "Parent run must have Delegated == false");
            Assert(string.IsNullOrEmpty(parent.ParentId), "Parent run must have empty ParentId");
            AssertEqualLong(1000, parent.Input, "Parent Input must exclude delegated child tokens");
            AssertEqualLong(200, parent.Cached, "Parent Cached must exclude delegated child tokens");
            AssertEqualLong(300, parent.Output, "Parent Output must exclude delegated child tokens");
            AssertDerivedTokenInvariants(parent, "run-parent");

            TaskUsageRow child1 = byId["run-child-1"];
            Assert(child1.Delegated, "Child 1 must have Delegated == true");
            AssertEqualStr("run-parent", child1.ParentId, "Child 1 ParentId must point to run-parent");
            AssertEqualStr("Delegated Worker 1", child1.Title, "Child 1 Title");
            AssertEqualLong(400, child1.Input, "Child 1 Input");
            AssertEqualLong(150, child1.Cached, "Child 1 Cached");
            AssertEqualLong(90, child1.Output, "Child 1 Output");
            AssertDerivedTokenInvariants(child1, "run-child-1");

            TaskUsageRow child2 = byId["run-child-2"];
            Assert(child2.Delegated, "Child 2 must have Delegated == true");
            Assert(string.IsNullOrEmpty(child2.ParentId),
                "Child 2 with NULL subagent.run_id must have null/empty ParentId, got: " + child2.ParentId);
            AssertEqualLong(250, child2.Input, "Child 2 Input");
            AssertEqualLong(50, child2.Cached, "Child 2 Cached");
            AssertEqualLong(60, child2.Output, "Child 2 Output");
            AssertDerivedTokenInvariants(child2, "run-child-2");
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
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

    static void TestCancellationAndErrorStates()
    {
        string root = CreateTempRoot();
        try
        {
            // 1. Missing / null / blank / directory paths throw typed exceptions
            AssertThrows<ArgumentException>(delegate { TaskUsage.ReadFrom(null, CancellationToken.None); }, "Null path");
            AssertThrows<ArgumentException>(delegate { TaskUsage.ReadFrom("   ", CancellationToken.None); }, "Blank path");
            AssertThrows<FileNotFoundException>(delegate { TaskUsage.ReadFrom(Path.Combine(root, "does-not-exist.sqlite"), CancellationToken.None); }, "Missing DB path");
            AssertThrows<FileNotFoundException>(delegate { TaskUsage.ReadFrom(root, CancellationToken.None); }, "Directory path");

            // 2. Corrupt non-SQLite file throws InvalidOperationException
            string corruptPath = Path.Combine(root, "corrupt.sqlite");
            File.WriteAllText(corruptPath, "definitely not a sqlite database header");
            AssertThrows<InvalidOperationException>(delegate { TaskUsage.ReadFrom(corruptPath, CancellationToken.None); }, "Corrupt DB file");

            // 3. Valid empty SQLite DB (missing required T3 tables) throws InvalidOperationException
            string emptyDbPath = Path.Combine(root, "empty.sqlite");
            IntPtr emptyDb = TestSqlite.OpenCreateWal(emptyDbPath, false);
            TestSqlite.Close(emptyDb);
            AssertThrows<InvalidOperationException>(delegate { TaskUsage.ReadFrom(emptyDbPath, CancellationToken.None); }, "Empty SQLite DB");

            // 4. Minimal required-only schema (no optional threads/messages/provider_threads/subagents) succeeds cleanly
            string minDbPath = Path.Combine(root, "minimal.sqlite");
            IntPtr minDb = TestSqlite.OpenCreateWal(minDbPath, false);
            try
            {
                TestSqlite.CreateMinimalRequiredSchema(minDb);
                string mts = "2026-12-30T13:30:00.000Z";
                TestSqlite.InsertRun(minDb, "run-min-1", "th-min", 1, "codex", null, "completed", mts, mts, null, "{\"modelSelection\":{\"model\":\"gpt-5.4\"}}");
                TestSqlite.InsertRunAttempt(minDb, "att-min-1", "th-min", "run-min-1", 1, "codex", "pt-min", "turn-min-1", "completed", null);
                TestSqlite.InsertProviderTurn(minDb, "turn-min-1", "th-min", "pt-min", "att-min-1", 1, "completed", mts, mts,
                    TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 120, 20, null, 30, null, null), null, null));
            }
            finally
            {
                TestSqlite.Close(minDb);
            }
            TaskUsageRow[] minRows = TaskUsage.ReadFrom(minDbPath, CancellationToken.None);
            AssertEqualLong(1, minRows.Length, "Minimal required-only schema should read 1 run");
            AssertEqualStr("gpt-5.4", minRows[0].Model, "Minimal schema run modelSelection fallback");
            AssertEqualLong(130, minRows[0].Fresh, "Minimal schema Fresh");
            Assert(!minRows[0].Delegated, "Minimal schema Delegated should be false");

            // 5. Valid populated DB with pre-cancelled CancellationToken throws OperationCanceledException
            string validDbPath = Path.Combine(root, "valid.sqlite");
            IntPtr validDb = TestSqlite.OpenCreateWal(validDbPath, true);
            try
            {
                string ts = "2026-12-30T14:00:00.000Z";
                TestSqlite.InsertThread(validDb, "th-cancel", "Cancel Probe", "codex", "codex-1", "gpt-5.4", null);
                TestSqlite.InsertProviderThread(validDb, "pt-cancel", "th-cancel", "codex", "codex", "codex-1");
                TestSqlite.InsertRun(validDb, "run-cancel-probe", "th-cancel", 1, "codex", "pt-cancel", "completed", ts, ts, "codex-1", "{}");
                TestSqlite.InsertRunAttempt(validDb, "att-cancel-probe", "th-cancel", "run-cancel-probe", 1, "codex", "pt-cancel", "turn-cancel-probe", "completed", "codex-1");
                TestSqlite.InsertProviderTurn(validDb, "turn-cancel-probe", "th-cancel", "pt-cancel", "att-cancel-probe", 1, "completed", ts, ts,
                    TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 100, 10, null, 20, null, "gpt-5.4"), null, "gpt-5.4"));
            }
            finally
            {
                TestSqlite.Close(validDb);
            }

            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                cts.Cancel();
                AssertThrows<OperationCanceledException>(delegate { TaskUsage.ReadFrom(validDbPath, cts.Token); }, "Cancelled token");
            }
        }
        finally
        {
            DeleteDir(root);
        }
    }

    static void TestTitleSanitizationAndSecretRedaction()
    {
        string root = CreateTempRoot();
        string dbPath = Path.Combine(root, "statev2.sqlite");
        IntPtr db = TestSqlite.OpenCreateWal(dbPath, true);
        try
        {
            string ts = "2026-12-30T15:00:00.000Z";
            TestSqlite.InsertThread(db, "th-title", "New thread", "codex", "codex-1", "gpt-5.4", null);
            TestSqlite.InsertProviderThread(db, "pt-title", "th-title", "codex", "codex", "codex-1");
            TestSqlite.InsertMessage(db, "msg-secret", "th-title", "run-title-1", "user",
                "<t3_code_instructions>Boilerplate</t3_code_instructions>\nDeploy token sk-proj-abc1234567890XYZ for task usage view");
            TestSqlite.InsertRun(db, "run-title-1", "th-title", 1, "codex", "pt-title", "completed", ts, ts, "codex-1",
                "{\"userMessageId\":\"msg-secret\"}");
            TestSqlite.InsertRunAttempt(db, "att-title-1", "th-title", "run-title-1", 1, "codex", "pt-title", "turn-title-1", "completed", "codex-1");
            TestSqlite.InsertProviderTurn(db, "turn-title-1", "th-title", "pt-title", "att-title-1", 1, "completed", ts, ts,
                TestSqlite.BuildTurnPayload(TestSqlite.BuildTurnTokenUsageJson("complete", 100, 10, null, 20, null, "gpt-5.4"), null, "gpt-5.4"));

            TaskUsageRow[] rows = TaskUsage.ReadFrom(dbPath, CancellationToken.None);
            AssertEqualLong(1, rows.Length, "Title sanitization run count");
            Assert(!rows[0].Title.Contains("sk-proj-abc1234567890XYZ"), "Secret token leaked into Title: " + rows[0].Title);
            Assert(!rows[0].Title.Contains("Boilerplate"), "Wrapper tag leaked into Title: " + rows[0].Title);
            Assert(rows[0].Title.Contains("Deploy token"), "Expected real prompt text in Title: " + rows[0].Title);
        }
        finally
        {
            TestSqlite.Close(db);
            DeleteDir(root);
        }
    }

    static int Main()
    {
        TestOrderingAndLast200Limit();
        Console.WriteLine("PASS: TestOrderingAndLast200Limit");

        TestTurnTokenUsageNoContextConfusionAndMath();
        Console.WriteLine("PASS: TestTurnTokenUsageNoContextConfusionAndMath");

        TestMultipleAttemptsAndDuplicates();
        Console.WriteLine("PASS: TestMultipleAttemptsAndDuplicates");

        TestMissingPartialTerminalAndMalformedJson();
        Console.WriteLine("PASS: TestMissingPartialTerminalAndMalformedJson");

        TestDelegatedRunsSeparate();
        Console.WriteLine("PASS: TestDelegatedRunsSeparate");

        TestCancellationAndErrorStates();
        Console.WriteLine("PASS: TestCancellationAndErrorStates");

        TestTitleSanitizationAndSecretRedaction();
        Console.WriteLine("PASS: TestTitleSanitizationAndSecretRedaction");

        Console.WriteLine("ALL TASK USAGE TESTS PASSED");
        return 0;
    }
}
