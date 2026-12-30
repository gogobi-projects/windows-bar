using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

sealed partial class Shelf : Form
{
    enum Edge { Left, Right, Top, Bottom }
    enum Mode { Idle, Handle, Moving, File, Export, Scroll }
    enum MonitorPhase { Closed, Opening, Open, Closing }

    const int WM_SETTINGCHANGE = 0x001A;
    const int WM_ACTIVATEAPP = 0x001C;
    const int WM_DISPLAYCHANGE = 0x007E;
    const int WM_NCHITTEST = 0x0084;
    const int WM_KEYDOWN = 0x0100;
    const int WM_SYSKEYDOWN = 0x0104;
    const int WM_MOUSEMOVE = 0x0200;
    const int WM_MOUSELEAVE = 0x02A3;
    const int WM_HOTKEY = 0x0312;
    const int SPI_SETWORKAREA = 0x002F;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_LAYERED = 0x00080000;
    const int CS_DBLCLKS = 0x0008;
    const int HTTRANSPARENT = -1;
    const int HTCLIENT = 1;
    const uint TME_LEAVE = 0x00000002;
    const uint MOD_CONTROL = 0x0002;
    const uint MOD_NOREPEAT = 0x4000;
    const int PasteHotkeyId = 0x4642;
    const int DeleteHotkeyId = 0x4643;
    const int ClipboardRetryAttempts = 5;
    const int ClipboardRetryDelayMs = 25;

