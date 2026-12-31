using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class TaskUsageRow
{
    public string Id;
    public string Title;
    public string Provider;
    public string InstanceId;
    public string Model;
    public string Status;
    public string ParentId;
    public DateTime CompletedUtc;
    public long Input;
    public long Cached;
    public long Output;
    public bool Delegated;

    public long Fresh
    {
        get { return Math.Max(0, Input - Cached) + Output; }
    }

    public long Total
    {
        get { return Input + Output; }
    }
}

internal static class TaskUsage
{
    const int MaxRows = 200;
    const int SqliteBusyTimeoutMs = 1000;
    const int MaxTitleLength = 120;
    const int TitleWordBreakFloor = 80;
    const int MaxSanitizeInputLength = 4096;

    const string StatusComplete = "complete";
    const string StatusPartial = "partial";
    const string StatusUnavailable = "unavailable";

    static readonly IntPtr SqliteTransient = new IntPtr(-1);
    static readonly byte[] EmptyUtf8Zero = new byte[] { 0 };
    static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    static readonly Dictionary<string, string> ProviderDisplayNames = CreateProviderDisplayMap();

    static readonly HashSet<string> ActiveRunStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "queued",
        "preparing",
        "starting",
        "running",
        "waiting"
    };

    static readonly HashSet<string> GenericThreadTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "new thread",
        "untitled",
        "untitled thread"
    };

    static readonly HashSet<string> TrivialPrompts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "continue",
        "proceed",
        "yes",
        "ok",
        "okay",
        "retry",
        "go",
        "done",
        "next"
    };

    static readonly Regex NoisyTagBlockRegex = new Regex(
        @"<(t3_code_instructions|runtime_info|workspace_folders|context_handoff|context-handoff|handoff|system-reminder|system_instructions|environment_context|attachments|thinking?)\b[^>]*>[\s\S]*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex UnclosedNoisyTagRegex = new Regex(
        @"<(t3_code_instructions|runtime_info|workspace_folders|context_handoff|context-handoff|handoff|system-reminder|system_instructions|environment_context|attachments|thinking?)\b[^>]*>[\s\S]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex UserRequestTagRegex = new Regex(
        @"</?user_request\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex StandaloneWrapperTagLineRegex = new Regex(
        @"^\s*</?(?:instructions|context|prompt|task|metadata|system|user_request|context_handoff|handoff)\b[^>]*>\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex T3AgentPreambleRegex = new Regex(
        @"^\s*\[T3 Code:[^\]]*\]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex WorkerBoilerplateLineRegex = new Regex(
        @"^\s*(?:Read\s+[^\r\n]*(?:worker\.md|SKILL\.md)\b[^\r\n]*|Mandatory\s+pstack\s+poteto\s+mode\b[^\r\n]*)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex ContextHandoffHeaderLineRegex = new Regex(
        @"^\s*(?:#{1,6}\s*)?(?:context\s+handoff|handoff\s+from\s+thread|continuing\s+from\s+thread|summary\s+of\s+previous\s+conversation|compacted\s+conversation\s+summary)\b[:\s-]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex PemKeyRegex = new Regex(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|$)",
        RegexOptions.Compiled);

    static readonly Regex UrlCredsRegex = new Regex(
        @"(https?://)([^/\s:@]+):([^/\s@]+)@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex UrlQuerySecretRegex = new Regex(
        @"([?&](?:token|access_token|refresh_token|id_token|api_key|apikey|secret|password|passwd|pwd|sig|signature|auth|key)=)[^&\s]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex BearerAuthRegex = new Regex(
        @"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex TokenPrefixRegex = new Regex(
        @"\b(?:sk-(?:proj|ant|live|test|svcacct|admin)-[A-Za-z0-9_\-]{6,}|sk-[A-Za-z0-9_\-]{12,}|(?:pk|rk)_(?:live|test)_[A-Za-z0-9_]{8,}|(?:gh[pousr]|github_pat)_[A-Za-z0-9_]{8,}|glpat-[A-Za-z0-9_\-]{8,}|AIza[A-Za-z0-9_\-]{12,}|ya29\.[A-Za-z0-9_\-]{10,}|xox[baprs]-[A-Za-z0-9_\-]{8,}|A(?:KIA|SIA)[0-9A-Z]{12,}|(?:npm|hf)_[A-Za-z0-9]{8,}|pypi-[A-Za-z0-9_\-]{8,}|whsec_[A-Za-z0-9_\-]{8,}|SG\.[A-Za-z0-9_\-]{8,}(?:\.[A-Za-z0-9_\-]+)?)\b",
        RegexOptions.Compiled);

    static readonly Regex JwtRegex = new Regex(
        @"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\b",
        RegexOptions.Compiled);

    static readonly Regex KeyValueSecretRegex = new Regex(
        @"\b((?:[A-Za-z0-9_]*(?:api_?key|access_?token|auth_?token|refresh_?token|client_?secret|secret_?key|private_?key|webhook_?secret|connection_?string|password|passwd|pwd)|token|secret)\s*[:=]\s*)(?:""([^""\r\n]*)""|'([^'\r\n]*)'|([^\s,;\]\)}]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex MultiWhitespaceRegex = new Regex(
        @"\s+",
        RegexOptions.Compiled);

    sealed class SchemaInfo
    {
        public bool HasRuns;
        public bool HasRunAttempts;
        public bool HasProviderTurns;
        public bool HasThreads;
        public bool HasMessages;
        public bool HasProviderThreads;
        public bool HasSubagents;
    }

    struct TurnAggregate
    {
        public long Input;
        public long Cached;
        public long Output;
        public string Status;
        public string Model;
        public bool HasConsumedUsage;
    }

    struct SubagentInfo
    {
        public bool Found;
        public string ParentRunId;
        public string Title;
    }

    static class NativeSqlite
    {
        internal const int SQLITE_OK = 0;
        internal const int SQLITE_ROW = 100;
        internal const int SQLITE_DONE = 101;
        internal const int SQLITE_NULL = 5;
        internal const int SQLITE_OPEN_READONLY = 0x00000001;

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_open_v2(IntPtr filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_prepare_v2(IntPtr db, IntPtr zSql, int nByte, out IntPtr ppStmt, IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_step(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_reset(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_clear_bindings(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_finalize(IntPtr pStmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_text(IntPtr pStmt, int index, IntPtr value, int nBytes, IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_type(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr sqlite3_column_text(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_bytes(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr sqlite3_errmsg(IntPtr db);
    }

    public static Task<TaskUsageRow[]> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string dbPath = ResolveDefaultT3StateDbPath();
        return Task.Run(delegate
        {
            token.ThrowIfCancellationRequested();
            return ReadFrom(dbPath, token);
        }, token);
    }

    internal static TaskUsageRow[] ReadFrom(string databasePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("T3 state database path cannot be empty.", "databasePath");
        }

        string fullPath = Path.GetFullPath(databasePath.Trim().Trim('"'));
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("T3 state database was not found: " + fullPath, fullPath);
        }

        IntPtr db = IntPtr.Zero;
        IntPtr runsStmt = IntPtr.Zero;
        IntPtr turnsStmt = IntPtr.Zero;
        IntPtr messageStmt = IntPtr.Zero;
        IntPtr subagentByIdStmt = IntPtr.Zero;
        IntPtr subagentByThreadStmt = IntPtr.Zero;

        try
        {
            int rc = OpenReadOnlyUtf8(fullPath, out db);
            if (rc != NativeSqlite.SQLITE_OK || db == IntPtr.Zero)
            {
                string err = db != IntPtr.Zero ? ReadSqliteError(db, rc) : "sqlite3_open_v2 returned code " + rc;
                throw new InvalidOperationException("Unable to open T3 state database: " + err);
            }

            NativeSqlite.sqlite3_busy_timeout(db, SqliteBusyTimeoutMs);

            SchemaInfo schema = InspectSchema(db);
            ValidateRequiredSchema(schema);

            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;

            string runsSql = BuildRunsQuerySql(schema);
            runsStmt = PrepareOrThrow(db, runsSql);

            string turnsSql =
                "SELECT pt.provider_turn_id, pt.payload_json " +
                "FROM orchestration_v2_projection_run_attempts ra " +
                "JOIN orchestration_v2_projection_provider_turns pt " +
                "  ON pt.run_attempt_id = ra.attempt_id " +
                "  OR (ra.provider_turn_id IS NOT NULL AND pt.provider_turn_id = ra.provider_turn_id) " +
                "WHERE ra.run_id = ?1;";
            turnsStmt = PrepareOrThrow(db, turnsSql);

            if (schema.HasMessages)
            {
                messageStmt = PrepareOrThrow(
                    db,
                    "SELECT payload_json FROM orchestration_v2_projection_messages WHERE message_id = ?1 LIMIT 1;");
            }

            if (schema.HasSubagents)
            {
                subagentByIdStmt = PrepareOrThrow(
                    db,
                    "SELECT COALESCE(run_id, ''), payload_json " +
                    "FROM orchestration_v2_projection_subagents " +
                    "WHERE subagent_id = ?1 LIMIT 1;");

                subagentByThreadStmt = PrepareOrThrow(
                    db,
                    "SELECT COALESCE(run_id, ''), payload_json " +
                    "FROM orchestration_v2_projection_subagents " +
                    "WHERE child_thread_id = ?1 " +
                    "ORDER BY CASE WHEN origin = 'app_owned' THEN 0 ELSE 1 END ASC, " +
                    "         CASE WHEN started_at IS NOT NULL AND replace(started_at, ' ', 'T') <= ?2 THEN 0 ELSE 1 END ASC, " +
                    "         replace(COALESCE(started_at, ''), ' ', 'T') DESC, rowid DESC " +
                    "LIMIT 1;");
            }

            List<TaskUsageRow> results = new List<TaskUsageRow>(MaxRows);
            while (results.Count < MaxRows)
            {
                token.ThrowIfCancellationRequested();

                int stepRc = NativeSqlite.sqlite3_step(runsStmt);
                if (stepRc == NativeSqlite.SQLITE_DONE)
                {
                    break;
                }
                if (stepRc != NativeSqlite.SQLITE_ROW)
                {
                    throw new InvalidOperationException("Failed reading runs from T3 state database: " + ReadSqliteError(db, stepRc));
                }

                string runId = ReadColumnText(runsStmt, 0);
                string threadId = ReadColumnText(runsStmt, 1);
                string rawProvider = ReadColumnText(runsStmt, 2);
                string runInstanceId = ReadColumnText(runsStmt, 3);
                string runStatus = ReadColumnText(runsStmt, 4);
                string requestedAt = ReadColumnText(runsStmt, 5);
                string completedAt = ReadColumnText(runsStmt, 6);
                string runPayloadJson = ReadColumnText(runsStmt, 7);
                string driver = ReadColumnText(runsStmt, 8);
                string providerThreadInstanceId = ReadColumnText(runsStmt, 9);
                string threadTitle = ReadColumnText(runsStmt, 10);
                string threadDeletedAt = ReadColumnText(runsStmt, 11);
                string threadPayloadJson = ReadColumnText(runsStmt, 12);

                if (string.IsNullOrEmpty(runId) || string.IsNullOrWhiteSpace(completedAt))
                {
                    continue;
                }
                if (ActiveRunStatuses.Contains(runStatus.Trim()))
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(threadDeletedAt))
                {
                    continue;
                }

                TurnAggregate usage = AggregateRunUsage(db, turnsStmt, runId, serializer, token);

                bool isCompletedRun = string.Equals(runStatus.Trim(), "completed", StringComparison.OrdinalIgnoreCase);
                if (!isCompletedRun && !usage.HasConsumedUsage)
                {
                    continue;
                }

                Dictionary<string, object> runPayload = TryParseObject(serializer, runPayloadJson);
                Dictionary<string, object> threadPayload = TryParseObject(serializer, threadPayloadJson);

                string userMessageId = GetString(runPayload, "userMessageId");
                string delegatedTaskId = GetString(runPayload, "delegatedTaskId");
                Dictionary<string, object> modelSelection = GetObject(runPayload, "modelSelection");

                SubagentInfo subagent = LookupSubagent(
                    db,
                    subagentByIdStmt,
                    subagentByThreadStmt,
                    delegatedTaskId,
                    threadId,
                    NormalizeIsoString(requestedAt),
                    serializer);

                Dictionary<string, object> delegatedFrom = GetObject(threadPayload, "delegatedFrom");
                Dictionary<string, object> lineage = GetObject(threadPayload, "lineage");
                string relationshipToParent = GetString(lineage, "relationshipToParent");

                bool isDelegated =
                    !string.IsNullOrEmpty(delegatedTaskId) ||
                    subagent.Found ||
                    delegatedFrom != null ||
                    string.Equals(relationshipToParent, "subagent", StringComparison.OrdinalIgnoreCase);

                string parentId = null;
                if (!string.IsNullOrWhiteSpace(subagent.ParentRunId))
                {
                    parentId = subagent.ParentRunId;
                }

                string delegatedTaskTitle = !string.IsNullOrWhiteSpace(subagent.Title)
                    ? subagent.Title
                    : GetString(delegatedFrom, "title");

                string userPrompt = LookupUserMessageText(db, messageStmt, userMessageId, serializer);
                string title = BuildMeaningfulTitle(userPrompt, delegatedTaskTitle, threadTitle, isDelegated);

                string instanceId = FirstNonEmpty(
                    runInstanceId,
                    GetString(runPayload, "providerInstanceId"),
                    GetString(modelSelection, "instanceId"),
                    providerThreadInstanceId,
                    rawProvider);

                string model = FirstNonEmpty(
                    usage.Model,
                    GetString(modelSelection, "model"),
                    GetString(runPayload, "model"));

                results.Add(new TaskUsageRow
                {
                    Id = runId,
                    Title = title,
                    Provider = ResolveProviderDisplayName(rawProvider, driver),
                    InstanceId = instanceId,
                    Model = model,
                    Status = usage.Status,
                    ParentId = parentId,
                    CompletedUtc = ParseUtcTimestamp(completedAt),
                    Input = usage.Input,
                    Cached = usage.Cached,
                    Output = usage.Output,
                    Delegated = isDelegated
                });
            }

            return results.ToArray();
        }
        catch (DllNotFoundException ex)
        {
            throw new InvalidOperationException("winsqlite3.dll could not be loaded to read T3 state database.", ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidOperationException("winsqlite3.dll is missing a required SQLite entry point.", ex);
        }
        finally
        {
            FinalizeStmt(ref subagentByThreadStmt);
            FinalizeStmt(ref subagentByIdStmt);
            FinalizeStmt(ref messageStmt);
            FinalizeStmt(ref turnsStmt);
            FinalizeStmt(ref runsStmt);
            if (db != IntPtr.Zero)
            {
                try { NativeSqlite.sqlite3_close_v2(db); } catch { }
            }
        }
    }

    static string ResolveDefaultT3StateDbPath()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.GetFullPath(Path.Combine(Path.Combine(Path.Combine(userProfile, ".t3"), "userdata"), "statev2.sqlite"));
    }

    static SchemaInfo InspectSchema(IntPtr db)
    {
        SchemaInfo info = new SchemaInfo();
        IntPtr stmt = PrepareOrThrow(db, "SELECT name FROM sqlite_master WHERE type IN ('table', 'view');");
        try
        {
            while (true)
            {
                int rc = NativeSqlite.sqlite3_step(stmt);
                if (rc == NativeSqlite.SQLITE_DONE)
                {
                    return info;
                }
                if (rc != NativeSqlite.SQLITE_ROW)
                {
                    throw new InvalidOperationException("Invalid T3 state database schema: " + ReadSqliteError(db, rc));
                }

                string name = ReadColumnText(stmt, 0);
                if (string.Equals(name, "orchestration_v2_projection_runs", StringComparison.OrdinalIgnoreCase)) info.HasRuns = true;
                else if (string.Equals(name, "orchestration_v2_projection_run_attempts", StringComparison.OrdinalIgnoreCase)) info.HasRunAttempts = true;
                else if (string.Equals(name, "orchestration_v2_projection_provider_turns", StringComparison.OrdinalIgnoreCase)) info.HasProviderTurns = true;
                else if (string.Equals(name, "orchestration_v2_projection_threads", StringComparison.OrdinalIgnoreCase)) info.HasThreads = true;
                else if (string.Equals(name, "orchestration_v2_projection_messages", StringComparison.OrdinalIgnoreCase)) info.HasMessages = true;
                else if (string.Equals(name, "orchestration_v2_projection_provider_threads", StringComparison.OrdinalIgnoreCase)) info.HasProviderThreads = true;
                else if (string.Equals(name, "orchestration_v2_projection_subagents", StringComparison.OrdinalIgnoreCase)) info.HasSubagents = true;
            }
        }
        finally
        {
            FinalizeStmt(ref stmt);
        }
    }

    static void ValidateRequiredSchema(SchemaInfo schema)
    {
        List<string> missing = new List<string>();
        if (!schema.HasRuns) missing.Add("orchestration_v2_projection_runs");
        if (!schema.HasRunAttempts) missing.Add("orchestration_v2_projection_run_attempts");
        if (!schema.HasProviderTurns) missing.Add("orchestration_v2_projection_provider_turns");

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "T3 state database is missing required schema table(s): " + string.Join(", ", missing.ToArray()));
        }
    }

    static string BuildRunsQuerySql(SchemaInfo schema)
    {
        string driverExpr = schema.HasProviderThreads ? "COALESCE(pthr.driver, '')" : "''";
        string pthrInstanceExpr = schema.HasProviderThreads ? "COALESCE(pthr.provider_instance_id, '')" : "''";
        string pthrJoin = schema.HasProviderThreads
            ? "LEFT JOIN orchestration_v2_projection_provider_threads pthr ON pthr.provider_thread_id = r.provider_thread_id "
            : string.Empty;

        string threadTitleExpr = schema.HasThreads ? "COALESCE(th.title, '')" : "''";
        string threadDeletedExpr = schema.HasThreads ? "COALESCE(th.deleted_at, '')" : "''";
        string threadPayloadExpr = schema.HasThreads ? "COALESCE(th.payload_json, '')" : "''";
        string threadJoin = schema.HasThreads
            ? "LEFT JOIN orchestration_v2_projection_threads th ON th.thread_id = r.thread_id "
            : string.Empty;

        return
            "SELECT " +
            "  r.run_id, " +
            "  r.thread_id, " +
            "  r.provider, " +
            "  COALESCE(r.provider_instance_id, ''), " +
            "  r.status, " +
            "  COALESCE(r.requested_at, ''), " +
            "  COALESCE(r.completed_at, ''), " +
            "  COALESCE(r.payload_json, ''), " +
            "  " + driverExpr + ", " +
            "  " + pthrInstanceExpr + ", " +
            "  " + threadTitleExpr + ", " +
            "  " + threadDeletedExpr + ", " +
            "  " + threadPayloadExpr + " " +
            "FROM orchestration_v2_projection_runs r " +
            pthrJoin +
            threadJoin +
            "WHERE r.completed_at IS NOT NULL " +
            "  AND trim(r.completed_at) != '' " +
            "ORDER BY replace(r.completed_at, ' ', 'T') DESC, r.rowid DESC;";
    }

    static TurnAggregate AggregateRunUsage(
        IntPtr db,
        IntPtr turnsStmt,
        string runId,
        JavaScriptSerializer serializer,
        CancellationToken token)
    {
        TurnAggregate agg = new TurnAggregate();
        agg.Status = StatusUnavailable;
        agg.Model = string.Empty;

        HashSet<string> seenTurnIds = new HashSet<string>(StringComparer.Ordinal);
        List<string> models = new List<string>();
        HashSet<string> seenModels = new HashSet<string>(StringComparer.Ordinal);

        int completeCount = 0;
        int partialCount = 0;
        int unavailableCount = 0;

        NativeSqlite.sqlite3_reset(turnsStmt);
        NativeSqlite.sqlite3_clear_bindings(turnsStmt);
        BindTextUtf8(turnsStmt, 1, runId);

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();

                int rc = NativeSqlite.sqlite3_step(turnsStmt);
                if (rc == NativeSqlite.SQLITE_DONE)
                {
                    break;
                }
                if (rc != NativeSqlite.SQLITE_ROW)
                {
                    throw new InvalidOperationException("Failed reading provider turns from T3 state database: " + ReadSqliteError(db, rc));
                }

                string turnId = ReadColumnText(turnsStmt, 0);
                if (!string.IsNullOrEmpty(turnId) && !seenTurnIds.Add(turnId))
                {
                    continue;
                }

                string turnPayloadJson = ReadColumnText(turnsStmt, 1);
                Dictionary<string, object> turnObj = TryParseObject(serializer, turnPayloadJson);
                if (turnObj == null)
                {
                    unavailableCount++;
                    continue;
                }

                AddDistinctModel(models, seenModels, GetString(turnObj, "model"));

                Dictionary<string, object> usageObj = GetObject(turnObj, "turnTokenUsage");
                if (usageObj == null)
                {
                    unavailableCount++;
                    continue;
                }

                CollectModelsFromArray(models, seenModels, usageObj);

                long turnInput;
                long turnCached;
                long turnOutput;
                bool hasInput = TryGetNonNegativeInt64(usageObj, "inputTokens", out turnInput);
                bool hasCached = TryGetNonNegativeInt64(usageObj, "cachedInputTokens", out turnCached);
                bool hasOutput = TryGetNonNegativeInt64(usageObj, "outputTokens", out turnOutput);

                agg.Input += turnInput;
                agg.Cached += turnCached;
                agg.Output += turnOutput;

                if (turnInput > 0 || turnCached > 0 || turnOutput > 0)
                {
                    agg.HasConsumedUsage = true;
                }

                string rawStatus = GetString(usageObj, "usageStatus").Trim().ToLowerInvariant();
                if (string.Equals(rawStatus, StatusComplete, StringComparison.Ordinal))
                {
                    completeCount++;
                }
                else if (string.Equals(rawStatus, StatusPartial, StringComparison.Ordinal))
                {
                    partialCount++;
                }
                else if (string.Equals(rawStatus, StatusUnavailable, StringComparison.Ordinal))
                {
                    unavailableCount++;
                }
                else if (hasInput || hasOutput || hasCached)
                {
                    completeCount++;
                }
                else
                {
                    unavailableCount++;
                }
            }
        }
        finally
        {
            NativeSqlite.sqlite3_reset(turnsStmt);
        }

        if (partialCount > 0 || (completeCount > 0 && unavailableCount > 0))
        {
            agg.Status = StatusPartial;
        }
        else if (completeCount > 0)
        {
            agg.Status = StatusComplete;
        }
        else
        {
            agg.Status = StatusUnavailable;
        }

        if (models.Count > 0)
        {
            agg.Model = string.Join(", ", models.ToArray());
        }

        return agg;
    }

    static SubagentInfo LookupSubagent(
        IntPtr db,
        IntPtr byIdStmt,
        IntPtr byThreadStmt,
        string delegatedTaskId,
        string threadId,
        string requestedAtIso,
        JavaScriptSerializer serializer)
    {
        SubagentInfo info = new SubagentInfo();
        if (byIdStmt != IntPtr.Zero && !string.IsNullOrEmpty(delegatedTaskId))
        {
            if (TryReadSubagentRow(db, byIdStmt, delegatedTaskId, null, serializer, out info))
            {
                return info;
            }
        }

        if (byThreadStmt != IntPtr.Zero && !string.IsNullOrEmpty(threadId))
        {
            if (TryReadSubagentRow(db, byThreadStmt, threadId, requestedAtIso, serializer, out info))
            {
                return info;
            }
        }

        return info;
    }

    static bool TryReadSubagentRow(
        IntPtr db,
        IntPtr stmt,
        string arg1,
        string arg2,
        JavaScriptSerializer serializer,
        out SubagentInfo info)
    {
        info = new SubagentInfo();
        NativeSqlite.sqlite3_reset(stmt);
        NativeSqlite.sqlite3_clear_bindings(stmt);
        BindTextUtf8(stmt, 1, arg1);
        if (arg2 != null)
        {
            BindTextUtf8(stmt, 2, arg2);
        }

        try
        {
            int rc = NativeSqlite.sqlite3_step(stmt);
            if (rc == NativeSqlite.SQLITE_DONE)
            {
                return false;
            }
            if (rc != NativeSqlite.SQLITE_ROW)
            {
                throw new InvalidOperationException("Failed reading subagent metadata from T3 state database: " + ReadSqliteError(db, rc));
            }

            info.Found = true;
            info.ParentRunId = ReadColumnText(stmt, 0);
            Dictionary<string, object> payload = TryParseObject(serializer, ReadColumnText(stmt, 1));
            info.Title = GetString(payload, "title");
            return true;
        }
        finally
        {
            NativeSqlite.sqlite3_reset(stmt);
        }
    }

    static string LookupUserMessageText(
        IntPtr db,
        IntPtr messageStmt,
        string userMessageId,
        JavaScriptSerializer serializer)
    {
        if (messageStmt == IntPtr.Zero || string.IsNullOrEmpty(userMessageId))
        {
            return string.Empty;
        }

        NativeSqlite.sqlite3_reset(messageStmt);
        NativeSqlite.sqlite3_clear_bindings(messageStmt);
        BindTextUtf8(messageStmt, 1, userMessageId);

        try
        {
            int rc = NativeSqlite.sqlite3_step(messageStmt);
            if (rc == NativeSqlite.SQLITE_DONE)
            {
                return string.Empty;
            }
            if (rc != NativeSqlite.SQLITE_ROW)
            {
                throw new InvalidOperationException("Failed reading message metadata from T3 state database: " + ReadSqliteError(db, rc));
            }

            Dictionary<string, object> msgPayload = TryParseObject(serializer, ReadColumnText(messageStmt, 0));
            return GetString(msgPayload, "text");
        }
        finally
        {
            NativeSqlite.sqlite3_reset(messageStmt);
        }
    }

    internal static string BuildMeaningfulTitle(
        string userPrompt,
        string delegatedTaskTitle,
        string threadTitle,
        bool isDelegated)
    {
        bool promptWasNoisy;
        string cleanedPrompt = CleanUserPrompt(userPrompt, out promptWasNoisy);
        string cleanedDelegated = SanitizeOneLine(delegatedTaskTitle);
        string cleanedThread = SanitizeOneLine(threadTitle);
        if (GenericThreadTitles.Contains(cleanedThread))
        {
            cleanedThread = string.Empty;
        }

        bool promptUsable = !string.IsNullOrEmpty(cleanedPrompt) && !TrivialPrompts.Contains(cleanedPrompt);

        string chosen;
        if (isDelegated)
        {
            if (promptWasNoisy || !promptUsable)
            {
                chosen = FirstNonEmpty(cleanedDelegated, cleanedThread, cleanedPrompt);
            }
            else
            {
                chosen = FirstNonEmpty(cleanedPrompt, cleanedDelegated, cleanedThread);
            }
        }
        else if (promptWasNoisy || !promptUsable)
        {
            chosen = FirstNonEmpty(cleanedThread, cleanedPrompt, cleanedDelegated);
        }
        else
        {
            chosen = FirstNonEmpty(cleanedPrompt, cleanedThread);
        }

        if (string.IsNullOrEmpty(chosen))
        {
            return "Untitled";
        }

        return TruncateTitle(chosen);
    }

    static string CleanUserPrompt(string rawPrompt, out bool isNoisy)
    {
        isNoisy = false;
        if (string.IsNullOrWhiteSpace(rawPrompt))
        {
            return string.Empty;
        }

        string text = rawPrompt;
        if (text.Length > MaxSanitizeInputLength)
        {
            text = text.Substring(0, MaxSanitizeInputLength);
        }

        if (NoisyTagBlockRegex.IsMatch(text) || UnclosedNoisyTagRegex.IsMatch(text))
        {
            isNoisy = true;
            text = NoisyTagBlockRegex.Replace(text, "\n");
            text = UnclosedNoisyTagRegex.Replace(text, string.Empty);
        }

        text = UserRequestTagRegex.Replace(text, "\n");

        string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        StringBuilder kept = new StringBuilder(text.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }
            if (T3AgentPreambleRegex.IsMatch(line) ||
                WorkerBoilerplateLineRegex.IsMatch(line) ||
                ContextHandoffHeaderLineRegex.IsMatch(line) ||
                StandaloneWrapperTagLineRegex.IsMatch(line))
            {
                isNoisy = true;
                continue;
            }
            if (line == "---" || line == "===")
            {
                continue;
            }
            if (kept.Length > 0)
            {
                kept.Append(' ');
            }
            kept.Append(line);
        }

        return SanitizeOneLine(kept.ToString());
    }

    internal static string SanitizeOneLine(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        string cleaned = rawText;
        if (cleaned.Length > MaxSanitizeInputLength)
        {
            cleaned = cleaned.Substring(0, MaxSanitizeInputLength);
        }

        cleaned = RedactSecrets(cleaned);
        cleaned = StripControlChars(cleaned);
        cleaned = MultiWhitespaceRegex.Replace(cleaned, " ").Trim();
        return cleaned;
    }

    internal static string RedactSecrets(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        string s = PemKeyRegex.Replace(input, "[REDACTED]");
        s = UrlCredsRegex.Replace(s, "$1[REDACTED]@");
        s = UrlQuerySecretRegex.Replace(s, "$1[REDACTED]");
        s = BearerAuthRegex.Replace(s, "$1 [REDACTED]");
        s = TokenPrefixRegex.Replace(s, "[REDACTED]");
        s = JwtRegex.Replace(s, "[REDACTED]");
        s = KeyValueSecretRegex.Replace(s, "$1[REDACTED]");
        return s;
    }

    static string TruncateTitle(string oneLine)
    {
        if (oneLine.Length <= MaxTitleLength)
        {
            return oneLine;
        }

        int cut = MaxTitleLength - 3;
        if (cut > 0 && char.IsHighSurrogate(oneLine[cut - 1]))
        {
            cut--;
        }

        int space = oneLine.LastIndexOf(' ', cut);
        if (space >= TitleWordBreakFloor)
        {
            cut = space;
        }

        return oneLine.Substring(0, cut).TrimEnd() + "...";
    }

    static string StripControlChars(string s)
    {
        StringBuilder sb = null;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool strip = (c < ' ' && c != '\r' && c != '\n' && c != '\t') || c == '\u200B' || c == '\uFEFF';
            if (strip)
            {
                if (sb == null)
                {
                    sb = new StringBuilder(s.Length);
                    sb.Append(s, 0, i);
                }
            }
            else if (sb != null)
            {
                sb.Append(c);
            }
        }
        return sb != null ? sb.ToString() : s;
    }

    static Dictionary<string, string> CreateProviderDisplayMap()
    {
        Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        map.Add("codex", "Codex");
        map.Add("openai", "Codex");
        map.Add("antigravity", "Antigravity");
        map.Add("agy", "Antigravity");
        map.Add("claude", "Claude");
        map.Add("claudeagent", "Claude");
        map.Add("claude-agent", "Claude");
        map.Add("claude_agent", "Claude");
        map.Add("claudecode", "Claude");
        map.Add("claude-code", "Claude");
        map.Add("claude_code", "Claude");
        map.Add("anthropic", "Claude");
        map.Add("gemini", "Gemini");
        map.Add("geminicli", "Gemini");
        map.Add("gemini-cli", "Gemini");
        map.Add("gemini_cli", "Gemini");
        map.Add("google", "Gemini");
        return map;
    }

    static string ResolveProviderDisplayName(string provider, string driver)
    {
        string resolved = TryLookupProviderName(driver);
        if (resolved != null)
        {
            return resolved;
        }
        resolved = TryLookupProviderName(provider);
        if (resolved != null)
        {
            return resolved;
        }

        string fallback = CleanProviderToken(!string.IsNullOrWhiteSpace(driver) ? driver : provider);
        if (string.IsNullOrEmpty(fallback))
        {
            return "Agent";
        }
        if (fallback.Length == 1)
        {
            return fallback.ToUpperInvariant();
        }
        return char.ToUpperInvariant(fallback[0]) + fallback.Substring(1);
    }

    static string TryLookupProviderName(string raw)
    {
        string cleaned = CleanProviderToken(raw);
        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        string mapped;
        if (ProviderDisplayNames.TryGetValue(cleaned, out mapped))
        {
            return mapped;
        }

        string lower = cleaned.ToLowerInvariant();
        if (lower.StartsWith("codex", StringComparison.Ordinal)) return "Codex";
        if (lower.StartsWith("antigravity", StringComparison.Ordinal)) return "Antigravity";
        if (lower.StartsWith("claude", StringComparison.Ordinal)) return "Claude";
        if (lower.StartsWith("gemini", StringComparison.Ordinal)) return "Gemini";
        return null;
    }

    static string CleanProviderToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        string s = raw.Trim();
        int sep = s.Length - 1;
        while (sep >= 0 && char.IsDigit(s[sep]))
        {
            sep--;
        }
        if (sep > 0 && sep < s.Length - 1 && (s[sep] == '_' || s[sep] == '-' || s[sep] == ':'))
        {
            s = s.Substring(0, sep);
        }
        return s.Trim();
    }

    static DateTime ParseUtcTimestamp(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return UnixEpochUtc;
        }
        DateTime parsed;
        if (DateTime.TryParse(
            raw.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out parsed))
        {
            return parsed.Kind == DateTimeKind.Utc
                ? parsed
                : DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }
        return UnixEpochUtc;
    }

    static string NormalizeIsoString(string raw)
    {
        return string.IsNullOrEmpty(raw) ? string.Empty : raw.Trim().Replace(' ', 'T');
    }

    static Dictionary<string, object> TryParseObject(JavaScriptSerializer serializer, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            return serializer.DeserializeObject(json) as Dictionary<string, object>;
        }
        catch
        {
            return null;
        }
    }

    static Dictionary<string, object> GetObject(Dictionary<string, object> obj, string key)
    {
        if (obj == null)
        {
            return null;
        }
        object value;
        if (obj.TryGetValue(key, out value))
        {
            return value as Dictionary<string, object>;
        }
        return null;
    }

    static string GetString(Dictionary<string, object> obj, string key)
    {
        if (obj == null)
        {
            return string.Empty;
        }
        object value;
        if (!obj.TryGetValue(key, out value) || value == null)
        {
            return string.Empty;
        }
        string s = value as string;
        return s ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    static bool TryGetNonNegativeInt64(Dictionary<string, object> obj, string key, out long result)
    {
        result = 0;
        if (obj == null)
        {
            return false;
        }
        object value;
        if (!obj.TryGetValue(key, out value) || value == null)
        {
            return false;
        }

        try
        {
            if (value is long)
            {
                result = Math.Max(0L, (long)value);
                return true;
            }
            if (value is int)
            {
                result = Math.Max(0L, (long)(int)value);
                return true;
            }
            if (value is decimal)
            {
                result = Math.Max(0L, Convert.ToInt64((decimal)value));
                return true;
            }
            if (value is double)
            {
                result = Math.Max(0L, Convert.ToInt64((double)value));
                return true;
            }
            long parsed;
            if (long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                result = Math.Max(0L, parsed);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    static void CollectModelsFromArray(List<string> models, HashSet<string> seenModels, Dictionary<string, object> usageObj)
    {
        object rawModels;
        if (!usageObj.TryGetValue("models", out rawModels) || rawModels == null)
        {
            return;
        }

        object[] arr = rawModels as object[];
        if (arr != null)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                AddDistinctModel(models, seenModels, arr[i] as string);
            }
            return;
        }

        ArrayList list = rawModels as ArrayList;
        if (list != null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                AddDistinctModel(models, seenModels, list[i] as string);
            }
        }
    }

    static void AddDistinctModel(List<string> models, HashSet<string> seenModels, string model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return;
        }
        string trimmed = model.Trim();
        if (seenModels.Add(trimmed))
        {
            models.Add(trimmed);
        }
    }

    static string FirstNonEmpty(params string[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(values[i]))
            {
                return values[i].Trim();
            }
        }
        return string.Empty;
    }

    static int OpenReadOnlyUtf8(string path, out IntPtr db)
    {
        byte[] pathBytes = ToNullTerminatedUtf8(path);
        GCHandle handle = GCHandle.Alloc(pathBytes, GCHandleType.Pinned);
        try
        {
            return NativeSqlite.sqlite3_open_v2(
                handle.AddrOfPinnedObject(),
                out db,
                NativeSqlite.SQLITE_OPEN_READONLY,
                IntPtr.Zero);
        }
        finally
        {
            handle.Free();
        }
    }

    static IntPtr PrepareOrThrow(IntPtr db, string sql)
    {
        IntPtr stmt = IntPtr.Zero;
        byte[] sqlBytes = ToNullTerminatedUtf8(sql);
        GCHandle handle = GCHandle.Alloc(sqlBytes, GCHandleType.Pinned);
        try
        {
            int rc = NativeSqlite.sqlite3_prepare_v2(
                db,
                handle.AddrOfPinnedObject(),
                sqlBytes.Length - 1,
                out stmt,
                IntPtr.Zero);
            if (rc != NativeSqlite.SQLITE_OK || stmt == IntPtr.Zero)
            {
                string err = ReadSqliteError(db, rc);
                FinalizeStmt(ref stmt);
                throw new InvalidOperationException("T3 state database query error: " + err);
            }
            return stmt;
        }
        finally
        {
            handle.Free();
        }
    }

    static void BindTextUtf8(IntPtr stmt, int index, string value)
    {
        byte[] bytes = string.IsNullOrEmpty(value) ? EmptyUtf8Zero : Encoding.UTF8.GetBytes(value);
        int byteCount = string.IsNullOrEmpty(value) ? 0 : bytes.Length;
        GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            NativeSqlite.sqlite3_bind_text(stmt, index, handle.AddrOfPinnedObject(), byteCount, SqliteTransient);
        }
        finally
        {
            handle.Free();
        }
    }

    static string ReadColumnText(IntPtr stmt, int col)
    {
        if (NativeSqlite.sqlite3_column_type(stmt, col) == NativeSqlite.SQLITE_NULL)
        {
            return string.Empty;
        }
        IntPtr ptr = NativeSqlite.sqlite3_column_text(stmt, col);
        int len = NativeSqlite.sqlite3_column_bytes(stmt, col);
        if (ptr == IntPtr.Zero || len <= 0)
        {
            return string.Empty;
        }
        byte[] buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }

    static string ReadSqliteError(IntPtr db, int rc)
    {
        if (db != IntPtr.Zero)
        {
            try
            {
                IntPtr ptr = NativeSqlite.sqlite3_errmsg(db);
                if (ptr != IntPtr.Zero)
                {
                    int len = 0;
                    while (Marshal.ReadByte(ptr, len) != 0 && len < 512)
                    {
                        len++;
                    }
                    if (len > 0)
                    {
                        byte[] buf = new byte[len];
                        Marshal.Copy(ptr, buf, 0, len);
                        return Encoding.UTF8.GetString(buf) + " (SQLite code " + rc + ")";
                    }
                }
            }
            catch
            {
            }
        }
        return "SQLite code " + rc;
    }

    static void FinalizeStmt(ref IntPtr stmt)
    {
        if (stmt != IntPtr.Zero)
        {
            try { NativeSqlite.sqlite3_finalize(stmt); } catch { }
            stmt = IntPtr.Zero;
        }
    }

    static byte[] ToNullTerminatedUtf8(string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[] buf = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, buf, 0);
        return buf;
    }
}
