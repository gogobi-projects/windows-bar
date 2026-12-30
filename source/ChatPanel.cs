using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class ChatPanel : Form
{
    internal const int PanelWidth = 342;
    internal const int PanelHeight = 230;

    internal static readonly string[] Providers = new string[] { "Codex", "Antigravity", "Claude", "Gemini" };

    const int CornerRadius = 14;
    const int OuterPadding = 16;
    const int PeriodicRefreshIntervalMs = 60000;
    const int LoginWatchIntervalMs = 2500;
    const int LoginWatchTimeoutMs = 60000;
    const int TabAnimIntervalMs = 16;
    const int TabAnimDurationMs = 150;
    const int StaleTickGuardSeconds = 12;

    const int DwmWindowCornerPreference = 33;
    const int DwmBorderColor = 34;
    const int DwmRoundCorners = 2;

    static readonly Color ColorOuterBlack = Color.FromArgb(0, 0, 0);
    static readonly Color ColorSurface = Color.FromArgb(0, 0, 0);
    static readonly Color ColorWindowBorder = Color.FromArgb(38, 38, 42);
    static readonly Color ColorGrip = Color.FromArgb(68, 68, 74);
    static readonly Color ColorGripActive = Color.FromArgb(116, 116, 124);
    static readonly Color ColorSegmentTrack = Color.FromArgb(14, 14, 16);
    static readonly Color ColorSegmentActive = Color.FromArgb(34, 34, 39);
    static readonly Color ColorSegmentHover = Color.FromArgb(24, 24, 28);
    static readonly Color ColorSegmentPressed = Color.FromArgb(52, 52, 60);
    static readonly Color ColorIconHover = Color.FromArgb(24, 24, 28);
    static readonly Color ColorIconPressed = Color.FromArgb(40, 40, 46);
    static readonly Color ColorBarTrack = Color.FromArgb(36, 36, 40);
    static readonly Color ColorBarFill = Color.FromArgb(246, 246, 248);
    static readonly Color ColorTextPrimary = Color.FromArgb(248, 248, 250);
    static readonly Color ColorTextSecondary = Color.FromArgb(172, 172, 180);
    static readonly Color ColorTextMuted = Color.FromArgb(118, 118, 126);
    static readonly Color ColorCtaPrimaryBg = Color.FromArgb(242, 242, 245);
    static readonly Color ColorCtaPrimaryHover = Color.FromArgb(255, 255, 255);
    static readonly Color ColorCtaPrimaryPressed = Color.FromArgb(210, 210, 216);
    static readonly Color ColorCtaPrimaryText = Color.FromArgb(10, 10, 12);
    static readonly Color ColorCtaSecondaryBg = Color.FromArgb(32, 32, 37);
    static readonly Color ColorCtaSecondaryHover = Color.FromArgb(44, 44, 50);
    static readonly Color ColorCtaSecondaryPressed = Color.FromArgb(56, 56, 64);
    static readonly Color ColorFocusRing = Color.FromArgb(186, 186, 196);

    internal enum UsageViewState
    {
        Loading,
        Ready,
        Unlimited,
        SignedOut,
        MissingCli,
        Unsupported,
        Unavailable
    }

    internal struct UsageBarItem
    {
        public string Group;
        public string Label;
        public int RemainingPercent;
        public string ResetText;
    }

    internal sealed class UsageSnapshot
    {
        public string Provider;
        public UsageViewState State;
        public UsageBarItem[] Items;
        public string StatusTitle;
        public string StatusDetail;
        public string ActionLabel;
        public DateTime UpdatedAtLocal;
        public string RawText;
    }

    enum HitZone
    {
        None,
        RefreshButton,
        CloseButton,
        Provider0,
        Provider1,
        Provider2,
        Provider3,
        ActionButton
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    readonly Func<string, CancellationToken, Task<string>> readQuotaAsyncFn;
    readonly Func<string, CancellationToken, Task<string>> getAccountStateAsyncFn;
    readonly Action<string> linkAccountFn;
    readonly Action<string> openInstallPageFn;
    readonly Dictionary<string, UsageSnapshot> snapshotCache = new Dictionary<string, UsageSnapshot>(StringComparer.OrdinalIgnoreCase);

    readonly Font titleFont;
    readonly Font subtitleFont;
    readonly Font segmentFont;
    readonly Font segmentBoldFont;
    readonly Font labelBoldFont;
    readonly Font percentFont;
    readonly Font captionFont;
    readonly Font detailFont;
    readonly Font buttonFont;
    readonly ToolTip tip;
    readonly System.Windows.Forms.Timer refreshTimer;
    readonly System.Windows.Forms.Timer loginWatchTimer;
    readonly System.Windows.Forms.Timer tabAnimTimer;

    readonly Rectangle gripRect = new Rectangle((PanelWidth - 32) / 2, 6, 32, 3);
    readonly Rectangle headerDragHighlightRect = new Rectangle(0, 0, PanelWidth, 40);
    readonly Rectangle refreshButtonRect = new Rectangle(PanelWidth - OuterPadding - 52, 13, 24, 24);
    readonly Rectangle closeButtonRect = new Rectangle(PanelWidth - OuterPadding - 24, 13, 24, 24);
    readonly Rectangle segmentTrackRect = new Rectangle(OuterPadding, 44, PanelWidth - OuterPadding * 2, 28);
    readonly Rectangle[] providerRects;
    readonly Rectangle bodyRect = new Rectangle(OuterPadding, 86, PanelWidth - OuterPadding * 2, PanelHeight - 86 - OuterPadding);

    string currentProvider = Providers[0];
    bool isRefreshing;
    string inFlightProvider;
    DateTime inFlightStartedUtc;
    long refreshGeneration;
    CancellationTokenSource activeCts;

    string loginWatchProvider;
    DateTime loginWatchStartedUtc;

    int animatingProviderIndex = -1;
    DateTime tabAnimStartUtc;

    HitZone hoverZone = HitZone.None;
    HitZone pressedZone = HitZone.None;
    HitZone focusZone = HitZone.None;
    bool hoverInHeader;
    bool keyboardFocusActive;
    bool dwmRounded;
    string lastToolTipText = string.Empty;

    bool isDragging;
    bool dragMoved;
    Point dragStartFormLocation;
    Point dragStartClientPoint;

    public event EventHandler UserMoved;
    internal event EventHandler UsageUpdated;

    public ChatPanel()
        : this(
            MiniQuota.ReadAsync,
            MiniQuota.GetAccountStateAsync,
            MiniQuota.LinkAccount,
            MiniQuota.OpenInstallPage)
    {
    }

    internal ChatPanel(Func<string, CancellationToken, Task<string>> readQuotaAsync)
        : this(readQuotaAsync, null, null, null)
    {
    }

    internal ChatPanel(
        Func<string, CancellationToken, Task<string>> readQuotaAsync,
        Func<string, CancellationToken, Task<string>> getAccountStateAsync,
        Action<string> linkAccount,
        Action<string> openInstallPage)
    {
        if (readQuotaAsync == null)
        {
            throw new ArgumentNullException("readQuotaAsync");
        }

        readQuotaAsyncFn = readQuotaAsync;
        getAccountStateAsyncFn = getAccountStateAsync;
        linkAccountFn = linkAccount;
        openInstallPageFn = openInstallPage;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        titleFont = new Font("Segoe UI", 14.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        subtitleFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        segmentFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        segmentBoldFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        labelBoldFont = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        percentFont = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        captionFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        detailFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        buttonFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);

        tip = new ToolTip();

        refreshTimer = new System.Windows.Forms.Timer();
        refreshTimer.Interval = PeriodicRefreshIntervalMs;
        refreshTimer.Tick += OnPeriodicTick;

        loginWatchTimer = new System.Windows.Forms.Timer();
        loginWatchTimer.Interval = LoginWatchIntervalMs;
        loginWatchTimer.Tick += OnLoginWatchTick;

        tabAnimTimer = new System.Windows.Forms.Timer();
        tabAnimTimer.Interval = TabAnimIntervalMs;
        tabAnimTimer.Tick += OnTabAnimTick;

        providerRects = BuildProviderRects(segmentTrackRect);

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(PanelWidth, PanelHeight);
        MinimumSize = new Size(PanelWidth, PanelHeight);
        MaximumSize = new Size(PanelWidth, PanelHeight);
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = ColorOuterBlack;
        ForeColor = ColorTextPrimary;
        Text = "Usage";
        AccessibleName = "Usage monitor";
    }

    internal string SelectedProvider
    {
        get { return currentProvider; }
    }

    internal UsageSnapshot CurrentSnapshot
    {
        get
        {
            UsageSnapshot cached;
            if (snapshotCache.TryGetValue(currentProvider, out cached))
            {
                return cached;
            }
            return CreateLoadingSnapshot(currentProvider);
        }
    }

    internal bool IsRefreshing
    {
        get { return isRefreshing; }
    }

    internal bool PeriodicTimerActive
    {
        get { return refreshTimer.Enabled; }
    }

    internal bool LoginWatchActive
    {
        get { return loginWatchTimer.Enabled; }
    }

    internal bool TabAnimationActive
    {
        get { return tabAnimTimer.Enabled; }
    }

    internal void SelectProvider(string provider)
    {
        SelectProvider(provider, false);
    }

    void SelectProvider(string provider, bool withClickFeedback)
    {
        string normalized = NormalizeProvider(provider);
        int idx = Array.IndexOf(Providers, normalized);
        if (withClickFeedback && idx >= 0)
        {
            StartTabClickAnimation(idx);
        }

        if (string.Equals(normalized, currentProvider, StringComparison.Ordinal))
        {
            return;
        }

        currentProvider = normalized;
        if (keyboardFocusActive && IsProviderZone(focusZone) && idx >= 0)
        {
            focusZone = (HitZone)((int)HitZone.Provider0 + idx);
        }
        else if (focusZone == HitZone.ActionButton)
        {
            focusZone = HitZone.None;
        }

        Invalidate();
        RefreshUsage();
    }

    public void RefreshUsage()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke((Action)RefreshUsage);
            }
            catch
            {
            }
            return;
        }

        StartUsageRefresh();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyWindowRounding();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (IsDisposed || Disposing)
        {
            return;
        }

        if (Visible)
        {
            if (!refreshTimer.Enabled)
            {
                refreshTimer.Start();
            }
            RefreshUsage();
        }
        else
        {
            if (refreshTimer.Enabled)
            {
                refreshTimer.Stop();
            }
            StopLoginWatch();
            StopTabAnimation();
            CancelDragWithoutMoving();
            CancelActiveRefresh();
            pressedZone = HitZone.None;
            hoverZone = HitZone.None;
            hoverInHeader = false;
            UpdateToolTip(string.Empty);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Hide();
            return true;
        }
        if (keyData == Keys.F5 || keyData == (Keys.Control | Keys.R))
        {
            RefreshUsage();
            return true;
        }
        if (keyData == Keys.Left)
        {
            MoveProviderSelection(-1);
            return true;
        }
        if (keyData == Keys.Right)
        {
            MoveProviderSelection(1);
            return true;
        }
        if (keyData == Keys.Tab)
        {
            CycleKeyboardFocus(1);
            return true;
        }
        if (keyData == (Keys.Shift | Keys.Tab))
        {
            CycleKeyboardFocus(-1);
            return true;
        }
        if ((keyData == Keys.Enter || keyData == Keys.Space) && keyboardFocusActive && focusZone != HitZone.None)
        {
            ActivateZone(focusZone);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (isDragging)
        {
            int dx = e.X - dragStartClientPoint.X;
            int dy = e.Y - dragStartClientPoint.Y;
            if (dx != 0 || dy != 0)
            {
                dragMoved = true;
                Location = new Point(Location.X + dx, Location.Y + dy);
            }
            return;
        }

        HitZone next = HitTest(e.Location);
        bool nextHeaderHover = next == HitZone.None && headerDragHighlightRect.Contains(e.Location);
        if (next != hoverZone || nextHeaderHover != hoverInHeader)
        {
            hoverZone = next;
            hoverInHeader = nextHeaderHover;
            Cursor = next == HitZone.None ? Cursors.Default : Cursors.Hand;
            UpdateToolTipForZone(next);
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (isDragging)
        {
            return;
        }

        if (hoverZone != HitZone.None || pressedZone != HitZone.None || hoverInHeader)
        {
            hoverZone = HitZone.None;
            pressedZone = HitZone.None;
            hoverInHeader = false;
            Cursor = Cursors.Default;
            UpdateToolTip(string.Empty);
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        keyboardFocusActive = false;
        HitZone zone = HitTest(e.Location);
        if (zone == HitZone.None)
        {
            pressedZone = HitZone.None;
            isDragging = true;
            dragMoved = false;
            dragStartFormLocation = Location;
            dragStartClientPoint = e.Location;
            Capture = true;
            Cursor = Cursors.SizeAll;
            Invalidate(headerDragHighlightRect);
            return;
        }

        if (zone != pressedZone)
        {
            pressedZone = zone;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        if (isDragging)
        {
            FinishDrag(e.Location);
            return;
        }

        HitZone released = HitTest(e.Location);
        HitZone target = pressedZone;
        pressedZone = HitZone.None;
        Invalidate();

        if (target != HitZone.None && target == released)
        {
            ActivateZone(target);
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (isDragging)
        {
            FinishDrag(PointToClient(Control.MousePosition));
            return;
        }

        if (pressedZone != HitZone.None)
        {
            pressedZone = HitZone.None;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using (SolidBrush outerBrush = new SolidBrush(ColorOuterBlack))
        {
            g.FillRectangle(outerBrush, ClientRectangle);
        }

        RectangleF surfaceRect = new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f);
        using (GraphicsPath surfacePath = MakeRoundedRect(surfaceRect, CornerRadius))
        using (SolidBrush surfaceBrush = new SolidBrush(ColorSurface))
        {
            g.FillPath(surfaceBrush, surfacePath);
            if (!dwmRounded)
            {
                using (Pen borderPen = new Pen(ColorWindowBorder, 1f))
                {
                    g.DrawPath(borderPen, surfacePath);
                }
            }
        }

        UsageSnapshot snapshot = CurrentSnapshot;
        DrawHeader(g, snapshot);
        DrawProviderSelector(g);
        DrawBody(g, snapshot);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelActiveRefresh();

            refreshTimer.Tick -= OnPeriodicTick;
            refreshTimer.Stop();
            refreshTimer.Dispose();

            loginWatchTimer.Tick -= OnLoginWatchTick;
            loginWatchTimer.Stop();
            loginWatchTimer.Dispose();

            tabAnimTimer.Tick -= OnTabAnimTick;
            tabAnimTimer.Stop();
            tabAnimTimer.Dispose();

            if (Region != null)
            {
                Region.Dispose();
                Region = null;
            }

            tip.Dispose();
            titleFont.Dispose();
            subtitleFont.Dispose();
            segmentFont.Dispose();
            segmentBoldFont.Dispose();
            labelBoldFont.Dispose();
            percentFont.Dispose();
            captionFont.Dispose();
            detailFont.Dispose();
            buttonFont.Dispose();
        }
        base.Dispose(disposing);
    }

    void FinishDrag(Point clientPoint)
    {
        if (!isDragging)
        {
            return;
        }

        bool moved = dragMoved && Location != dragStartFormLocation;
        isDragging = false;
        dragMoved = false;
        if (Capture)
        {
            Capture = false;
        }

        HitZone next = HitTest(clientPoint);
        hoverZone = next;
        hoverInHeader = next == HitZone.None && headerDragHighlightRect.Contains(clientPoint);
        Cursor = next == HitZone.None ? Cursors.Default : Cursors.Hand;
        UpdateToolTipForZone(next);
        Invalidate();

        if (moved)
        {
            EventHandler handler = UserMoved;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }
    }

    void CancelDragWithoutMoving()
    {
        if (!isDragging)
        {
            return;
        }

        isDragging = false;
        dragMoved = false;
        if (Capture)
        {
            Capture = false;
        }
        Cursor = Cursors.Default;
    }

    void OnPeriodicTick(object sender, EventArgs e)
    {
        if (!Visible || IsDisposed || Disposing)
        {
            refreshTimer.Stop();
            return;
        }

        if (isRefreshing &&
            string.Equals(inFlightProvider, currentProvider, StringComparison.Ordinal) &&
            (DateTime.UtcNow - inFlightStartedUtc).TotalSeconds < StaleTickGuardSeconds)
        {
            return;
        }

        RefreshUsage();
    }

    void OnLoginWatchTick(object sender, EventArgs e)
    {
        if (!Visible || IsDisposed || Disposing || string.IsNullOrEmpty(loginWatchProvider))
        {
            StopLoginWatch();
            return;
        }

        if ((DateTime.UtcNow - loginWatchStartedUtc).TotalMilliseconds >= LoginWatchTimeoutMs)
        {
            StopLoginWatch();
            Invalidate();
            return;
        }

        if (!string.Equals(currentProvider, loginWatchProvider, StringComparison.Ordinal))
        {
            return;
        }

        if (isRefreshing && string.Equals(inFlightProvider, loginWatchProvider, StringComparison.Ordinal))
        {
            return;
        }

        RefreshUsage();
    }

    void OnTabAnimTick(object sender, EventArgs e)
    {
        if (IsDisposed || Disposing || !Visible || animatingProviderIndex < 0)
        {
            StopTabAnimation();
            return;
        }

        double elapsed = (DateTime.UtcNow - tabAnimStartUtc).TotalMilliseconds;
        if (elapsed >= TabAnimDurationMs)
        {
            animatingProviderIndex = -1;
            tabAnimTimer.Stop();
        }
        Invalidate(segmentTrackRect);
    }

    void StartTabClickAnimation(int providerIndex)
    {
        animatingProviderIndex = providerIndex;
        tabAnimStartUtc = DateTime.UtcNow;
        if (!tabAnimTimer.Enabled)
        {
            tabAnimTimer.Start();
        }
        Invalidate(segmentTrackRect);
    }

    void StopTabAnimation()
    {
        animatingProviderIndex = -1;
        if (tabAnimTimer.Enabled)
        {
            tabAnimTimer.Stop();
        }
    }

    void StartLoginWatch(string provider)
    {
        loginWatchProvider = provider;
        loginWatchStartedUtc = DateTime.UtcNow;
        if (!loginWatchTimer.Enabled)
        {
            loginWatchTimer.Start();
        }
        Invalidate();
    }

    void StopLoginWatch()
    {
        loginWatchProvider = null;
        if (loginWatchTimer.Enabled)
        {
            loginWatchTimer.Stop();
        }
    }

    void CancelActiveRefresh()
    {
        Interlocked.Increment(ref refreshGeneration);
        isRefreshing = false;
        inFlightProvider = null;

        CancellationTokenSource cts = activeCts;
        activeCts = null;
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
    }

    async void StartUsageRefresh()
    {
        CancelActiveRefresh();

        CancellationTokenSource cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        activeCts = cts;

        long gen = Interlocked.Increment(ref refreshGeneration);
        string provider = currentProvider;
        isRefreshing = true;
        inFlightProvider = provider;
        inFlightStartedUtc = DateTime.UtcNow;
        Invalidate();

        try
        {
            UsageSnapshot next = await FetchProviderSnapshotAsync(provider, token);
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref refreshGeneration) || token.IsCancellationRequested)
            {
                return;
            }

            snapshotCache[provider] = next;
            if (string.Equals(loginWatchProvider, provider, StringComparison.Ordinal) && IsLoginTerminalState(next.State))
            {
                StopLoginWatch();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref refreshGeneration) || token.IsCancellationRequested)
            {
                return;
            }

            snapshotCache[provider] = CreateTransientErrorSnapshot(provider, ex.Message, DateTime.Now);
        }
        finally
        {
            if (object.ReferenceEquals(activeCts, cts))
            {
                activeCts = null;
            }
            cts.Dispose();

            if (!IsDisposed && !Disposing && gen == Interlocked.Read(ref refreshGeneration))
            {
                isRefreshing = false;
                inFlightProvider = null;
                if (keyboardFocusActive && focusZone == HitZone.ActionButton && GetActionButtonRect(CurrentSnapshot).IsEmpty)
                {
                    focusZone = HitZone.None;
                }
                Invalidate();
                EventHandler handler = UsageUpdated;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }
    }

    async Task<UsageSnapshot> FetchProviderSnapshotAsync(string provider, CancellationToken token)
    {
        if (getAccountStateAsyncFn != null)
        {
            string rawAccountState = await getAccountStateAsyncFn(provider, token);
            if (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            string accountState = NormalizeAccountState(rawAccountState);
            if (string.Equals(accountState, "unsupported", StringComparison.Ordinal))
            {
                return CreateUnsupportedSnapshot(provider, DateTime.Now);
            }
            if (string.Equals(accountState, "missing", StringComparison.Ordinal))
            {
                return CreateMissingCliSnapshot(provider, DateTime.Now);
            }
            if (string.Equals(accountState, "signed-out", StringComparison.Ordinal))
            {
                return CreateSignedOutSnapshot(provider, DateTime.Now);
            }
            if (!string.Equals(accountState, "connected", StringComparison.Ordinal))
            {
                return CreateTransientErrorSnapshot(provider, "Could not verify " + provider + " account state. Try again.", DateTime.Now);
            }
        }

        Task<string> task = readQuotaAsyncFn(provider, token);
        string raw = task == null ? null : await task;
        if (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }

        UsageSnapshot parsed = ParseUsageSnapshot(provider, raw, DateTime.Now);
        if (parsed.State == UsageViewState.Unavailable)
        {
            if (getAccountStateAsyncFn == null && IsKnownUnsupportedProvider(provider))
            {
                return CreateUnsupportedSnapshot(provider, parsed.UpdatedAtLocal);
            }
            return CreateTransientErrorSnapshot(provider, parsed.StatusDetail, parsed.UpdatedAtLocal, parsed.RawText);
        }

        return parsed;
    }

    void DrawHeader(Graphics g, UsageSnapshot snapshot)
    {
        Color gripColor = (isDragging || hoverInHeader) ? ColorGripActive : ColorGrip;
        using (GraphicsPath gripPath = MakeRoundedRect(gripRect, 1.5f))
        using (SolidBrush gripBrush = new SolidBrush(gripColor))
        {
            g.FillPath(gripBrush, gripPath);
        }

        Rectangle titleRect = new Rectangle(OuterPadding, 13, 56, 24);
        TextRenderer.DrawText(
            g,
            "Usage",
            titleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        string statusText = string.Empty;
        Color statusColor = ColorTextMuted;
        if (string.Equals(loginWatchProvider, currentProvider, StringComparison.Ordinal))
        {
            statusText = "Waiting for sign-in...";
            statusColor = ColorTextSecondary;
        }
        else if (isRefreshing && string.Equals(inFlightProvider, currentProvider, StringComparison.Ordinal))
        {
            statusText = "Syncing...";
            statusColor = ColorTextSecondary;
        }
        else if (snapshot.State != UsageViewState.Loading && snapshot.UpdatedAtLocal != DateTime.MinValue)
        {
            statusText = "Updated " + snapshot.UpdatedAtLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
            statusColor = ColorTextMuted;
        }

        if (!string.IsNullOrEmpty(statusText))
        {
            Rectangle subRect = new Rectangle(70, 14, refreshButtonRect.Left - 76, 22);
            TextRenderer.DrawText(
                g,
                statusText,
                subtitleFont,
                subRect,
                statusColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        DrawIconButton(g, refreshButtonRect, HitZone.RefreshButton, true);
        DrawIconButton(g, closeButtonRect, HitZone.CloseButton, false);
    }

    void DrawIconButton(Graphics g, Rectangle rect, HitZone zone, bool isRefresh)
    {
        bool hovered = hoverZone == zone;
        bool pressed = pressedZone == zone;
        bool focused = keyboardFocusActive && focusZone == zone;

        if (pressed || hovered || focused)
        {
            Color bg = pressed ? ColorIconPressed : (hovered ? ColorIconHover : ColorSurface);
            using (GraphicsPath path = MakeRoundedRect(rect, 7f))
            {
                if (pressed || hovered)
                {
                    using (SolidBrush fill = new SolidBrush(bg))
                    {
                        g.FillPath(fill, path);
                    }
                }
                if (focused)
                {
                    using (Pen pen = new Pen(ColorFocusRing, 1f))
                    {
                        g.DrawPath(pen, path);
                    }
                }
            }
        }

        Color iconColor = (hovered || pressed || focused) ? ColorTextPrimary : ColorTextMuted;
        float cx = rect.X + rect.Width * 0.5f;
        float cy = rect.Y + rect.Height * 0.5f;

        if (isRefresh)
        {
            using (Pen pen = new Pen(iconColor, 1.45f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                RectangleF arcRect = new RectangleF(cx - 4.75f, cy - 4.75f, 9.5f, 9.5f);
                g.DrawArc(pen, arcRect, -40f, 275f);

                PointF tipPt = new PointF(cx + 3.6f, cy - 3.0f);
                g.DrawLine(pen, tipPt.X - 3.0f, tipPt.Y - 0.3f, tipPt.X, tipPt.Y);
                g.DrawLine(pen, tipPt.X + 0.4f, tipPt.Y - 3.0f, tipPt.X, tipPt.Y);
            }
        }
        else
        {
            using (Pen pen = new Pen(iconColor, 1.5f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                float r = 3.8f;
                g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
                g.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
            }
        }
    }

    void DrawProviderSelector(Graphics g)
    {
        using (GraphicsPath trackPath = MakeRoundedRect(segmentTrackRect, 8f))
        using (SolidBrush trackBrush = new SolidBrush(ColorSegmentTrack))
        {
            g.FillPath(trackBrush, trackPath);
        }

        double animPulse = 0.0;
        if (animatingProviderIndex >= 0)
        {
            double elapsed = (DateTime.UtcNow - tabAnimStartUtc).TotalMilliseconds;
            double t = Math.Max(0.0, Math.Min(1.0, elapsed / TabAnimDurationMs));
            animPulse = t < 0.3
                ? Math.Sin((t / 0.3) * (Math.PI * 0.5))
                : Math.Cos(((t - 0.3) / 0.7) * (Math.PI * 0.5));
        }

        for (int i = 0; i < Providers.Length; i++)
        {
            Rectangle pillRect = providerRects[i];
            HitZone zone = (HitZone)((int)HitZone.Provider0 + i);
            bool active = string.Equals(Providers[i], currentProvider, StringComparison.Ordinal);
            bool hovered = hoverZone == zone;
            bool pressed = pressedZone == zone;
            bool focused = keyboardFocusActive && focusZone == zone;
            bool animating = i == animatingProviderIndex && animPulse > 0.01;

            if (active || hovered || pressed || focused || animating)
            {
                Color pillBg;
                if (pressed)
                {
                    pillBg = ColorSegmentPressed;
                }
                else if (active)
                {
                    int boost = animating ? (int)Math.Round(18.0 * animPulse) : 0;
                    pillBg = Color.FromArgb(
                        Math.Min(255, ColorSegmentActive.R + boost),
                        Math.Min(255, ColorSegmentActive.G + boost),
                        Math.Min(255, ColorSegmentActive.B + boost));
                }
                else
                {
                    pillBg = ColorSegmentHover;
                }

                RectangleF drawRect = pillRect;
                if (animating)
                {
                    float dx = (float)(1.8 * animPulse);
                    float dy = (float)(1.2 * animPulse);
                    drawRect = new RectangleF(pillRect.X - dx, pillRect.Y - dy, pillRect.Width + dx * 2f, pillRect.Height + dy * 2f);
                }

                using (GraphicsPath pillPath = MakeRoundedRect(drawRect, 6f))
                using (SolidBrush fill = new SolidBrush(pillBg))
                {
                    g.FillPath(fill, pillPath);
                    if (focused)
                    {
                        using (Pen focusPen = new Pen(ColorFocusRing, 1f))
                        {
                            g.DrawPath(focusPen, pillPath);
                        }
                    }
                }
            }

            Color textColor = (active || pressed || animating)
                ? ColorTextPrimary
                : (hovered ? ColorTextSecondary : ColorTextMuted);

            TextRenderer.DrawText(
                g,
                Providers[i],
                active ? segmentBoldFont : segmentFont,
                pillRect,
                textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    void DrawBody(Graphics g, UsageSnapshot snapshot)
    {
        if (snapshot.State == UsageViewState.Ready && snapshot.Items != null && snapshot.Items.Length > 0)
        {
            if (snapshot.Items.Length <= 2)
            {
                DrawStandardBars(g, snapshot.Items);
            }
            else
            {
                DrawCompactBars(g, snapshot.Items);
            }
            return;
        }

        if (snapshot.State == UsageViewState.Unlimited)
        {
            DrawUnlimitedState(g, snapshot);
            return;
        }

        if (snapshot.State == UsageViewState.Loading)
        {
            DrawLoadingState(g, snapshot);
            return;
        }

        DrawStatusState(g, snapshot);
    }

    void DrawStandardBars(Graphics g, UsageBarItem[] items)
    {
        if (items.Length == 1)
        {
            DrawStandardBarRow(g, bodyRect.X, bodyRect.Y + 34, bodyRect.Width, items[0]);
            return;
        }

        DrawStandardBarRow(g, bodyRect.X, bodyRect.Y + 8, bodyRect.Width, items[0]);
        DrawStandardBarRow(g, bodyRect.X, bodyRect.Y + 70, bodyRect.Width, items[1]);
    }

    void DrawStandardBarRow(Graphics g, int x, int y, int width, UsageBarItem item)
    {
        string title = FormatItemTitle(item);
        string pctText = item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "% remaining";

        Rectangle labelRect = new Rectangle(x, y, width - 110, 18);
        Rectangle pctRect = new Rectangle(x + width - 108, y, 108, 18);

        TextRenderer.DrawText(
            g,
            title,
            labelBoldFont,
            labelRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        TextRenderer.DrawText(
            g,
            pctText,
            percentFont,
            pctRect,
            ColorTextPrimary,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        RectangleF trackRect = new RectangleF(x, y + 23f, width, 5f);
        DrawProgressBar(g, trackRect, item.RemainingPercent);

        string resetCaption = FormatResetCaption(item.ResetText);
        Rectangle resetRect = new Rectangle(x, y + 33, width, 16);
        TextRenderer.DrawText(
            g,
            resetCaption,
            captionFont,
            resetRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    void DrawCompactBars(Graphics g, UsageBarItem[] items)
    {
        int count = Math.Min(items.Length, 4);
        int rowH = bodyRect.Height / count;
        int x = bodyRect.X;
        int innerW = bodyRect.Width;

        for (int i = 0; i < count; i++)
        {
            UsageBarItem item = items[i];
            int rowY = bodyRect.Y + 2 + i * rowH;

            string title = FormatItemTitle(item);
            string right = string.IsNullOrEmpty(item.ResetText)
                ? (item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "% remaining")
                : (item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "% · " + FormatResetShort(item.ResetText));

            Rectangle leftRect = new Rectangle(x, rowY, innerW - 114, 15);
            Rectangle rightRect = new Rectangle(x + innerW - 112, rowY, 112, 15);

            TextRenderer.DrawText(
                g,
                title,
                segmentBoldFont,
                leftRect,
                ColorTextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            TextRenderer.DrawText(
                g,
                right,
                captionFont,
                rightRect,
                ColorTextMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            RectangleF trackRect = new RectangleF(x, rowY + 18f, innerW, 4f);
            DrawProgressBar(g, trackRect, item.RemainingPercent);
        }
    }

    void DrawUnlimitedState(Graphics g, UsageSnapshot snapshot)
    {
        Rectangle titleRect = new Rectangle(bodyRect.X, bodyRect.Y + 18, bodyRect.Width, 22);
        TextRenderer.DrawText(
            g,
            "Unlimited",
            titleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        RectangleF barRect = new RectangleF(bodyRect.X, bodyRect.Y + 48, bodyRect.Width, 5f);
        DrawProgressBar(g, barRect, 100);

        Rectangle detailRect = new Rectangle(bodyRect.X, bodyRect.Y + 62, bodyRect.Width, 40);
        TextRenderer.DrawText(
            g,
            snapshot.StatusDetail,
            detailFont,
            detailRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak);
    }

    void DrawLoadingState(Graphics g, UsageSnapshot snapshot)
    {
        int x = bodyRect.X;
        int w = bodyRect.Width;
        using (SolidBrush skeleton = new SolidBrush(Color.FromArgb(24, 24, 28)))
        {
            using (GraphicsPath p1 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 16, w * 0.42f, 9f), 4.5f))
                g.FillPath(skeleton, p1);
            using (GraphicsPath p2 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 34, w, 5f), 2.5f))
                g.FillPath(skeleton, p2);
            using (GraphicsPath p3 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 58, w * 0.34f, 9f), 4.5f))
                g.FillPath(skeleton, p3);
        }

        Rectangle labelRect = new Rectangle(x, bodyRect.Y + 84, w, 20);
        TextRenderer.DrawText(
            g,
            "Checking " + snapshot.Provider + " usage...",
            detailFont,
            labelRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    void DrawStatusState(Graphics g, UsageSnapshot snapshot)
    {
        bool hasAction = !string.IsNullOrEmpty(snapshot.ActionLabel);
        int titleY = hasAction ? bodyRect.Y + 10 : bodyRect.Y + 24;
        int detailY = titleY + 24;

        string title = string.IsNullOrEmpty(snapshot.StatusTitle)
            ? (snapshot.Provider + " usage unavailable")
            : snapshot.StatusTitle;

        Rectangle titleRect = new Rectangle(bodyRect.X, titleY, bodyRect.Width, 22);
        TextRenderer.DrawText(
            g,
            title,
            labelBoldFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        string detail = string.IsNullOrEmpty(snapshot.StatusDetail)
            ? GetDefaultUnavailableDetail(snapshot.Provider)
            : snapshot.StatusDetail;

        Rectangle detailRect = new Rectangle(bodyRect.X, detailY, bodyRect.Width, hasAction ? 40 : 52);
        TextRenderer.DrawText(
            g,
            detail,
            detailFont,
            detailRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak);

        Rectangle buttonRect = GetActionButtonRect(snapshot);
        if (!buttonRect.IsEmpty)
        {
            DrawActionButton(g, buttonRect, snapshot.ActionLabel, snapshot.State != UsageViewState.Unavailable);
        }
    }

    void DrawActionButton(Graphics g, Rectangle rect, string label, bool primary)
    {
        bool hovered = hoverZone == HitZone.ActionButton;
        bool pressed = pressedZone == HitZone.ActionButton;
        bool focused = keyboardFocusActive && focusZone == HitZone.ActionButton;

        Color bg;
        Color fg;
        if (primary)
        {
            bg = pressed ? ColorCtaPrimaryPressed : (hovered ? ColorCtaPrimaryHover : ColorCtaPrimaryBg);
            fg = ColorCtaPrimaryText;
        }
        else
        {
            bg = pressed ? ColorCtaSecondaryPressed : (hovered ? ColorCtaSecondaryHover : ColorCtaSecondaryBg);
            fg = ColorTextPrimary;
        }

        using (GraphicsPath path = MakeRoundedRect(rect, 8f))
        using (SolidBrush fill = new SolidBrush(bg))
        {
            g.FillPath(fill, path);
            if (focused)
            {
                using (Pen pen = new Pen(primary ? ColorTextPrimary : ColorFocusRing, 1.5f))
                {
                    g.DrawPath(pen, path);
                }
            }
        }

        TextRenderer.DrawText(
            g,
            label,
            buttonFont,
            rect,
            fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    static void DrawProgressBar(Graphics g, RectangleF trackRect, int percent)
    {
        float radius = trackRect.Height * 0.5f;
        using (GraphicsPath trackPath = MakeRoundedRect(trackRect, radius))
        using (SolidBrush trackBrush = new SolidBrush(ColorBarTrack))
        {
            g.FillPath(trackBrush, trackPath);
        }

        int clamped = Math.Max(0, Math.Min(100, percent));
        if (clamped <= 0)
        {
            return;
        }

        float fillW = trackRect.Width * (clamped / 100f);
        float minVisibleW = trackRect.Height;
        if (fillW < minVisibleW)
        {
            fillW = minVisibleW;
        }
        if (fillW > trackRect.Width)
        {
            fillW = trackRect.Width;
        }

        RectangleF fillRect = new RectangleF(trackRect.X, trackRect.Y, fillW, trackRect.Height);
        using (GraphicsPath fillPath = MakeRoundedRect(fillRect, radius))
        using (SolidBrush fillBrush = new SolidBrush(ColorBarFill))
        {
            g.FillPath(fillBrush, fillPath);
        }
    }

    Rectangle GetActionButtonRect(UsageSnapshot snapshot)
    {
        if (snapshot == null || string.IsNullOrEmpty(snapshot.ActionLabel))
        {
            return Rectangle.Empty;
        }

        int width;
        if (string.Equals(snapshot.ActionLabel, "Link account", StringComparison.Ordinal))
        {
            width = 116;
        }
        else if (string.Equals(snapshot.ActionLabel, "Get CLI", StringComparison.Ordinal))
        {
            width = 96;
        }
        else
        {
            width = 86;
        }

        return new Rectangle(bodyRect.X, bodyRect.Y + 82, width, 30);
    }

    static string FormatItemTitle(UsageBarItem item)
    {
        string label = item.Label ?? string.Empty;
        if (string.Equals(label, "5h", StringComparison.OrdinalIgnoreCase))
        {
            label = "5h window";
        }
        else if (string.Equals(label, "week", StringComparison.OrdinalIgnoreCase))
        {
            label = "Weekly";
        }

        if (!string.IsNullOrEmpty(item.Group) && !string.IsNullOrEmpty(label))
        {
            return item.Group + " · " + label;
        }
        if (!string.IsNullOrEmpty(item.Group))
        {
            return item.Group;
        }
        return string.IsNullOrEmpty(label) ? "Quota" : label;
    }

    static string FormatResetCaption(string resetText)
    {
        if (string.IsNullOrWhiteSpace(resetText))
        {
            return "Reset time unavailable";
        }
        if (string.Equals(resetText.Trim(), "now", StringComparison.OrdinalIgnoreCase))
        {
            return "Resets now";
        }
        return "Resets in " + resetText.Trim();
    }

    static string FormatResetShort(string resetText)
    {
        if (string.IsNullOrWhiteSpace(resetText))
        {
            return string.Empty;
        }
        if (string.Equals(resetText.Trim(), "now", StringComparison.OrdinalIgnoreCase))
        {
            return "now";
        }
        return "in " + resetText.Trim();
    }

    static Rectangle[] BuildProviderRects(Rectangle track)
    {
        const int pad = 3;
        const int gap = 2;
        int innerX = track.X + pad;
        int innerY = track.Y + pad;
        int innerH = track.Height - pad * 2;
        int[] widths = new int[] { 68, 96, 67, 67 };
        Rectangle[] rects = new Rectangle[Providers.Length];
        int x = innerX;
        for (int i = 0; i < Providers.Length; i++)
        {
            rects[i] = new Rectangle(x, innerY, widths[i], innerH);
            x += widths[i] + gap;
        }
        return rects;
    }

    HitZone HitTest(Point pt)
    {
        if (refreshButtonRect.Contains(pt))
        {
            return HitZone.RefreshButton;
        }
        if (closeButtonRect.Contains(pt))
        {
            return HitZone.CloseButton;
        }
        for (int i = 0; i < providerRects.Length; i++)
        {
            if (providerRects[i].Contains(pt))
            {
                return (HitZone)((int)HitZone.Provider0 + i);
            }
        }

        Rectangle actionRect = GetActionButtonRect(CurrentSnapshot);
        if (!actionRect.IsEmpty && actionRect.Contains(pt))
        {
            return HitZone.ActionButton;
        }
        return HitZone.None;
    }

    void ActivateZone(HitZone zone)
    {
        if (zone == HitZone.CloseButton)
        {
            Hide();
            return;
        }
        if (zone == HitZone.RefreshButton)
        {
            RefreshUsage();
            return;
        }
        if (zone == HitZone.ActionButton)
        {
            ActivateCurrentAction();
            return;
        }

        int idx = (int)zone - (int)HitZone.Provider0;
        if (idx >= 0 && idx < Providers.Length)
        {
            SelectProvider(Providers[idx], true);
        }
    }

    void ActivateCurrentAction()
    {
        UsageSnapshot snapshot = CurrentSnapshot;
        if (snapshot == null || string.IsNullOrEmpty(snapshot.ActionLabel))
        {
            return;
        }

        string provider = snapshot.Provider ?? currentProvider;
        if (snapshot.State == UsageViewState.SignedOut)
        {
            try
            {
                if (linkAccountFn != null)
                {
                    linkAccountFn(provider);
                }
                StartLoginWatch(provider);
            }
            catch (Exception ex)
            {
                StopLoginWatch();
                snapshotCache[provider] = CreateTransientErrorSnapshot(provider, ex.Message, DateTime.Now);
                Invalidate();
            }
            return;
        }

        if (snapshot.State == UsageViewState.MissingCli)
        {
            try
            {
                if (openInstallPageFn != null)
                {
                    openInstallPageFn(provider);
                }
            }
            catch (Exception ex)
            {
                snapshotCache[provider] = CreateTransientErrorSnapshot(provider, ex.Message, DateTime.Now);
                Invalidate();
            }
            return;
        }

        if (snapshot.State == UsageViewState.Unavailable)
        {
            RefreshUsage();
        }
    }

    void MoveProviderSelection(int delta)
    {
        int currentIndex = 0;
        for (int i = 0; i < Providers.Length; i++)
        {
            if (string.Equals(Providers[i], currentProvider, StringComparison.Ordinal))
            {
                currentIndex = i;
                break;
            }
        }

        int nextIndex = (currentIndex + delta + Providers.Length) % Providers.Length;
        SelectProvider(Providers[nextIndex], true);
    }

    void CycleKeyboardFocus(int delta)
    {
        List<HitZone> order = new List<HitZone>(7);
        order.Add(HitZone.Provider0);
        order.Add(HitZone.Provider1);
        order.Add(HitZone.Provider2);
        order.Add(HitZone.Provider3);
        if (!GetActionButtonRect(CurrentSnapshot).IsEmpty)
        {
            order.Add(HitZone.ActionButton);
        }
        order.Add(HitZone.RefreshButton);
        order.Add(HitZone.CloseButton);

        keyboardFocusActive = true;
        int idx = order.IndexOf(focusZone);
        if (idx < 0)
        {
            focusZone = delta >= 0 ? order[0] : order[order.Count - 1];
        }
        else
        {
            focusZone = order[(idx + delta + order.Count) % order.Count];
        }
        Invalidate();
    }

    static bool IsProviderZone(HitZone zone)
    {
        return zone >= HitZone.Provider0 && zone <= HitZone.Provider3;
    }

    void UpdateToolTipForZone(HitZone zone)
    {
        if (zone == HitZone.RefreshButton)
        {
            UpdateToolTip("Refresh usage (F5)");
            return;
        }
        if (zone == HitZone.CloseButton)
        {
            UpdateToolTip("Hide (Esc)");
            return;
        }
        if (zone == HitZone.ActionButton)
        {
            UsageSnapshot snapshot = CurrentSnapshot;
            if (snapshot.State == UsageViewState.SignedOut)
            {
                UpdateToolTip("Start CLI sign-in");
            }
            else if (snapshot.State == UsageViewState.MissingCli)
            {
                UpdateToolTip("Open CLI install page");
            }
            else if (snapshot.State == UsageViewState.Unavailable)
            {
                UpdateToolTip("Retry usage check");
            }
            else
            {
                UpdateToolTip(string.Empty);
            }
            return;
        }
        UpdateToolTip(string.Empty);
    }

    void UpdateToolTip(string text)
    {
        string next = text ?? string.Empty;
        if (string.Equals(next, lastToolTipText, StringComparison.Ordinal))
        {
            return;
        }
        lastToolTipText = next;
        tip.SetToolTip(this, next);
    }

    void ApplyWindowRounding()
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }

        dwmRounded = false;
        try
        {
            int pref = DwmRoundCorners;
            if (DwmSetWindowAttribute(Handle, DwmWindowCornerPreference, ref pref, sizeof(int)) == 0)
            {
                int borderColorRef = ColorWindowBorder.R | (ColorWindowBorder.G << 8) | (ColorWindowBorder.B << 16);
                DwmSetWindowAttribute(Handle, DwmBorderColor, ref borderColorRef, sizeof(int));
                dwmRounded = true;
                if (Region != null)
                {
                    Region.Dispose();
                    Region = null;
                }
                return;
            }
        }
        catch
        {
            dwmRounded = false;
        }

        RectangleF bounds = new RectangleF(0f, 0f, ClientSize.Width, ClientSize.Height);
        using (GraphicsPath path = MakeRoundedRect(bounds, CornerRadius))
        {
            Region old = Region;
            Region = new Region(path);
            if (old != null)
            {
                old.Dispose();
            }
        }
    }

    static GraphicsPath MakeRoundedRect(RectangleF r, float radius)
    {
        GraphicsPath path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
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

    static string NormalizeAccountState(string rawState)
    {
        if (string.IsNullOrWhiteSpace(rawState))
        {
            return "unknown";
        }
        return rawState.Trim().ToLowerInvariant();
    }

    static bool IsLoginTerminalState(UsageViewState state)
    {
        return state == UsageViewState.Ready ||
            state == UsageViewState.Unlimited ||
            state == UsageViewState.Unsupported ||
            state == UsageViewState.MissingCli;
    }

    static bool IsKnownUnsupportedProvider(string provider)
    {
        return string.Equals(provider, "Claude", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(provider, "Gemini", StringComparison.OrdinalIgnoreCase);
    }

    static UsageSnapshot CreateLoadingSnapshot(string provider)
    {
        return new UsageSnapshot
        {
            Provider = provider,
            State = UsageViewState.Loading,
            Items = new UsageBarItem[0],
            StatusTitle = string.Empty,
            StatusDetail = string.Empty,
            ActionLabel = null,
            UpdatedAtLocal = DateTime.MinValue,
            RawText = string.Empty
        };
    }

    static UsageSnapshot CreateSignedOutSnapshot(string provider, DateTime nowLocal)
    {
        return new UsageSnapshot
        {
            Provider = provider,
            State = UsageViewState.SignedOut,
            Items = new UsageBarItem[0],
            StatusTitle = provider + " not signed in",
            StatusDetail = "Link your " + provider + " account via CLI login to view usage.",
            ActionLabel = "Link account",
            UpdatedAtLocal = nowLocal,
            RawText = "signed-out"
        };
    }

    static UsageSnapshot CreateMissingCliSnapshot(string provider, DateTime nowLocal)
    {
        string cliName = string.Equals(provider, "Antigravity", StringComparison.OrdinalIgnoreCase)
            ? "Antigravity CLI (agy)"
            : (provider + " CLI");

        return new UsageSnapshot
        {
            Provider = provider,
            State = UsageViewState.MissingCli,
            Items = new UsageBarItem[0],
            StatusTitle = provider + " CLI missing",
            StatusDetail = "Install the " + cliName + " to track usage here.",
            ActionLabel = "Get CLI",
            UpdatedAtLocal = nowLocal,
            RawText = "missing"
        };
    }

    static UsageSnapshot CreateUnsupportedSnapshot(string provider, DateTime nowLocal)
    {
        return new UsageSnapshot
        {
            Provider = provider,
            State = UsageViewState.Unsupported,
            Items = new UsageBarItem[0],
            StatusTitle = provider + " not supported",
            StatusDetail = provider + " does not expose local CLI usage quotas yet.",
            ActionLabel = null,
            UpdatedAtLocal = nowLocal,
            RawText = "unsupported"
        };
    }

    static UsageSnapshot CreateTransientErrorSnapshot(string provider, string detail, DateTime nowLocal)
    {
        return CreateTransientErrorSnapshot(provider, detail, nowLocal, detail);
    }

    static UsageSnapshot CreateTransientErrorSnapshot(string provider, string detail, DateTime nowLocal, string rawText)
    {
        string normalizedDetail = string.IsNullOrWhiteSpace(detail)
            ? GetDefaultUnavailableDetail(provider)
            : NormalizeWhitespace(detail);

        return new UsageSnapshot
        {
            Provider = provider,
            State = UsageViewState.Unavailable,
            Items = new UsageBarItem[0],
            StatusTitle = "Couldn't load " + provider + " usage",
            StatusDetail = normalizedDetail,
            ActionLabel = "Retry",
            UpdatedAtLocal = nowLocal,
            RawText = rawText ?? string.Empty
        };
    }

    internal static UsageSnapshot ParseUsageSnapshot(string provider, string rawText, DateTime nowLocal)
    {
        string normalizedProvider = NormalizeProvider(provider);
        string cleaned = NormalizeWhitespace(rawText);

        if (string.IsNullOrEmpty(cleaned) ||
            string.Equals(cleaned, "Usage unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return new UsageSnapshot
            {
                Provider = normalizedProvider,
                State = UsageViewState.Unavailable,
                Items = new UsageBarItem[0],
                StatusTitle = normalizedProvider + " usage unavailable",
                StatusDetail = GetDefaultUnavailableDetail(normalizedProvider),
                ActionLabel = "Retry",
                UpdatedAtLocal = nowLocal,
                RawText = rawText ?? string.Empty
            };
        }

        if (string.Equals(cleaned, "Unlimited", StringComparison.OrdinalIgnoreCase))
        {
            return new UsageSnapshot
            {
                Provider = normalizedProvider,
                State = UsageViewState.Unlimited,
                Items = new UsageBarItem[0],
                StatusTitle = "Unlimited",
                StatusDetail = "No active rate-limit window reported for " + normalizedProvider + ".",
                ActionLabel = null,
                UpdatedAtLocal = nowLocal,
                RawText = rawText ?? string.Empty
            };
        }

        List<UsageBarItem> items = new List<UsageBarItem>(4);
        string[] groupSegments = cleaned.Split('|');
        for (int g = 0; g < groupSegments.Length; g++)
        {
            string segment = groupSegments[g].Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            string groupName = string.Empty;
            string windowsPart = segment;
            int colonIdx = segment.IndexOf(':');
            if (colonIdx > 0 && colonIdx + 1 < segment.Length)
            {
                string candidateGroup = segment.Substring(0, colonIdx).Trim();
                string candidateRest = segment.Substring(colonIdx + 1).Trim();
                List<UsageBarItem> probe = new List<UsageBarItem>();
                ParseWindowList(candidateRest, candidateGroup, probe);
                if (probe.Count > 0)
                {
                    items.AddRange(probe);
                    continue;
                }
            }

            ParseWindowList(windowsPart, groupName, items);
        }

        if (items.Count > 0)
        {
            return new UsageSnapshot
            {
                Provider = normalizedProvider,
                State = UsageViewState.Ready,
                Items = items.ToArray(),
                StatusTitle = string.Empty,
                StatusDetail = string.Empty,
                ActionLabel = null,
                UpdatedAtLocal = nowLocal,
                RawText = rawText ?? string.Empty
            };
        }

        return new UsageSnapshot
        {
            Provider = normalizedProvider,
            State = UsageViewState.Unavailable,
            Items = new UsageBarItem[0],
            StatusTitle = normalizedProvider + " usage unavailable",
            StatusDetail = cleaned,
            ActionLabel = "Retry",
            UpdatedAtLocal = nowLocal,
            RawText = rawText ?? string.Empty
        };
    }

    static void ParseWindowList(string windowsPart, string groupName, List<UsageBarItem> output)
    {
        if (string.IsNullOrWhiteSpace(windowsPart))
        {
            return;
        }

        string[] parts = windowsPart.Split(',');
        for (int i = 0; i < parts.Length; i++)
        {
            UsageBarItem item;
            if (TryParseWindowToken(parts[i], groupName, out item))
            {
                output.Add(item);
            }
        }
    }

    static bool TryParseWindowToken(string rawToken, string groupName, out UsageBarItem item)
    {
        item = new UsageBarItem();
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return false;
        }

        string s = rawToken.Trim();
        int pctIdx = s.IndexOf('%');
        if (pctIdx <= 0)
        {
            return false;
        }

        int numStart = pctIdx - 1;
        while (numStart >= 0 && char.IsDigit(s[numStart]))
        {
            numStart--;
        }
        numStart++;

        if (numStart >= pctIdx)
        {
            return false;
        }

        int pct;
        if (!int.TryParse(s.Substring(numStart, pctIdx - numStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out pct))
        {
            return false;
        }
        if (pct < 0) pct = 0;
        if (pct > 100) pct = 100;

        string label = s.Substring(0, numStart).Trim();
        string resetText = string.Empty;
        string tail = s.Substring(pctIdx + 1).Trim();
        if (tail.StartsWith("(", StringComparison.Ordinal))
        {
            int closeIdx = tail.IndexOf(')');
            if (closeIdx > 1)
            {
                resetText = tail.Substring(1, closeIdx - 1).Trim();
            }
        }

        item.Group = groupName ?? string.Empty;
        item.Label = label;
        item.RemainingPercent = pct;
        item.ResetText = resetText;
        return true;
    }

    static string GetDefaultUnavailableDetail(string provider)
    {
        if (IsKnownUnsupportedProvider(provider))
        {
            return provider + " does not expose local CLI usage quotas yet.";
        }
        if (string.Equals(provider, "Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not reach Antigravity CLI (agy). Check your session and retry.";
        }
        return "Could not reach Codex CLI. Check your connection and retry.";
    }

    static string NormalizeProvider(string provider)
    {
        if (!string.IsNullOrWhiteSpace(provider))
        {
            string trimmed = provider.Trim();
            for (int i = 0; i < Providers.Length; i++)
            {
                if (string.Equals(Providers[i], trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return Providers[i];
                }
            }
        }
        return Providers[0];
    }

    static string NormalizeWhitespace(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        string[] parts = raw.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts);
    }
}