    const double ExpandDurationMs = 300.0;
    const double CloseDurationMs = 150.0;
    const double DragShrinkDurationMs = 210.0;
    const double PulseDurationMs = 180.0;
    const float PulseMaxOffsetPx = 4f;
    const int HoverPollIntervalMs = 20;
    const int LeaveCollapseDelayMs = 50;
    const int DragLeaveDelayMs = 260;
    const int ProgrammaticExpandLingerMs = 450;
    const int CompactMusicTimerMs = 75;
    const int ExpandedMusicTimerMs = 1000;
    const int ChatPanelWidth = 342;
    const int ChatPanelHeight = 230;
    const double MonitorUnfurlDurationMs = 220.0;
    const float MonitorCornerRadius = 10f;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_TOPMOST = 0x00000008;
    const uint LWA_ALPHA = 0x00000002;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    sealed class AnimationClock : IDisposable
    {
        const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
        const uint TIMER_ALL_ACCESS = 0x001F0003;
        const uint INFINITE = 0xFFFFFFFF;
        const uint WAIT_OBJECT_0 = 0;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateWaitableTimerEx(
            IntPtr lpTimerAttributes,
            string lpTimerName,
            uint dwFlags,
            uint dwDesiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetWaitableTimer(
            IntPtr hTimer,
            ref long pDueTime,
            int lPeriod,
            IntPtr pfnCompletionRoutine,
            IntPtr lpArgToCompletionRoutine,
            bool fResume);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CancelWaitableTimer(IntPtr hTimer);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateEvent(
            IntPtr lpEventAttributes,
            bool bManualReset,
            bool bInitialState,
            string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForMultipleObjects(
            uint nCount,
            IntPtr[] lpHandles,
            bool bWaitAll,
            uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint uPeriod);

        readonly Control owner;
        readonly Action tickHandler;
        readonly object sync = new object();
        readonly long frameTicks = Math.Max(1L, (long)Math.Round(Stopwatch.Frequency / 60.0));
        readonly bool needsFallbackPeriod;

        IntPtr hTimer;
        IntPtr hStopEvent;
        System.Threading.Thread waitThread;
        bool enabled;
        bool frameQueued;
        bool periodActive;
        bool disposed;
        long nextFrameTicks;

        public bool Enabled {
            get {
                lock (sync) { return enabled; }
            }
        }

        public AnimationClock(Control owner, Action tickHandler) {
            this.owner = owner;
            this.tickHandler = tickHandler;

            hTimer = CreateWaitableTimerEx(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (hTimer == IntPtr.Zero) {
                hTimer = CreateWaitableTimerEx(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
                needsFallbackPeriod = true;
            }
            hStopEvent = CreateEvent(IntPtr.Zero, true, false, null);

            if (hTimer != IntPtr.Zero && hStopEvent != IntPtr.Zero) {
                waitThread = new System.Threading.Thread(WaitLoop);
                waitThread.IsBackground = true;
                waitThread.Priority = System.Threading.ThreadPriority.AboveNormal;
                waitThread.Name = "ShelfAnimationClock";
                waitThread.Start();
            }
        }

        public void Start() {
            lock (sync) {
                if (disposed) return;
                if (!enabled) {
                    enabled = true;
                    if (needsFallbackPeriod) BeginHighResPeriodLocked();
                    long now = Stopwatch.GetTimestamp();
                    nextFrameTicks = now + frameTicks;
                    if (!frameQueued && owner.IsHandleCreated && !owner.IsDisposed) {
                        ArmLocked(now);
                    }
                }
            }
        }

        public void Stop() {
            lock (sync) {
                enabled = false;
                if (!disposed && hTimer != IntPtr.Zero) {
                    CancelWaitableTimer(hTimer);
                }
                EndHighResPeriodLocked();
            }
        }

        public void EnsureArmedIfNeeded() {
            lock (sync) {
                if (disposed || !enabled || frameQueued) return;
                if (owner.IsHandleCreated && !owner.IsDisposed) {
                    long now = Stopwatch.GetTimestamp();
                    if (nextFrameTicks <= now) nextFrameTicks = now + frameTicks;
                    ArmLocked(now);
                }
            }
        }

        void BeginHighResPeriodLocked() {
            if (!periodActive) {
                timeBeginPeriod(1);
                periodActive = true;
            }
        }

        void EndHighResPeriodLocked() {
            if (periodActive) {
                periodActive = false;
                timeEndPeriod(1);
            }
        }

        void ArmLocked(long nowTicks) {
            if (hTimer == IntPtr.Zero) return;
            long remTicks = nextFrameTicks - nowTicks;
            long rem100ns = (long)Math.Round(remTicks * 10000000.0 / Stopwatch.Frequency);
            if (rem100ns < 5000L) rem100ns = 5000L;
            long dueTime = -rem100ns;
            SetWaitableTimer(hTimer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false);
        }

        void WaitLoop() {
            IntPtr[] handles = new IntPtr[] { hStopEvent, hTimer };
            while (true) {
                uint wait = WaitForMultipleObjects(2, handles, false, INFINITE);
                if (wait == WAIT_OBJECT_0) break;
                if (wait != WAIT_OBJECT_0 + 1) break;

                bool post;
                lock (sync) {
                    post = !disposed && enabled && !frameQueued &&
                           owner.IsHandleCreated && !owner.IsDisposed && !owner.Disposing;
                    if (post) frameQueued = true;
                }
                if (!post) continue;

                try {
                    owner.BeginInvoke((Action)OnUiTick);
                } catch (ObjectDisposedException) {
                    ClearQueued();
                } catch (InvalidOperationException) {
                    ClearQueued();
                }
            }

            lock (sync) {
                if (hTimer != IntPtr.Zero) { CloseHandle(hTimer); hTimer = IntPtr.Zero; }
                if (hStopEvent != IntPtr.Zero) { CloseHandle(hStopEvent); hStopEvent = IntPtr.Zero; }
            }
        }

        void ClearQueued() {
            lock (sync) {
                frameQueued = false;
            }
        }

        void OnUiTick() {
            bool run;
            lock (sync) {
                frameQueued = false;
                run = !disposed && enabled && owner.IsHandleCreated && !owner.IsDisposed && !owner.Disposing;
            }
            if (!run) return;

            tickHandler();

            lock (sync) {
                if (disposed || !enabled || frameQueued) return;
                if (!owner.IsHandleCreated || owner.IsDisposed || owner.Disposing) return;
                long now = Stopwatch.GetTimestamp();
                nextFrameTicks += frameTicks;
                if (nextFrameTicks <= now) {
                    long behind = now - nextFrameTicks;
                    long skip = (behind / frameTicks) + 1;
                    nextFrameTicks += skip * frameTicks;
                }
                ArmLocked(now);
            }
        }

        public void Dispose() {
            System.Threading.Thread threadToJoin = null;
            lock (sync) {
                if (disposed) return;
                disposed = true;
                enabled = false;
                frameQueued = false;
                if (hTimer != IntPtr.Zero) CancelWaitableTimer(hTimer);
                if (hStopEvent != IntPtr.Zero) SetEvent(hStopEvent);
                EndHighResPeriodLocked();
                threadToJoin = waitThread;
            }
            if (threadToJoin != null && System.Threading.Thread.CurrentThread != threadToJoin) {
                threadToJoin.Join(250);
            }
            if (threadToJoin == null) {
                lock (sync) {
                    if (hTimer != IntPtr.Zero) { CloseHandle(hTimer); hTimer = IntPtr.Zero; }
                    if (hStopEvent != IntPtr.Zero) { CloseHandle(hStopEvent); hStopEvent = IntPtr.Zero; }
                }
            }
        }
    }

    Edge edge = Edge.Right;
    Mode mode;
    Rectangle area = Screen.PrimaryScreen.WorkingArea;
    double fraction = .43;
    bool expanded, dropping, modal, desktopDrop, suppressHoverUntilCollapsed;
    DragDropEffects lastDragEffect;
    Point start, desktopDropPoint;
    Rectangle grip, body;
    int first, selected = -1, hover = -1, pending;
    bool hoverScrollbar;
    double scrollDragGrabOffset;
    FileSystemInfo[] files;
    FileSystemInfo pressed;
    readonly Bank bank;
    readonly string settings;
    readonly string desktopDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    readonly Timer timer = new Timer { Interval = HoverPollIntervalMs };
    readonly Timer musicTimer = new Timer { Interval = CompactMusicTimerMs };
    readonly AnimationClock animation;
    readonly Stopwatch motion = new Stopwatch();
    readonly Stopwatch pulseMotion = new Stopwatch();
    double openness, origin, animDurationMs = ExpandDurationMs;
    bool transitionActive, pulseActive;
    float pulseOriginPx, pulseOffsetPx;
    Edge grabEdge;
    double grabOffset, grabStartCoord;
    bool hasGrabOffset;
    Action onAnimationFrame = null;
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly HashSet<string> inFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    long leaveAtTicks;
    bool pointerInside;
    bool mouseLeaveTracking;
    bool handlingMouseLeave;
    bool suppressMouseEnterExpand;
    struct HotkeySlot {
        public readonly int Id;
        public readonly uint Modifiers;
        public readonly uint VirtualKey;
        public bool Registered;
        public IntPtr Hwnd;

        public HotkeySlot(int id, uint modifiers, uint virtualKey) {
            Id = id;
            Modifiers = modifiers;
            VirtualKey = virtualKey;
            Registered = false;
            Hwnd = IntPtr.Zero;
        }
    }

    HotkeySlot pasteHotkey = new HotkeySlot(PasteHotkeyId, MOD_CONTROL | MOD_NOREPEAT, (uint)Keys.V);
    HotkeySlot deleteHotkey = new HotkeySlot(DeleteHotkeyId, MOD_NOREPEAT, (uint)Keys.Delete);
    internal Func<Point> cursorPositionProvider = null;
    internal Func<MouseButtons> mouseButtonsProvider = null;
    bool suppressHotkeyUntilPointerActivity;
    bool menuClosedHooked;
    Task queue = Task.FromResult(0);
    bool uiResourcesDisposed;
    PictureZoom pictureZoom;
    int zoomWheelDelta;
    bool textOnlyExport;
    AppleMusic music;
    bool lastMusicAvailable;
    bool hoverMusicCard;
    internal static bool disableRealMusic =
        string.Equals(Environment.GetEnvironmentVariable("FILEBANK_NO_REAL_MUSIC"), "1", StringComparison.Ordinal);
    internal bool? simulatedMusicAvailable = null;
    internal bool? simulatedMusicPlaying = null;
    internal Func<Point, Rectangle, bool> musicClickHook = null;
    internal static bool disableRealCodexWatcher =
        string.Equals(Environment.GetEnvironmentVariable("FILEBANK_NO_REAL_CODEX_WATCHER"), "1", StringComparison.Ordinal) ||
        string.Equals(Environment.GetEnvironmentVariable("FILEBANK_NO_REAL_AGENT_WATCHER"), "1", StringComparison.Ordinal);
    internal static Func<Action, IDisposable> codexWatcherFactory = null;
    internal static Func<Action<string, string>, IDisposable> agentWatcherFactory = null;
    internal static string agentWatcherT3DbOverride = null;
    internal static string agentWatcherCodexHomeOverride = null;
    IDisposable codexWatcher;
    CompletionBubble completionBubble;
    volatile bool codexNotificationsEnabled = true;
    volatile bool showReplyPreviews = true;
    readonly string notificationSettings;
    readonly string previewSettings;
    readonly object pendingCompletionsSync = new object();
    readonly Queue<KeyValuePair<string, string>> pendingCompletions = new Queue<KeyValuePair<string, string>>();
    bool completionDrainScheduled;
    const int MaxPendingCompletions = 16;
    internal Func<Form> chatPanelFactory = null;
    internal Form chatPanel;
    Form wiredChatPanel;
    MonitorBackdrop monitorBackdrop;
    MonitorPhase monitorPhase = MonitorPhase.Closed;
    double monitorOpenness, monitorOrigin, monitorDurationMs = MonitorUnfurlDurationMs;
    bool monitorAnimActive;
    readonly Stopwatch monitorMotion = new Stopwatch();
    byte lastChatPanelAlpha = 255;
    Rectangle lastChatPanelRgn = Rectangle.Empty;
    bool hasChatPanelRgn;
    bool suppressPanelHideEvent;
    bool closingChatPanelOnExit;
    bool positioningChatPanel;
    bool handledDoubleClickInMouseDown;
    bool suppressMouseUpAfterDoubleClick;
    bool hasPendingScrollUndo;
    int pendingScrollUndoFirst;
    Point pendingScrollUndoScreen;
    long pendingScrollUndoTicks;

    internal bool ChatVisible {
        get {
            return chatPanel != null && !chatPanel.IsDisposed && chatPanel.Visible &&
                (monitorPhase == MonitorPhase.Opening || monitorPhase == MonitorPhase.Open);
        }
    }

    bool IsMonitorVisualActive {
        get { return monitorPhase != MonitorPhase.Closed; }
    }

    bool HasMusic {
        get { return simulatedMusicAvailable.HasValue ? simulatedMusicAvailable.Value : (music != null && music.Available); }
    }

    bool IsMusicPlaying {
        get { return simulatedMusicPlaying.HasValue ? simulatedMusicPlaying.Value : (HasMusic && music != null && music.Playing); }
    }

    int MusicSlotCount {
        get { return HasMusic ? 1 : 0; }
    }

    int FileCount {
        get { return files == null ? 0 : files.Length; }
    }

    int FileSlots {
        get { return Math.Max(0, CardCount - MusicSlotCount); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TRACKMOUSEEVENT {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    bool Vertical { get { return edge == Edge.Left || edge == Edge.Right; } }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_LAYERED;
            cp.ClassStyle |= CS_DBLCLKS;
            return cp;
        }
    }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", SetLastError = true)] static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(NativePoint pt);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);
    [STAThread] static void Main() {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        bool unique;
        using (var mutex = new System.Threading.Mutex(true, "Local\\FileBank_109D7E", out unique)) {
            if (!unique) return;
            try {
                string root = Path.Combine(Application.StartupPath, "FileBankData");
                Application.Run(new Shelf(root));
            } catch (Exception ex) { MessageBox.Show(ex.Message, "File Bank"); }
        }
    }

    internal Shelf(string root) {
        Directory.CreateDirectory(root);
        settings = Path.Combine(root, "dock.txt");
        notificationSettings = Path.Combine(root, "notifications.txt");
        previewSettings = Path.Combine(root, "notification-previews.txt");
        bank = new Bank(Path.Combine(root, "Files"));
        files = bank.Load();
        codexNotificationsEnabled = ReadBoolSetting(notificationSettings, true);
        showReplyPreviews = ReadBoolSetting(previewSettings, true);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Text = "File Bank";
        ShowInTaskbar = false;
        TopMost = AllowDrop = true;
        DoubleBuffered = false;
        BackColor = Color.Black;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.Opaque |
            ControlStyles.StandardClick |
            ControlStyles.StandardDoubleClick,
            true);
        SetStyle(ControlStyles.OptimizedDoubleBuffer, false);
        if (File.Exists(settings)) {
            var a = File.ReadAllLines(settings);
            int side, pos;
            if (a.Length >= 3 && int.TryParse(a[0], out side) && side >= 0 && side <= 3 &&
                int.TryParse(a[1], out pos) && pos >= 0 && pos <= 10000) {
                edge = (Edge)side;
                fraction = pos / 10000.0;
                var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == a[2]);
                if (screen != null) area = screen.WorkingArea;
            }
        }
        animation = new AnimationClock(this, OnAnimationTick);
        musicTimer.Tick += delegate {
            if (DesiredMusicTimerIntervalMs() <= 0) {
                musicTimer.Stop();
                return;
            }
            PresentFrame();
        };
        Arrange();
        timer.Tick += delegate {
            if (!expanded && !dropping) {
                timer.Stop();
                SyncHotkeys();
                return;
            }
            if (mode != Mode.Idle || menu.Visible || modal || dropping) {
                SyncHotkeys();
                return;
            }
            if (IsPointerOverVisibleShelf()) {
                pointerInside = true;
                leaveAtTicks = DeadlineTicks(LeaveCollapseDelayMs);
                SyncHotkeys();
                return;
            }
            ClearHoveredState();
            if (pointerInside) {
                pointerInside = false;
                DismissPictureZoom();
                long leaveDeadline = DeadlineTicks(LeaveCollapseDelayMs);
                if (leaveAtTicks > leaveDeadline) leaveAtTicks = leaveDeadline;
            }
            SyncHotkeys();
            if (expanded && Stopwatch.GetTimestamp() >= leaveAtTicks) Expand(false);
        };
        Task.Run(delegate {
            try {
                bank.CleanupArchive(TimeSpan.FromDays(7), 32);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        });
        FormClosing += (s, e) => {
            if (pending > 0 && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                ShowError("Finishing copies first.");
            }
        };
        FormClosed += delegate { DisposeUiResources(); };
        Disposed += delegate { DisposeUiResources(); };
    }

    void DisposeUiResources() {
        UnregisterAllHotkeys();
        if (uiResourcesDisposed) return;
        uiResourcesDisposed = true;
        closingChatPanelOnExit = true;
        monitorAnimActive = false;
        monitorMotion.Stop();
        if (monitorBackdrop != null) {
            var mb = monitorBackdrop;
            monitorBackdrop = null;
            if (!mb.IsDisposed) {
                mb.Dispose();
            }
        }
        if (chatPanel != null) {
            var cp = chatPanel;
            chatPanel = null;
            UnwireChatPanel(cp);
            if (!cp.IsDisposed) {
                cp.Dispose();
            }
        }
        lock (pendingCompletionsSync) {
            pendingCompletions.Clear();
            completionDrainScheduled = false;
        }
        if (codexWatcher != null) {
            var w = codexWatcher;
            codexWatcher = null;
            try { w.Dispose(); } catch (Exception) { }
        }
        if (completionBubble != null) {
            var b = completionBubble;
            completionBubble = null;
            if (!b.IsDisposed) {
                b.Dispose();
            }
        }
        if (music != null) {
            var m = music;
            music = null;
            m.Dispose();
        }
        ClearMusicArtCache();
        if (pictureZoom != null) {
            pictureZoom.Dispose();
            pictureZoom = null;
        }
        if (animation != null) animation.Dispose();
        musicTimer.Dispose();
        timer.Dispose();
        menu.Dispose();
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        EnsureMusicInitialized();
        EnsureCodexWatcherInitialized();
    }

    void EnsureCodexWatcherInitialized() {
        if (codexWatcher != null || uiResourcesDisposed || IsDisposed || Disposing)
            return;
        if (agentWatcherFactory != null) {
            codexWatcher = agentWatcherFactory(OnAgentCompletedFromWatcher);
            return;
        }
        if (codexWatcherFactory != null) {
            codexWatcher = codexWatcherFactory(OnCodexCompletedFromWatcher);
            return;
        }
        if (disableRealCodexWatcher)
            return;
        if (!string.IsNullOrEmpty(agentWatcherT3DbOverride) || !string.IsNullOrEmpty(agentWatcherCodexHomeOverride)) {
            codexWatcher = new AgentCompletionWatcher(OnAgentCompletedFromWatcher, agentWatcherT3DbOverride, agentWatcherCodexHomeOverride);
            return;
        }
        codexWatcher = new AgentCompletionWatcher(OnAgentCompletedFromWatcher);
    }

    void OnCodexCompletedFromWatcher() {
        OnAgentCompletedFromWatcher("Codex", string.Empty);
    }

    void OnAgentCompletedFromWatcher(string provider, string preview) {
        if (uiResourcesDisposed || IsDisposed || Disposing || !IsHandleCreated)
            return;
        string safeProvider = provider ?? string.Empty;
        string safePreview = showReplyPreviews ? (preview ?? string.Empty) : string.Empty;
        bool needInvoke = false;
        lock (pendingCompletionsSync) {
            if (uiResourcesDisposed || IsDisposed || Disposing)
                return;
            while (pendingCompletions.Count >= MaxPendingCompletions) {
                pendingCompletions.Dequeue();
            }
            pendingCompletions.Enqueue(new KeyValuePair<string, string>(safeProvider, safePreview));
            if (!completionDrainScheduled) {
                completionDrainScheduled = true;
                needInvoke = true;
            }
        }
        if (!needInvoke)
            return;
        try {
            BeginInvoke((Action)HandleAgentCompletionsOnUi);
        } catch (ObjectDisposedException) {
            lock (pendingCompletionsSync) { completionDrainScheduled = false; }
        } catch (InvalidOperationException) {
            lock (pendingCompletionsSync) { completionDrainScheduled = false; }
        }
    }

    void HandleAgentCompletionsOnUi() {
        List<KeyValuePair<string, string>> batch = null;
        lock (pendingCompletionsSync) {
            completionDrainScheduled = false;
            if (pendingCompletions.Count > 0) {
                batch = new List<KeyValuePair<string, string>>(pendingCompletions.Count);
                while (pendingCompletions.Count > 0) {
                    batch.Add(pendingCompletions.Dequeue());
                }
            }
        }
        if (uiResourcesDisposed || IsDisposed || Disposing || batch == null || batch.Count == 0)
            return;
        if (ChatVisible) {
            RefreshVisibleUsagePanel();
        }
        if (codexNotificationsEnabled) {
            for (int i = 0; i < batch.Count; i++) {
                ShowCompletionBubble(batch[i].Key, showReplyPreviews ? batch[i].Value : string.Empty);
            }
        }
    }

    void RefreshVisibleUsagePanel() {
        if (!ChatVisible) return;
        var usagePanel = chatPanel as ChatPanel;
        if (usagePanel != null) {
            usagePanel.RefreshUsage();
            return;
        }
        var refreshMethod = chatPanel.GetType().GetMethod("RefreshUsage", Type.EmptyTypes);
        if (refreshMethod != null) {
            refreshMethod.Invoke(chatPanel, null);
        }
    }

    CompletionBubble EnsureCompletionBubble() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return null;
        if (completionBubble == null || completionBubble.IsDisposed) {
            completionBubble = new CompletionBubble();
            completionBubble.SetShowPreviews(showReplyPreviews);
        }
        return completionBubble;
    }

    CompletionBubble.AnchorEdge ToBubbleAnchorEdge() {
        switch (edge) {
            case Edge.Left: return CompletionBubble.AnchorEdge.Left;
            case Edge.Top: return CompletionBubble.AnchorEdge.Top;
            case Edge.Bottom: return CompletionBubble.AnchorEdge.Bottom;
            default: return CompletionBubble.AnchorEdge.Right;
        }
    }

    Rectangle CurrentAvoidRectForBubble() {
        return IsMonitorVisualActive && chatPanel != null && !chatPanel.IsDisposed && chatPanel.Visible
            ? chatPanel.Bounds
            : Rectangle.Empty;
    }

    void SyncBubbleZOrder() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return;
        if (completionBubble != null && !completionBubble.IsDisposed && completionBubble.Visible && completionBubble.IsHandleCreated) {
            completionBubble.EnsureTopMostNoActivate();
        }
    }

    void ShowCompletionBubble(string provider, string preview) {
        CompletionBubble bubble = EnsureCompletionBubble();
        if (bubble == null || bubble.IsDisposed) return;
        bubble.SetShowPreviews(showReplyPreviews);
        bubble.Notify(provider, preview, ToBubbleAnchorEdge(), LiveBounds(), area, CurrentAvoidRectForBubble());
        if (IsMonitorVisualActive) SyncMonitorZOrder();
        else SyncBubbleZOrder();
    }

    void TriggerTestNotification() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return;
        string preview = showReplyPreviews
            ? "Sample notification preview. Agent completions appear here."
            : string.Empty;
        ShowCompletionBubble("Codex", preview);
    }

    void UpdateCompletionBubblePosition() {
        if (completionBubble == null || completionBubble.IsDisposed || !completionBubble.IsActive) return;
        completionBubble.UpdateAnchor(ToBubbleAnchorEdge(), LiveBounds(), area, CurrentAvoidRectForBubble());
    }

    void SetCodexNotificationsEnabled(bool enabled) {
        codexNotificationsEnabled = enabled;
        if (!enabled) {
            lock (pendingCompletionsSync) {
                pendingCompletions.Clear();
            }
            if (completionBubble != null && !completionBubble.IsDisposed) {
                completionBubble.DismissImmediate();
            }
        }
        WriteBoolSetting(notificationSettings, enabled);
    }

    void SetShowReplyPreviews(bool enabled) {
        showReplyPreviews = enabled;
        if (!enabled) {
            lock (pendingCompletionsSync) {
                int count = pendingCompletions.Count;
                for (int i = 0; i < count; i++) {
                    KeyValuePair<string, string> item = pendingCompletions.Dequeue();
                    pendingCompletions.Enqueue(new KeyValuePair<string, string>(item.Key, string.Empty));
                }
            }
        }
        if (completionBubble != null && !completionBubble.IsDisposed) {
            completionBubble.SetShowPreviews(enabled);
        }
        WriteBoolSetting(previewSettings, enabled);
    }

    static bool ReadBoolSetting(string path, bool defaultValue) {
        if (!File.Exists(path)) return defaultValue;
        try {
            string val = File.ReadAllText(path).Trim();
            if (string.Equals(val, "0", StringComparison.Ordinal) ||
                string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            if (string.Equals(val, "1", StringComparison.Ordinal) ||
                string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        } catch (Exception) {
        }
        return defaultValue;
    }

    static void WriteBoolSetting(string path, bool value) {
        try {
            File.WriteAllText(path, value ? "1" : "0");
        } catch (Exception) {
        }
    }

    void EnsureMusicInitialized() {
        if (music != null || disableRealMusic || uiResourcesDisposed || IsDisposed || Disposing)
            return;
        music = new AppleMusic(this, OnMusicChanged);
        SyncMusicState();
    }

    void OnMusicChanged() {
        RunOnUi(SyncMusicState);
    }

    void SyncMusicState() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return;
        bool hasMusic = HasMusic;
        bool availabilityChanged = hasMusic != lastMusicAvailable;
        if (availabilityChanged) {
            lastMusicAvailable = hasMusic;
            DismissPictureZoom();
            CancelScrollDrag(false);
            int maxFirst = Math.Max(0, FileCount - FileSlots);
            if (first > maxFirst) first = maxFirst;
            if (first < 0) first = 0;
            hover = -1;
            if (selected >= FileCount) selected = -1;
            Arrange();
        } else {
            if (!HasScrollOverflow) CancelScrollDrag(false);
            Arrange();
            PresentFrame();
        }
        if (expanded && !animation.Enabled && mode == Mode.Idle && !dropping && !modal && !menu.Visible &&
            CurrentMouseButtons() == MouseButtons.None && IsPointerOverVisibleShelf()) {
            Point pt = ScreenToClientPoint(CurrentCursorPosition());
            int nextHover = Hit(pt);
            bool nextScrollHover = IsScrollInteractive && ScrollHitRect().Contains(pt);
            if (nextHover != hover || nextScrollHover != hoverScrollbar) {
                hover = nextHover;
                hoverScrollbar = nextScrollHover;
                PresentFrame();
            }
        }
        SyncHotkeys();
        SyncMusicTimer();
    }

    int DesiredMusicTimerIntervalMs() {
        if (uiResourcesDisposed || IsDisposed || Disposing || !IsHandleCreated || !Visible)
            return 0;
        if (!HasMusic || !IsMusicPlaying)
            return 0;
        if (animation.Enabled)
            return 0;
        if (!expanded && openness <= 0.001 && lastStraightEdge >= 0)
            return CompactMusicTimerMs;
        if (expanded && openness >= 0.999)
            return ExpandedMusicTimerMs;
        return 0;
    }

    void SyncMusicTimer() {
        if (IsMonitorVisualActive && !positioningChatPanel)
            PositionChatPanel();
        UpdateCompletionBubblePosition();
        int desired = DesiredMusicTimerIntervalMs();
        if (desired <= 0) {
            if (musicTimer.Enabled) musicTimer.Stop();
            return;
        }
        if (musicTimer.Interval != desired)
            musicTimer.Interval = desired;
        if (!musicTimer.Enabled)
            musicTimer.Start();
    }

    Rectangle LiveBounds() {
        return lastRailRect.IsEmpty ? Bounds : lastRailRect;
    }

    Point ClientToScreenPoint(Point client) {
        Rectangle liveBounds = LiveBounds();
        return new Point(liveBounds.X + client.X, liveBounds.Y + client.Y);
    }

    static long DeadlineTicks(int milliseconds) {
        return Stopwatch.GetTimestamp() + (Stopwatch.Frequency * milliseconds) / 1000;
    }

    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        PresentFrame();
        animation.EnsureArmedIfNeeded();
        SyncMusicTimer();
    }

    protected override void OnPaintBackground(PaintEventArgs e) {
    }

    Point CurrentCursorPosition() {
        return cursorPositionProvider != null ? cursorPositionProvider() : Cursor.Position;
    }

    MouseButtons CurrentMouseButtons() {
        return mouseButtonsProvider != null ? mouseButtonsProvider() : MouseButtons;
    }

    Point ScreenToClientPoint(Point screen) {
        Rectangle liveBounds = LiveBounds();
        return new Point(screen.X - liveBounds.X, screen.Y - liveBounds.Y);
    }

    bool IsCursorOnShelf() {
        Rectangle liveBounds = LiveBounds();
        Point cursor = CurrentCursorPosition();
        Point pt = new Point(cursor.X - liveBounds.X, cursor.Y - liveBounds.Y);
        return liveBounds.Contains(cursor) && ContainsShelfPoint(pt);
    }

    bool IsPointerOverVisibleShelf() {
        if (!IsHandleCreated || IsDisposed || !Visible) return false;
        if (!IsCursorOnShelf()) return false;
        Point cursor = CurrentCursorPosition();
        return WindowFromPoint(new NativePoint { x = cursor.X, y = cursor.Y }) == Handle;
    }

    bool CanRegisterShelfHotkey() {
        return IsHandleCreated && !IsDisposed && !Disposing && Visible &&
               expanded && pointerInside && !ChatVisible &&
               mode == Mode.Idle && !dropping && !modal && !menu.Visible &&
               !ContainsFocus && !suppressHotkeyUntilPointerActivity &&
               IsPointerOverVisibleShelf();
    }

    bool ShouldRegisterPasteHotkey() {
        return CanRegisterShelfHotkey();
    }

    bool TryGetHoveredVisibleCard(out int index) {
        index = -1;
        if (!expanded || animation.Enabled || files == null || files.Length == 0) return false;
        if (hover < first || hover >= first + FileSlots || hover >= files.Length) return false;
        index = hover;
        return true;
    }

    bool CanDeleteBankItem(FileSystemInfo item) {
        return item != null && !string.IsNullOrEmpty(item.FullName) && !IsTransferring(item);
    }

    bool ShouldRegisterDeleteHotkey(out FileSystemInfo target) {
        target = null;
        if (!CanRegisterShelfHotkey()) return false;
        int index;
        if (!TryGetHoveredVisibleCard(out index)) return false;
        if (Hit(ScreenToClientPoint(CurrentCursorPosition())) != index) return false;
        FileSystemInfo candidate = files[index];
        if (!CanDeleteBankItem(candidate)) return false;
        target = candidate;
        return true;
    }

    void SyncHotkeys() {
        SyncHotkey(ref pasteHotkey, ShouldRegisterPasteHotkey());
        FileSystemInfo deleteTarget;
        SyncHotkey(ref deleteHotkey, ShouldRegisterDeleteHotkey(out deleteTarget));
    }

    void SyncHotkey(ref HotkeySlot slot, bool shouldRegister) {
        if (shouldRegister) {
            if (!slot.Registered) {
                if (RegisterHotKey(Handle, slot.Id, slot.Modifiers, slot.VirtualKey)) {
                    slot.Registered = true;
                    slot.Hwnd = Handle;
                }
            }
        } else {
            UnregisterHotkey(ref slot);
        }
    }

    void UnregisterAllHotkeys() {
        UnregisterHotkey(ref pasteHotkey);
        UnregisterHotkey(ref deleteHotkey);
    }

    void UnregisterHotkey(ref HotkeySlot slot) {
        if (!slot.Registered) return;
        IntPtr hwnd = slot.Hwnd != IntPtr.Zero ? slot.Hwnd : (IsHandleCreated ? Handle : IntPtr.Zero);
        slot.Registered = false;
        slot.Hwnd = IntPtr.Zero;
        if (hwnd != IntPtr.Zero) {
            UnregisterHotKey(hwnd, slot.Id);
        }
    }

    protected override void OnActivated(EventArgs e) {
        base.OnActivated(e);
        if (IsMonitorVisualActive) SyncMonitorZOrder();
        else SyncBubbleZOrder();
        SyncHotkeys();
    }

    protected override void OnDeactivate(EventArgs e) {
        suppressHotkeyUntilPointerActivity = true;
        UnregisterAllHotkeys();
        base.OnDeactivate(e);
    }

    protected override void OnVisibleChanged(EventArgs e) {
        base.OnVisibleChanged(e);
        SyncHotkeys();
        SyncMusicTimer();
    }

    protected override void OnHandleDestroyed(EventArgs e) {
        UnregisterAllHotkeys();
        base.OnHandleDestroyed(e);
    }

    void EnsureMouseLeaveTracking() {
        if (mouseLeaveTracking || !IsHandleCreated || IsDisposed) return;
        var tme = new TRACKMOUSEEVENT {
            cbSize = (uint)Marshal.SizeOf(typeof(TRACKMOUSEEVENT)),
            dwFlags = TME_LEAVE,
            hwndTrack = Handle,
            dwHoverTime = 0
        };
        if (TrackMouseEvent(ref tme)) mouseLeaveTracking = true;
    }

    void ClearHoveredState() {
        if (hover != -1 || hoverMusicCard || hoverScrollbar) {
            hover = -1;
            hoverMusicCard = false;
            hoverScrollbar = false;
            PresentFrame();
        }
    }

    void HandlePointerLeave() {
        DismissPictureZoom();
        ClearHoveredState();
        suppressHotkeyUntilPointerActivity = false;
        if (pointerInside) {
            pointerInside = false;
            if (expanded) {
                leaveAtTicks = DeadlineTicks(LeaveCollapseDelayMs);
                timer.Start();
            }
        }
        UnregisterAllHotkeys();
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == WM_NCHITTEST) {
            long lp = m.LParam.ToInt64();
            int screenX = unchecked((short)(lp & 0xFFFF));
            int screenY = unchecked((short)((lp >> 16) & 0xFFFF));
            Rectangle liveBounds = LiveBounds();
            Point client = new Point(screenX - liveBounds.X, screenY - liveBounds.Y);
            m.Result = (IntPtr)(ContainsShelfPoint(client) ? HTCLIENT : HTTRANSPARENT);
            return;
        }
        if (m.Msg == WM_MOUSEMOVE) {
            long lp = m.LParam.ToInt64();
            Point client = new Point(
                unchecked((short)(lp & 0xFFFF)),
                unchecked((short)((lp >> 16) & 0xFFFF)));
            if (ContainsShelfPoint(client)) {
                EnsureMouseLeaveTracking();
                if (mode == Mode.Idle && !dropping && !suppressHoverUntilCollapsed && CurrentMouseButtons() == MouseButtons.None) {
                    suppressHotkeyUntilPointerActivity = false;
                    pointerInside = true;
                    if (!expanded) Expand(true);
                    else leaveAtTicks = DeadlineTicks(LeaveCollapseDelayMs);
                    SyncHotkeys();
                }
                base.WndProc(ref m);
            } else {
                bool prevSuppress = suppressMouseEnterExpand;
                if (mode == Mode.Idle && CurrentMouseButtons() == MouseButtons.None) {
                    suppressMouseEnterExpand = true;
                    ClearHoveredState();
                    if (Cursor != Cursors.Default) Cursor = Cursors.Default;
                }
                try {
                    base.WndProc(ref m);
                } finally {
                    suppressMouseEnterExpand = prevSuppress;
                }
            }
            return;
        }
        if (m.Msg == WM_MOUSELEAVE) {
            mouseLeaveTracking = false;
            handlingMouseLeave = true;
            try {
                base.WndProc(ref m);
            } finally {
                bool stillNeedsLeave = handlingMouseLeave;
                handlingMouseLeave = false;
                if (stillNeedsLeave) HandlePointerLeave();
            }
            return;
        }
        if (m.Msg == WM_HOTKEY) {
            int hotkeyId = m.WParam.ToInt32();
            if (hotkeyId == PasteHotkeyId) {
                if (ShouldRegisterPasteHotkey()) {
                    Paste();
                } else {
                    UnregisterHotkey(ref pasteHotkey);
                }
                m.Result = IntPtr.Zero;
                return;
            }
            if (hotkeyId == DeleteHotkeyId) {
                FileSystemInfo deleteTarget;
                if (ShouldRegisterDeleteHotkey(out deleteTarget)) {
                    DeleteBankItemImmediate(deleteTarget);
                } else {
                    UnregisterHotkey(ref deleteHotkey);
                }
                m.Result = IntPtr.Zero;
                return;
            }
        }
        if (m.Msg == WM_ACTIVATEAPP && m.WParam == IntPtr.Zero) {
            suppressHotkeyUntilPointerActivity = true;
            UnregisterAllHotkeys();
        }
        base.WndProc(ref m);
        if (m.Msg == WM_DISPLAYCHANGE || (m.Msg == WM_SETTINGCHANGE && m.WParam.ToInt32() == SPI_SETWORKAREA)) {
            if (IsHandleCreated && !IsDisposed) RefreshWorkingArea();
        }
    }

