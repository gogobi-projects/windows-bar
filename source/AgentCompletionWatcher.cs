using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class AgentCompletionWatcher : IDisposable
{
    const int MaxPreviewLength = 140;
    const int PreviewWordBreakFloor = 100;
    const int MaxRedactionInputLength = 2048;
    const int SqliteBusyTimeoutMs = 250;
    const int QueryBatchLimit = 64;
    const int BaselineRunSeedLimit = 128;
    const int SeenRunCap = 1024;
    const int SeenRunRetainCount = 256;
    const int MaxBatchesPerTick = 16;
    const int SeenSubagentCap = 1024;
    const int DbPollIdleMs = 500;
    const int DbMissingPollMs = 1000;
    const int HeldCodexPollMs = 50;
    const int StreamingRetryWaitMs = 100;
    const int MissingAssistantGraceMs = 3000;
    const int StreamingAssistantGraceMs = 15000;
    const int CodexHoldWindowMs = 650;
    const int T3CodexCreditTtlMs = 10000;
    const int StandaloneEmittedCreditTtlMs = 2500;
    const int MaxDedupCredits = 64;
    const int FsWatcherBufferSize = 16384;
    const int DisposeJoinMs = 2000;

    static readonly IntPtr SqliteTransient = new IntPtr(-1);
    static readonly byte[] EmptyUtf8Zero = new byte[] { 0 };

    static readonly Dictionary<string, string> ProviderDisplayNames = CreateProviderDisplayMap();

    static readonly Regex ThinkBlockRegex = new Regex(
        @"<think(?:ing)?\b[^>]*>[\s\S]*?</think(?:ing)?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex UnclosedThinkRegex = new Regex(
        @"<think(?:ing)?\b[^>]*>[\s\S]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex PemKeyRegex = new Regex(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|$)",
        RegexOptions.Compiled);

    static readonly Regex BearerAuthRegex = new Regex(
        @"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex UrlCredsRegex = new Regex(
        @"(https?://)([^/\s:@]+):([^/\s@]+)@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex TokenPrefixRegex = new Regex(
        @"\b(?:sk-proj-|sk-ant-|sk-live-|pk_live_|rk_live_|sk-|ghp_|gho_|ghu_|ghs_|ghr_|github_pat_|glpat-|AIza|xox[baprs]-|AKIA|ASIA|npm_|pypi-|hf_|whsec_)[A-Za-z0-9_\-]{8,}",
        RegexOptions.Compiled);

    static readonly Regex JwtRegex = new Regex(
        @"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\b",
        RegexOptions.Compiled);

    static readonly Regex KeyValueSecretRegex = new Regex(
        @"\b(api_?key|access_?token|auth_?token|refresh_?token|client_?secret|secret_?key|password|passwd|private_?key)\s*([:=])\s*(['""]?)([^\s'""]{6,})\3",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex MultiWhitespaceRegex = new Regex(
        @"\s+",
        RegexOptions.Compiled);

    struct SeenEntry
    {
        public string Key;
        public string CompletedAt;
    }

    enum CompletionKind
    {
        Run = 0,
        NativeSubagent = 1
    }

    struct CompletionCandidate
    {
        public CompletionKind Kind;
        public string Key;
        public string ProviderDisplayName;
        public string Preview;
        public string CompletedAt;
        public bool IsCodex;
        public bool HasAssistantMessage;
        public bool HasStreamingAssistant;
    }

    struct StandaloneEvent
    {
        public string ProviderDisplayName;
        public string Preview;
        public long ArrivedTicks;
    }

    struct HeldStandaloneEvent
    {
        public string ProviderDisplayName;
        public string Preview;
        public long ReleaseAtTicks;
    }

    struct DedupCredit
    {
        public string Preview;
        public long ExpiresAtTicks;
    }

    sealed class NativeSqlite
    {
        internal const int SQLITE_OK = 0;
        internal const int SQLITE_BUSY = 5;
        internal const int SQLITE_LOCKED = 6;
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
        internal static extern int sqlite3_bind_int64(IntPtr pStmt, int index, long value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_type(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long sqlite3_column_int64(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr sqlite3_column_text(IntPtr pStmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_bytes(IntPtr pStmt, int iCol);
    }

    sealed class SqliteSession : IDisposable
    {
        public IntPtr Db;
        public IntPtr StmtDataVersion;
        public IntPtr StmtCompletedRuns;
        public IntPtr StmtCompletedSubagents;
        public IntPtr StmtActiveCodex;
        public bool HasSubagentsTable;

        public void Dispose()
        {
            FinalizeStmt(ref StmtActiveCodex);
            FinalizeStmt(ref StmtCompletedSubagents);
            FinalizeStmt(ref StmtCompletedRuns);
            FinalizeStmt(ref StmtDataVersion);
            if (Db != IntPtr.Zero)
            {
                try { NativeSqlite.sqlite3_close_v2(Db); } catch { }
                Db = IntPtr.Zero;
            }
        }

        static void FinalizeStmt(ref IntPtr stmt)
        {
            if (stmt != IntPtr.Zero)
            {
                try { NativeSqlite.sqlite3_finalize(stmt); } catch { }
                stmt = IntPtr.Zero;
            }
        }
    }

    readonly Action<string, string> completed;
    readonly string t3StateDbPath;
    readonly string t3DataDir;
    readonly string t3StateDbFileName;
    readonly string codexHomeOverride;
    readonly Func<Action<string, string>, IDisposable> codexWatcherFactory;
    readonly bool dbExistedAtCtor;
    readonly string watcherStartUtcIso;

    readonly object sync = new object();
    readonly Queue<StandaloneEvent> standaloneQueue = new Queue<StandaloneEvent>();
    readonly AutoResetEvent wakeEvent = new AutoResetEvent(false);
    readonly Thread workerThread;

    IDisposable codexWatcher;
    FileSystemWatcher dbDirWatcher;
    volatile bool dbDirtyFlag = true;
    volatile bool sqliteDisabled;
    volatile bool disposed;

    // Worker-thread-only state (single-threaded access; no lock needed).
    SqliteSession sqliteSession;
    bool t3BaselineInitialized;
    long lastDataVersion = -1;
    string runWatermarkIso = string.Empty;
    string subagentWatermarkIso = string.Empty;
    readonly HashSet<string> seenRunIds = new HashSet<string>(StringComparer.Ordinal);
    readonly List<SeenEntry> seenRunOrder = new List<SeenEntry>();
    readonly HashSet<string> seenSubagentKeys = new HashSet<string>(StringComparer.Ordinal);
    readonly List<SeenEntry> seenSubagentOrder = new List<SeenEntry>();
    readonly Dictionary<string, long> missingAssistantFirstSeenTicks = new Dictionary<string, long>(StringComparer.Ordinal);
    readonly List<DedupCredit> recentT3CodexCredits = new List<DedupCredit>();
    readonly List<DedupCredit> recentStandaloneCredits = new List<DedupCredit>();
    readonly List<HeldStandaloneEvent> heldStandaloneEvents = new List<HeldStandaloneEvent>();

    public AgentCompletionWatcher(Action<string, string> completed)
        : this(completed, null, null, null)
    {
    }

    internal AgentCompletionWatcher(
        Action<string, string> completed,
        string t3StateDbPathOverride,
        string codexHomeOverride)
        : this(completed, t3StateDbPathOverride, codexHomeOverride, null)
    {
    }

    internal AgentCompletionWatcher(
        Action<string, string> completed,
        string t3StateDbPathOverride,
        string codexHomeOverride,
        Func<Action<string, string>, IDisposable> codexWatcherFactory)
    {
        if (completed == null)
        {
            throw new ArgumentNullException("completed");
        }

        this.completed = completed;
        this.codexHomeOverride = codexHomeOverride;
        this.codexWatcherFactory = codexWatcherFactory;

        t3StateDbPath = ResolveT3StateDbPath(t3StateDbPathOverride);
        t3DataDir = Path.GetDirectoryName(t3StateDbPath) ?? string.Empty;
        t3StateDbFileName = Path.GetFileName(t3StateDbPath) ?? "statev2.sqlite";
        watcherStartUtcIso = DateTime.UtcNow.AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        try
        {
            dbExistedAtCtor = File.Exists(t3StateDbPath);
        }
        catch
        {
            dbExistedAtCtor = false;
        }

        if (!dbExistedAtCtor)
        {
            runWatermarkIso = watcherStartUtcIso;
            subagentWatermarkIso = watcherStartUtcIso;
            t3BaselineInitialized = true;
        }
        else
        {
            CaptureBaselineBeforeWorkerStart();
        }

        TryStartDbDirWatcher();
        StartStandaloneCodexWatcher();

        workerThread = new Thread(WorkerLoop);
        workerThread.IsBackground = true;
        workerThread.Name = "AgentCompletionWatcher";
        workerThread.Start();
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

    static string ResolveT3StateDbPath(string overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath.Trim().Trim('"'));
        }
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.GetFullPath(Path.Combine(Path.Combine(Path.Combine(userProfile, ".t3"), "userdata"), "statev2.sqlite"));
    }

    void StartStandaloneCodexWatcher()
    {
        if (disposed)
        {
            return;
        }

        IDisposable created = null;
        try
        {
            if (codexWatcherFactory != null)
            {
                created = codexWatcherFactory(OnStandaloneCodexCompleted);
            }
            else
            {
                created = CreateCodexCompletionWatcherInstance();
            }
        }
        catch
        {
            created = null;
        }

        if (created == null)
        {
            return;
        }

        bool disposeImmediately = false;
        lock (sync)
        {
            if (disposed)
            {
                disposeImmediately = true;
            }
            else
            {
                codexWatcher = created;
            }
        }

        if (disposeImmediately)
        {
            try { created.Dispose(); } catch { }
        }
    }

    IDisposable CreateCodexCompletionWatcherInstance()
    {
        Type codexType = typeof(AgentCompletionWatcher).Assembly.GetType("CodexCompletionWatcher", false);
        if (codexType == null)
        {
            codexType = Type.GetType("CodexCompletionWatcher", false);
        }
        if (codexType == null)
        {
            return null;
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        Action<string, string> twoArgCb = OnStandaloneCodexCompleted;
        Action zeroArgCb = delegate { OnStandaloneCodexCompleted("Codex", string.Empty); };

        if (!string.IsNullOrWhiteSpace(codexHomeOverride))
        {
            ConstructorInfo ctor2Str = codexType.GetConstructor(flags, null, new Type[] { typeof(Action<string, string>), typeof(string) }, null);
            if (ctor2Str != null)
            {
                return ctor2Str.Invoke(new object[] { twoArgCb, codexHomeOverride }) as IDisposable;
            }

            ConstructorInfo ctor1Str = codexType.GetConstructor(flags, null, new Type[] { typeof(Action), typeof(string) }, null);
            if (ctor1Str != null)
            {
                return ctor1Str.Invoke(new object[] { zeroArgCb, codexHomeOverride }) as IDisposable;
            }
        }

        ConstructorInfo ctor2 = codexType.GetConstructor(flags, null, new Type[] { typeof(Action<string, string>) }, null);
        if (ctor2 != null)
        {
            return ctor2.Invoke(new object[] { twoArgCb }) as IDisposable;
        }

        ConstructorInfo ctor1 = codexType.GetConstructor(flags, null, new Type[] { typeof(Action) }, null);
        if (ctor1 != null)
        {
            return ctor1.Invoke(new object[] { zeroArgCb }) as IDisposable;
        }

        return null;
    }

    void OnStandaloneCodexCompleted(string providerDisplayName, string preview)
    {
        if (disposed)
        {
            return;
        }

        string normalizedProvider = string.IsNullOrWhiteSpace(providerDisplayName)
            ? "Codex"
            : ResolveProviderDisplayName(providerDisplayName, string.Empty);
        string safePreview = FormatSafePreview(preview);

        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            standaloneQueue.Enqueue(new StandaloneEvent
            {
                ProviderDisplayName = normalizedProvider,
                Preview = safePreview,
                ArrivedTicks = DateTime.UtcNow.Ticks
            });
        }

        SafeWake();
    }

    void TryStartDbDirWatcher()
    {
        if (disposed || dbDirWatcher != null || string.IsNullOrEmpty(t3DataDir) || !Directory.Exists(t3DataDir))
        {
            return;
        }

        FileSystemWatcher watcher = null;
        try
        {
            watcher = new FileSystemWatcher(t3DataDir, t3StateDbFileName + "*");
            watcher.IncludeSubdirectories = false;
            watcher.InternalBufferSize = FsWatcherBufferSize;
            watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
            watcher.Created += OnDbFileEvent;
            watcher.Changed += OnDbFileEvent;
            watcher.Renamed += OnDbFileRenamed;
            watcher.Error += OnDbWatcherError;
            watcher.EnableRaisingEvents = true;

            lock (sync)
            {
                if (disposed || dbDirWatcher != null)
                {
                    watcher.Dispose();
                    return;
                }
                dbDirWatcher = watcher;
            }
        }
        catch
        {
            if (watcher != null)
            {
                try { watcher.Dispose(); } catch { }
            }
        }
    }

    void OnDbFileEvent(object sender, FileSystemEventArgs e)
    {
        dbDirtyFlag = true;
        SafeWake();
    }

    void OnDbFileRenamed(object sender, RenamedEventArgs e)
    {
        dbDirtyFlag = true;
        SafeWake();
    }

    void OnDbWatcherError(object sender, ErrorEventArgs e)
    {
        FileSystemWatcher stale = null;
        lock (sync)
        {
            stale = dbDirWatcher;
            dbDirWatcher = null;
        }
        if (stale != null)
        {
            try { stale.Dispose(); } catch { }
        }
        dbDirtyFlag = true;
        SafeWake();
    }

    void SafeWake()
    {
        if (disposed)
        {
            return;
        }
        try
        {
            wakeEvent.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    void WorkerLoop()
    {
        try
        {
            while (!disposed)
            {
                TickOnce();

                if (disposed)
                {
                    break;
                }

                int waitMs = ComputeIdleWaitMs();
                try
                {
                    wakeEvent.WaitOne(waitMs);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
        finally
        {
            CloseSqliteSession();
            if (Thread.CurrentThread == workerThread)
            {
                try { wakeEvent.Dispose(); } catch { }
            }
        }
    }

    void TickOnce()
    {
        if (disposed)
        {
            return;
        }

        if (dbDirWatcher == null)
        {
            TryStartDbDirWatcher();
        }

        bool forcePoll = dbDirtyFlag;
        dbDirtyFlag = false;

        if (!sqliteDisabled)
        {
            PollT3Database(forcePoll);
        }

        if (disposed)
        {
            return;
        }

        DrainStandaloneQueue();
        FlushExpiredHeldStandaloneEvents();
    }

    int ComputeIdleWaitMs()
    {
        if (heldStandaloneEvents.Count > 0)
        {
            return HeldCodexPollMs;
        }
        if (missingAssistantFirstSeenTicks.Count > 0)
        {
            return StreamingRetryWaitMs;
        }
        if (sqliteSession != null)
        {
            return DbPollIdleMs;
        }
        return DbMissingPollMs;
    }

    void PollT3Database(bool forcePoll)
    {
        if (sqliteSession == null)
        {
            if (!File.Exists(t3StateDbPath))
            {
                return;
            }
            if (!TryOpenSqliteSession())
            {
                return;
            }
        }

        if (!File.Exists(t3StateDbPath))
        {
            CloseSqliteSession();
            return;
        }

        long dataVersion;
        if (!TryReadDataVersion(out dataVersion))
        {
            CloseSqliteSession();
            return;
        }

        bool versionChanged = dataVersion != lastDataVersion;
        bool hasPendingRetry = missingAssistantFirstSeenTicks.Count > 0;
        if (!versionChanged && !hasPendingRetry && !forcePoll)
        {
            return;
        }

        if (!t3BaselineInitialized)
        {
            if (!TryCaptureInitialBaseline())
            {
                CloseSqliteSession();
                dbDirtyFlag = true;
                return;
            }
            t3BaselineInitialized = true;
            lastDataVersion = dataVersion;
            return;
        }

        bool runsFatal;
        bool runsOk = PollCompletedRuns(out runsFatal);
        bool subagentsFatal = false;
        bool subagentsOk = true;
        if (!disposed && sqliteSession != null && sqliteSession.HasSubagentsTable)
        {
            subagentsOk = PollCompletedNativeSubagents(out subagentsFatal);
        }

        if (!runsOk || !subagentsOk)
        {
            dbDirtyFlag = true;
            if (runsFatal || subagentsFatal)
            {
                CloseSqliteSession();
            }
            return;
        }

        lastDataVersion = dataVersion;
    }

    void CaptureBaselineBeforeWorkerStart()
    {
        if (TryOpenSqliteSession())
        {
            if (TryCaptureInitialBaseline())
            {
                t3BaselineInitialized = true;
                return;
            }
            CloseSqliteSession();
        }
        // If the DB could not be baselined synchronously (e.g. transient lock or missing schema),
        // fall back to watcherStartUtcIso so events arriving after ctor are not lost.
        runWatermarkIso = watcherStartUtcIso;
        subagentWatermarkIso = watcherStartUtcIso;
        t3BaselineInitialized = true;
    }

    bool TryOpenSqliteSession()
    {
        SqliteSession session = new SqliteSession();
        try
        {
            IntPtr db;
            int rc = OpenReadOnlyUtf8(t3StateDbPath, out db);
            if (rc != NativeSqlite.SQLITE_OK || db == IntPtr.Zero)
            {
                if (db != IntPtr.Zero)
                {
                    try { NativeSqlite.sqlite3_close_v2(db); } catch { }
                }
                return false;
            }

            session.Db = db;
            NativeSqlite.sqlite3_busy_timeout(db, SqliteBusyTimeoutMs);

            bool hasRuns;
            bool hasMessages;
            bool hasProviderThreads;
            bool hasThreads;
            bool hasSubagents;
            if (!InspectSchemaTables(db, out hasRuns, out hasMessages, out hasProviderThreads, out hasThreads, out hasSubagents))
            {
                session.Dispose();
                return false;
            }

            if (!hasRuns || !hasMessages)
            {
                session.Dispose();
                return false;
            }

            session.HasSubagentsTable = hasSubagents;

            if (!PrepareStatement(db, "PRAGMA data_version;", out session.StmtDataVersion))
            {
                session.Dispose();
                return false;
            }

            string providerThreadJoin = hasProviderThreads
                ? "LEFT JOIN orchestration_v2_projection_provider_threads pt ON pt.provider_thread_id = r.provider_thread_id "
                : string.Empty;
            string providerThreadDriverExpr = hasProviderThreads
                ? "COALESCE(pt.driver, '')"
                : "''";
            string threadsJoin = hasThreads
                ? "LEFT JOIN orchestration_v2_projection_threads th ON th.thread_id = r.thread_id "
                : string.Empty;
            string deletedAtExpr = hasThreads
                ? "COALESCE(th.deleted_at, '')"
                : "''";

            string runsSql =
                "SELECT r.run_id, r.provider, " + providerThreadDriverExpr + ", COALESCE(r.completed_at, ''), " + deletedAtExpr + ", " +
                "(SELECT json_extract(m.payload_json, '$.text') " +
                " FROM orchestration_v2_projection_messages m " +
                " WHERE m.run_id = r.run_id AND m.role = 'assistant' AND m.streaming = 0 " +
                "   AND length(trim(COALESCE(json_extract(m.payload_json, '$.text'), ''))) > 0 " +
                " ORDER BY m.created_at DESC, m.rowid DESC LIMIT 1), " +
                "EXISTS(SELECT 1 FROM orchestration_v2_projection_messages m2 " +
                "       WHERE m2.run_id = r.run_id AND m2.role = 'assistant' AND m2.streaming = 0), " +
                "EXISTS(SELECT 1 FROM orchestration_v2_projection_messages m3 " +
                "       WHERE m3.run_id = r.run_id AND m3.role = 'assistant' AND m3.streaming = 1), " +
                "r.rowid " +
                "FROM orchestration_v2_projection_runs r " +
                providerThreadJoin +
                threadsJoin +
                "WHERE r.status = 'completed' " +
                "  AND (replace(COALESCE(r.completed_at, ''), ' ', 'T') > ?1 " +
                "       OR (replace(COALESCE(r.completed_at, ''), ' ', 'T') = ?1 AND r.rowid > ?2)) " +
                "ORDER BY replace(COALESCE(r.completed_at, ''), ' ', 'T') ASC, r.rowid ASC LIMIT " + QueryBatchLimit + ";";

            if (!PrepareStatement(db, runsSql, out session.StmtCompletedRuns))
            {
                session.Dispose();
                return false;
            }

            if (hasSubagents)
            {
                string subagentsSql =
                    "SELECT s.subagent_id, s.provider, COALESCE(s.driver, ''), COALESCE(s.completed_at, ''), " +
                    "(SELECT json_extract(m.payload_json, '$.text') " +
                    " FROM orchestration_v2_projection_messages m " +
                    " WHERE m.thread_id = s.child_thread_id AND m.role = 'assistant' AND m.streaming = 0 " +
                    "   AND length(trim(COALESCE(json_extract(m.payload_json, '$.text'), ''))) > 0 " +
                    " ORDER BY m.created_at DESC, m.rowid DESC LIMIT 1), " +
                    "json_extract(s.payload_json, '$.result'), " +
                    "s.rowid " +
                    "FROM orchestration_v2_projection_subagents s " +
                    "WHERE s.origin = 'provider_native' " +
                    "  AND s.status IN ('completed', 'idle') " +
                    "  AND s.completed_at IS NOT NULL " +
                    "  AND (replace(s.completed_at, ' ', 'T') > ?1 " +
                    "       OR (replace(s.completed_at, ' ', 'T') = ?1 AND s.rowid > ?2)) " +
                    "  AND (s.child_thread_id IS NULL " +
                    "       OR NOT EXISTS(SELECT 1 FROM orchestration_v2_projection_runs r WHERE r.thread_id = s.child_thread_id)) " +
                    "ORDER BY replace(s.completed_at, ' ', 'T') ASC, s.rowid ASC LIMIT " + QueryBatchLimit + ";";

                if (!PrepareStatement(db, subagentsSql, out session.StmtCompletedSubagents))
                {
                    session.HasSubagentsTable = false;
                }
            }

            string activeCodexSql = hasProviderThreads
                ? "SELECT EXISTS(" +
                  "  SELECT 1 FROM orchestration_v2_projection_runs r " +
                  "  LEFT JOIN orchestration_v2_projection_provider_threads pt ON pt.provider_thread_id = r.provider_thread_id " +
                  "  WHERE r.status IN ('queued', 'preparing', 'starting', 'running', 'waiting') " +
                  "    AND (lower(r.provider) LIKE 'codex%' OR lower(COALESCE(pt.driver, '')) = 'codex')" +
                  ");"
                : "SELECT EXISTS(" +
                  "  SELECT 1 FROM orchestration_v2_projection_runs r " +
                  "  WHERE r.status IN ('queued', 'preparing', 'starting', 'running', 'waiting') " +
                  "    AND lower(r.provider) LIKE 'codex%'" +
                  ");";

            PrepareStatement(db, activeCodexSql, out session.StmtActiveCodex);

            sqliteSession = session;
            lastDataVersion = -1;
            return true;
        }
        catch (DllNotFoundException)
        {
            sqliteDisabled = true;
            session.Dispose();
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            sqliteDisabled = true;
            session.Dispose();
            return false;
        }
        catch
        {
            session.Dispose();
            return false;
        }
    }

    void CloseSqliteSession()
    {
        if (sqliteSession != null)
        {
            sqliteSession.Dispose();
            sqliteSession = null;
        }
        lastDataVersion = -1;
    }

    static bool InspectSchemaTables(
        IntPtr db,
        out bool hasRuns,
        out bool hasMessages,
        out bool hasProviderThreads,
        out bool hasThreads,
        out bool hasSubagents)
    {
        hasRuns = false;
        hasMessages = false;
        hasProviderThreads = false;
        hasThreads = false;
        hasSubagents = false;

        IntPtr stmt;
        if (!PrepareStatement(db, "SELECT name FROM sqlite_master WHERE type='table';", out stmt))
        {
            return false;
        }

        try
        {
            while (true)
            {
                int rc = NativeSqlite.sqlite3_step(stmt);
                if (rc == NativeSqlite.SQLITE_DONE)
                {
                    return true;
                }
                if (rc != NativeSqlite.SQLITE_ROW)
                {
                    return false;
                }
                string name = ReadColumnText(stmt, 0);
                if (string.Equals(name, "orchestration_v2_projection_runs", StringComparison.OrdinalIgnoreCase)) hasRuns = true;
                else if (string.Equals(name, "orchestration_v2_projection_messages", StringComparison.OrdinalIgnoreCase)) hasMessages = true;
                else if (string.Equals(name, "orchestration_v2_projection_provider_threads", StringComparison.OrdinalIgnoreCase)) hasProviderThreads = true;
                else if (string.Equals(name, "orchestration_v2_projection_threads", StringComparison.OrdinalIgnoreCase)) hasThreads = true;
                else if (string.Equals(name, "orchestration_v2_projection_subagents", StringComparison.OrdinalIgnoreCase)) hasSubagents = true;
            }
        }
        finally
        {
            NativeSqlite.sqlite3_finalize(stmt);
        }
    }

    bool TryReadDataVersion(out long dataVersion)
    {
        dataVersion = -1;
        if (sqliteSession == null || sqliteSession.StmtDataVersion == IntPtr.Zero)
        {
            return false;
        }

        IntPtr stmt = sqliteSession.StmtDataVersion;
        NativeSqlite.sqlite3_reset(stmt);
        int rc = NativeSqlite.sqlite3_step(stmt);
        if (rc == NativeSqlite.SQLITE_ROW)
        {
            dataVersion = NativeSqlite.sqlite3_column_int64(stmt, 0);
            NativeSqlite.sqlite3_reset(stmt);
            return true;
        }
        NativeSqlite.sqlite3_reset(stmt);
        return false;
    }

    bool TryCaptureInitialBaseline()
    {
        IntPtr db = sqliteSession.Db;

        IntPtr runStmt;
        string runSeedSql =
            "SELECT run_id, COALESCE(completed_at, '') " +
            "FROM orchestration_v2_projection_runs " +
            "WHERE status = 'completed' " +
            "ORDER BY replace(COALESCE(completed_at, ''), ' ', 'T') DESC, rowid DESC LIMIT " + BaselineRunSeedLimit + ";";

        if (!PrepareStatement(db, runSeedSql, out runStmt))
        {
            return false;
        }

        string oldestRunTs = null;
        int seededRunCount = 0;
        try
        {
            while (true)
            {
                int rc = NativeSqlite.sqlite3_step(runStmt);
                if (rc == NativeSqlite.SQLITE_DONE)
                {
                    break;
                }
                if (rc != NativeSqlite.SQLITE_ROW)
                {
                    return false;
                }
                seededRunCount++;
                string runId = ReadColumnText(runStmt, 0);
                string completedAt = ReadColumnText(runStmt, 1);
                if (!string.IsNullOrEmpty(runId))
                {
                    RecordSeenRun(runId, completedAt);
                }
                if (!string.IsNullOrEmpty(completedAt))
                {
                    oldestRunTs = NormalizeTimestamp(completedAt);
                }
            }
        }
        finally
        {
            NativeSqlite.sqlite3_finalize(runStmt);
        }

        if (seededRunCount >= BaselineRunSeedLimit && !string.IsNullOrEmpty(oldestRunTs))
        {
            if (!SeedTiedBaselineRows(
                db,
                "SELECT run_id, COALESCE(completed_at, '') FROM orchestration_v2_projection_runs " +
                "WHERE status = 'completed' AND replace(COALESCE(completed_at, ''), ' ', 'T') = ?1 " +
                "LIMIT " + (SeenRunCap - BaselineRunSeedLimit) + ";",
                oldestRunTs,
                true))
            {
                return false;
            }
        }

        runWatermarkIso = string.IsNullOrEmpty(oldestRunTs) ? watcherStartUtcIso : oldestRunTs;

        if (sqliteSession.HasSubagentsTable)
        {
            IntPtr subStmt;
            string subSeedSql =
                "SELECT subagent_id, COALESCE(completed_at, '') " +
                "FROM orchestration_v2_projection_subagents " +
                "WHERE origin = 'provider_native' AND status IN ('completed', 'idle') AND completed_at IS NOT NULL " +
                "ORDER BY replace(completed_at, ' ', 'T') DESC, rowid DESC LIMIT " + BaselineRunSeedLimit + ";";

            if (PrepareStatement(db, subSeedSql, out subStmt))
            {
                string oldestSubTs = null;
                int seededSubCount = 0;
                try
                {
                    while (true)
                    {
                        int rc = NativeSqlite.sqlite3_step(subStmt);
                        if (rc == NativeSqlite.SQLITE_DONE)
                        {
                            break;
                        }
                        if (rc != NativeSqlite.SQLITE_ROW)
                        {
                            break;
                        }
                        seededSubCount++;
                        string subId = ReadColumnText(subStmt, 0);
                        string completedAt = ReadColumnText(subStmt, 1);
                        if (!string.IsNullOrEmpty(subId) && !string.IsNullOrEmpty(completedAt))
                        {
                            RecordSeenSubagent(subId + "|" + completedAt, completedAt);
                            oldestSubTs = NormalizeTimestamp(completedAt);
                        }
                    }
                }
                finally
                {
                    NativeSqlite.sqlite3_finalize(subStmt);
                }

                if (seededSubCount >= BaselineRunSeedLimit && !string.IsNullOrEmpty(oldestSubTs))
                {
                    SeedTiedBaselineRows(
                        db,
                        "SELECT subagent_id, COALESCE(completed_at, '') FROM orchestration_v2_projection_subagents " +
                        "WHERE origin = 'provider_native' AND status IN ('completed', 'idle') " +
                        "  AND replace(COALESCE(completed_at, ''), ' ', 'T') = ?1 " +
                        "LIMIT " + (SeenSubagentCap - BaselineRunSeedLimit) + ";",
                        oldestSubTs,
                        false);
                }

                subagentWatermarkIso = string.IsNullOrEmpty(oldestSubTs) ? watcherStartUtcIso : oldestSubTs;
            }
        }

        return true;
    }

    bool SeedTiedBaselineRows(IntPtr db, string sql, string tiedTs, bool isRuns)
    {
        IntPtr stmt;
        if (!PrepareStatement(db, sql, out stmt))
        {
            return false;
        }
        try
        {
            BindTextUtf8(stmt, 1, tiedTs);
            while (true)
            {
                int rc = NativeSqlite.sqlite3_step(stmt);
                if (rc == NativeSqlite.SQLITE_DONE)
                {
                    return true;
                }
                if (rc != NativeSqlite.SQLITE_ROW)
                {
                    return false;
                }
                string id = ReadColumnText(stmt, 0);
                string completedAt = ReadColumnText(stmt, 1);
                if (isRuns)
                {
                    if (!string.IsNullOrEmpty(id))
                    {
                        RecordSeenRun(id, completedAt);
                    }
                }
                else if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(completedAt))
                {
                    RecordSeenSubagent(id + "|" + completedAt, completedAt);
                }
            }
        }
        finally
        {
            NativeSqlite.sqlite3_finalize(stmt);
        }
    }

    bool PollCompletedRuns(out bool fatalError)
    {
        fatalError = false;
        string cursorTs = runWatermarkIso ?? string.Empty;
        long cursorRowId = 0;
        string deferredEarliestTs = null;
        int totalRows = 0;

        for (int pass = 0; pass < MaxBatchesPerTick; pass++)
        {
            if (disposed)
            {
                return true;
            }

            bool hasMore;
            int batchRows;
            if (!PollCompletedRunsBatch(ref cursorTs, ref cursorRowId, ref deferredEarliestTs, out hasMore, out batchRows, out fatalError))
            {
                return false;
            }

            totalRows += batchRows;
            if (!hasMore)
            {
                break;
            }
        }

        if (totalRows >= QueryBatchLimit)
        {
            string candidate = cursorTs;
            if (deferredEarliestTs != null &&
                (string.IsNullOrEmpty(candidate) || string.CompareOrdinal(deferredEarliestTs, candidate) < 0))
            {
                candidate = deferredEarliestTs;
            }
            if (!string.IsNullOrEmpty(candidate) && string.CompareOrdinal(candidate, runWatermarkIso) > 0)
            {
                runWatermarkIso = candidate;
            }
        }

        return true;
    }

    bool PollCompletedRunsBatch(
        ref string cursorTs,
        ref long cursorRowId,
        ref string deferredEarliestTs,
        out bool hasMore,
        out int rowCount,
        out bool fatalError)
    {
        hasMore = false;
        rowCount = 0;
        fatalError = false;

        if (sqliteSession == null || sqliteSession.StmtCompletedRuns == IntPtr.Zero)
        {
            fatalError = true;
            return false;
        }

        List<CompletionCandidate> batch = new List<CompletionCandidate>();
        long nowTicks = DateTime.UtcNow.Ticks;

        IntPtr stmt = sqliteSession.StmtCompletedRuns;
        NativeSqlite.sqlite3_reset(stmt);
        NativeSqlite.sqlite3_clear_bindings(stmt);
        BindTextUtf8(stmt, 1, cursorTs ?? string.Empty);
        NativeSqlite.sqlite3_bind_int64(stmt, 2, cursorRowId);

        string lastRowCompletedAt = cursorTs ?? string.Empty;
        long lastRowId = cursorRowId;

        while (true)
        {
            int rc = NativeSqlite.sqlite3_step(stmt);
            if (rc == NativeSqlite.SQLITE_DONE)
            {
                break;
            }
            if (rc != NativeSqlite.SQLITE_ROW)
            {
                fatalError = rc != NativeSqlite.SQLITE_BUSY && rc != NativeSqlite.SQLITE_LOCKED;
                NativeSqlite.sqlite3_reset(stmt);
                return false;
            }

            rowCount++;
            string runId = ReadColumnText(stmt, 0);
            string provider = ReadColumnText(stmt, 1);
            string driver = ReadColumnText(stmt, 2);
            string completedAt = ReadColumnText(stmt, 3);
            string deletedAt = ReadColumnText(stmt, 4);
            string rawText = ReadColumnText(stmt, 5);
            bool hasAssistantMsg = NativeSqlite.sqlite3_column_int64(stmt, 6) != 0;
            bool hasStreaming = NativeSqlite.sqlite3_column_int64(stmt, 7) != 0;
            lastRowId = NativeSqlite.sqlite3_column_int64(stmt, 8);
            lastRowCompletedAt = NormalizeTimestamp(completedAt);

            if (string.IsNullOrEmpty(runId) || seenRunIds.Contains(runId))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(deletedAt))
            {
                RecordSeenRun(runId, completedAt);
                missingAssistantFirstSeenTicks.Remove(runId);
                continue;
            }

            string displayProvider = ResolveProviderDisplayName(provider, driver);
            bool isCodex = string.Equals(displayProvider, "Codex", StringComparison.Ordinal);

            batch.Add(new CompletionCandidate
            {
                Kind = CompletionKind.Run,
                Key = runId,
                ProviderDisplayName = displayProvider,
                Preview = FormatSafePreview(rawText),
                CompletedAt = completedAt,
                IsCodex = isCodex,
                HasAssistantMessage = hasAssistantMsg,
                HasStreamingAssistant = hasStreaming
            });
        }

        NativeSqlite.sqlite3_reset(stmt);

        for (int i = 0; i < batch.Count; i++)
        {
            CompletionCandidate item = batch[i];
            if (item.HasStreamingAssistant)
            {
                long firstSeen;
                if (!missingAssistantFirstSeenTicks.TryGetValue(item.Key, out firstSeen))
                {
                    missingAssistantFirstSeenTicks[item.Key] = nowTicks;
                    RecordDeferredTimestamp(item.CompletedAt, ref deferredEarliestTs);
                    continue;
                }
                if (nowTicks - firstSeen < TimeSpan.FromMilliseconds(StreamingAssistantGraceMs).Ticks)
                {
                    RecordDeferredTimestamp(item.CompletedAt, ref deferredEarliestTs);
                    continue;
                }
                missingAssistantFirstSeenTicks.Remove(item.Key);
                RecordSeenRun(item.Key, item.CompletedAt);
                if (item.HasAssistantMessage)
                {
                    EmitT3Completion(item);
                }
                continue;
            }

            if (!item.HasAssistantMessage)
            {
                long firstSeen;
                if (!missingAssistantFirstSeenTicks.TryGetValue(item.Key, out firstSeen))
                {
                    missingAssistantFirstSeenTicks[item.Key] = nowTicks;
                    RecordDeferredTimestamp(item.CompletedAt, ref deferredEarliestTs);
                    continue;
                }
                if (nowTicks - firstSeen < TimeSpan.FromMilliseconds(MissingAssistantGraceMs).Ticks)
                {
                    RecordDeferredTimestamp(item.CompletedAt, ref deferredEarliestTs);
                    continue;
                }
                missingAssistantFirstSeenTicks.Remove(item.Key);
                RecordSeenRun(item.Key, item.CompletedAt);
                continue;
            }

            missingAssistantFirstSeenTicks.Remove(item.Key);
            RecordSeenRun(item.Key, item.CompletedAt);
            EmitT3Completion(item);
        }

        if (rowCount >= QueryBatchLimit)
        {
            cursorTs = lastRowCompletedAt;
            cursorRowId = lastRowId;
            hasMore = true;
        }
        return true;
    }

    static void RecordDeferredTimestamp(string completedAt, ref string deferredEarliestTs)
    {
        string norm = NormalizeTimestamp(completedAt);
        if (deferredEarliestTs == null || string.CompareOrdinal(norm, deferredEarliestTs) < 0)
        {
            deferredEarliestTs = norm;
        }
    }

    bool PollCompletedNativeSubagents(out bool fatalError)
    {
        fatalError = false;
        string cursorTs = subagentWatermarkIso ?? string.Empty;
        long cursorRowId = 0;
        int totalRows = 0;

        for (int pass = 0; pass < MaxBatchesPerTick; pass++)
        {
            if (disposed)
            {
                return true;
            }

            bool hasMore;
            int batchRows;
            if (!PollCompletedNativeSubagentsBatch(ref cursorTs, ref cursorRowId, out hasMore, out batchRows, out fatalError))
            {
                return false;
            }

            totalRows += batchRows;
            if (!hasMore)
            {
                break;
            }
        }

        if (totalRows >= QueryBatchLimit && !string.IsNullOrEmpty(cursorTs) &&
            string.CompareOrdinal(cursorTs, subagentWatermarkIso) > 0)
        {
            subagentWatermarkIso = cursorTs;
        }

        return true;
    }

    bool PollCompletedNativeSubagentsBatch(
        ref string cursorTs,
        ref long cursorRowId,
        out bool hasMore,
        out int rowCount,
        out bool fatalError)
    {
        hasMore = false;
        rowCount = 0;
        fatalError = false;

        if (sqliteSession == null || sqliteSession.StmtCompletedSubagents == IntPtr.Zero)
        {
            fatalError = true;
            return false;
        }

        List<CompletionCandidate> batch = new List<CompletionCandidate>();

        IntPtr stmt = sqliteSession.StmtCompletedSubagents;
        NativeSqlite.sqlite3_reset(stmt);
        NativeSqlite.sqlite3_clear_bindings(stmt);
        BindTextUtf8(stmt, 1, cursorTs ?? string.Empty);
        NativeSqlite.sqlite3_bind_int64(stmt, 2, cursorRowId);

        string lastRowCompletedAt = cursorTs ?? string.Empty;
        long lastRowId = cursorRowId;

        while (true)
        {
            int rc = NativeSqlite.sqlite3_step(stmt);
            if (rc == NativeSqlite.SQLITE_DONE)
            {
                break;
            }
            if (rc != NativeSqlite.SQLITE_ROW)
            {
                fatalError = rc != NativeSqlite.SQLITE_BUSY && rc != NativeSqlite.SQLITE_LOCKED;
                NativeSqlite.sqlite3_reset(stmt);
                return false;
            }

            rowCount++;
            string subId = ReadColumnText(stmt, 0);
            string provider = ReadColumnText(stmt, 1);
            string driver = ReadColumnText(stmt, 2);
            string completedAt = ReadColumnText(stmt, 3);
            string msgText = ReadColumnText(stmt, 4);
            string resultText = ReadColumnText(stmt, 5);
            lastRowId = NativeSqlite.sqlite3_column_int64(stmt, 6);
            lastRowCompletedAt = NormalizeTimestamp(completedAt);

            if (string.IsNullOrEmpty(subId) || string.IsNullOrEmpty(completedAt))
            {
                continue;
            }

            string key = subId + "|" + completedAt;
            if (seenSubagentKeys.Contains(key))
            {
                continue;
            }

            string chosenText = !string.IsNullOrWhiteSpace(msgText) ? msgText : resultText;
            string displayProvider = ResolveProviderDisplayName(provider, driver);

            batch.Add(new CompletionCandidate
            {
                Kind = CompletionKind.NativeSubagent,
                Key = key,
                ProviderDisplayName = displayProvider,
                Preview = FormatSafePreview(chosenText),
                CompletedAt = completedAt,
                IsCodex = string.Equals(displayProvider, "Codex", StringComparison.Ordinal),
                HasAssistantMessage = true,
                HasStreamingAssistant = false
            });
        }

        NativeSqlite.sqlite3_reset(stmt);

        for (int i = 0; i < batch.Count; i++)
        {
            CompletionCandidate item = batch[i];
            RecordSeenSubagent(item.Key, item.CompletedAt);
            EmitT3Completion(item);
        }

        if (rowCount >= QueryBatchLimit)
        {
            cursorTs = lastRowCompletedAt;
            cursorRowId = lastRowId;
            hasMore = true;
        }
        return true;
    }

    void EmitT3Completion(CompletionCandidate item)
    {
        if (disposed)
        {
            return;
        }

        long nowTicks = DateTime.UtcNow.Ticks;
        if (item.IsCodex)
        {
            PruneExpiredCredits(nowTicks);

            // 1. If a standalone Codex event is currently held waiting on this T3 run, consume it.
            int heldIdx = FindMatchingHeldEvent(item.Preview);
            if (heldIdx >= 0)
            {
                HeldStandaloneEvent held = heldStandaloneEvents[heldIdx];
                heldStandaloneEvents.RemoveAt(heldIdx);
                string finalPreview = !string.IsNullOrEmpty(item.Preview) ? item.Preview : held.Preview;
                InvokeCompleted(item.ProviderDisplayName, finalPreview);
                return;
            }

            // 2. If standalone Codex already emitted this completion ahead of T3 projection, suppress duplicate.
            int emittedIdx = FindMatchingCredit(recentStandaloneCredits, item.Preview, false);
            if (emittedIdx >= 0)
            {
                recentStandaloneCredits.RemoveAt(emittedIdx);
                return;
            }

            // 3. Emit now and record credit so subsequent CodexCompletionWatcher notification is deduped.
            AddCredit(recentT3CodexCredits, item.Preview, nowTicks + TimeSpan.FromMilliseconds(T3CodexCreditTtlMs).Ticks);
        }

        InvokeCompleted(item.ProviderDisplayName, item.Preview);
    }

    void DrainStandaloneQueue()
    {
        while (!disposed)
        {
            StandaloneEvent ev;
            lock (sync)
            {
                if (standaloneQueue.Count == 0)
                {
                    break;
                }
                ev = standaloneQueue.Dequeue();
            }

            long nowTicks = DateTime.UtcNow.Ticks;
            PruneExpiredCredits(nowTicks);

            int t3Idx = FindMatchingCredit(recentT3CodexCredits, ev.Preview, true);
            if (t3Idx >= 0)
            {
                recentT3CodexCredits.RemoveAt(t3Idx);
                continue;
            }

            if (HasActiveT3CodexWork())
            {
                heldStandaloneEvents.Add(new HeldStandaloneEvent
                {
                    ProviderDisplayName = ev.ProviderDisplayName,
                    Preview = ev.Preview,
                    ReleaseAtTicks = ev.ArrivedTicks + TimeSpan.FromMilliseconds(CodexHoldWindowMs).Ticks
                });
                continue;
            }

            if (!string.IsNullOrEmpty(ev.Preview))
            {
                AddCredit(recentStandaloneCredits, ev.Preview, nowTicks + TimeSpan.FromMilliseconds(StandaloneEmittedCreditTtlMs).Ticks);
            }
            InvokeCompleted(ev.ProviderDisplayName, ev.Preview);
        }
    }

    void FlushExpiredHeldStandaloneEvents()
    {
        if (heldStandaloneEvents.Count == 0)
        {
            return;
        }

        long nowTicks = DateTime.UtcNow.Ticks;
        PruneExpiredCredits(nowTicks);

        for (int i = 0; i < heldStandaloneEvents.Count; )
        {
            HeldStandaloneEvent held = heldStandaloneEvents[i];
            if (nowTicks < held.ReleaseAtTicks)
            {
                i++;
                continue;
            }

            heldStandaloneEvents.RemoveAt(i);

            int t3Idx = FindMatchingCredit(recentT3CodexCredits, held.Preview, true);
            if (t3Idx >= 0)
            {
                recentT3CodexCredits.RemoveAt(t3Idx);
                continue;
            }

            if (!string.IsNullOrEmpty(held.Preview))
            {
                AddCredit(recentStandaloneCredits, held.Preview, nowTicks + TimeSpan.FromMilliseconds(StandaloneEmittedCreditTtlMs).Ticks);
            }
            InvokeCompleted(held.ProviderDisplayName, held.Preview);
        }
    }

    bool HasActiveT3CodexWork()
    {
        if (sqliteSession == null || sqliteSession.StmtActiveCodex == IntPtr.Zero)
        {
            return false;
        }

        IntPtr stmt = sqliteSession.StmtActiveCodex;
        NativeSqlite.sqlite3_reset(stmt);
        int rc = NativeSqlite.sqlite3_step(stmt);
        bool active = rc == NativeSqlite.SQLITE_ROW && NativeSqlite.sqlite3_column_int64(stmt, 0) != 0;
        NativeSqlite.sqlite3_reset(stmt);
        return active;
    }

    void InvokeCompleted(string providerDisplayName, string preview)
    {
        if (disposed)
        {
            return;
        }
        try
        {
            completed(providerDisplayName, preview ?? string.Empty);
        }
        catch
        {
        }
    }

    static string NormalizeTimestamp(string ts)
    {
        return string.IsNullOrEmpty(ts) ? string.Empty : ts.Replace(' ', 'T');
    }

    void RecordSeenRun(string runId, string completedAt)
    {
        RecordSeenBounded(runId, NormalizeTimestamp(completedAt), seenRunIds, seenRunOrder, SeenRunCap, ref runWatermarkIso);
    }

    void RecordSeenSubagent(string key, string completedAt)
    {
        RecordSeenBounded(key, NormalizeTimestamp(completedAt), seenSubagentKeys, seenSubagentOrder, SeenSubagentCap, ref subagentWatermarkIso);
    }

    static void RecordSeenBounded(
        string key,
        string normalizedTs,
        HashSet<string> set,
        List<SeenEntry> order,
        int cap,
        ref string watermarkIso)
    {
        if (!set.Add(key))
        {
            return;
        }
        order.Add(new SeenEntry { Key = key, CompletedAt = normalizedTs });
        if (order.Count <= cap)
        {
            return;
        }

        int targetRemove = order.Count - SeenRunRetainCount;
        string advanceTs = null;
        for (int i = targetRemove; i < order.Count; i++)
        {
            string ts = order[i].CompletedAt;
            if (!string.IsNullOrEmpty(ts) && (advanceTs == null || string.CompareOrdinal(ts, advanceTs) < 0))
            {
                advanceTs = ts;
            }
        }
        if (string.IsNullOrEmpty(advanceTs))
        {
            return;
        }

        for (int i = order.Count - 1; i >= 0; i--)
        {
            string entryTs = order[i].CompletedAt;
            if (!string.IsNullOrEmpty(entryTs) && string.CompareOrdinal(entryTs, advanceTs) < 0)
            {
                set.Remove(order[i].Key);
                order.RemoveAt(i);
            }
        }

        if (string.IsNullOrEmpty(watermarkIso) || string.CompareOrdinal(advanceTs, watermarkIso) > 0)
        {
            watermarkIso = advanceTs;
        }
    }

    void PruneExpiredCredits(long nowTicks)
    {
        PruneList(recentT3CodexCredits, nowTicks);
        PruneList(recentStandaloneCredits, nowTicks);
    }

    static void PruneList(List<DedupCredit> list, long nowTicks)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].ExpiresAtTicks <= nowTicks)
            {
                list.RemoveAt(i);
            }
        }
    }

    static void AddCredit(List<DedupCredit> list, string preview, long expiresAtTicks)
    {
        if (list.Count >= MaxDedupCredits)
        {
            list.RemoveAt(0);
        }
        list.Add(new DedupCredit
        {
            Preview = preview ?? string.Empty,
            ExpiresAtTicks = expiresAtTicks
        });
    }

    int FindMatchingHeldEvent(string t3Preview)
    {
        if (heldStandaloneEvents.Count == 0)
        {
            return -1;
        }
        for (int i = 0; i < heldStandaloneEvents.Count; i++)
        {
            if (PreviewsMatch(t3Preview, heldStandaloneEvents[i].Preview))
            {
                return i;
            }
        }
        for (int i = 0; i < heldStandaloneEvents.Count; i++)
        {
            if (string.IsNullOrEmpty(heldStandaloneEvents[i].Preview) || string.IsNullOrEmpty(t3Preview))
            {
                return i;
            }
        }
        return -1;
    }

    static int FindMatchingCredit(List<DedupCredit> credits, string preview, bool allowEmptyWildcard)
    {
        for (int i = 0; i < credits.Count; i++)
        {
            if (PreviewsMatch(preview, credits[i].Preview))
            {
                return i;
            }
        }
        if (allowEmptyWildcard && string.IsNullOrEmpty(preview) && credits.Count > 0)
        {
            return 0;
        }
        return -1;
    }

    static bool PreviewsMatch(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }
        string sa = StripTrailingEllipsis(a);
        string sb = StripTrailingEllipsis(b);
        int minLen = Math.Min(sa.Length, sb.Length);
        if (minLen < 20)
        {
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }
        return sa.StartsWith(sb, StringComparison.Ordinal) || sb.StartsWith(sa, StringComparison.Ordinal);
    }

    static string StripTrailingEllipsis(string s)
    {
        if (s.EndsWith("...", StringComparison.Ordinal))
        {
            return s.Substring(0, s.Length - 3).TrimEnd();
        }
        return s;
    }

    internal static string ResolveProviderDisplayName(string provider, string driver)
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

    internal static string FormatSafePreview(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        string cleaned = rawText;
        if (cleaned.IndexOf('<') >= 0)
        {
            cleaned = ThinkBlockRegex.Replace(cleaned, " ");
            cleaned = UnclosedThinkRegex.Replace(cleaned, string.Empty);
        }

        if (cleaned.Length > MaxRedactionInputLength)
        {
            cleaned = cleaned.Substring(0, MaxRedactionInputLength);
        }

        cleaned = PemKeyRegex.Replace(cleaned, "[REDACTED]");
        cleaned = UrlCredsRegex.Replace(cleaned, "$1[REDACTED]@");
        cleaned = BearerAuthRegex.Replace(cleaned, "$1 [REDACTED]");
        cleaned = TokenPrefixRegex.Replace(cleaned, "[REDACTED]");
        cleaned = JwtRegex.Replace(cleaned, "[REDACTED]");
        cleaned = KeyValueSecretRegex.Replace(cleaned, "$1$2[REDACTED]");

        cleaned = StripControlChars(cleaned);
        cleaned = MultiWhitespaceRegex.Replace(cleaned, " ").Trim();
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        if (cleaned.Length <= MaxPreviewLength)
        {
            return cleaned;
        }

        int cut = MaxPreviewLength - 3;
        if (cut > 0 && char.IsHighSurrogate(cleaned[cut - 1]))
        {
            cut--;
        }

        int space = cleaned.LastIndexOf(' ', cut);
        if (space >= PreviewWordBreakFloor)
        {
            cut = space;
        }

        return cleaned.Substring(0, cut).TrimEnd() + "...";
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

    static bool PrepareStatement(IntPtr db, string sql, out IntPtr stmt)
    {
        stmt = IntPtr.Zero;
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
            if (rc != NativeSqlite.SQLITE_OK)
            {
                if (stmt != IntPtr.Zero)
                {
                    try { NativeSqlite.sqlite3_finalize(stmt); } catch { }
                    stmt = IntPtr.Zero;
                }
                return false;
            }
            return stmt != IntPtr.Zero;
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

    static byte[] ToNullTerminatedUtf8(string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[] buf = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, buf, 0);
        return buf;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        IDisposable codex;
        FileSystemWatcher watcher;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            codex = codexWatcher;
            codexWatcher = null;
            watcher = dbDirWatcher;
            dbDirWatcher = null;
        }

        if (watcher != null)
        {
            try { watcher.EnableRaisingEvents = false; } catch { }
            try { watcher.Dispose(); } catch { }
        }

        if (codex != null)
        {
            try { codex.Dispose(); } catch { }
        }

        try { wakeEvent.Set(); } catch { }

        if (workerThread != null && Thread.CurrentThread != workerThread)
        {
            try { workerThread.Join(DisposeJoinMs); } catch { }
        }
    }
}
