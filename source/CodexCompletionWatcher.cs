using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

internal sealed class CodexCompletionWatcher : IDisposable
{
    const int ReadChunkSize = 16384;
    const int MaxBytesPerFileTurn = 262144;
    const int WatcherBufferSize = 65536;
    const int BootstrapPollMs = 250;
    const int PartialLinePollMs = 100;
    const int ActiveHandlePollMs = 200;
    const int MaxActiveWatchFiles = 32;
    const int ActiveWatchIdleMinutes = 15;
    const int RecentBaselineMinutes = 30;
    const int RetryWaitMs = 100;
    const int MaxRetryCount = 5;
    const int DisposeJoinMs = 2000;
    const int CaptureCapacity = 32;

    static readonly byte[] KeyType = Encoding.ASCII.GetBytes("type");
    static readonly byte[] KeyPayload = Encoding.ASCII.GetBytes("payload");
    static readonly byte[] KeyStatus = Encoding.ASCII.GetBytes("status");
    static readonly byte[] KeyOutcome = Encoding.ASCII.GetBytes("outcome");
    static readonly byte[] KeyError = Encoding.ASCII.GetBytes("error");
    static readonly byte[] KeyCanceled = Encoding.ASCII.GetBytes("canceled");
    static readonly byte[] KeyCancelled = Encoding.ASCII.GetBytes("cancelled");
    static readonly byte[] KeyAborted = Encoding.ASCII.GetBytes("aborted");
    static readonly byte[] KeyFailed = Encoding.ASCII.GetBytes("failed");
    static readonly byte[] KeyReason = Encoding.ASCII.GetBytes("reason");

    static readonly byte[] ValEventMsg = Encoding.ASCII.GetBytes("event_msg");
    static readonly byte[] ValTaskComplete = Encoding.ASCII.GetBytes("task_complete");

    static readonly byte[][] FailureStatusValues = new byte[][]
    {
        Encoding.ASCII.GetBytes("failed"),
        Encoding.ASCII.GetBytes("failure"),
        Encoding.ASCII.GetBytes("error"),
        Encoding.ASCII.GetBytes("errored"),
        Encoding.ASCII.GetBytes("canceled"),
        Encoding.ASCII.GetBytes("cancelled"),
        Encoding.ASCII.GetBytes("aborted"),
        Encoding.ASCII.GetBytes("interrupted"),
        Encoding.ASCII.GetBytes("timeout"),
        Encoding.ASCII.GetBytes("timed_out"),
        Encoding.ASCII.GetBytes("rejected")
    };

    enum KeyKind
    {
        None = 0,
        Type,
        Payload,
        Status,
        Outcome,
        Error,
        CanceledFlag,
        Reason
    }

    enum StringRole
    {
        Skip = 0,
        Key,
        Value
    }

    enum JsonState
    {
        LineStart = 0,
        ExpectKeyOrEnd,
        AfterKey,
        ExpectValue,
        ExpectValueOrEnd,
        AfterValue,
        InString,
        InPrimitive,
        AfterRoot,
        IgnoreLine
    }

    sealed class FileState
    {
        public long Offset;
        public int BomStage;
        public int RetryCount;
        public long LastGrowthUtcTicks;
        public LineEnvelopeScanner Partial;

        public FileState(long initialOffset, bool atStartOfFile, long nowUtcTicks)
        {
            Offset = initialOffset;
            BomStage = atStartOfFile ? 0 : 3;
            LastGrowthUtcTicks = nowUtcTicks;
        }
    }

    struct BaselineEntry
    {
        public readonly string Path;
        public readonly long Length;
        public readonly bool IsRecent;

        public BaselineEntry(string path, long length, bool isRecent)
        {
            Path = path;
            Length = length;
            IsRecent = isRecent;
        }
    }

    // Streaming structural JSON envelope scanner: keeps O(1) metadata state per incomplete line
    // and skips prompt, tool output, and response text bytes without copying or storing them.
    sealed class LineEnvelopeScanner
    {
        const byte ContainerObject = 1;
        const byte ContainerArray = 2;

        JsonState state;
        JsonState afterStringState;
        StringRole stringRole;
        KeyKind currentKey;
        bool inPayload;
        bool expectKeyAfterComma;
        bool malformed;

        bool escapeNext;
        int unicodeRemaining;
        int unicodeAccum;

        readonly byte[] capture = new byte[CaptureCapacity];
        int captureLen;
        bool captureActive;
        bool captureOverflow;

        byte[] containers = new byte[32];
        int depth;

        public bool RootIsEventMsg;
        public bool PayloadIsTaskComplete;
        public bool HasFailureOrCancel;

        public bool IsAtLineStart
        {
            get { return state == JsonState.LineStart && depth == 0 && !malformed; }
        }

        public LineEnvelopeScanner()
        {
            Reset();
        }