    void RefreshWorkingArea() {
        Rectangle nextArea = Screen.FromRectangle(LiveBounds()).WorkingArea;
        if (nextArea != area) {
            DismissPictureZoom();
            area = nextArea;
            Arrange();
        }
        if (IsMonitorVisualActive) PositionChatPanel();
        UpdateCompletionBubblePosition();
    }

    static double EaseExpand(double t) {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;
        // Cubic Bezier (0.28, 0.0, 0.20, 1.0): gentle initial acceleration, smooth settle.
        const double x1 = 0.28;
        const double x2 = 0.20;
        const double ax = 1.0 - 3.0 * x2 + 3.0 * x1;
        const double bx = 3.0 * x2 - 6.0 * x1;
        const double cx = 3.0 * x1;
        double u = t;
        for (int i = 0; i < 5; i++) {
            double x = ((ax * u + bx) * u + cx) * u - t;
            double dx = (3.0 * ax * u + 2.0 * bx) * u + cx;
            if (Math.Abs(x) < 1e-7 || dx < 1e-6) break;
            u -= x / dx;
            if (u < 0.0) u = 0.0;
            else if (u > 1.0) u = 1.0;
        }
        return u * u * (3.0 - 2.0 * u);
    }

    static double EaseClose(double t) {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;
        return t * t * (3.0 - 2.0 * t);
    }

    static float EvaluatePulseOffset(double t, float originPx) {
        if (t <= 0.0) return originPx;
        if (t >= 1.0) return 0f;
        const double attackFraction = 0.38;
        if (t < attackFraction) {
            double u = t / attackFraction;
            double inv = 1.0 - u;
            double easedOut = 1.0 - inv * inv * inv;
            return originPx + (PulseMaxOffsetPx - originPx) * (float)easedOut;
        }
        double r = (t - attackFraction) / (1.0 - attackFraction);
        double smoothReturn = 1.0 - (r * r * (3.0 - 2.0 * r));
        return PulseMaxOffsetPx * (float)smoothReturn;
    }

    void SyncAnimationClock() {
        if (transitionActive || pulseActive || monitorAnimActive) animation.Start();
        else animation.Stop();
    }

    void StartPulse() {
        pulseOriginPx = pulseOffsetPx;
        pulseActive = true;
        pulseMotion.Restart();
        SyncAnimationClock();
        SyncMusicTimer();
    }

    void CancelPulse(bool repaint) {
        bool hadPulse = pulseActive || pulseOffsetPx > 0f;
        pulseActive = false;
        pulseOffsetPx = 0f;
        pulseOriginPx = 0f;
        pulseMotion.Stop();
        SyncAnimationClock();
        if (repaint && hadPulse) {
            Arrange();
        }
    }

    void StartTransition(bool show, double fullDurationMs) {
        if (show) {
            suppressHoverUntilCollapsed = false;
            if (monitorPhase == MonitorPhase.Closing) {
                CancelMonitorClosingVisuals();
            }
        } else {
            DismissPictureZoom();
        }
        expanded = show;
        hover = -1;
        hoverMusicCard = false;
        hoverScrollbar = false;
        origin = openness;
        double target = show ? 1.0 : 0.0;
        double distance = Math.Abs(target - origin);
        if (distance < 1e-6) {
            openness = target;
            if (!show) suppressHoverUntilCollapsed = false;
            transitionActive = false;
            motion.Stop();
            SyncAnimationClock();
            Arrange();
            return;
        }
        animDurationMs = Math.Max(16.0, fullDurationMs * distance);
        transitionActive = true;
        motion.Restart();
        SyncAnimationClock();
        SyncMusicTimer();
    }

    void OnAnimationTick() {
        bool transitionFinished = false;
        if (transitionActive) {
            double target = expanded ? 1.0 : 0.0;
            double elapsed = Math.Min(1.0, motion.Elapsed.TotalMilliseconds / animDurationMs);
            double eased = expanded ? EaseExpand(elapsed) : EaseClose(elapsed);
            openness = origin + (target - origin) * eased;
            if (elapsed >= 1.0) {
                transitionActive = false;
                transitionFinished = true;
                motion.Stop();
                openness = target;
                if (!expanded) suppressHoverUntilCollapsed = false;
            }
        }
        bool pulseFinished = false;
        if (pulseActive) {
            double pElapsed = Math.Min(1.0, pulseMotion.Elapsed.TotalMilliseconds / PulseDurationMs);
            pulseOffsetPx = EvaluatePulseOffset(pElapsed, pulseOriginPx);
            if (pElapsed >= 1.0) {
                pulseActive = false;
                pulseFinished = true;
                pulseOffsetPx = 0f;
                pulseOriginPx = 0f;
                pulseMotion.Stop();
            }
        }
        bool monitorFinished = false;
        bool monitorOpening = monitorPhase == MonitorPhase.Opening;
        if (monitorAnimActive) {
            double mTarget = monitorOpening ? 1.0 : 0.0;
            double mElapsed = Math.Min(1.0, monitorMotion.Elapsed.TotalMilliseconds / monitorDurationMs);
            double mEased = monitorOpening ? EaseExpand(mElapsed) : EaseClose(mElapsed);
            monitorOpenness = monitorOrigin + (mTarget - monitorOrigin) * mEased;
            if (mElapsed >= 1.0) {
                monitorAnimActive = false;
                monitorFinished = true;
                monitorMotion.Stop();
                monitorOpenness = mTarget;
            }
        }
        SyncAnimationClock();
        Arrange();
        if (IsMonitorVisualActive && !positioningChatPanel) {
            PositionChatPanel();
        }
        if (monitorFinished) {
            if (monitorPhase == MonitorPhase.Opening) {
                monitorPhase = MonitorPhase.Open;
                UpdateMonitorAnimationVisuals();
                SyncMonitorZOrder();
            } else if (monitorPhase == MonitorPhase.Closing) {
                FinishMonitorClose();
            }
        }
        if (!transitionActive && !pulseActive && (transitionFinished || pulseFinished)) {
            if (expanded && mode == Mode.Idle && !dropping && !modal && !menu.Visible &&
                CurrentMouseButtons() == MouseButtons.None && IsPointerOverVisibleShelf()) {
                Point client = ScreenToClientPoint(CurrentCursorPosition());
                pointerInside = true;
                leaveAtTicks = DeadlineTicks(LeaveCollapseDelayMs);
                int nextHover = Hit(client);
                bool overScroll = IsScrollInteractive && ScrollHitRect().Contains(client);
                bool overMusic = !overScroll && HasMusic && body.Contains(client) && CardRect(0).Contains(client);
                if (nextHover != hover || overMusic != hoverMusicCard || overScroll != hoverScrollbar) {
                    hover = nextHover;
                    hoverMusicCard = overMusic;
                    hoverScrollbar = overScroll;
                    PresentFrame();
                }
                Cursor nextCursor = CursorForPoint(client, nextHover, overScroll);
                if (Cursor != nextCursor) Cursor = nextCursor;
            } else if (!IsPointerOverVisibleShelf()) {
                ClearHoveredState();
            }
            SyncHotkeys();
            SyncMusicTimer();
        }
        if (onAnimationFrame != null) onAnimationFrame();
    }

    void Expand(bool show) {
        if (show && ChatVisible) {
            return;
        }
        if (show) {
            if (IsPointerOverVisibleShelf()) pointerInside = true;
            leaveAtTicks = DeadlineTicks(pointerInside ? LeaveCollapseDelayMs : ProgrammaticExpandLingerMs);
            timer.Start();
        } else {
            DismissPictureZoom();
            pointerInside = false;
            suppressHotkeyUntilPointerActivity = false;
            leaveAtTicks = 0;
            timer.Stop();
            UnregisterAllHotkeys();
        }
        if (expanded == show) {
            if (show) SyncHotkeys();
            return;
        }
        StartTransition(show, show ? ExpandDurationMs : CloseDurationMs);
        if (show) SyncHotkeys();
    }

    void ShowError(string message) {
        modal = true;
        UnregisterAllHotkeys();
        try { MessageBox.Show(this, message, "File Bank", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { modal = false; SyncHotkeys(); }
    }

    void RefreshFiles() {
        RefreshFiles(false);
    }

    void RefreshFiles(bool keepScroll) {
        DismissPictureZoom();
        CancelScrollDrag(false);
        files = bank.Load();
        Arrange();
        if (keepScroll) {
            int maxFirst = Math.Max(0, FileCount - FileSlots);
            if (first > maxFirst) first = maxFirst;
            if (first < 0) first = 0;
        } else {
            first = 0;
        }
        selected = hover = -1;
        PresentFrame();
        SyncHotkeys();
    }

    void RunOnUi(Action action) {
        if (IsDisposed || Disposing) return;
        if (!InvokeRequired) {
            action();
            return;
        }
        if (IsHandleCreated) {
            try { BeginInvoke(action); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    async void Import(string[] paths) {
        if (paths == null || paths.Length == 0) return;
        Expand(true); pending += paths.Length; PresentFrame();
        int errors = 0;
        string error = null;
        var previous = queue;
        queue = Task.Run(async delegate {
            await previous.ConfigureAwait(false);
            foreach (var path in paths) {
                try { bank.Add(path); }
                catch (Exception ex) { errors++; error = ex.Message; }
                RunOnUi(delegate {
                    if (!IsDisposed) {
                        pending--;
                        PresentFrame();
                    }
                });
            }
        });
        await queue.ConfigureAwait(false);
        RunOnUi(delegate {
            if (IsDisposed) return;
            RefreshFiles(false);
            if (errors > 0) ShowError(errors + " item(s) skipped.\n" + error);
        });
    }

    async void ExportToDesktopAsync(FileSystemInfo item) {
        if (item == null || !inFlight.Add(item.FullName)) return;
        SyncHotkeys();
        pending++;
        PresentFrame();
        Point dropPoint = desktopDropPoint;
        string error = null;
        string exportedPath = null;
        var previous = queue;
        string targetDir = desktopDirectory;
        queue = Task.Run(async delegate {
            await previous.ConfigureAwait(false);
            try {
                exportedPath = Export.CopyUniqueAtomic(item, targetDir);
                bank.Remove(item);
            } catch (Exception ex) {
                error = ex.Message;
            }
        });
        await queue.ConfigureAwait(false);
        RunOnUi(delegate {
            inFlight.Remove(item.FullName);
            if (IsDisposed) return;
            pending--;
            RefreshFiles(true);
            if (error != null) ShowError(error);
        });
        if (!string.IsNullOrEmpty(exportedPath)) {
            await Export.PositionDesktopItemAsync(exportedPath, dropPoint).ConfigureAwait(false);
        }
    }

    sealed class WinFormsPasteDataObject : Bank.IPasteDataObject, IDisposable {
        const int CfBitmap = 2;
        const int CfDib = 8;
        const int ClipbrdECantOpen = unchecked((int)0x800401D0);
        const int StatFlagNoname = 1;

        [DllImport("ole32.dll")]
        static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM pmedium);

        [DllImport("kernel32.dll")]
        static extern UIntPtr GlobalSize(IntPtr hMem);

        [DllImport("kernel32.dll")]
        static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GlobalUnlock(IntPtr hMem);

        readonly IDataObject data;
        readonly List<IDisposable> ownedDisposables = new List<IDisposable>();
        bool disposed;

        public WinFormsPasteDataObject(IDataObject data) { this.data = data; }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            for (int i = 0; i < ownedDisposables.Count; i++) {
                try { ownedDisposables[i].Dispose(); }
                catch (Exception) { }
            }
            ownedDisposables.Clear();
        }

        static bool IsAutoConvertAllowedFormat(string format) {
            return string.Equals(format, "FileDrop", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "UnicodeText", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "Text", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsImageFormat(string format) {
            return string.Equals(format, "PNG", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "image/png", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "Bitmap", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "DeviceIndependentBitmap", StringComparison.OrdinalIgnoreCase);
        }

        public bool GetDataPresent(string format, bool autoConvert) {
            if (data == null || disposed || string.IsNullOrEmpty(format)) return false;
            if (IsAutoConvertAllowedFormat(format)) return data.GetDataPresent(format, autoConvert);
            if (IsImageFormat(format)) return data.GetDataPresent(format, false);
            return false;
        }

        public object GetData(string format, bool autoConvert) {
            if (data == null || disposed || string.IsNullOrEmpty(format)) return null;
            if (IsAutoConvertAllowedFormat(format)) return data.GetData(format, autoConvert);

            var comData = data as System.Runtime.InteropServices.ComTypes.IDataObject;
            if (string.Equals(format, "PNG", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(format, "image/png", StringComparison.OrdinalIgnoreCase)) {
                byte[] bytes;
                bool handled;
                if (TryReadComBytes(comData, unchecked((short)DataFormats.GetFormat(format).Id), true, Bank.MaxClipboardImageBytes, out bytes, out handled))
                    return bytes;
                return handled ? null : data.GetData(format, false);
            }

            if (string.Equals(format, "DeviceIndependentBitmap", StringComparison.OrdinalIgnoreCase)) {
                byte[] bytes;
                bool handled;
                if (TryReadComBytes(comData, CfDib, false, Bank.MaxClipboardImageBytes, out bytes, out handled))
                    return bytes;
                return handled ? null : data.GetData("DeviceIndependentBitmap", false);
            }

            if (string.Equals(format, "Bitmap", StringComparison.OrdinalIgnoreCase)) {
                Bitmap bmp;
                bool handled;
                if (TryReadComHBitmap(comData, out bmp, out handled))
                    return bmp;
                return handled ? null : data.GetData("Bitmap", false) as Image;
            }

            return null;
        }

        static bool TryReadComBytes(
            System.Runtime.InteropServices.ComTypes.IDataObject comData,
            short cfFormat,
            bool allowStream,
            int maxBytes,
            out byte[] bytes,
            out bool handled) {
            bytes = null;
            handled = false;
            if (comData == null) return false;

            if (TryReadComTymed(comData, cfFormat, System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL, maxBytes, out bytes, out handled))
                return true;
            if (bytes == null && allowStream) {
                bool streamHandled;
                if (TryReadComTymed(comData, cfFormat, System.Runtime.InteropServices.ComTypes.TYMED.TYMED_ISTREAM, maxBytes, out bytes, out streamHandled)) {
                    handled = true;
                    return true;
                }
                handled = handled || streamHandled;
            }
            return false;
        }

        static bool TryReadComTymed(
            System.Runtime.InteropServices.ComTypes.IDataObject comData,
            short cfFormat,
            System.Runtime.InteropServices.ComTypes.TYMED tymed,
            int maxBytes,
            out byte[] bytes,
            out bool handled) {
            bytes = null;
            handled = false;
            var fmt = new System.Runtime.InteropServices.ComTypes.FORMATETC {
                cfFormat = cfFormat,
                ptd = IntPtr.Zero,
                dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = tymed
            };
            var stg = new System.Runtime.InteropServices.ComTypes.STGMEDIUM();
            try {
                comData.GetData(ref fmt, out stg);
            } catch (COMException ex) {
                if (ex.ErrorCode == ClipbrdECantOpen) throw;
                handled = true;
                return false;
            } catch (ExternalException) {
                throw;
            }

            if (stg.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_NULL)
                return false;

            handled = true;
            try {
                if (stg.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL && stg.unionmember != IntPtr.Zero) {
                    bytes = ReadHGlobalBounded(stg.unionmember, maxBytes);
                    return bytes != null;
                }
                if (stg.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_ISTREAM && stg.unionmember != IntPtr.Zero) {
                    bytes = ReadIStreamBounded(stg.unionmember, maxBytes);
                    return bytes != null;
                }
                return false;
            } finally {
                ReleaseStgMedium(ref stg);
            }
        }

        bool TryReadComHBitmap(
            System.Runtime.InteropServices.ComTypes.IDataObject comData,
            out Bitmap bitmap,
            out bool handled) {
            bitmap = null;
            handled = false;
            if (comData == null) return false;

            var fmt = new System.Runtime.InteropServices.ComTypes.FORMATETC {
                cfFormat = CfBitmap,
                ptd = IntPtr.Zero,
                dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_GDI
            };
            var stg = new System.Runtime.InteropServices.ComTypes.STGMEDIUM();
            try {
                comData.GetData(ref fmt, out stg);
            } catch (COMException ex) {
                if (ex.ErrorCode == ClipbrdECantOpen) throw;
                handled = true;
                return false;
            } catch (ExternalException) {
                throw;
            }

            if (stg.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_NULL)
                return false;

            handled = true;
            try {
                if (stg.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_GDI && stg.unionmember != IntPtr.Zero) {
                    bitmap = Image.FromHbitmap(stg.unionmember);
                    ownedDisposables.Add(bitmap);
                    return true;
                }
                return false;
            } catch (ArgumentException) {
                return false;
            } catch (ExternalException) {
                return false;
            } finally {
                ReleaseStgMedium(ref stg);
            }
        }

        static byte[] ReadHGlobalBounded(IntPtr hMem, int maxBytes) {
            ulong size = GlobalSize(hMem).ToUInt64();
            if (size == 0 || size > (ulong)maxBytes) return null;
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return null;
            try {
                var bytes = new byte[(int)size];
                Marshal.Copy(ptr, bytes, 0, (int)size);
                return bytes;
            } finally {
                GlobalUnlock(hMem);
            }
        }

        static byte[] ReadIStreamBounded(IntPtr unk, int maxBytes) {
            var stream = Marshal.GetObjectForIUnknown(unk) as System.Runtime.InteropServices.ComTypes.IStream;
            if (stream == null) return null;
            IntPtr pcbRead = IntPtr.Zero;
            try {
                System.Runtime.InteropServices.ComTypes.STATSTG stat;
                stream.Stat(out stat, StatFlagNoname);
                if (stat.cbSize > maxBytes) return null;
                int capacity = stat.cbSize > 0 ? (int)stat.cbSize : 0;
                pcbRead = Marshal.AllocCoTaskMem(4);
                var buffer = new byte[81920];
                using (var ms = new MemoryStream(capacity)) {
                    int total = 0;
                    while (true) {
                        Marshal.WriteInt32(pcbRead, 0);
                        stream.Read(buffer, buffer.Length, pcbRead);
                        int read = Marshal.ReadInt32(pcbRead);
                        if (read <= 0) break;
                        if (read > maxBytes - total) return null;
                        ms.Write(buffer, 0, read);
                        total += read;
                    }
                    return total > 0 ? ms.ToArray() : null;
                }
            } catch (COMException) {
                return null;
            } finally {
                if (pcbRead != IntPtr.Zero) Marshal.FreeCoTaskMem(pcbRead);
                if (Marshal.IsComObject(stream)) Marshal.ReleaseComObject(stream);
            }
        }
    }

    static Bank.IPasteDataObject ReadClipboardDataObject() {
        var data = Clipboard.GetDataObject();
        return data == null ? null : new WinFormsPasteDataObject(data);
    }

    async void ImportGenerated(Action addItem) {
        Expand(true);
        pending++;
        PresentFrame();
        string error = null;
        var previous = queue;
        queue = Task.Run(async delegate {
            await previous.ConfigureAwait(false);
            try { addItem(); }
            catch (Exception ex) { error = ex.Message; }
        });
        await queue.ConfigureAwait(false);
        RunOnUi(delegate {
            if (IsDisposed) return;
            pending--;
            RefreshFiles(false);
            if (error != null) ShowError(error);
        });
    }

    void Paste() {
        try {
            var payload = Bank.ReadPastePayloadWithRetry(ReadClipboardDataObject, ClipboardRetryAttempts, ClipboardRetryDelayMs);
            if (payload == null) return;
            if (payload.Paths != null && payload.Paths.Length > 0) {
                Import(payload.Paths);
            } else if (payload.PngBytes != null && payload.PngBytes.Length > 0) {
                byte[] pngBytes = payload.PngBytes;
                ImportGenerated(delegate { bank.AddPng(pngBytes); });
            } else if (!string.IsNullOrEmpty(payload.Text)) {
                string text = payload.Text;
                ImportGenerated(delegate { bank.AddText(text); });
            }
        } catch (Exception e) {
            ShowError(e.Message);
        }
    }

    protected override void OnDragEnter(DragEventArgs e) {
        if (mode == Mode.Export || !e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.None; return; }
        e.Effect = e.AllowedEffect & DragDropEffects.Copy;
        dropping = e.Effect != DragDropEffects.None;
        if (dropping) {
            DismissPictureZoom();
            CancelScrollDrag(false);
            Expand(true);
        }
        PresentFrame();
        SyncHotkeys();
    }
    protected override void OnDragOver(DragEventArgs e) { e.Effect = dropping ? e.AllowedEffect & DragDropEffects.Copy : DragDropEffects.None; }
    protected override void OnDragLeave(EventArgs e) {
        dropping = false;
        CancelScrollDrag(false);
        pointerInside = false;
        leaveAtTicks = DeadlineTicks(DragLeaveDelayMs);
        if (expanded) timer.Start();
        PresentFrame();
        SyncHotkeys();
    }
    protected override void OnDragDrop(DragEventArgs e) {
        bool accepted = dropping && (e.AllowedEffect & DragDropEffects.Copy) != 0;
        e.Effect = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        dropping = false; CancelScrollDrag(false); PresentFrame(); SyncHotkeys();
        if (accepted) Import(e.Data.GetData(DataFormats.FileDrop) as string[]);
    }

    protected override void OnGiveFeedback(GiveFeedbackEventArgs gfbevent) {
        if (mode == Mode.Export) lastDragEffect = gfbevent.Effect;
        base.OnGiveFeedback(gfbevent);
    }

    protected override void OnQueryContinueDrag(QueryContinueDragEventArgs qcdevent) {
        if (mode == Mode.Export && !textOnlyExport && qcdevent != null && qcdevent.Action == DragAction.Drop && !qcdevent.EscapePressed) {
            Point dropPoint = Cursor.Position;
            if ((lastDragEffect & DragDropEffects.Copy) != 0 && Export.IsDesktopBackground(dropPoint)) {
                desktopDrop = true;
                desktopDropPoint = dropPoint;
                qcdevent.Action = DragAction.Cancel;
                return;
            }
        }
        base.OnQueryContinueDrag(qcdevent);
    }

    internal Action<string> copyTextSink = null;
    internal Action<StringCollection> copyDropSink = null;

    internal static bool TryBuildCopyPayload(FileSystemInfo f, out string noteText, out string dropPath, out string error) {
        noteText = null;
        dropPath = null;
        error = null;
        if (f == null) return false;
        if (Bank.IsNoteFile(f)) {
            if (!Bank.TryReadNoteText(f.FullName, out noteText)) {
                error = "Could not read text note.";
                return false;
            }
            return true;
        }
        dropPath = f.FullName;
        return true;
    }

    static void WriteTextToSystemClipboard(string text) {
        if (!string.IsNullOrEmpty(text)) {
            Clipboard.SetText(text, TextDataFormat.UnicodeText);
            return;
        }
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, true, string.Empty);
        Clipboard.SetDataObject(data, true);
    }

    void Copy(FileSystemInfo f) {
        string noteText;
        string dropPath;
        string error;
        if (!TryBuildCopyPayload(f, out noteText, out dropPath, out error)) {
            if (!string.IsNullOrEmpty(error)) ShowError(error);
            return;
        }
        try {
            if (noteText != null) {
                if (copyTextSink != null) copyTextSink(noteText);
                else WriteTextToSystemClipboard(noteText);
            } else if (!string.IsNullOrEmpty(dropPath)) {
                var list = new StringCollection { dropPath };
                if (copyDropSink != null) copyDropSink(list);
                else Clipboard.SetFileDropList(list);
            }
        }
        catch (Exception e) { ShowError(e.Message); }
    }

    void Reveal(FileSystemInfo f) {
        if (f == null || Bank.IsNoteFile(f)) return;
        try { Process.Start("explorer.exe", "/select,\"" + f.FullName + "\""); }
        catch (Exception e) { ShowError(e.Message); }
    }

    void Remove(FileSystemInfo f) {
        if (!CanDeleteBankItem(f)) return;
        modal = true;
        UnregisterAllHotkeys();
        try {
            if (MessageBox.Show(this, "Delete the bank copy of " + f.Name + "?\nThe original is untouched.", "File Bank",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes) {
                bank.Remove(f); RefreshFiles(true);
            }
        } catch (Exception e) {
            MessageBox.Show(this, e.Message, "File Bank", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { modal = false; SyncHotkeys(); }
    }

    void DeleteBankItemImmediate(FileSystemInfo item) {
        if (mode != Mode.Idle || dropping || modal || menu.Visible || !CanDeleteBankItem(item)) return;
        try {
            bank.Remove(item);
        } catch (FileNotFoundException) {
        } catch (DirectoryNotFoundException) {
        } catch (Exception ex) {
            RefreshFiles(true);
            ShowError(ex.Message);
            return;
        }
        RefreshFiles(true);
    }

    const int DragLeaveDeadlineMs = 60;

    enum DragExportOutcome { None, DesktopExport, ArchiveExport }

    string activeDragPath;

    bool IsTransferring(FileSystemInfo item) {
        if (item == null || string.IsNullOrEmpty(item.FullName)) return false;
        return inFlight.Contains(item.FullName) ||
            (!string.IsNullOrEmpty(activeDragPath) &&
             StringComparer.OrdinalIgnoreCase.Equals(activeDragPath, item.FullName));
    }

    static DragExportOutcome ClassifyDragExport(bool isDesktopDrop, DragDropEffects result, bool copyConfirmed) {
        if (isDesktopDrop) return DragExportOutcome.DesktopExport;
        if ((result & DragDropEffects.Copy) != 0 && copyConfirmed) return DragExportOutcome.ArchiveExport;
        return DragExportOutcome.None;
    }

    /// <summary>
    /// Applies the outcome of an OLE drag-out: desktop drops export and remove asynchronously,
    /// destination-confirmed Copy drops archive in place and refresh, and canceled or unconfirmed
    /// drops preserve the item and restore its normal appearance.
    /// </summary>
    DragExportOutcome HandleDragExportOutcome(FileSystemInfo item, bool isDesktopDrop, DragDropEffects result, bool copyConfirmed) {
        var outcome = ClassifyDragExport(isDesktopDrop, result, copyConfirmed);
        if (item == null || string.IsNullOrEmpty(item.FullName)) {
            if (!IsDisposed) PresentFrame();
            return DragExportOutcome.None;
        }
        if (outcome == DragExportOutcome.DesktopExport) {
            ExportToDesktopAsync(item);
        } else if (outcome == DragExportOutcome.ArchiveExport && !inFlight.Contains(item.FullName)) {
            try {
                bank.Archive(item);
                RefreshFiles(true);
            } catch (Exception ex) {
                if (!IsDisposed) PresentFrame();
                ShowError(ex.Message);
            }
        } else {
            if (!IsDisposed) PresentFrame();
        }
        return outcome;
    }

    static string FormatArchivedMenuLabel(FileSystemInfo entry) {
        if (!Bank.IsNoteFile(entry)) return entry != null ? entry.Name : string.Empty;
        string raw;
        bool truncated;
        if (!Bank.TryReadNoteTextPrefix(entry.FullName, 128, out raw, out truncated) || string.IsNullOrWhiteSpace(raw))
            return "Text note";

        var sb = new System.Text.StringBuilder(40);
        bool prevSpace = false;
        for (int i = 0; i < raw.Length && sb.Length < 36; i++) {
            char c = raw[i];
            if (char.IsWhiteSpace(c) || c < ' ' || c == '\x007F') {
                if (sb.Length > 0 && !prevSpace) {
                    sb.Append(' ');
                    prevSpace = true;
                }
            } else {
                sb.Append(c);
                prevSpace = false;
            }
        }
        string label = sb.ToString().TrimEnd();
        if (label.Length == 0) return "Text note";
        if (truncated || raw.Length > 36) label += "\u2026";
        return label;
    }

    void PopulateContextMenu(int i) {
        menu.Items.Clear();
        if (i >= 0 && files != null && i < files.Length) {
            var f = files[i];
            bool isNote = Bank.IsNoteFile(f);
            menu.Items.Add(isNote ? "Copy text" : "Copy item", null, (s, e) => Copy(f));
            if (!isNote)
                menu.Items.Add("Show in Explorer", null, (s, e) => Reveal(f));
            var removeItem = menu.Items.Add("Remove from bank", null, (s, e) => Remove(f));
            if (IsTransferring(f)) removeItem.Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
        }
        menu.Items.Add("Paste", null, (s, e) => Paste());
        var archived = bank.LoadArchived();
        if (archived.Length > 0) {
            var restoreMenu = new ToolStripMenuItem("Restore removed");
            int limit = Math.Min(10, archived.Length);
            for (int k = 0; k < limit; k++) {
                var entry = archived[k];
                restoreMenu.DropDownItems.Add(FormatArchivedMenuLabel(entry), null, (s, e) => {
                    try { bank.Restore(entry); RefreshFiles(false); }
                    catch (Exception ex) { ShowError(ex.Message); }
                });
            }
            restoreMenu.DropDownItems.Add(new ToolStripSeparator());
            restoreMenu.DropDownItems.Add("Clear archive", null, async (s, e) => {
                try { await Task.Run(() => bank.ClearArchive()); }
                catch (Exception ex) { if (!IsDisposed) ShowError(ex.Message); }
            });
            menu.Items.Add(restoreMenu);
        }
        menu.Items.Add(ChatVisible ? "Hide Usage monitor" : "Usage monitor", null, (s, e) => ToggleChat());
        var notifyItem = new ToolStripMenuItem("Agent notifications");
        notifyItem.Checked = codexNotificationsEnabled;
        notifyItem.Click += (s, e) => SetCodexNotificationsEnabled(!codexNotificationsEnabled);
        menu.Items.Add(notifyItem);
        var previewItem = new ToolStripMenuItem("Show reply previews");
        previewItem.Checked = showReplyPreviews;
        previewItem.Click += (s, e) => SetShowReplyPreviews(!showReplyPreviews);
        menu.Items.Add(previewItem);
        menu.Items.Add("Test notification", null, (s, e) => TriggerTestNotification());
        menu.Items.Add("Exit File Bank", null, (s, e) => Close());
    }

    void MenuAt(Point p, int i) {
        if (IsDisposed || Disposing) return;
        DismissPictureZoom();
        CancelScrollDrag(true);
        if (!menuClosedHooked) {
            menuClosedHooked = true;
            menu.Closed += delegate {
                if (!IsDisposed && !Disposing) {
                    bool canHover = expanded && !animation.Enabled && mode == Mode.Idle &&
                        !dropping && !modal && IsPointerOverVisibleShelf();
                    Point pt = canHover ? ScreenToClientPoint(CurrentCursorPosition()) : Point.Empty;
                    int nextHover = canHover ? Hit(pt) : -1;
                    bool nextScrollHover = canHover && IsScrollInteractive && ScrollHitRect().Contains(pt);
                    if (nextHover != hover || nextScrollHover != hoverScrollbar) {
                        hover = nextHover;
                        hoverScrollbar = nextScrollHover;
                        PresentFrame();
                    }
                    if (IsMonitorVisualActive) SyncMonitorZOrder();
                    else SyncBubbleZOrder();
                    SyncHotkeys();
                }
            };
        }
        if (menu.Visible) menu.Close();
        PopulateContextMenu(i);
        UnregisterAllHotkeys();
        menu.Show(this, p);
    }

    void BeginHandleGrab(Point screenStart) {
        mode = Mode.Handle;
        grabEdge = edge;
        grabStartCoord = Vertical ? screenStart.Y : screenStart.X;
        double anchorCoord = Vertical
            ? area.Top + fraction * AreaHeight
            : area.Left + fraction * AreaWidth;
        grabOffset = anchorCoord - grabStartCoord;
        hasGrabOffset = true;
    }

    Point ApplyGrabOffset(Point pt) {
        if (!hasGrabOffset || Screen.FromPoint(pt).WorkingArea != area)
            return pt;

        const double cornerZone = 48.0;
        if (grabEdge == Edge.Left || grabEdge == Edge.Right) {
            double effective = grabOffset;
            if (grabOffset > 0.0) {
                double startDist = Math.Min(cornerZone, Math.Max(1.0, grabStartCoord - area.Top));
                double dist = Math.Max(0.0, pt.Y - area.Top);
                if (dist < startDist) effective *= dist / startDist;
            } else if (grabOffset < 0.0) {
                double startDist = Math.Min(cornerZone, Math.Max(1.0, area.Bottom - grabStartCoord));
                double dist = Math.Max(0.0, area.Bottom - pt.Y);
                if (dist < startDist) effective *= dist / startDist;
            }
            int y = (int)Math.Round(Math.Max(area.Top, Math.Min(area.Bottom, pt.Y + effective)));
            return new Point(pt.X, y);
        } else {
            double effective = grabOffset;
            if (grabOffset > 0.0) {
                double startDist = Math.Min(cornerZone, Math.Max(1.0, grabStartCoord - area.Left));
                double dist = Math.Max(0.0, pt.X - area.Left);
                if (dist < startDist) effective *= dist / startDist;
            } else if (grabOffset < 0.0) {
                double startDist = Math.Min(cornerZone, Math.Max(1.0, area.Right - grabStartCoord));
                double dist = Math.Max(0.0, area.Right - pt.X);
                if (dist < startDist) effective *= dist / startDist;
            }
            int x = (int)Math.Round(Math.Max(area.Left, Math.Min(area.Right, pt.X + effective)));
            return new Point(x, pt.Y);
        }
    }

    void MoveFollowingPointer(Point pt) {
        Edge prevEdge = edge;
        Point target = ApplyGrabOffset(pt);
        MoveTo(target);
        if (edge != prevEdge) {
            bool prevVert = prevEdge == Edge.Left || prevEdge == Edge.Right;
            bool nextVert = edge == Edge.Left || edge == Edge.Right;
            if (prevVert != nextVert) {
                hasGrabOffset = false;
                grabOffset = 0.0;
            }
            grabEdge = edge;
        }
        if (IsMonitorVisualActive) PositionChatPanel();
    }

    protected override void OnMouseEnter(EventArgs e) {
        base.OnMouseEnter(e);
        if (suppressMouseEnterExpand) return;
        if (IsHandleCreated && !IsDisposed) EnsureMouseLeaveTracking();
        if (mode == Mode.Idle && !dropping && !suppressHoverUntilCollapsed && CurrentMouseButtons() == MouseButtons.None) {
            suppressHotkeyUntilPointerActivity = false;
            pointerInside = true;
            Expand(true);
            SyncHotkeys();
        }
    }

    protected override void OnMouseLeave(EventArgs e) {
        handlingMouseLeave = false;
        HandlePointerLeave();
        base.OnMouseLeave(e);
    }

    bool TryHandleMusicClick(Point clientPoint, Rectangle musicRect) {
        if (musicClickHook != null) return musicClickHook(clientPoint, musicRect);
        return music != null && HandleMusicClick(clientPoint, musicRect);
    }

    void CancelScrollDrag(bool repaint) {
        bool changed = hoverScrollbar || mode == Mode.Scroll;
        if (mode == Mode.Scroll)
            mode = Mode.Idle;
        hoverScrollbar = false;
        if (Capture) Capture = false;
        if (repaint && changed)
            PresentFrame();
    }

    Cursor CursorForPoint(Point location, int hoveredCard, bool overScroll) {
        if (overScroll || mode == Mode.Scroll) return Cursors.Default;
        if (RailHit(location)) return Cursors.SizeAll;
        return hoveredCard >= 0 ? Cursors.Hand : Cursors.Default;
    }

    bool HandleScrollMouseDown(Point location) {
        if (!IsScrollInteractive) return false;
        Rectangle track, thumb, hit;
        ComputeScrollGeometry(out track, out thumb, out hit);
        if (hit.IsEmpty || !hit.Contains(location) || track.IsEmpty || thumb.IsEmpty)
            return false;

        bool vertical = Vertical;
        int coord = vertical ? location.Y : location.X;
        int thumbStart = vertical ? thumb.Top : thumb.Left;
        int thumbEnd = vertical ? thumb.Bottom : thumb.Right;
        int trackStart = vertical ? track.Top : track.Left;
        int trackLen = vertical ? track.Height : track.Width;
        int thumbLen = vertical ? thumb.Height : thumb.Width;
        int travel = Math.Max(0, trackLen - thumbLen);
        int maxFirst = Math.Max(0, FileCount - FileSlots);

        mode = Mode.Scroll;
        hover = -1;
        hoverMusicCard = false;
        hoverScrollbar = true;
        Capture = true;

        int prevFirst = first;
        if (coord >= thumbStart && coord < thumbEnd) {
            scrollDragGrabOffset = coord - thumbStart;
        } else {
            scrollDragGrabOffset = thumbLen * 0.5;
            if (travel > 0 && maxFirst > 0) {
                double desiredThumbStart = coord - scrollDragGrabOffset;
                double frac = Math.Max(0.0, Math.Min(1.0, (desiredThumbStart - trackStart) / travel));
                int nextFirst = (int)Math.Round(frac * maxFirst);
                if (coord < thumbStart)
                    nextFirst = Math.Min(first - 1, nextFirst);
                else
                    nextFirst = Math.Max(first + 1, nextFirst);
                first = Math.Max(0, Math.Min(maxFirst, nextFirst));
            }
        }
        hasPendingScrollUndo = first != prevFirst;
        if (hasPendingScrollUndo) {
            pendingScrollUndoFirst = prevFirst;
            pendingScrollUndoScreen = ClientToScreenPoint(location);
            pendingScrollUndoTicks = Stopwatch.GetTimestamp();
        }

        PresentFrame();
        SyncHotkeys();
        if (Cursor != Cursors.Default) Cursor = Cursors.Default;
        return true;
    }

    void HandleScrollDragMove(Point location) {
        if (!IsScrollInteractive) {
            CancelScrollDrag(true);
            SyncHotkeys();
            return;
        }

        Rectangle track, thumb, hit;
        ComputeScrollGeometry(out track, out thumb, out hit);
        if (track.IsEmpty || thumb.IsEmpty) return;

        int trackStart = Vertical ? track.Top : track.Left;
        int trackLen = Vertical ? track.Height : track.Width;
        int thumbLen = Vertical ? thumb.Height : thumb.Width;
        int travel = Math.Max(0, trackLen - thumbLen);
        int maxFirst = Math.Max(0, FileCount - FileSlots);
        int coord = Vertical ? location.Y : location.X;

        if (travel > 0 && maxFirst > 0) {
            double desiredThumbStart = coord - scrollDragGrabOffset;
            double frac = Math.Max(0.0, Math.Min(1.0, (desiredThumbStart - trackStart) / travel));
            int nextFirst = Math.Max(0, Math.Min(maxFirst, (int)Math.Round(frac * maxFirst)));
            if (nextFirst != first) {
                first = nextFirst;
                hover = -1;
                hoverMusicCard = false;
                PresentFrame();
            }
        }
        if (Cursor != Cursors.Default) Cursor = Cursors.Default;
    }

    bool IsPointInMusicCardSlot(Point location) {
        return HasMusic && CardCount > 0 && openness >= 0.18 &&
            !RailHit(location) && body.Contains(location) && CardRect(0).Contains(location);
    }

    bool ShouldPulseOnHandlePress(Point location) {
        if (!ContainsShelfPoint(location)) return false;
        if (IsPointInAnyFileCardSlot(location)) return false;
        if (IsPointInMusicCardSlot(location)) return false;
        return true;
    }

    protected override void OnMouseDown(MouseEventArgs e) {
        base.OnMouseDown(e);
        Activate(); Focus();
        DismissPictureZoom();
        int i = Hit(e.Location);
        if (e.Button == MouseButtons.Right) { MenuAt(e.Location, i); return; }
        if (e.Button != MouseButtons.Left) return;
        start = ClientToScreenPoint(e.Location);
        bool isDoubleClick = e.Clicks == 2;
        if (!isDoubleClick) {
            suppressMouseUpAfterDoubleClick = false;
            handledDoubleClickInMouseDown = false;
            hasPendingScrollUndo = false;
            if (HandleScrollMouseDown(e.Location)) return;
        }
        hoverScrollbar = false;
        if (expanded && !transitionActive && !RailHit(e.Location) && HasMusic && body.Contains(e.Location)) {
            Rectangle musicRect = CardRect(0);
            if (musicRect.Contains(e.Location) && TryHandleMusicClick(e.Location, musicRect)) {
                if (isDoubleClick) {
                    handledDoubleClickInMouseDown = true;
                    suppressMouseUpAfterDoubleClick = true;
                }
                PresentFrame();
                SyncHotkeys();
                SyncMusicTimer();
                return;
            }
        }
        if (isDoubleClick) {
            if (i >= 0 && files != null && i < files.Length) {
                selected = i;
                pressed = null;
                mode = Mode.Idle;
                PresentFrame();
                Reveal(files[i]);
                handledDoubleClickInMouseDown = true;
                suppressMouseUpAfterDoubleClick = true;
                SyncHotkeys();
                return;
            }
            if (TryHandleChatDoubleClick(e.Location)) {
                handledDoubleClickInMouseDown = true;
                suppressMouseUpAfterDoubleClick = true;
                SyncHotkeys();
                return;
            }
        }
        if (!expanded || animation.Enabled || RailHit(e.Location) || i < 0) {
            BeginHandleGrab(start);
            if (!isDoubleClick && ShouldPulseOnHandlePress(e.Location)) {
                StartPulse();
            }
        } else {
            selected = i; pressed = files[i]; mode = Mode.File; PresentFrame();
        }
        SyncHotkeys();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e) {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left) return;
        if (handledDoubleClickInMouseDown) {
            handledDoubleClickInMouseDown = false;
            return;
        }
        DismissPictureZoom();
        int i = Hit(e.Location);
        if (expanded && !animation.Enabled && !RailHit(e.Location) && HasMusic && body.Contains(e.Location)) {
            Rectangle musicRect = CardRect(0);
            if (musicRect.Contains(e.Location) && TryHandleMusicClick(e.Location, musicRect)) {
                suppressMouseUpAfterDoubleClick = true;
                PresentFrame();
                SyncHotkeys();
                SyncMusicTimer();
                return;
            }
        }
        if (i >= 0 && files != null && i < files.Length) {
            selected = i;
            pressed = null;
            mode = Mode.Idle;
            PresentFrame();
            Reveal(files[i]);
            suppressMouseUpAfterDoubleClick = true;
            SyncHotkeys();
            return;
        }
        if (TryHandleChatDoubleClick(e.Location)) {
            suppressMouseUpAfterDoubleClick = true;
            SyncHotkeys();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e) {
        Point pt = ClientToScreenPoint(e.Location);
        if (mode == Mode.Moving) {
            MoveFollowingPointer(pt);
            return;
        }
        if (mode == Mode.Scroll) {
            HandleScrollDragMove(e.Location);
            return;
        }
        if (Math.Abs(start.X - pt.X) + Math.Abs(start.Y - pt.Y) > 6 && e.Button == MouseButtons.Left) {
            if (mode == Mode.Handle) {
                DismissPictureZoom();
                CancelPulse(false);
                mode = Mode.Moving;
                timer.Stop();
                if (expanded || openness > 0.0001 || animation.Enabled) {
                    suppressHoverUntilCollapsed = true;
                }
                if (expanded || (openness > 0.0001 && !animation.Enabled)) {
                    StartTransition(false, DragShrinkDurationMs);
                }
                MoveFollowingPointer(pt);
                return;
            }
            if (mode == Mode.File) {
                DismissPictureZoom();
                var draggedItem = pressed;
                if (draggedItem != null) draggedItem.Refresh();
                if (draggedItem == null || !draggedItem.Exists || inFlight.Contains(draggedItem.FullName)) {
                    mode = Mode.Idle;
                    return;
                }

                ConfirmedDropData confirmedData;
                bool textOnly;
                bool blockedTextOnly;
                DataObject dragData = CreateExportDragData(draggedItem, ModifierKeys, out confirmedData, out textOnly, out blockedTextOnly);
                if (blockedTextOnly || dragData == null) {
                    mode = Mode.Idle;
                    pressed = null;
                    if (blockedTextOnly) {
                        bool isNote = !(draggedItem is DirectoryInfo) &&
                            string.Equals(draggedItem.Extension, ".fbnote", StringComparison.OrdinalIgnoreCase);
                        ShowError(isNote
                            ? "Note drag is available only for readable UTF-8 notes up to 32 MiB."
                            : "Plain text drag is available only for readable .txt files up to 1 MiB.");
                    }
                    return;
                }

                mode = Mode.Export;
                textOnlyExport = textOnly;
                desktopDrop = false;
                lastDragEffect = DragDropEffects.None;
                activeDragPath = textOnly ? null : draggedItem.FullName;
                PresentFrame();
                DragDropEffects result = DragDropEffects.None;
                bool completed = false;
                try {
                    result = DoDragDrop(dragData, DragDropEffects.Copy);
                    completed = true;
                } finally {
                    mode = Mode.Idle;
                    textOnlyExport = false;
                    pressed = null;
                    activeDragPath = null;
                    if (!IsDisposed) {
                        leaveAtTicks = DeadlineTicks(DragLeaveDeadlineMs);
                        if (expanded) timer.Start();
                        if (!completed) PresentFrame();
                        if (!IsPointerOverVisibleShelf() && hover != -1) {
                            hover = -1;
                            PresentFrame();
                        }
                        SyncHotkeys();
                    }
                }

                if (IsDisposed) return;

                if (!textOnly)
                    HandleDragExportOutcome(draggedItem, desktopDrop, result, confirmedData.CopyConfirmed);
                else
                    PresentFrame();
                return;
            }
        }
        if (pictureZoom != null && pictureZoom.IsOpen) {
            int zoomFileIndex;
            Rectangle zoomCardRect;
            if (!TryHitPictureIcon(e.Location, out zoomFileIndex, out zoomCardRect) ||
                !string.Equals(pictureZoom.ActivePath, files[zoomFileIndex].FullName, StringComparison.OrdinalIgnoreCase)) {
                DismissPictureZoom();
            }
        }
        int i = Hit(e.Location);
        bool overScroll = mode == Mode.Idle && IsScrollInteractive && ScrollHitRect().Contains(e.Location);
        bool overMusic = !overScroll && expanded && !animation.Enabled && HasMusic && body.Contains(e.Location) && CardRect(0).Contains(e.Location);
        if (i != hover || overMusic || hoverMusicCard || overScroll != hoverScrollbar) {
            hover = i;
            hoverMusicCard = overMusic;
            hoverScrollbar = overScroll;
            PresentFrame();
        }
        SyncHotkeys();
        Cursor nextCursor = CursorForPoint(e.Location, i, overScroll);
        if (Cursor != nextCursor) Cursor = nextCursor;
    }

    protected override void OnMouseUp(MouseEventArgs e) {
        base.OnMouseUp(e);
        if (suppressMouseUpAfterDoubleClick) {
            suppressMouseUpAfterDoubleClick = false;
            handledDoubleClickInMouseDown = false;
            hasGrabOffset = false;
            mode = Mode.Idle;
            if (Capture) Capture = false;
            SyncHotkeys();
            return;
        }
        handledDoubleClickInMouseDown = false;
        if (mode == Mode.Scroll) {
            mode = Mode.Idle;
            if (Capture) Capture = false;
            hoverScrollbar = IsScrollInteractive && ScrollHitRect().Contains(e.Location);
            hover = Hit(e.Location);
            hoverMusicCard = !hoverScrollbar && expanded && !animation.Enabled && HasMusic && body.Contains(e.Location) && CardRect(0).Contains(e.Location);
            PresentFrame();
            SyncHotkeys();
            Cursor nextCursor = CursorForPoint(e.Location, hover, hoverScrollbar);
            if (Cursor != nextCursor) Cursor = nextCursor;
            return;
        }
        if (mode == Mode.Moving) {
            Rectangle liveBounds = LiveBounds();
            try { File.WriteAllLines(settings, new[] { ((int)edge).ToString(), ((int)Math.Round(fraction * 10000)).ToString(), Screen.FromRectangle(liveBounds).DeviceName }); }
            catch (Exception ex) { ShowError("Could not save position: " + ex.Message); }
        } else if (mode == Mode.Handle) {
            if (!ChatVisible) Expand(true);
        }
        hasGrabOffset = false;
        mode = Mode.Idle;
        SyncHotkeys();
    }

    protected override void OnMouseCaptureChanged(EventArgs e) {
        if (!Capture && mode == Mode.Scroll) {
            CancelScrollDrag(true);
            SyncHotkeys();
        } else if (!Capture && CurrentMouseButtons() != MouseButtons.None && mode != Mode.Export) {
            hasGrabOffset = false;
            mode = Mode.Idle;
        }
        base.OnMouseCaptureChanged(e);
    }

    PictureZoom.AnchorEdge ToZoomAnchorEdge() {
        switch (edge) {
            case Edge.Left: return PictureZoom.AnchorEdge.Left;
            case Edge.Top: return PictureZoom.AnchorEdge.Top;
            case Edge.Bottom: return PictureZoom.AnchorEdge.Bottom;
            default: return PictureZoom.AnchorEdge.Right;
        }
    }

    static DataObject CreateExportDragData(
        FileSystemInfo item,
        Keys modifiers,
        out ConfirmedDropData confirmedData,
        out bool textOnly,
        out bool blockedTextOnly) {
        confirmedData = null;
        textOnly = false;
        blockedTextOnly = false;
        if (item == null) return null;

        bool isDir = item is DirectoryInfo;
        bool isNote = !isDir &&
            string.Equals(item.Extension, ".fbnote", StringComparison.OrdinalIgnoreCase);
        if (isNote) {
            DataObject noteData = ConfirmedDropData.CreateTextOnly(item.FullName);
            if (noteData == null) {
                blockedTextOnly = true;
                return null;
            }
            textOnly = true;
            return noteData;
        }

        bool isTxt = !isDir &&
            string.Equals(item.Extension, ".txt", StringComparison.OrdinalIgnoreCase);
        if (isTxt) {
            bool ctrlHeld = (modifiers & Keys.Control) != 0;
            bool shiftHeld = (modifiers & Keys.Shift) != 0;
            if (!shiftHeld || ctrlHeld) {
                DataObject textData = ConfirmedDropData.CreateTextOnly(item.FullName);
                if (textData != null) {
                    textOnly = true;
                    return textData;
                }
                if (ctrlHeld) {
                    blockedTextOnly = true;
                    return null;
                }
            }
        }

        confirmedData = new ConfirmedDropData(item.FullName);
        return confirmedData;
    }

    static Rectangle PictureIconHitRect(Rectangle cardRect) {
        if (cardRect.IsEmpty) return Rectangle.Empty;
        return new Rectangle(cardRect.X + 14, cardRect.Y + 8, cardRect.Width - 28, 62);
    }

    bool TryHitPictureIcon(Point clientPoint, out int fileIndex, out Rectangle cardRect) {
        fileIndex = -1;
        cardRect = Rectangle.Empty;
        if (!expanded || animation.Enabled || files == null || files.Length == 0 || !body.Contains(clientPoint))
            return false;

        int fileStartSlot = MusicSlotCount;
        int count = CardCount;
        for (int slot = fileStartSlot; slot < count; slot++) {
            int index = first + (slot - fileStartSlot);
            if (index >= files.Length) break;
            Rectangle rect = CardRect(slot);
            if (!rect.Contains(clientPoint)) continue;
            FileSystemInfo item = files[index];
            if (item == null || !IsPictureFile(item)) return false;
            if (!PictureIconHitRect(rect).Contains(clientPoint)) return false;
            fileIndex = index;
            cardRect = rect;
            return true;
        }
        return false;
    }

    PictureZoom EnsurePictureZoom() {
        if (pictureZoom == null)
            pictureZoom = new PictureZoom(LoadPicturePreview);
        return pictureZoom;
    }

    void DismissPictureZoom() {
        zoomWheelDelta = 0;
        if (pictureZoom != null && pictureZoom.IsOpen)
            pictureZoom.Dismiss();
    }

    bool HandlePictureZoomWheel(int delta, FileSystemInfo item, Rectangle cardRect) {
        if (item == null || string.IsNullOrEmpty(item.FullName)) return false;
        if (delta == 0) return true;
        if (zoomWheelDelta != 0 && Math.Sign(zoomWheelDelta) != Math.Sign(delta))
            zoomWheelDelta = 0;

        zoomWheelDelta += delta;
        int steps = zoomWheelDelta / 120;
        zoomWheelDelta %= 120;
        if (steps == 0) return true;

        Rectangle shelfScreenBounds = LiveBounds();
        Rectangle cardScreenBounds = new Rectangle(ClientToScreenPoint(cardRect.Location), cardRect.Size);
        PictureZoom zoom = EnsurePictureZoom();
        bool stillOpen = zoom.AdjustLevel(
            steps,
            item.FullName,
            ToZoomAnchorEdge(),
            shelfScreenBounds,
            cardScreenBounds,
            area);
        if (!stillOpen)
            zoomWheelDelta = 0;
        return true;
    }

    protected override void OnMouseWheel(MouseEventArgs e) {
        var handled = e as HandledMouseEventArgs;
        if (handled != null) handled.Handled = true;
        if (expanded) Expand(true);

        int fileIndex;
        Rectangle cardRect;
        bool overPictureIcon = TryHitPictureIcon(e.Location, out fileIndex, out cardRect);
        bool zoomOpen = pictureZoom != null && pictureZoom.IsOpen;
        bool sameZoomItem = zoomOpen && overPictureIcon &&
            string.Equals(pictureZoom.ActivePath, files[fileIndex].FullName, StringComparison.OrdinalIgnoreCase);

        if (sameZoomItem || (!zoomOpen && overPictureIcon && e.Delta > 0)) {
            if (HandlePictureZoomWheel(e.Delta, files[fileIndex], cardRect))
                return;
        } else if (zoomOpen) {
            DismissPictureZoom();
        }

        zoomWheelDelta = 0;
    }

    static bool IsFreshKeyDown(Message m) {
        return (m.Msg != WM_KEYDOWN && m.Msg != WM_SYSKEYDOWN) ||
               (m.LParam.ToInt64() & 0x40000000L) == 0;
    }

    protected override bool ProcessCmdKey(ref Message m, Keys keys) {
        if (ChatVisible) return base.ProcessCmdKey(ref m, keys);
        if (keys == Keys.Escape) {
            if (mode == Mode.Scroll) {
                CancelScrollDrag(true);
                SyncHotkeys();
                return true;
            }
            if (pictureZoom != null && pictureZoom.IsOpen) {
                DismissPictureZoom();
                return true;
            }
            Expand(false);
        }
        else if (keys == (Keys.Control | Keys.V)) {
            if (IsFreshKeyDown(m)) {
                Paste();
            }
        }
        else if (selected >= 0 && selected < files.Length && keys == (Keys.Control | Keys.C)) Copy(files[selected]);
        else if (keys == Keys.Delete) {
            if (!IsFreshKeyDown(m)) return true;
            int hoverIndex;
            if (mode == Mode.Idle && !dropping && !modal && !menu.Visible &&
                TryGetHoveredVisibleCard(out hoverIndex) &&
                CanDeleteBankItem(files[hoverIndex])) {
                DeleteBankItemImmediate(files[hoverIndex]);
                return true;
            }
            return base.ProcessCmdKey(ref m, keys);
        }
        else return base.ProcessCmdKey(ref m, keys);
        return true;
    }

    bool IsPointInAnyFileCardSlot(Point p) {
        if (files == null || files.Length == 0 || !body.Contains(p) || openness < 0.18)
            return false;
        int fileStartSlot = MusicSlotCount;
        int count = CardCount;
        for (int slot = fileStartSlot; slot < count; slot++) {
            int index = first + (slot - fileStartSlot);
            if (index >= files.Length) break;
            if (CardRect(slot).Contains(p)) return true;
        }
        return false;
    }

    bool CanDoubleClickToggleChatAt(Point location) {
        if (!ContainsShelfPoint(location))
            return false;
        if (RailHit(location))
            return true;
        if (CardCount == 0 || openness < 0.18 || body.IsEmpty || !body.Contains(location))
            return true;
        if (IsPointInAnyFileCardSlot(location))
            return false;
        if (animation.Enabled && HasMusic && CardRect(0).Contains(location))
            return false;
        return true;
    }

    bool TryHandleChatDoubleClick(Point location) {
        if (!CanDoubleClickToggleChatAt(location))
            return false;
        if (hasPendingScrollUndo && RailHit(location)) {
            Size dblSize = SystemInformation.DoubleClickSize;
            long elapsedMs = (Stopwatch.GetTimestamp() - pendingScrollUndoTicks) * 1000L / Stopwatch.Frequency;
            Point screenPt = ClientToScreenPoint(location);
            if (elapsedMs <= SystemInformation.DoubleClickTime &&
                Math.Abs(screenPt.X - pendingScrollUndoScreen.X) <= Math.Max(4, dblSize.Width) &&
                Math.Abs(screenPt.Y - pendingScrollUndoScreen.Y) <= Math.Max(4, dblSize.Height)) {
                int maxFirst = Math.Max(0, FileCount - FileSlots);
                first = Math.Max(0, Math.Min(maxFirst, pendingScrollUndoFirst));
            }
        }
        hasPendingScrollUndo = false;
        CancelScrollDrag(false);
        CancelPulse(false);
        hasGrabOffset = false;
        pressed = null;
        mode = Mode.Idle;
        ToggleChat();
        return true;
    }

    sealed class MonitorBackdrop : Form {
        IntPtr surfaceDc;
        IntPtr surfaceDib;
        IntPtr surfaceOldBmp;
        IntPtr surfaceBits;
        int surfaceCapW;
        int surfaceCapH;
        Bitmap surfaceBitmap;
        int surfaceBmpW;
        int surfaceBmpH;
        bool surfacePresenting;
        bool resourcesDisposed;

        internal MonitorBackdrop() {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, false);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams {
            get {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_NCHITTEST) {
                m.Result = (IntPtr)HTTRANSPARENT;
                return;
            }
            if (m.Msg == WM_MOUSEACTIVATE) {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        internal void HideImmediate() {
            if (!IsDisposed && IsHandleCreated && Visible) {
                Hide();
            }
        }

        internal void Present(Rectangle bounds, Rectangle panelRect, bool drawPanel, Rectangle[] bridges, float cornerRadius) {
            if (surfacePresenting || resourcesDisposed || IsDisposed || Disposing)
                return;
            if (bounds.Width <= 0 || bounds.Height <= 0) {
                HideImmediate();
                return;
            }
            if (!IsHandleCreated) {
                CreateHandle();
            }
            if (!EnsureSurface(bounds.Width, bounds.Height))
                return;

            surfacePresenting = true;
            try {
                using (Graphics g = Graphics.FromImage(surfaceBitmap)) {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.Transparent);
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TranslateTransform(-bounds.X, -bounds.Y);

                    if (bridges != null) {
                        for (int i = 0; i < bridges.Length; i++) {
                            if (bridges[i].Width > 0 && bridges[i].Height > 0) {
                                g.FillRectangle(Brushes.Black, bridges[i]);
                            }
                        }
                    }

                    if (drawPanel && panelRect.Width > 0 && panelRect.Height > 0) {
                        float r = Math.Min(cornerRadius, Math.Min(panelRect.Width, panelRect.Height) * 0.45f);
                        if (r <= 0.5f) {
                            g.FillRectangle(Brushes.Black, panelRect);
                        } else {
                            using (GraphicsPath path = MakeRoundedRect(panelRect, r)) {
                                g.FillPath(Brushes.Black, path);
                            }
                        }
                    }
                }

                NativePoint ptDst = new NativePoint { x = bounds.X, y = bounds.Y };
                NativeSize size = new NativeSize { cx = bounds.Width, cy = bounds.Height };
                NativePoint ptSrc = new NativePoint { x = 0, y = 0 };
                BlendFunction blend = new BlendFunction {
                    BlendOp = AcSrcOver,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AcSrcAlpha
                };
                if (!Visible) {
                    Bounds = bounds;
                    UpdateLayeredWindow(Handle, IntPtr.Zero, ref ptDst, ref size, surfaceDc, ref ptSrc, 0, ref blend, UlwAlpha);
                    Show();
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                } else {
                    UpdateLayeredWindow(Handle, IntPtr.Zero, ref ptDst, ref size, surfaceDc, ref ptSrc, 0, ref blend, UlwAlpha);
                }
            } finally {
                surfacePresenting = false;
            }
        }

        static GraphicsPath MakeRoundedRect(Rectangle r, float radius) {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        bool EnsureSurface(int width, int height) {
            if (surfaceDc == IntPtr.Zero) {
                surfaceDc = CreateCompatibleDC(IntPtr.Zero);
                if (surfaceDc == IntPtr.Zero) return false;
            }
            bool needAlloc = surfaceDib == IntPtr.Zero ||
                width > surfaceCapW ||
                height > surfaceCapH ||
                (surfaceCapW * surfaceCapH > Math.Max(262144, width * height * 4));
            if (needAlloc) {
                if (surfaceBitmap != null) {
                    surfaceBitmap.Dispose();
                    surfaceBitmap = null;
                    surfaceBmpW = 0;
                    surfaceBmpH = 0;
                }
                if (surfaceDib != IntPtr.Zero) {
                    if (surfaceOldBmp != IntPtr.Zero) {
                        SelectObject(surfaceDc, surfaceOldBmp);
                        surfaceOldBmp = IntPtr.Zero;
                    }
                    DeleteObject(surfaceDib);
                    surfaceDib = IntPtr.Zero;
                    surfaceBits = IntPtr.Zero;
                }
                int allocW = (width + 63) & ~63;
                int allocH = (height + 63) & ~63;
                if (allocW < width) allocW = width;
                if (allocH < height) allocH = height;

                BitmapInfoHeader bmi = new BitmapInfoHeader();
                bmi.biSize = Marshal.SizeOf(typeof(BitmapInfoHeader));
                bmi.biWidth = allocW;
                bmi.biHeight = -allocH;
                bmi.biPlanes = 1;
                bmi.biBitCount = 32;
                bmi.biCompression = BiRgb;

                IntPtr bits;
                IntPtr dib = CreateDIBSection(surfaceDc, ref bmi, DibRgbColors, out bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero) {
                    if (dib != IntPtr.Zero) DeleteObject(dib);
                    surfaceCapW = 0;
                    surfaceCapH = 0;
                    return false;
                }
                surfaceDib = dib;
                surfaceBits = bits;
                surfaceOldBmp = SelectObject(surfaceDc, surfaceDib);
                surfaceCapW = allocW;
                surfaceCapH = allocH;
            }
            if (surfaceBitmap == null || surfaceBmpW != width || surfaceBmpH != height) {
                if (surfaceBitmap != null) {
                    surfaceBitmap.Dispose();
                    surfaceBitmap = null;
                }
                surfaceBitmap = new Bitmap(width, height, surfaceCapW * 4, PixelFormat.Format32bppPArgb, surfaceBits);
                surfaceBmpW = width;
                surfaceBmpH = height;
            }
            return true;
        }

        void DisposeSurfaceResources() {
            if (surfaceBitmap != null) {
                surfaceBitmap.Dispose();
                surfaceBitmap = null;
            }
            surfaceBmpW = 0;
            surfaceBmpH = 0;
            if (surfaceDc != IntPtr.Zero) {
                if (surfaceOldBmp != IntPtr.Zero) {
                    SelectObject(surfaceDc, surfaceOldBmp);
                    surfaceOldBmp = IntPtr.Zero;
                }
                if (surfaceDib != IntPtr.Zero) {
                    DeleteObject(surfaceDib);
                    surfaceDib = IntPtr.Zero;
                }
                DeleteDC(surfaceDc);
                surfaceDc = IntPtr.Zero;
            } else if (surfaceDib != IntPtr.Zero) {
                DeleteObject(surfaceDib);
                surfaceDib = IntPtr.Zero;
            }
            surfaceBits = IntPtr.Zero;
            surfaceCapW = 0;
            surfaceCapH = 0;
        }

        protected override void Dispose(bool disposing) {
            if (!resourcesDisposed) {
                resourcesDisposed = true;
                DisposeSurfaceResources();
            }
            base.Dispose(disposing);
        }
    }

    MonitorBackdrop EnsureMonitorBackdrop() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return null;
        if (monitorBackdrop == null || monitorBackdrop.IsDisposed) {
            monitorBackdrop = new MonitorBackdrop();
        }
        return monitorBackdrop;
    }

    void UnwireChatPanel(Form panel) {
        if (panel == null || wiredChatPanel != panel) return;
        panel.VisibleChanged -= OnChatPanelVisibleChanged;
        panel.Disposed -= OnChatPanelDisposed;
        panel.Activated -= OnChatPanelActivated;
        wiredChatPanel = null;
    }

    Form EnsureChatPanel() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return null;
        if (chatPanel == null || chatPanel.IsDisposed) {
            Form panel = chatPanelFactory != null ? chatPanelFactory() : new ChatPanel();
            if (panel == null) return null;
            chatPanel = panel;
        }
        if (wiredChatPanel != chatPanel) {
            UnwireChatPanel(wiredChatPanel);
            wiredChatPanel = chatPanel;
            wiredChatPanel.VisibleChanged += OnChatPanelVisibleChanged;
            wiredChatPanel.Disposed += OnChatPanelDisposed;
            wiredChatPanel.Activated += OnChatPanelActivated;
        }
        return chatPanel;
    }

    void OnChatPanelActivated(object sender, EventArgs e) {
        if (uiResourcesDisposed || IsDisposed || Disposing) return;
        if (IsMonitorVisualActive) SyncMonitorZOrder();
        else SyncBubbleZOrder();
    }

    Rectangle ComputeCollapsedRailScreenBounds() {
        double s = Math.Round(EdgeToPerimeter(edge, fraction));
        RectangleF railBounds;
        int cornerIndex;
        ComputeCollapsedRailInfo(s, RailThickness, out railBounds, out cornerIndex);
        Rectangle r = Rectangle.Intersect(EnclosingRect(railBounds), area);
        if (r.IsEmpty) r = EnclosingRect(railBounds);
        return r;
    }

    Rectangle ComputeChatPanelBounds() {
        return ComputeChatPanelBounds(pulseOffsetPx);
    }

    Rectangle ComputeChatPanelBounds(float pulsePx) {
        double s = Math.Round(EdgeToPerimeter(edge, fraction));
        RectangleF railBounds;
        int cornerIndex;
        ComputeCollapsedRailInfo(s, RailThickness, out railBounds, out cornerIndex);

        int w = Math.Min(ChatPanelWidth, Math.Max(1, area.Width));
        int h = Math.Min(ChatPanelHeight, Math.Max(1, area.Height));
        int inset = (int)Math.Ceiling(RailThickness + Math.Max(0f, pulsePx) - 0.001f);

        int minX = Math.Min(area.Left + inset, Math.Max(area.Left, area.Right - w));
        int maxX = Math.Max(minX, Math.Max(area.Left, area.Right - inset - w));
        int minY = Math.Min(area.Top + inset, Math.Max(area.Top, area.Bottom - h));
        int maxY = Math.Max(minY, Math.Max(area.Top, area.Bottom - inset - h));

        int railCenterX = (int)Math.Round(railBounds.Left + railBounds.Width * 0.5f);
        int railCenterY = (int)Math.Round(railBounds.Top + railBounds.Height * 0.5f);

        int x;
        int y;
        if (edge == Edge.Right) {
            x = maxX;
            y = Math.Max(minY, Math.Min(maxY, railCenterY - h / 2));
        } else if (edge == Edge.Left) {
            x = minX;
            y = Math.Max(minY, Math.Min(maxY, railCenterY - h / 2));
        } else if (edge == Edge.Top) {
            x = Math.Max(minX, Math.Min(maxX, railCenterX - w / 2));
            y = minY;
        } else {
            x = Math.Max(minX, Math.Min(maxX, railCenterX - w / 2));
            y = maxY;
        }

        return new Rectangle(x, y, w, h);
    }

    Rectangle ComputeUnfurlingPanelRect(RectangleF railBounds, int cornerIndex, Rectangle targetPanel, double t) {
        double clamped = Math.Max(0.0, Math.Min(1.0, t));
        if (clamped >= 0.999) return targetPanel;
        if (clamped <= 0.001) return Rectangle.Empty;

        double startLeft, startTop, startRight, startBottom;
        if (cornerIndex >= 0) {
            int anchorX = (cornerIndex == 0 || cornerIndex == 3) ? targetPanel.Left : targetPanel.Right;
            int anchorY = (cornerIndex == 0 || cornerIndex == 1) ? targetPanel.Top : targetPanel.Bottom;
            startLeft = anchorX;
            startRight = anchorX;
            startTop = anchorY;
            startBottom = anchorY;
        } else if (edge == Edge.Right) {
            int spanH = Math.Min(targetPanel.Height, Math.Max(40, (int)Math.Round(railBounds.Height)));
            int sy = Math.Max(targetPanel.Top, Math.Min(targetPanel.Bottom - spanH, (int)Math.Round(railBounds.Top)));
            startLeft = targetPanel.Right;
            startRight = targetPanel.Right;
            startTop = sy;
            startBottom = sy + spanH;
        } else if (edge == Edge.Left) {
            int spanH = Math.Min(targetPanel.Height, Math.Max(40, (int)Math.Round(railBounds.Height)));
            int sy = Math.Max(targetPanel.Top, Math.Min(targetPanel.Bottom - spanH, (int)Math.Round(railBounds.Top)));
            startLeft = targetPanel.Left;
            startRight = targetPanel.Left;
            startTop = sy;
            startBottom = sy + spanH;
        } else if (edge == Edge.Top) {
            int spanW = Math.Min(targetPanel.Width, Math.Max(40, (int)Math.Round(railBounds.Width)));
            int sx = Math.Max(targetPanel.Left, Math.Min(targetPanel.Right - spanW, (int)Math.Round(railBounds.Left)));
            startLeft = sx;
            startRight = sx + spanW;
            startTop = targetPanel.Top;
            startBottom = targetPanel.Top;
        } else {
            int spanW = Math.Min(targetPanel.Width, Math.Max(40, (int)Math.Round(railBounds.Width)));
            int sx = Math.Max(targetPanel.Left, Math.Min(targetPanel.Right - spanW, (int)Math.Round(railBounds.Left)));
            startLeft = sx;
            startRight = sx + spanW;
            startTop = targetPanel.Bottom;
            startBottom = targetPanel.Bottom;
        }

        int l = (int)Math.Round(startLeft + (targetPanel.Left - startLeft) * clamped);
        int top = (int)Math.Round(startTop + (targetPanel.Top - startTop) * clamped);
        int r = (int)Math.Round(startRight + (targetPanel.Right - startRight) * clamped);
        int b = (int)Math.Round(startBottom + (targetPanel.Bottom - startBottom) * clamped);
        return Rectangle.FromLTRB(l, top, Math.Max(l, r), Math.Max(top, b));
    }

    Rectangle[] ComputeMonitorBridges(Rectangle railRect, Rectangle curPanel) {
        if (curPanel.Width <= 1 || curPanel.Height <= 1) return null;

        bool touchesRight = railRect.Right >= area.Right - 1;
        bool touchesLeft = railRect.Left <= area.Left + 1;
        bool touchesTop = railRect.Top <= area.Top + 1;
        bool touchesBottom = railRect.Bottom >= area.Bottom - 1;

        int reachX = Math.Min(14, Math.Max(2, curPanel.Width / 2));
        int reachY = Math.Min(14, Math.Max(2, curPanel.Height / 2));
        var list = new List<Rectangle>(2);

        if (touchesRight && curPanel.Right <= railRect.Right + 1) {
            int bx0 = Math.Max(curPanel.Left, curPanel.Right - reachX);
            int bx1 = Math.Max(bx0 + 1, area.Right - 6);
            int by0 = touchesTop
                ? Math.Max(area.Top + 6, Math.Min(curPanel.Top + 2, railRect.Top + 6))
                : Math.Max(curPanel.Top + 2, railRect.Top + 4);
            int by1 = touchesBottom
                ? Math.Min(area.Bottom - 6, Math.Max(curPanel.Bottom - 2, railRect.Bottom - 6))
                : Math.Min(curPanel.Bottom - 2, railRect.Bottom - 4);
            if (bx1 > bx0 && by1 > by0) {
                list.Add(Rectangle.FromLTRB(bx0, by0, bx1, by1));
            }
        }
        if (touchesLeft && curPanel.Left >= railRect.Left - 1) {
            int bx1 = Math.Min(curPanel.Right, curPanel.Left + reachX);
            int bx0 = Math.Min(bx1 - 1, area.Left + 6);
            int by0 = touchesTop
                ? Math.Max(area.Top + 6, Math.Min(curPanel.Top + 2, railRect.Top + 6))
                : Math.Max(curPanel.Top + 2, railRect.Top + 4);
            int by1 = touchesBottom
                ? Math.Min(area.Bottom - 6, Math.Max(curPanel.Bottom - 2, railRect.Bottom - 6))
                : Math.Min(curPanel.Bottom - 2, railRect.Bottom - 4);
            if (bx1 > bx0 && by1 > by0) {
                list.Add(Rectangle.FromLTRB(bx0, by0, bx1, by1));
            }
        }
        if (touchesTop && curPanel.Top >= railRect.Top - 1) {
            int by1 = Math.Min(curPanel.Bottom, curPanel.Top + reachY);
            int by0 = Math.Min(by1 - 1, area.Top + 6);
            int bx0 = touchesLeft
                ? Math.Max(area.Left + 6, Math.Min(curPanel.Left + 2, railRect.Left + 6))
                : Math.Max(curPanel.Left + 2, railRect.Left + 4);
            int bx1 = touchesRight
                ? Math.Min(area.Right - 6, Math.Max(curPanel.Right - 2, railRect.Right - 6))
                : Math.Min(curPanel.Right - 2, railRect.Right - 4);
            if (bx1 > bx0 && by1 > by0) {
                list.Add(Rectangle.FromLTRB(bx0, by0, bx1, by1));
            }
        }
        if (touchesBottom && curPanel.Bottom <= railRect.Bottom + 1) {
            int by0 = Math.Max(curPanel.Top, curPanel.Bottom - reachY);
            int by1 = Math.Max(by0 + 1, area.Bottom - 6);
            int bx0 = touchesLeft
                ? Math.Max(area.Left + 6, Math.Min(curPanel.Left + 2, railRect.Left + 6))
                : Math.Max(curPanel.Left + 2, railRect.Left + 4);
            int bx1 = touchesRight
                ? Math.Min(area.Right - 6, Math.Max(curPanel.Right - 2, railRect.Right - 6))
                : Math.Min(curPanel.Right - 2, railRect.Right - 4);
            if (bx1 > bx0 && by1 > by0) {
                list.Add(Rectangle.FromLTRB(bx0, by0, bx1, by1));
            }
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    static void EnsureLayeredWindowStyle(IntPtr hwnd) {
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((ex & WS_EX_LAYERED) == 0) {
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
        }
    }

    void ApplyChatPanelClipAndAlpha(Rectangle targetPanelRect, Rectangle curPanelRect) {
        if (chatPanel == null || chatPanel.IsDisposed || !chatPanel.IsHandleCreated) return;
        IntPtr hwnd = chatPanel.Handle;
        EnsureLayeredWindowStyle(hwnd);

        byte alpha;
        if (monitorPhase == MonitorPhase.Open && monitorOpenness >= 0.999) {
            alpha = 255;
        } else if (monitorPhase == MonitorPhase.Opening) {
            double u = Math.Max(0.0, Math.Min(1.0, (monitorOpenness - 0.12) / 0.78));
            double s = u * u * (3.0 - 2.0 * u);
            alpha = (byte)Math.Round(255.0 * s);
        } else if (monitorPhase == MonitorPhase.Closing) {
            double u = Math.Max(0.0, Math.Min(1.0, (monitorOpenness - 0.35) / 0.55));
            double s = u * u * (3.0 - 2.0 * u);
            alpha = (byte)Math.Round(255.0 * s);
        } else {
            alpha = 0;
        }

        if (monitorPhase == MonitorPhase.Open && monitorOpenness >= 0.999) {
            if (hasChatPanelRgn) {
                SetWindowRgn(hwnd, IntPtr.Zero, true);
                hasChatPanelRgn = false;
                lastChatPanelRgn = Rectangle.Empty;
            }
        } else {
            Rectangle inter = Rectangle.Intersect(targetPanelRect, curPanelRect);
            Rectangle clientClip = inter.IsEmpty
                ? Rectangle.Empty
                : new Rectangle(inter.X - targetPanelRect.X, inter.Y - targetPanelRect.Y, inter.Width, inter.Height);
            if (clientClip.Width <= 2 || clientClip.Height <= 2) {
                if (!hasChatPanelRgn || lastChatPanelRgn != Rectangle.Empty) {
                    IntPtr rgn = CreateRectRgn(0, 0, 0, 0);
                    if (rgn != IntPtr.Zero && SetWindowRgn(hwnd, rgn, false) == 0) DeleteObject(rgn);
                    hasChatPanelRgn = true;
                    lastChatPanelRgn = Rectangle.Empty;
                }
            } else if (!hasChatPanelRgn || lastChatPanelRgn != clientClip) {
                int diam = Math.Min((int)Math.Round(MonitorCornerRadius * 2f), Math.Min(clientClip.Width, clientClip.Height));
                IntPtr rgn = CreateRoundRectRgn(clientClip.Left, clientClip.Top, clientClip.Right + 1, clientClip.Bottom + 1, diam, diam);
                if (rgn != IntPtr.Zero) {
                    if (SetWindowRgn(hwnd, rgn, true) == 0) DeleteObject(rgn);
                    hasChatPanelRgn = true;
                    lastChatPanelRgn = clientClip;
                }
            }
        }

        if (lastChatPanelAlpha != alpha) {
            SetLayeredWindowAttributes(hwnd, 0, alpha, LWA_ALPHA);
            lastChatPanelAlpha = alpha;
        }
    }

    void ResetChatPanelWindowEffects(Form panel) {
        if (panel == null || panel.IsDisposed || !panel.IsHandleCreated) return;
        IntPtr hwnd = panel.Handle;
        if (hasChatPanelRgn) {
            SetWindowRgn(hwnd, IntPtr.Zero, false);
            hasChatPanelRgn = false;
            lastChatPanelRgn = Rectangle.Empty;
        }
        if (lastChatPanelAlpha != 255) {
            EnsureLayeredWindowStyle(hwnd);
            SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
            lastChatPanelAlpha = 255;
        }
    }

    void SyncMonitorZOrder() {
        if (uiResourcesDisposed || IsDisposed || Disposing || !IsHandleCreated) return;
        bool bubbleVis = completionBubble != null && !completionBubble.IsDisposed && completionBubble.Visible && completionBubble.IsHandleCreated;
        bool panelVis = chatPanel != null && !chatPanel.IsDisposed && chatPanel.Visible && chatPanel.IsHandleCreated;
        bool backdropVis = monitorBackdrop != null && !monitorBackdrop.IsDisposed && monitorBackdrop.Visible && monitorBackdrop.IsHandleCreated;
        if (!backdropVis) {
            if (bubbleVis) completionBubble.EnsureTopMostNoActivate();
            return;
        }

        IntPtr insertAfter = HWND_TOPMOST;
        if (bubbleVis) {
            completionBubble.EnsureTopMostNoActivate();
            insertAfter = completionBubble.Handle;
        }
        if (panelVis) {
            SetWindowPos(chatPanel.Handle, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            insertAfter = chatPanel.Handle;
        }
        SetWindowPos(Handle, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        SetWindowPos(monitorBackdrop.Handle, Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    void UpdateMonitorAnimationVisuals() {
        Rectangle targetPanel = ComputeChatPanelBounds();
        if (monitorPhase == MonitorPhase.Closed || monitorOpenness <= 0.001) {
            if (monitorBackdrop != null) monitorBackdrop.HideImmediate();
            return;
        }

        double s = Math.Round(EdgeToPerimeter(edge, fraction));
        RectangleF railBounds;
        int cornerIndex;
        ComputeCollapsedRailInfo(s, RailThickness, out railBounds, out cornerIndex);

        Rectangle railRect = lastRailRect.IsEmpty ? EnclosingRect(railBounds) : lastRailRect;
        Rectangle curPanel = (monitorPhase == MonitorPhase.Open && monitorOpenness >= 0.999)
            ? targetPanel
            : ComputeUnfurlingPanelRect(railBounds, cornerIndex, targetPanel, monitorOpenness);

        bool drawPanelBody = !(monitorPhase == MonitorPhase.Open && monitorOpenness >= 0.999);
        Rectangle[] bridges = ComputeMonitorBridges(railRect, curPanel);

        Rectangle backdropBounds = drawPanelBody ? curPanel : Rectangle.Empty;
        if (bridges != null) {
            for (int i = 0; i < bridges.Length; i++) {
                backdropBounds = backdropBounds.IsEmpty ? bridges[i] : Rectangle.Union(backdropBounds, bridges[i]);
            }
        }
        backdropBounds = Rectangle.Intersect(backdropBounds, area);

        MonitorBackdrop backdrop = EnsureMonitorBackdrop();
        if (backdrop != null && !backdrop.IsDisposed) {
            if (backdropBounds.Width > 0 && backdropBounds.Height > 0) {
                backdrop.Present(backdropBounds, curPanel, drawPanelBody, bridges, MonitorCornerRadius);
            } else {
                backdrop.HideImmediate();
            }
        }

        if (chatPanel != null && !chatPanel.IsDisposed && chatPanel.Visible) {
            ApplyChatPanelClipAndAlpha(targetPanel, curPanel);
        }
    }

    void PositionChatPanel() {
        if (positioningChatPanel) return;
        bool moved = false;
        positioningChatPanel = true;
        try {
            Rectangle targetBounds = ComputeChatPanelBounds();
            if (chatPanel != null && !chatPanel.IsDisposed && chatPanel.Bounds != targetBounds) {
                chatPanel.Bounds = targetBounds;
                moved = true;
            }
            if (IsMonitorVisualActive) {
                UpdateMonitorAnimationVisuals();
                SyncMonitorZOrder();
            }
        } finally {
            positioningChatPanel = false;
        }
        if (moved) {
            UpdateCompletionBubblePosition();
        }
    }

    internal void ToggleChat() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return;
        if (ChatVisible) {
            HideChatPanel();
        } else {
            ShowChatPanel();
        }
    }

    void ShowChatPanel() {
        Form panel = EnsureChatPanel();
        if (panel == null || panel.IsDisposed) return;

        DismissPictureZoom();
        CancelScrollDrag(false);
        CancelPulse(false);
        hasGrabOffset = false;
        pressed = null;
        mode = Mode.Idle;

        Rectangle targetBounds = ComputeChatPanelBounds();
        bool wasVisible = panel.Visible;
        monitorPhase = MonitorPhase.Opening;
        monitorOrigin = wasVisible ? Math.Max(0.0, Math.Min(1.0, monitorOpenness)) : 0.0;
        if (!wasVisible) {
            monitorOpenness = monitorOrigin;
        }

        positioningChatPanel = true;
        try {
            if (!wasVisible) {
                panel.StartPosition = FormStartPosition.Manual;
                panel.TopMost = true;
                panel.Bounds = targetBounds;
                IntPtr h = panel.Handle;
                EnsureLayeredWindowStyle(h);
                SetLayeredWindowAttributes(h, 0, 0, LWA_ALPHA);
                lastChatPanelAlpha = 0;
                IntPtr rgn = CreateRectRgn(0, 0, 0, 0);
                if (rgn != IntPtr.Zero && SetWindowRgn(h, rgn, false) == 0) DeleteObject(rgn);
                hasChatPanelRgn = true;
                lastChatPanelRgn = Rectangle.Empty;
                panel.Show();
                if (panel.Bounds != targetBounds) {
                    panel.Bounds = targetBounds;
                }
                panel.Update();
            } else if (panel.Bounds != targetBounds) {
                panel.Bounds = targetBounds;
            }
        } finally {
            positioningChatPanel = false;
        }

        monitorDurationMs = Math.Max(16.0, MonitorUnfurlDurationMs * (1.0 - monitorOrigin));
        monitorMotion.Restart();
        monitorAnimActive = true;

        UpdateMonitorAnimationVisuals();
        panel.Activate();
        SyncMonitorZOrder();

        Expand(false);
        SyncAnimationClock();
        UnregisterAllHotkeys();
        SyncHotkeys();
        SyncMusicTimer();
        UpdateCompletionBubblePosition();
    }

    void HideChatPanel() {
        if (monitorPhase == MonitorPhase.Closed || monitorPhase == MonitorPhase.Closing) return;

        monitorPhase = MonitorPhase.Closing;
        monitorOrigin = Math.Max(0.0, Math.Min(1.0, monitorOpenness));
        if (monitorOrigin <= 0.001) {
            FinishMonitorClose();
            return;
        }

        monitorDurationMs = Math.Max(16.0, MonitorUnfurlDurationMs * monitorOrigin);
        monitorMotion.Restart();
        monitorAnimActive = true;
        SyncAnimationClock();
        SyncHotkeys();
        SyncMusicTimer();
        UpdateCompletionBubblePosition();
    }

    void CancelMonitorClosingVisuals() {
        if (monitorPhase != MonitorPhase.Closing) return;
        monitorAnimActive = false;
        monitorMotion.Stop();
        monitorPhase = MonitorPhase.Closed;
        monitorOpenness = 0.0;
        monitorOrigin = 0.0;
        if (monitorBackdrop != null) monitorBackdrop.HideImmediate();
        SyncAnimationClock();
    }

    void FinishMonitorClose() {
        monitorAnimActive = false;
        monitorMotion.Stop();
        monitorPhase = MonitorPhase.Closed;
        monitorOpenness = 0.0;
        monitorOrigin = 0.0;
        if (monitorBackdrop != null) monitorBackdrop.HideImmediate();
        if (chatPanel != null && !chatPanel.IsDisposed) {
            if (chatPanel.Visible) {
                suppressPanelHideEvent = true;
                try {
                    chatPanel.Hide();
                } finally {
                    suppressPanelHideEvent = false;
                }
            }
            ResetChatPanelWindowEffects(chatPanel);
        }
        SyncAnimationClock();
        RestoreNormalShelfAfterChat();
    }

    void OnChatPanelVisibleChanged(object sender, EventArgs e) {
        Form panel = sender as Form;
        if (panel == null || panel != chatPanel || closingChatPanelOnExit || suppressPanelHideEvent) return;
        if (!panel.Visible) {
            ResetChatPanelWindowEffects(panel);
            if (monitorPhase == MonitorPhase.Opening || monitorPhase == MonitorPhase.Open) {
                monitorPhase = MonitorPhase.Closing;
                monitorOrigin = Math.Max(0.0, Math.Min(1.0, monitorOpenness));
                if (monitorOrigin > 0.001) {
                    monitorDurationMs = Math.Max(16.0, MonitorUnfurlDurationMs * monitorOrigin);
                    monitorMotion.Restart();
                    monitorAnimActive = true;
                    SyncAnimationClock();
                } else {
                    monitorAnimActive = false;
                    monitorMotion.Stop();
                    monitorPhase = MonitorPhase.Closed;
                    monitorOpenness = 0.0;
                    if (monitorBackdrop != null) monitorBackdrop.HideImmediate();
                }
            }
            RestoreNormalShelfAfterChat();
        }
    }

    void OnChatPanelDisposed(object sender, EventArgs e) {
        Form panel = sender as Form;
        if (panel == null || panel != chatPanel) return;
        UnwireChatPanel(panel);
        chatPanel = null;
        hasChatPanelRgn = false;
        lastChatPanelRgn = Rectangle.Empty;
        lastChatPanelAlpha = 255;
        if (!closingChatPanelOnExit) {
            monitorAnimActive = false;
            monitorMotion.Stop();
            monitorPhase = MonitorPhase.Closed;
            monitorOpenness = 0.0;
            if (monitorBackdrop != null) monitorBackdrop.HideImmediate();
            SyncAnimationClock();
            RestoreNormalShelfAfterChat();
        }
    }

    void RestoreNormalShelfAfterChat() {
        if (uiResourcesDisposed || IsDisposed || Disposing) return;
        suppressHoverUntilCollapsed = false;
        if (mode == Mode.Handle) mode = Mode.Idle;
        Arrange();
        PresentFrame();
        if (!ChatVisible && mode == Mode.Idle && !dropping && !modal && !menu.Visible &&
            CurrentMouseButtons() == MouseButtons.None && IsPointerOverVisibleShelf()) {
            pointerInside = true;
            Expand(true);
        }
        SyncHotkeys();
        SyncMusicTimer();
        UpdateCompletionBubblePosition();
    }
}