        public LineEnvelopeScanner Clone()
        {
            LineEnvelopeScanner copy = new LineEnvelopeScanner();
            copy.state = state;
            copy.afterStringState = afterStringState;
            copy.stringRole = stringRole;
            copy.currentKey = currentKey;
            copy.inPayload = inPayload;
            copy.expectKeyAfterComma = expectKeyAfterComma;
            copy.malformed = malformed;
            copy.escapeNext = escapeNext;
            copy.unicodeRemaining = unicodeRemaining;
            copy.unicodeAccum = unicodeAccum;
            Buffer.BlockCopy(capture, 0, copy.capture, 0, captureLen);
            copy.captureLen = captureLen;
            copy.captureActive = captureActive;
            copy.captureOverflow = captureOverflow;
            if (copy.containers.Length < containers.Length)
            {
                copy.containers = new byte[containers.Length];
            }
            Buffer.BlockCopy(containers, 0, copy.containers, 0, depth);
            copy.depth = depth;
            copy.RootIsEventMsg = RootIsEventMsg;
            copy.PayloadIsTaskComplete = PayloadIsTaskComplete;
            copy.HasFailureOrCancel = HasFailureOrCancel;
            return copy;
        }

        public void Reset()
        {
            state = JsonState.LineStart;
            afterStringState = JsonState.LineStart;
            stringRole = StringRole.Skip;
            currentKey = KeyKind.None;
            inPayload = false;
            expectKeyAfterComma = false;
            malformed = false;
            escapeNext = false;
            unicodeRemaining = 0;
            unicodeAccum = 0;
            captureLen = 0;
            captureActive = false;
            captureOverflow = false;
            depth = 0;
            RootIsEventMsg = false;
            PayloadIsTaskComplete = false;
            HasFailureOrCancel = false;
        }

        public bool FeedByte(byte b)
        {
            if (b == (byte)'\n')
            {
                if (state == JsonState.InPrimitive)
                {
                    FinalizePrimitive();
                    state = JsonState.AfterValue;
                }
                return !malformed && depth == 0 && state == JsonState.AfterRoot;
            }

            if (state == JsonState.IgnoreLine)
            {
                return false;
            }

            if (state == JsonState.InString)
            {
                ConsumeStringByte(b);
                return false;
            }

            if (state == JsonState.InPrimitive)
            {
                if (IsWhitespace(b) || b == (byte)',' || b == (byte)'}' || b == (byte)']')
                {
                    FinalizePrimitive();
                    state = JsonState.AfterValue;
                }
                else
                {
                    CaptureByte(b);
                    return false;
                }
            }

            if (IsWhitespace(b))
            {
                return false;
            }

            switch (state)
            {
                case JsonState.LineStart:
                    if (b == (byte)'{')
                    {
                        PushContainer(ContainerObject);
                        expectKeyAfterComma = false;
                        state = JsonState.ExpectKeyOrEnd;
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.ExpectKeyOrEnd:
                    if (b == (byte)'"')
                    {
                        BeginString(StringRole.Key, depth == 1 || (depth == 2 && inPayload), JsonState.AfterKey);
                    }
                    else if (b == (byte)'}' && !expectKeyAfterComma)
                    {
                        PopObject();
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.AfterKey:
                    if (b == (byte)':')
                    {
                        state = JsonState.ExpectValue;
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.ExpectValue:
                case JsonState.ExpectValueOrEnd:
                    if (state == JsonState.ExpectValueOrEnd && b == (byte)']')
                    {
                        PopArray();
                        break;
                    }
                    if (b == (byte)'"')
                    {
                        bool shouldCapture = IsTrackedScalarKeyAtCurrentDepth();
                        BeginString(shouldCapture ? StringRole.Value : StringRole.Skip, shouldCapture, JsonState.AfterValue);
                    }
                    else if (b == (byte)'{')
                    {
                        if (depth == 1 && currentKey == KeyKind.Payload)
                        {
                            inPayload = true;
                        }
                        else if (IsTrackedFailureContainerKey())
                        {
                            HasFailureOrCancel = true;
                        }
                        PushContainer(ContainerObject);
                        expectKeyAfterComma = false;
                        state = JsonState.ExpectKeyOrEnd;
                    }
                    else if (b == (byte)'[')
                    {
                        if (IsTrackedFailureContainerKey())
                        {
                            HasFailureOrCancel = true;
                        }
                        PushContainer(ContainerArray);
                        state = JsonState.ExpectValueOrEnd;
                    }
                    else if (IsPrimitiveStart(b))
                    {
                        captureLen = 0;
                        captureOverflow = false;
                        captureActive = IsTrackedScalarKeyAtCurrentDepth();
                        CaptureByte(b);
                        state = JsonState.InPrimitive;
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.AfterValue:
                    if (b == (byte)',')
                    {
                        byte top = PeekContainer();
                        if (top == ContainerObject)
                        {
                            expectKeyAfterComma = true;
                            state = JsonState.ExpectKeyOrEnd;
                        }
                        else if (top == ContainerArray)
                        {
                            state = JsonState.ExpectValue;
                        }
                        else
                        {
                            malformed = true;
                            state = JsonState.IgnoreLine;
                        }
                    }
                    else if (b == (byte)'}' && PeekContainer() == ContainerObject)
                    {
                        PopObject();
                    }
                    else if (b == (byte)']' && PeekContainer() == ContainerArray)
                    {
                        PopArray();
                    }
                    else
                    {
                        malformed = true;
                        state = JsonState.IgnoreLine;
                    }
                    break;

                case JsonState.AfterRoot:
                    malformed = true;
                    state = JsonState.IgnoreLine;
                    break;
            }

            return false;
        }

        bool IsTrackedScalarKeyAtCurrentDepth()
        {
            if (depth == 1)
            {
                return currentKey != KeyKind.None && currentKey != KeyKind.Payload;
            }
            if (depth == 2 && inPayload)
            {
                return currentKey != KeyKind.None && currentKey != KeyKind.Payload;
            }
            return false;
        }

        bool IsTrackedFailureContainerKey()
        {
            return (depth == 1 || (depth == 2 && inPayload)) && currentKey == KeyKind.Error;
        }

        void BeginString(StringRole role, bool captureBytes, JsonState nextState)
        {
            stringRole = role;
            afterStringState = nextState;
            captureActive = captureBytes;
            captureLen = 0;
            captureOverflow = false;
            escapeNext = false;
            unicodeRemaining = 0;
            unicodeAccum = 0;
            state = JsonState.InString;
        }

        void ConsumeStringByte(byte b)
        {
            if (unicodeRemaining > 0)
            {
                int hex = HexValue(b);
                if (hex < 0)
                {
                    malformed = true;
                    state = JsonState.IgnoreLine;
                    return;
                }
                unicodeAccum = (unicodeAccum << 4) | hex;
                unicodeRemaining--;
                if (unicodeRemaining == 0)
                {
                    if (unicodeAccum >= 0x20 && unicodeAccum <= 0x7E)
                    {
                        CaptureByte((byte)unicodeAccum);
                    }
                    else
                    {
                        captureOverflow = true;
                    }
                }
                return;
            }

            if (escapeNext)
            {
                escapeNext = false;
                if (b == (byte)'u')
                {
                    unicodeRemaining = 4;
                    unicodeAccum = 0;
                }
                else if (b == (byte)'"' || b == (byte)'\\' || b == (byte)'/')
                {
                    CaptureByte(b);
                }
                else
                {
                    captureOverflow = true;
                }
                return;
            }

            if (b == (byte)'\\')
            {
                escapeNext = true;
                return;
            }

            if (b == (byte)'"')
            {
                FinalizeString();
                state = afterStringState;
                return;
            }

            if (b < 0x20)
            {
                malformed = true;
                state = JsonState.IgnoreLine;
                return;
            }

            CaptureByte(b);
        }

        void CaptureByte(byte b)
        {
            if (!captureActive || captureOverflow)
            {
                return;
            }
            if (captureLen < CaptureCapacity)
            {
                capture[captureLen++] = b;
            }
            else
            {
                captureOverflow = true;
            }
        }

        void FinalizeString()
        {
            if (stringRole == StringRole.Key)
            {
                currentKey = IdentifyKey();
                return;
            }

            if (stringRole != StringRole.Value)
            {
                return;
            }

            if (depth == 1)
            {
                if (currentKey == KeyKind.Type)
                {
                    RootIsEventMsg = !captureOverflow && EqualsAscii(capture, captureLen, ValEventMsg);
                }
                else if (currentKey == KeyKind.Status || currentKey == KeyKind.Outcome)
                {
                    if (!captureOverflow && IsFailureStatus(capture, captureLen))
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.Error)
                {
                    if (captureOverflow || captureLen > 0)
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.CanceledFlag)
                {
                    if (!captureOverflow && EqualsAsciiIgnoreCase(capture, captureLen, "true"))
                    {
                        HasFailureOrCancel = true;
                    }
                }
            }
            else if (depth == 2 && inPayload)
            {
                if (currentKey == KeyKind.Type)
                {
                    PayloadIsTaskComplete = !captureOverflow && EqualsAscii(capture, captureLen, ValTaskComplete);
                }
                else if (currentKey == KeyKind.Status || currentKey == KeyKind.Outcome || currentKey == KeyKind.Reason)
                {
                    if (!captureOverflow && IsFailureStatus(capture, captureLen))
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.Error)
                {
                    if (captureOverflow || captureLen > 0)
                    {
                        HasFailureOrCancel = true;
                    }
                }
                else if (currentKey == KeyKind.CanceledFlag)
                {
                    if (!captureOverflow && EqualsAsciiIgnoreCase(capture, captureLen, "true"))
                    {
                        HasFailureOrCancel = true;
                    }
                }
            }
        }

        void FinalizePrimitive()
        {
            if (!captureActive || captureOverflow)
            {
                return;
            }

            if (currentKey == KeyKind.Error)
            {
                if (!EqualsAscii(capture, captureLen, "null") && !EqualsAscii(capture, captureLen, "false"))
                {
                    HasFailureOrCancel = true;
                }
            }
            else if (currentKey == KeyKind.CanceledFlag)
            {
                if (EqualsAscii(capture, captureLen, "true"))
                {
                    HasFailureOrCancel = true;
                }
            }
        }

        KeyKind IdentifyKey()
        {
            if (captureOverflow)
            {
                return KeyKind.None;
            }
            if (EqualsAscii(capture, captureLen, KeyType)) return KeyKind.Type;
            if (depth == 1 && EqualsAscii(capture, captureLen, KeyPayload)) return KeyKind.Payload;
            if (EqualsAscii(capture, captureLen, KeyStatus)) return KeyKind.Status;
            if (EqualsAscii(capture, captureLen, KeyOutcome)) return KeyKind.Outcome;
            if (EqualsAscii(capture, captureLen, KeyError)) return KeyKind.Error;
            if (EqualsAscii(capture, captureLen, KeyCanceled) ||
                EqualsAscii(capture, captureLen, KeyCancelled) ||
                EqualsAscii(capture, captureLen, KeyAborted) ||
                EqualsAscii(capture, captureLen, KeyFailed))
            {
                return KeyKind.CanceledFlag;
            }
            if (depth == 2 && inPayload && EqualsAscii(capture, captureLen, KeyReason)) return KeyKind.Reason;
            return KeyKind.None;
        }

        void PushContainer(byte kind)
        {
            if (depth == containers.Length)
            {
                byte[] grown = new byte[containers.Length * 2];
                Buffer.BlockCopy(containers, 0, grown, 0, containers.Length);
                containers = grown;
            }
            containers[depth++] = kind;
        }

        byte PeekContainer()
        {
            return depth > 0 ? containers[depth - 1] : (byte)0;
        }

        void PopObject()
        {
            if (depth == 2 && inPayload)
            {
                inPayload = false;
            }
            depth--;
            currentKey = KeyKind.None;
            state = depth == 0 ? JsonState.AfterRoot : JsonState.AfterValue;
        }

        void PopArray()
        {
            depth--;
            currentKey = KeyKind.None;
            state = JsonState.AfterValue;
        }

        static bool IsWhitespace(byte b)
        {
            return b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r';
        }

        static bool IsPrimitiveStart(byte b)
        {
            return b == (byte)'t' || b == (byte)'f' || b == (byte)'n' || b == (byte)'-' || (b >= (byte)'0' && b <= (byte)'9');
        }

        static int HexValue(byte b)
        {
            if (b >= (byte)'0' && b <= (byte)'9') return b - (byte)'0';
            if (b >= (byte)'a' && b <= (byte)'f') return 10 + (b - (byte)'a');
            if (b >= (byte)'A' && b <= (byte)'F') return 10 + (b - (byte)'A');
            return -1;
        }

        static bool EqualsAscii(byte[] buf, int len, byte[] expected)
        {
            if (len != expected.Length)
            {
                return false;
            }
            for (int i = 0; i < len; i++)
            {
                if (buf[i] != expected[i])
                {
                    return false;
                }
            }
            return true;
        }

        static bool EqualsAscii(byte[] buf, int len, string expected)
        {
            if (len != expected.Length)
            {
                return false;
            }
            for (int i = 0; i < len; i++)
            {
                if (buf[i] != (byte)expected[i])
                {
                    return false;
                }
            }
            return true;
        }

        static bool EqualsAsciiIgnoreCase(byte[] buf, int len, string expected)
        {
            if (len != expected.Length)
            {
                return false;
            }
            for (int i = 0; i < len; i++)
            {
                byte a = buf[i];
                if (a >= (byte)'A' && a <= (byte)'Z')
                {
                    a = (byte)(a + 32);
                }
                if (a != (byte)expected[i])
                {
                    return false;
                }
            }
            return true;
        }

        static bool IsFailureStatus(byte[] buf, int len)
        {
            for (int i = 0; i < FailureStatusValues.Length; i++)
            {
                byte[] target = FailureStatusValues[i];
                if (len != target.Length)
                {
                    continue;
                }
                bool match = true;
                for (int j = 0; j < len; j++)
                {
                    byte a = buf[j];
                    if (a >= (byte)'A' && a <= (byte)'Z')
                    {
                        a = (byte)(a + 32);
                    }
                    if (a != target[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    return true;
                }
            }
            return false;
        }
    }

    readonly Action completed;
    readonly string codexHome;
    readonly string sessionsDir;
    readonly string sessionsPrefix;

    readonly object sync = new object();
    readonly Dictionary<string, FileState> files = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> pendingQueue = new Queue<string>();
    readonly HashSet<string> pendingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> createdDuringBaseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> activePartialFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> activeWatchFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    readonly Queue<string> retryQueue = new Queue<string>();
    readonly HashSet<string> retrySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    readonly AutoResetEvent wakeEvent = new AutoResetEvent(false);
    readonly Thread workerThread;

    FileSystemWatcher sessionsWatcher;
    FileSystemWatcher homeWatcher;
    Timer bootstrapTimer;
    Timer retryTimer;
    bool baselineComplete;
    volatile bool rescanRequested;
    volatile bool rescanFromZero;
    volatile bool disposed;

    public CodexCompletionWatcher(Action completed)
        : this(completed, null)
    {
    }

    internal CodexCompletionWatcher(Action completed, string codexHomeOverride)
    {
        if (completed == null)
        {
            throw new ArgumentNullException("completed");
        }

        this.completed = completed;
        codexHome = ResolveCodexHome(codexHomeOverride);
        sessionsDir = Path.GetFullPath(Path.Combine(codexHome, "sessions"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        sessionsPrefix = sessionsDir + Path.DirectorySeparatorChar;

        InitializeWatchersAndBaseline();

        workerThread = new Thread(WorkerLoop);
        workerThread.IsBackground = true;
        workerThread.Name = "CodexCompletionWatcher";
        workerThread.Start();
    }

    static string ResolveCodexHome(string codexHomeOverride)
    {
        string candidate = codexHomeOverride;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = Environment.GetEnvironmentVariable("CODEX_HOME");
        }
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            string cleaned = candidate.Trim().Trim('"');
            if (!string.IsNullOrEmpty(cleaned))
            {
                return Path.GetFullPath(cleaned);
            }
        }
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.GetFullPath(Path.Combine(userProfile, ".codex"));
    }

    void InitializeWatchersAndBaseline()
    {
        if (Directory.Exists(sessionsDir))
        {
            TryStartSessionsWatcher();
            RecordInitialBaseline();
            return;
        }

        lock (sync)
        {
            baselineComplete = true;
        }

        TryStartHomeWatcher();
        bootstrapTimer = new Timer(OnBootstrapTick, null, BootstrapPollMs, BootstrapPollMs);
    }

    void TryStartSessionsWatcher()
    {
        if (disposed || sessionsWatcher != null || !Directory.Exists(sessionsDir))
        {
            return;
        }

        FileSystemWatcher watcher = null;
        try
        {
            watcher = new FileSystemWatcher(sessionsDir, "*");
            watcher.IncludeSubdirectories = true;
            watcher.InternalBufferSize = WatcherBufferSize;
            watcher.NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
            watcher.Created += OnSessionFsEvent;
            watcher.Changed += OnSessionFsEvent;
            watcher.Renamed += OnSessionRenamed;
            watcher.Error += OnSessionWatcherError;
            watcher.EnableRaisingEvents = true;

            lock (sync)
            {
                if (disposed || sessionsWatcher != null)
                {
                    watcher.Dispose();
                    return;
                }
                sessionsWatcher = watcher;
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

    void TryStartHomeWatcher()
    {
        if (disposed || homeWatcher != null || !Directory.Exists(codexHome))
        {
            return;
        }

        FileSystemWatcher watcher = null;
        try
        {
            watcher = new FileSystemWatcher(codexHome, "sessions");
            watcher.IncludeSubdirectories = false;
            watcher.NotifyFilter = NotifyFilters.DirectoryName;
            watcher.Created += OnHomeSessionsCreated;
            watcher.Renamed += OnHomeSessionsCreated;
            watcher.EnableRaisingEvents = true;

            lock (sync)
            {
                if (disposed || homeWatcher != null || sessionsWatcher != null)
                {
                    watcher.Dispose();
                    return;
                }
                homeWatcher = watcher;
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

    void OnHomeSessionsCreated(object sender, FileSystemEventArgs e)
    {
        TryAttachAfterSessionsCreated();
    }

    void OnBootstrapTick(object state)
    {
        TryAttachAfterSessionsCreated();
    }

    void TryAttachAfterSessionsCreated()
    {
        if (disposed)
        {
            return;
        }

        if (!Directory.Exists(sessionsDir))
        {
            if (homeWatcher == null && Directory.Exists(codexHome))
            {
                TryStartHomeWatcher();
            }
            return;
        }

        TryStartSessionsWatcher();

        FileSystemWatcher oldHomeWatcher = null;
        Timer oldTimer = null;
        lock (sync)
        {
            if (sessionsWatcher == null)
            {
                return;
            }
            oldHomeWatcher = homeWatcher;
            homeWatcher = null;
            oldTimer = bootstrapTimer;
            bootstrapTimer = null;
        }

        if (oldHomeWatcher != null)
        {
            try { oldHomeWatcher.Dispose(); } catch { }
        }
        if (oldTimer != null)
        {
            try { oldTimer.Dispose(); } catch { }
        }

        rescanFromZero = true;
        rescanRequested = true;
        SafeWake();
    }

    void RecordInitialBaseline()
    {
        List<BaselineEntry> snapshot = new List<BaselineEntry>();
        EnumerateRolloutMetadata(snapshot);
        long nowTicks = DateTime.UtcNow.Ticks;

        lock (sync)
        {
            for (int i = 0; i < snapshot.Count; i++)
            {
                BaselineEntry entry = snapshot[i];
                if (!createdDuringBaseline.Contains(entry.Path) && !files.ContainsKey(entry.Path))
                {
                    files[entry.Path] = new FileState(entry.Length, entry.Length == 0, nowTicks);
                    if (entry.IsRecent)
                    {
                        TrackActiveWatchFileLocked(entry.Path);
                    }
                }
            }
            baselineComplete = true;
            createdDuringBaseline.Clear();
        }
    }

    void EnumerateRolloutMetadata(List<BaselineEntry> results)
    {
        DateTime recentCutoff = DateTime.UtcNow.AddMinutes(-RecentBaselineMinutes);
        foreach (string path in EnumerateRolloutPaths())
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists)
                {
                    continue;
                }
                bool isRecent = fi.LastWriteTimeUtc >= recentCutoff;
                long length = isRecent ? QueryLiveFileLength(path, fi.Length) : fi.Length;
                results.Add(new BaselineEntry(path, length, isRecent));
            }
            catch
            {
            }
        }
    }

    static long QueryLiveFileLength(string path, long fallbackLength)
    {
        try
        {
            using (FileStream fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.None))
            {
                return fs.Length;
            }
        }
        catch
        {
            return fallbackLength;
        }
    }

    IEnumerable<string> EnumerateRolloutPaths()
    {
        IEnumerable<string> yearDirs;
        try
        {
            if (!Directory.Exists(sessionsDir))
            {
                yield break;
            }
            yearDirs = Directory.EnumerateDirectories(sessionsDir);
        }
        catch
        {
            yield break;
        }

        foreach (string yearDir in yearDirs)
        {
            if (!IsDigits(Path.GetFileName(yearDir), 4)) continue;

            IEnumerable<string> monthDirs;
            try { monthDirs = Directory.EnumerateDirectories(yearDir); }
            catch { continue; }

            foreach (string monthDir in monthDirs)
            {
                if (!IsDigits(Path.GetFileName(monthDir), 2)) continue;

                IEnumerable<string> dayDirs;
                try { dayDirs = Directory.EnumerateDirectories(monthDir); }
                catch { continue; }

                foreach (string dayDir in dayDirs)
                {
                    if (!IsDigits(Path.GetFileName(dayDir), 2)) continue;

                    IEnumerable<string> rolloutFiles;
                    try { rolloutFiles = Directory.EnumerateFiles(dayDir, "rollout-*.jsonl"); }
                    catch { continue; }

                    foreach (string file in rolloutFiles)
                    {
                        if (IsRolloutFileName(Path.GetFileName(file)))
                        {
                            yield return file;
                        }
                    }
                }
            }
        }
    }

    void OnSessionFsEvent(object sender, FileSystemEventArgs e)
    {
        if (disposed || e == null || string.IsNullOrEmpty(e.FullPath))
        {
            return;
        }

        string fullPath = e.FullPath;
        if (IsMatchingRolloutPath(fullPath))
        {
            EnqueuePath(fullPath, e.ChangeType == WatcherChangeTypes.Created);
            return;
        }

        if (e.ChangeType == WatcherChangeTypes.Created && IsDayDirectoryPath(fullPath))
        {
            EnqueueDayDirectory(fullPath);
        }
    }

    void OnSessionRenamed(object sender, RenamedEventArgs e)
    {
        if (disposed || e == null || string.IsNullOrEmpty(e.FullPath))
        {
            return;
        }

        if (IsMatchingRolloutPath(e.FullPath))
        {
            EnqueuePath(e.FullPath, true);
        }
        else if (IsDayDirectoryPath(e.FullPath))
        {
            EnqueueDayDirectory(e.FullPath);
        }
    }

    void OnSessionWatcherError(object sender, ErrorEventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (!Directory.Exists(sessionsDir))
        {
            FileSystemWatcher stale = null;
            lock (sync)
            {
                if (disposed)
                {
                    return;
                }
                stale = sessionsWatcher;
                sessionsWatcher = null;
                if (bootstrapTimer == null)
                {
                    bootstrapTimer = new Timer(OnBootstrapTick, null, BootstrapPollMs, BootstrapPollMs);
                }
            }
            if (stale != null)
            {
                try { stale.Dispose(); } catch { }
            }
            TryStartHomeWatcher();
            return;
        }

        rescanFromZero = true;
        rescanRequested = true;
        SafeWake();
    }

    void EnqueueDayDirectory(string dayDir)
    {
        try
        {
            if (!Directory.Exists(dayDir))
            {
                return;
            }
            foreach (string file in Directory.EnumerateFiles(dayDir, "rollout-*.jsonl"))
            {
                if (IsMatchingRolloutPath(file))
                {
                    EnqueuePath(file, true);
                }
            }
        }
        catch
        {
        }
    }

    void EnqueuePath(string fullPath, bool isCreateOrRename)
    {
        if (disposed)
        {
            return;
        }

        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            if (!baselineComplete && isCreateOrRename)
            {
                createdDuringBaseline.Add(fullPath);
            }
            TrackActiveWatchFileLocked(fullPath);
            if (pendingSet.Add(fullPath))
            {
                pendingQueue.Enqueue(fullPath);
            }
        }
        SafeWake();
    }

    void TrackActiveWatchFileLocked(string path)
    {
        if (activeWatchFiles.Contains(path))
        {
            return;
        }
        if (activeWatchFiles.Count >= MaxActiveWatchFiles)
        {
            string oldestPath = null;
            long oldestTicks = long.MaxValue;
            foreach (string existing in activeWatchFiles)
            {
                if (activePartialFiles.Contains(existing))
                {
                    continue;
                }
                FileState st;
                long ticks = files.TryGetValue(existing, out st) ? st.LastGrowthUtcTicks : 0;
                if (ticks < oldestTicks)
                {
                    oldestTicks = ticks;
                    oldestPath = existing;
                }
            }
            if (oldestPath != null)
            {
                activeWatchFiles.Remove(oldestPath);
            }
        }
        if (activeWatchFiles.Count < MaxActiveWatchFiles)
        {
            activeWatchFiles.Add(path);
        }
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
        byte[] buffer = new byte[ReadChunkSize];
        LineEnvelopeScanner sharedScanner = new LineEnvelopeScanner();

        while (!disposed)
        {
            if (rescanRequested)
            {
                rescanRequested = false;
                bool startNewAtZero = rescanFromZero;
                rescanFromZero = false;
                PerformRescan(startNewAtZero);
            }

            string nextPath = DequeueNextPath();
            if (nextPath != null)
            {
                ProcessFile(nextPath, buffer, sharedScanner);
                continue;
            }

            int waitMs = GetIdleWaitMs();
            try
            {
                wakeEvent.WaitOne(waitMs);
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (!disposed)
            {
                EnqueueActiveFiles();
            }
        }

        if (Thread.CurrentThread == workerThread)
        {
            try { wakeEvent.Dispose(); } catch { }
        }
    }

    int GetIdleWaitMs()
    {
        lock (sync)
        {
            if (activePartialFiles.Count > 0)
            {
                return PartialLinePollMs;
            }
            return activeWatchFiles.Count > 0 ? ActiveHandlePollMs : Timeout.Infinite;
        }
    }

    void EnqueueActiveFiles()
    {
        long idleCutoffTicks = DateTime.UtcNow.AddMinutes(-ActiveWatchIdleMinutes).Ticks;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            if (activeWatchFiles.Count > 0)
            {
                List<string> stale = null;
                foreach (string path in activeWatchFiles)
                {
                    if (!activePartialFiles.Contains(path))
                    {
                        FileState st;
                        if (files.TryGetValue(path, out st) && st.LastGrowthUtcTicks < idleCutoffTicks)
                        {
                            if (stale == null)
                            {
                                stale = new List<string>();
                            }
                            stale.Add(path);
                            continue;
                        }
                    }
                    if (pendingSet.Add(path))
                    {
                        pendingQueue.Enqueue(path);
                    }
                }
                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++)
                    {
                        activeWatchFiles.Remove(stale[i]);
                    }
                }
            }

            foreach (string path in activePartialFiles)
            {
                if (pendingSet.Add(path))
                {
                    pendingQueue.Enqueue(path);
                }
            }
        }
    }

    string DequeueNextPath()
    {
        lock (sync)
        {
            if (pendingQueue.Count == 0)
            {
                return null;
            }
            string path = pendingQueue.Dequeue();
            pendingSet.Remove(path);
            return path;
        }
    }

    void PerformRescan(bool startNewAtZero)
    {
        if (!Directory.Exists(sessionsDir))
        {
            return;
        }

        if (sessionsWatcher == null)
        {
            TryStartSessionsWatcher();
        }

        foreach (string path in EnumerateRolloutPaths())
        {
            if (disposed)
            {
                return;
            }

            lock (sync)
            {
                if (!files.ContainsKey(path) && !startNewAtZero)
                {
                    try
                    {
                        FileInfo fi = new FileInfo(path);
                        if (fi.Exists)
                        {
                            long nowTicks = DateTime.UtcNow.Ticks;
                            long len = QueryLiveFileLength(path, fi.Length);
                            files[path] = new FileState(len, len == 0, nowTicks);
                            continue;
                        }
                    }
                    catch
                    {
                        continue;
                    }
                }
                if (pendingSet.Add(path))
                {
                    pendingQueue.Enqueue(path);
                }
            }
        }
    }

    void ProcessFile(string path, byte[] buffer, LineEnvelopeScanner sharedScanner)
    {
        if (disposed)
        {
            return;
        }

        FileState state;
        long nowUtcTicks = DateTime.UtcNow.Ticks;
        lock (sync)
        {
            if (!files.TryGetValue(path, out state))
            {
                state = new FileState(0, true, nowUtcTicks);
                files[path] = state;
            }
            TrackActiveWatchFileLocked(path);
        }

        int completions = 0;
        bool hasMoreBytes = false;
        bool transientRetry = false;

        try
        {
            using (FileStream fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                ReadChunkSize,
                FileOptions.SequentialScan))
            {
                long length = fs.Length;
                if (length < state.Offset)
                {
                    state.Offset = 0;
                    state.BomStage = 0;
                    state.Partial = null;
                }

                if (state.Offset < length)
                {
                    fs.Seek(state.Offset, SeekOrigin.Begin);
                    LineEnvelopeScanner scanner = state.Partial;
                    if (scanner == null)
                    {
                        sharedScanner.Reset();
                        scanner = sharedScanner;
                    }

                    int bytesThisTurn = 0;
                    while (!disposed && bytesThisTurn < MaxBytesPerFileTurn)
                    {
                        int toRead = Math.Min(buffer.Length, MaxBytesPerFileTurn - bytesThisTurn);
                        int read = fs.Read(buffer, 0, toRead);
                        if (read <= 0)
                        {
                            break;
                        }

                        bytesThisTurn += read;
                        state.Offset += read;

                        for (int i = 0; i < read; i++)
                        {
                            byte b = buffer[i];
                            if (state.BomStage < 3 && ConsumeBomByte(state, b))
                            {
                                continue;
                            }

                            if (scanner.FeedByte(b))
                            {
                                if (scanner.RootIsEventMsg &&
                                    scanner.PayloadIsTaskComplete &&
                                    !scanner.HasFailureOrCancel)
                                {
                                    completions++;
                                }
                                scanner.Reset();
                                state.Partial = null;
                            }
                            else if (b == (byte)'\n')
                            {
                                scanner.Reset();
                                state.Partial = null;
                            }
                        }
                    }

                    if (!scanner.IsAtLineStart)
                    {
                        if (state.Partial == null)
                        {
                            state.Partial = scanner.Clone();
                        }
                    }
                    else
                    {
                        state.Partial = null;
                    }

                    long latestLength = fs.Length;
                    hasMoreBytes = state.Offset < latestLength;
                    if (bytesThisTurn > 0)
                    {
                        state.LastGrowthUtcTicks = DateTime.UtcNow.Ticks;
                    }
                    state.RetryCount = 0;
                }
            }
        }
        catch (FileNotFoundException)
        {
            RemoveMissingFile(path);
            return;
        }
        catch (DirectoryNotFoundException)
        {
            RemoveMissingFile(path);
            return;
        }
        catch (IOException)
        {
            transientRetry = true;
        }
        catch (UnauthorizedAccessException)
        {
            transientRetry = true;
        }

        if (disposed)
        {
            return;
        }

        lock (sync)
        {
            if (state.Partial != null && !hasMoreBytes)
            {
                activePartialFiles.Add(path);
            }
            else
            {
                activePartialFiles.Remove(path);
            }

            if (hasMoreBytes && pendingSet.Add(path))
            {
                pendingQueue.Enqueue(path);
            }
            else if (transientRetry && state.RetryCount < MaxRetryCount)
            {
                state.RetryCount++;
                ScheduleRetry(path);
            }
        }

        if (hasMoreBytes)
        {
            SafeWake();
        }

        for (int i = 0; i < completions; i++)
        {
            if (disposed)
            {
                return;
            }
            try
            {
                completed();
            }
            catch
            {
            }
        }
    }

    static bool ConsumeBomByte(FileState state, byte b)
    {
        if (state.BomStage == 0)
        {
            if (b == 0xEF)
            {
                state.BomStage = 1;
                return true;
            }
            state.BomStage = 3;
            return false;
        }
        if (state.BomStage == 1)
        {
            if (b == 0xBB)
            {
                state.BomStage = 2;
                return true;
            }
            state.BomStage = 3;
            return false;
        }
        if (state.BomStage == 2)
        {
            state.BomStage = 3;
            return b == 0xBF;
        }
        return false;
    }

    void RemoveMissingFile(string path)
    {
        lock (sync)
        {
            files.Remove(path);
            activePartialFiles.Remove(path);
            activeWatchFiles.Remove(path);
        }
    }

    void ScheduleRetry(string path)
    {
        if (disposed)
        {
            return;
        }
        if (retrySet.Add(path))
        {
            retryQueue.Enqueue(path);
        }
        if (retryTimer == null)
        {
            retryTimer = new Timer(OnRetryTick, null, RetryWaitMs, Timeout.Infinite);
        }
        else
        {
            try { retryTimer.Change(RetryWaitMs, Timeout.Infinite); } catch { }
        }
    }

    void OnRetryTick(object state)
    {
        if (disposed)
        {
            return;
        }
        bool woke = false;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            while (retryQueue.Count > 0)
            {
                string path = retryQueue.Dequeue();
                retrySet.Remove(path);
                if (pendingSet.Add(path))
                {
                    pendingQueue.Enqueue(path);
                    woke = true;
                }
            }
        }
        if (woke)
        {
            SafeWake();
        }
    }

    bool IsMatchingRolloutPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch
        {
            return false;
        }

        if (!normalized.StartsWith(sessionsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rel = normalized.Substring(sessionsPrefix.Length);
        string[] parts = rel.Split(new char[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        if (parts.Length != 4)
        {
            return false;
        }

        return IsDigits(parts[0], 4) &&
               IsDigits(parts[1], 2) &&
               IsDigits(parts[2], 2) &&
               IsRolloutFileName(parts[3]);
    }

    bool IsDayDirectoryPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        if (!normalized.StartsWith(sessionsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rel = normalized.Substring(sessionsPrefix.Length);
        string[] parts = rel.Split(new char[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        if (parts.Length != 3)
        {
            return false;
        }

        return IsDigits(parts[0], 4) &&
               IsDigits(parts[1], 2) &&
               IsDigits(parts[2], 2);
    }

    static bool IsDigits(string value, int expectedLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length != expectedLength)
        {
            return false;
        }
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
        }
        return true;
    }

    static bool IsRolloutFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.Length < 14)
        {
            return false;
        }
        return fileName.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        FileSystemWatcher sWatcher;
        FileSystemWatcher hWatcher;
        Timer bTimer;
        Timer rTimer;

        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            sWatcher = sessionsWatcher;
            sessionsWatcher = null;
            hWatcher = homeWatcher;
            homeWatcher = null;
            bTimer = bootstrapTimer;
            bootstrapTimer = null;
            rTimer = retryTimer;
            retryTimer = null;
        }

        if (sWatcher != null)
        {
            try { sWatcher.EnableRaisingEvents = false; } catch { }
            try { sWatcher.Dispose(); } catch { }
        }
        if (hWatcher != null)
        {
            try { hWatcher.EnableRaisingEvents = false; } catch { }
            try { hWatcher.Dispose(); } catch { }
        }
        if (bTimer != null)
        {
            try { bTimer.Dispose(); } catch { }
        }
        if (rTimer != null)
        {
            try { rTimer.Dispose(); } catch { }
        }

        try { wakeEvent.Set(); } catch { }

        if (workerThread != null && Thread.CurrentThread != workerThread)
        {
            try { workerThread.Join(DisposeJoinMs); } catch { }
        }

        if (Thread.CurrentThread != workerThread)
        {
            try { wakeEvent.Dispose(); } catch { }
        }
    }
}
