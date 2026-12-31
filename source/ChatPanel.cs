using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class ChatPanel : Form
{
    internal const int PanelWidth = 342;
    internal const int PanelHeight = 230;

    internal static readonly string[] Providers = new string[] { "Codex", "Antigravity", "Claude", "Gemini" };

    const int CornerRadius = 14;
    const int OuterPadding = 20;
    const int PeriodicRefreshIntervalMs = 60000;
    const int LoginWatchIntervalMs = 2500;
    const int LoginWatchTimeoutMs = 60000;
    const int StaleTickGuardSeconds = 12;

    const int DwmWindowCornerPreference = 33;
    const int DwmBorderColor = 34;
    const int DwmRoundCorners = 2;
    const int DwmColorNone = unchecked((int)0xFFFFFFFE);

    static readonly Color ColorPureBlack = Color.FromArgb(0, 0, 0);
    static readonly Color ColorSurfaceHover = Color.FromArgb(20, 20, 24);
    static readonly Color ColorSurfacePressed = Color.FromArgb(34, 34, 40);
    static readonly Color ColorBarTrack = Color.FromArgb(32, 32, 36);
    static readonly Color ColorBarFill = Color.FromArgb(250, 250, 252);
    static readonly Color ColorTextPrimary = Color.FromArgb(248, 248, 250);
    static readonly Color ColorTextSecondary = Color.FromArgb(184, 184, 192);
    static readonly Color ColorTextMuted = Color.FromArgb(118, 118, 126);
    static readonly Color ColorCtaPrimaryBg = Color.FromArgb(244, 244, 248);
    static readonly Color ColorCtaPrimaryHover = Color.FromArgb(255, 255, 255);
    static readonly Color ColorCtaPrimaryPressed = Color.FromArgb(212, 212, 218);
    static readonly Color ColorCtaPrimaryText = Color.FromArgb(8, 8, 10);
    static readonly Color ColorCtaSecondaryBg = Color.FromArgb(28, 28, 32);
    static readonly Color ColorCtaSecondaryHover = Color.FromArgb(40, 40, 46);
    static readonly Color ColorCtaSecondaryPressed = Color.FromArgb(52, 52, 58);
    static readonly Color ColorFocusRing = Color.FromArgb(164, 164, 174);
    static readonly Color ColorMenuBg = Color.FromArgb(12, 12, 14);
    static readonly Color ColorMenuBorder = Color.FromArgb(36, 36, 42);
    static readonly Color ColorMenuHover = Color.FromArgb(28, 28, 34);
    static readonly Color ColorMenuSeparator = Color.FromArgb(30, 30, 35);

    internal enum EntryKind
    {
        LocalProvider,
        T3Account
    }

    internal sealed class MonitorEntry
    {
        public string Id;
        public EntryKind Kind;
        public string Provider;
        public string DisplayName;
    }

    internal enum UsageViewState
    {
        Loading,
        Ready,
        Unlimited,
        SignedOut,
        MissingCli,
        Unsupported,
        Unavailable,
        NoAccounts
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

    enum PanelMode
    {
        Usage,
        Tasks
    }

    enum HitZone
    {
        None,
        AccountSwitcher,
        TasksBack,
        TasksToggle,
        AddButton,
        RefreshButton,
        CloseButton,
        ActionButton
    }

    sealed class DarkMenuColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return ColorMenuBg; } }
        public override Color MenuBorder { get { return ColorMenuBorder; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemSelected { get { return ColorMenuHover; } }
        public override Color MenuItemSelectedGradientBegin { get { return ColorMenuHover; } }
        public override Color MenuItemSelectedGradientEnd { get { return ColorMenuHover; } }
        public override Color MenuItemPressedGradientBegin { get { return ColorMenuHover; } }
        public override Color MenuItemPressedGradientEnd { get { return ColorMenuHover; } }
        public override Color ImageMarginGradientBegin { get { return ColorMenuBg; } }
        public override Color ImageMarginGradientMiddle { get { return ColorMenuBg; } }
        public override Color ImageMarginGradientEnd { get { return ColorMenuBg; } }
        public override Color SeparatorDark { get { return ColorMenuSeparator; } }
        public override Color SeparatorLight { get { return ColorMenuSeparator; } }
    }

    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer()
            : base(new DarkMenuColorTable())
        {
            RoundedEdges = true;
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Rectangle rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using (Pen pen = new Pen(ColorMenuBorder, 1f))
            {
                e.Graphics.DrawRectangle(pen, rect);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Rectangle rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Enabled && (e.Item.Selected || e.Item.Pressed))
            {
                using (GraphicsPath path = MakeRoundedRect(rect, 5f))
                using (SolidBrush brush = new SolidBrush(ColorMenuHover))
                {
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    e.Graphics.FillPath(brush, path);
                }
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? ColorTextPrimary : ColorTextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item.Enabled ? ColorTextMuted : Color.FromArgb(64, 64, 70);
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ImageRectangle;
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            using (Pen pen = new Pen(ColorTextPrimary, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(cx - 3.5f, cy + 0.2f),
                    new PointF(cx - 1.0f, cy + 2.8f),
                    new PointF(cx + 3.8f, cy - 2.6f)
                });
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen pen = new Pen(ColorMenuSeparator, 1f))
            {
                e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
            }
        }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    readonly Func<string, CancellationToken, Task<string>> readQuotaAsyncFn;
    readonly Func<string, CancellationToken, Task<string>> getAccountStateAsyncFn;
    readonly Action<string> linkAccountFn;
    readonly Action<string> openInstallPageFn;
    readonly Func<CancellationToken, Task<MiniAccount[]>> listAccountsAsyncFn;
    readonly Func<CancellationToken, Task<TaskUsageRow[]>> readTaskUsageAsyncFn;
    readonly string settingsFilePath;

    readonly Dictionary<string, UsageSnapshot> snapshotCache = new Dictionary<string, UsageSnapshot>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, MiniAccount> t3AccountsById = new Dictionary<string, MiniAccount>(StringComparer.OrdinalIgnoreCase);
    readonly List<MiniAccount> t3AccountsOrdered = new List<MiniAccount>();
    readonly List<string> visibleIds = new List<string>();
    readonly TaskUsageView taskView;

    readonly Font accountFont;
    readonly Font labelFont;
    readonly Font percentFont;
    readonly Font captionFont;
    readonly Font compactLabelFont;
    readonly Font titleFont;
    readonly Font detailFont;
    readonly Font buttonFont;
    readonly Font menuFont;
    readonly ToolTip tip;
    readonly DarkMenuRenderer menuRenderer;
    readonly System.Windows.Forms.Timer refreshTimer;
    readonly System.Windows.Forms.Timer loginWatchTimer;

    readonly Rectangle tasksButtonRect = new Rectangle(PanelWidth - OuterPadding - 134, 17, 54, 24);
    readonly Rectangle addButtonRect = new Rectangle(PanelWidth - OuterPadding - 76, 17, 24, 24);
    readonly Rectangle refreshButtonRect = new Rectangle(PanelWidth - OuterPadding - 50, 17, 24, 24);
    readonly Rectangle closeButtonRect = new Rectangle(PanelWidth - OuterPadding - 24, 17, 24, 24);
    readonly Rectangle bodyRect = new Rectangle(OuterPadding, 62, PanelWidth - OuterPadding * 2, PanelHeight - 62 - 18);
    readonly Rectangle tasksBodyRect = new Rectangle(OuterPadding, 48, PanelWidth - OuterPadding * 2, PanelHeight - 48 - 14);

    PanelMode panelMode = PanelMode.Usage;
    string selectedId;
    bool t3AccountsLoadedWhileVisible;
    bool t3AccountsLoading;
    long t3FetchGeneration;
    CancellationTokenSource t3FetchCts;

    bool isRefreshing;
    string inFlightEntryId;
    DateTime inFlightStartedUtc;
    long refreshGeneration;
    CancellationTokenSource activeCts;

    bool isTasksRefreshing;
    bool tasksLoadedOnce;
    bool tasksDirty;
    bool usageStaleWhileInTasks;
    DateTime tasksInFlightStartedUtc;
    long tasksRefreshGeneration;
    CancellationTokenSource tasksCts;

    string loginWatchEntryId;
    string loginWatchProvider;
    DateTime loginWatchStartedUtc;

    HitZone hoverZone = HitZone.None;
    HitZone pressedZone = HitZone.None;
    HitZone focusZone = HitZone.None;
    bool keyboardFocusActive;
    string lastToolTipText = string.Empty;

    ContextMenuStrip activeSwitcherMenu;
    ContextMenuStrip activeAddMenu;
    ContextMenuStrip activeFilterMenu;

    internal event EventHandler UsageUpdated;
    internal event EventHandler TasksUpdated;

    public ChatPanel()
        : this(
            MiniQuota.ReadAsync,
            MiniQuota.GetAccountStateAsync,
            MiniQuota.LinkAccount,
            MiniQuota.OpenInstallPage,
            MiniQuota.ListAccountsAsync,
            GetDefaultSettingsFilePath(),
            TaskUsage.ReadAsync)
    {
    }

    internal ChatPanel(Func<string, CancellationToken, Task<string>> readQuotaAsync)
        : this(readQuotaAsync, null, null, null, null, null, null)
    {
    }

    internal ChatPanel(
        Func<string, CancellationToken, Task<string>> readQuotaAsync,
        Func<string, CancellationToken, Task<string>> getAccountStateAsync,
        Action<string> linkAccount,
        Action<string> openInstallPage)
        : this(readQuotaAsync, getAccountStateAsync, linkAccount, openInstallPage, null, null, null)
    {
    }

    internal ChatPanel(
        Func<string, CancellationToken, Task<string>> readQuotaAsync,
        Func<string, CancellationToken, Task<string>> getAccountStateAsync,
        Action<string> linkAccount,
        Action<string> openInstallPage,
        Func<CancellationToken, Task<MiniAccount[]>> listAccountsAsync,
        string settingsPath)
        : this(readQuotaAsync, getAccountStateAsync, linkAccount, openInstallPage, listAccountsAsync, settingsPath, TaskUsage.ReadAsync)
    {
    }

    internal ChatPanel(
        Func<string, CancellationToken, Task<string>> readQuotaAsync,
        Func<string, CancellationToken, Task<string>> getAccountStateAsync,
        Action<string> linkAccount,
        Action<string> openInstallPage,
        Func<CancellationToken, Task<MiniAccount[]>> listAccountsAsync,
        string settingsPath,
        Func<CancellationToken, Task<TaskUsageRow[]>> readTaskUsageAsync)
    {
        if (readQuotaAsync == null)
        {
            throw new ArgumentNullException("readQuotaAsync");
        }

        readQuotaAsyncFn = readQuotaAsync;
        getAccountStateAsyncFn = getAccountStateAsync;
        linkAccountFn = linkAccount;
        openInstallPageFn = openInstallPage;
        listAccountsAsyncFn = listAccountsAsync;
        readTaskUsageAsyncFn = readTaskUsageAsync;
        settingsFilePath = string.IsNullOrWhiteSpace(settingsPath) ? null : settingsPath.Trim();

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        accountFont = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        labelFont = new Font("Segoe UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        percentFont = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        captionFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        compactLabelFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        titleFont = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        detailFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        buttonFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        menuFont = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);

        tip = new ToolTip();
        menuRenderer = new DarkMenuRenderer();
        taskView = new TaskUsageView();
        taskView.ResolveAccountNameFn = ResolveTaskAccountDisplayName;
        taskView.RequestInvalidateFn = Invalidate;
        taskView.RequestRefreshFn = RefreshUsage;
        taskView.OpenFilterMenuFn = ShowTaskFilterMenu;
        taskView.UpdateToolTipFn = UpdateToolTip;

        refreshTimer = new System.Windows.Forms.Timer();
        refreshTimer.Interval = PeriodicRefreshIntervalMs;
        refreshTimer.Tick += OnPeriodicTick;

        loginWatchTimer = new System.Windows.Forms.Timer();
        loginWatchTimer.Interval = LoginWatchIntervalMs;
        loginWatchTimer.Tick += OnLoginWatchTick;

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
        BackColor = ColorPureBlack;
        ForeColor = ColorTextPrimary;
        Text = "Usage";
        AccessibleName = "Usage monitor";

        LoadPersistedChoices();
    }

    internal string SelectedProvider
    {
        get
        {
            MonitorEntry entry = GetSelectedEntry();
            if (entry != null && !string.IsNullOrEmpty(entry.Provider))
            {
                return entry.Provider;
            }
            return Providers[0];
        }
    }

    internal string SelectedEntryId
    {
        get { return selectedId; }
    }

    internal string[] VisibleEntryIds
    {
        get { return visibleIds.ToArray(); }
    }

    internal UsageSnapshot CurrentSnapshot
    {
        get
        {
            MonitorEntry entry = GetSelectedEntry();
            if (entry == null)
            {
                return CreateNoAccountsSnapshot();
            }

            UsageSnapshot cached;
            if (snapshotCache.TryGetValue(entry.Id, out cached))
            {
                return cached;
            }

            string label = !string.IsNullOrEmpty(entry.Provider) ? entry.Provider : entry.DisplayName;
            return CreateLoadingSnapshot(label);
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

    internal bool SwitcherMenuOpen
    {
        get { return activeSwitcherMenu != null && activeSwitcherMenu.Visible; }
    }

    internal bool AddMenuOpen
    {
        get { return activeAddMenu != null && activeAddMenu.Visible; }
    }

    internal bool FilterMenuOpen
    {
        get { return activeFilterMenu != null && activeFilterMenu.Visible; }
    }

    internal bool IsTasksMode
    {
        get { return panelMode == PanelMode.Tasks; }
    }

    internal bool IsTasksRefreshing
    {
        get { return isTasksRefreshing; }
    }

    internal TaskUsageView TasksView
    {
        get { return taskView; }
    }

    internal void ShowTasksView()
    {
        SwitchToTasks();
    }

    internal void ShowUsageView()
    {
        SwitchToUsage();
    }

    internal void SelectProvider(string provider)
    {
        string normalized = NormalizeProvider(provider);
        string localId = GetLocalProviderId(normalized);
        if (ContainsId(visibleIds, localId))
        {
            SelectEntry(localId);
            return;
        }

        List<MonitorEntry> entries = ResolveVisibleEntries();
        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Provider, normalized, StringComparison.OrdinalIgnoreCase))
            {
                SelectEntry(entries[i].Id);
                return;
            }
        }

        AddVisibleEntry(localId, true);
    }

    internal void SelectEntry(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return;
        }

        string matched = FindMatchingId(visibleIds, entryId);
        if (matched == null)
        {
            return;
        }

        if (string.Equals(matched, selectedId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        selectedId = matched;
        if (focusZone == HitZone.ActionButton)
        {
            focusZone = HitZone.None;
        }
        SavePersistedChoices();
        Invalidate();

        MonitorEntry entry = GetSelectedEntry();
        if (entry != null && ShouldUseVisibleCacheOnSelect(entry))
        {
            CancelActiveRefresh();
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
            return;
        }

        RefreshUsage();
    }

    internal bool AddVisibleEntry(string entryId, bool select)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return false;
        }

        string canonical = CanonicalizeKnownId(entryId);
        bool added = false;
        if (!ContainsId(visibleIds, canonical))
        {
            visibleIds.Add(canonical);
            added = true;
        }

        if (select || string.IsNullOrEmpty(selectedId))
        {
            selectedId = FindMatchingId(visibleIds, canonical) ?? canonical;
        }

        MiniAccount acct;
        if (!IsLocalProviderId(canonical) && t3AccountsById.TryGetValue(canonical, out acct))
        {
            snapshotCache[canonical] = ParseT3AccountSnapshot(acct, DateTime.Now);
        }

        SavePersistedChoices();
        Invalidate();

        if (string.Equals(selectedId, canonical, StringComparison.OrdinalIgnoreCase))
        {
            MonitorEntry current = GetSelectedEntry();
            if (current != null && ShouldUseVisibleCacheOnSelect(current))
            {
                EventHandler handler = UsageUpdated;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
            else
            {
                RefreshUsage();
            }
        }

        return added;
    }

    internal bool RemoveVisibleEntry(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return false;
        }

        int idx = IndexOfId(visibleIds, entryId);
        if (idx < 0)
        {
            return false;
        }

        string removedId = visibleIds[idx];
        visibleIds.RemoveAt(idx);
        snapshotCache.Remove(removedId);

        if (string.Equals(loginWatchEntryId, removedId, StringComparison.OrdinalIgnoreCase))
        {
            StopLoginWatch();
        }

        bool selectionChanged = string.Equals(selectedId, removedId, StringComparison.OrdinalIgnoreCase);
        if (selectionChanged)
        {
            if (visibleIds.Count == 0)
            {
                selectedId = null;
            }
            else
            {
                int nextIdx = idx < visibleIds.Count ? idx : visibleIds.Count - 1;
                selectedId = visibleIds[nextIdx];
            }
            CancelActiveRefresh();
        }

        SavePersistedChoices();
        if (keyboardFocusActive && focusZone == HitZone.ActionButton && GetActionButtonRect(CurrentSnapshot).IsEmpty)
        {
            focusZone = HitZone.None;
        }
        Invalidate();

        if (selectionChanged)
        {
            MonitorEntry nextEntry = GetSelectedEntry();
            if (nextEntry != null && !ShouldUseVisibleCacheOnSelect(nextEntry))
            {
                RefreshUsage();
            }
            else
            {
                EventHandler handler = UsageUpdated;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }

        return true;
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

        if (panelMode == PanelMode.Tasks)
        {
            usageStaleWhileInTasks = true;
            StartTasksRefresh(true);
            return;
        }

        tasksDirty = true;
        StartUsageRefresh(true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyWindowRounding();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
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
            CloseMenus();
            StopLoginWatch();
            CancelActiveRefresh();
            CancelTasksRefresh();
            InvalidateVisibleT3Cache();
            taskView.ClearTransientPointerState();
            pressedZone = HitZone.None;
            hoverZone = HitZone.None;
            UpdateToolTip(string.Empty);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            if (SwitcherMenuOpen || AddMenuOpen || FilterMenuOpen)
            {
                CloseMenus();
                return true;
            }
            if (panelMode == PanelMode.Tasks && taskView.SubView == TaskSubView.Detail)
            {
                taskView.BackToList();
                return true;
            }
            Hide();
            return true;
        }
        if (keyData == Keys.F5 || keyData == (Keys.Control | Keys.R))
        {
            RefreshUsage();
            return true;
        }
        if (panelMode == PanelMode.Tasks)
        {
            if (keyData == Keys.Tab)
            {
                CycleTasksKeyboardFocus(1);
                return true;
            }
            if (keyData == (Keys.Shift | Keys.Tab))
            {
                CycleTasksKeyboardFocus(-1);
                return true;
            }
            if ((keyData == Keys.Enter || keyData == Keys.Space) && keyboardFocusActive && focusZone != HitZone.None)
            {
                ActivateZone(focusZone);
                return true;
            }
            bool unusedHeaderFocus;
            if (taskView.HandleKey(keyData, tasksBodyRect, out unusedHeaderFocus))
            {
                keyboardFocusActive = true;
                focusZone = HitZone.None;
                Invalidate();
                return true;
            }
            if (keyData == Keys.Back && taskView.SubView == TaskSubView.List)
            {
                SwitchToUsage();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
        if (keyData == Keys.Left)
        {
            MoveEntrySelection(-1);
            return true;
        }
        if (keyData == Keys.Right)
        {
            MoveEntrySelection(1);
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

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (panelMode == PanelMode.Tasks)
        {
            taskView.HandleMouseWheel(e.Delta);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        HitZone next = HitTest(e.Location);
        if (panelMode == PanelMode.Tasks && next == HitZone.None)
        {
            if (hoverZone != HitZone.None)
            {
                hoverZone = HitZone.None;
                Invalidate();
            }
            Cursor bodyCursor;
            taskView.HandleMouseMove(e.Location, tasksBodyRect, FilterMenuOpen, out bodyCursor);
            Cursor = bodyCursor;
            return;
        }

        if (panelMode == PanelMode.Tasks)
        {
            taskView.ClearTransientPointerState();
        }
        if (next != hoverZone)
        {
            hoverZone = next;
            Cursor = next == HitZone.None ? Cursors.Default : Cursors.Hand;
            UpdateToolTipForZone(next);
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (panelMode == PanelMode.Tasks)
        {
            taskView.ClearTransientPointerState();
        }
        if (hoverZone != HitZone.None || pressedZone != HitZone.None)
        {
            hoverZone = HitZone.None;
            pressedZone = HitZone.None;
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
        if (panelMode == PanelMode.Tasks && zone == HitZone.None)
        {
            taskView.ClearBodyFocus();
            taskView.HandleMouseDown(e.Location, tasksBodyRect);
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

        if (panelMode == PanelMode.Tasks && pressedZone == HitZone.None)
        {
            taskView.HandleMouseUp(e.Location, tasksBodyRect);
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
        if (panelMode == PanelMode.Tasks)
        {
            taskView.ClearTransientPointerState();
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

        using (SolidBrush outerBrush = new SolidBrush(ColorPureBlack))
        {
            g.FillRectangle(outerBrush, ClientRectangle);
        }

        if (panelMode == PanelMode.Tasks)
        {
            DrawTasksHeader(g);
            taskView.Paint(g, tasksBodyRect, keyboardFocusActive);
            return;
        }

        UsageSnapshot snapshot = CurrentSnapshot;
        DrawHeader(g);
        DrawBody(g, snapshot);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CloseMenus();
            CancelActiveRefresh();
            CancelTasksRefresh();
            InvalidateVisibleT3Cache();
            taskView.Dispose();

            refreshTimer.Tick -= OnPeriodicTick;
            refreshTimer.Stop();
            refreshTimer.Dispose();

            loginWatchTimer.Tick -= OnLoginWatchTick;
            loginWatchTimer.Stop();
            loginWatchTimer.Dispose();

            if (Region != null)
            {
                Region.Dispose();
                Region = null;
            }

            tip.Dispose();
            accountFont.Dispose();
            labelFont.Dispose();
            percentFont.Dispose();
            captionFont.Dispose();
            compactLabelFont.Dispose();
            titleFont.Dispose();
            detailFont.Dispose();
            buttonFont.Dispose();
            menuFont.Dispose();
        }
        base.Dispose(disposing);
    }

    void OnPeriodicTick(object sender, EventArgs e)
    {
        if (!Visible || IsDisposed || Disposing)
        {
            refreshTimer.Stop();
            return;
        }

        if (panelMode == PanelMode.Tasks)
        {
            if (isTasksRefreshing &&
                (DateTime.UtcNow - tasksInFlightStartedUtc).TotalSeconds < StaleTickGuardSeconds)
            {
                return;
            }
            RefreshUsage();
            return;
        }

        if (isRefreshing &&
            string.Equals(inFlightEntryId, selectedId, StringComparison.OrdinalIgnoreCase) &&
            (DateTime.UtcNow - inFlightStartedUtc).TotalSeconds < StaleTickGuardSeconds)
        {
            return;
        }

        RefreshUsage();
    }

    void OnLoginWatchTick(object sender, EventArgs e)
    {
        if (!Visible || IsDisposed || Disposing || string.IsNullOrEmpty(loginWatchEntryId))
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

        if (!string.Equals(selectedId, loginWatchEntryId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (isRefreshing && string.Equals(inFlightEntryId, loginWatchEntryId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RefreshUsage();
    }

    void StartLoginWatch(string entryId, string provider)
    {
        loginWatchEntryId = entryId;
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
        loginWatchEntryId = null;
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
        inFlightEntryId = null;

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

    void CancelTasksRefresh()
    {
        Interlocked.Increment(ref tasksRefreshGeneration);
        if (isTasksRefreshing)
        {
            tasksDirty = true;
        }
        isTasksRefreshing = false;

        CancellationTokenSource cts = tasksCts;
        tasksCts = null;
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

    void SwitchToTasks()
    {
        if (panelMode == PanelMode.Tasks)
        {
            return;
        }
        CloseMenus();
        panelMode = PanelMode.Tasks;
        hoverZone = HitZone.None;
        pressedZone = HitZone.None;
        focusZone = HitZone.None;
        taskView.ClearBodyFocus();
        taskView.ClearTransientPointerState();
        UpdateToolTip(string.Empty);

        if (Visible && listAccountsAsyncFn != null && !t3AccountsLoadedWhileVisible && !t3AccountsLoading)
        {
            Task unused = EnsureT3AccountsLoadedAsync(false);
        }

        if (!tasksLoadedOnce || tasksDirty)
        {
            StartTasksRefresh(false);
        }
        else
        {
            Invalidate();
        }
    }

    void SwitchToUsage()
    {
        if (panelMode == PanelMode.Usage)
        {
            return;
        }
        CloseMenus();
        panelMode = PanelMode.Usage;
        hoverZone = HitZone.None;
        pressedZone = HitZone.None;
        focusZone = HitZone.None;
        taskView.ClearBodyFocus();
        taskView.ClearTransientPointerState();
        UpdateToolTip(string.Empty);

        MonitorEntry current = GetSelectedEntry();
        bool needUsageRefresh = usageStaleWhileInTasks || (current != null && !snapshotCache.ContainsKey(current.Id));
        if (needUsageRefresh)
        {
            usageStaleWhileInTasks = false;
            RefreshUsage();
        }
        else
        {
            Invalidate();
        }
    }

    async void StartTasksRefresh(bool force)
    {
        CancelTasksRefresh();

        if (readTaskUsageAsyncFn == null)
        {
            tasksLoadedOnce = true;
            tasksDirty = false;
            taskView.SetError("Task usage reader is unavailable.");
            Invalidate();
            return;
        }

        CancellationTokenSource cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        tasksCts = cts;

        long gen = Interlocked.Increment(ref tasksRefreshGeneration);
        isTasksRefreshing = true;
        tasksInFlightStartedUtc = DateTime.UtcNow;
        if (!tasksLoadedOnce || taskView.LoadState == TaskLoadState.Idle)
        {
            taskView.SetLoading();
        }
        Invalidate();

        try
        {
            Task<TaskUsageRow[]> task = readTaskUsageAsyncFn(token);
            TaskUsageRow[] rows = task == null ? new TaskUsageRow[0] : await task;

            if (IsDisposed || Disposing || gen != Interlocked.Read(ref tasksRefreshGeneration) || token.IsCancellationRequested)
            {
                return;
            }

            tasksLoadedOnce = true;
            tasksDirty = false;
            taskView.SetRows(rows ?? new TaskUsageRow[0]);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref tasksRefreshGeneration) || token.IsCancellationRequested)
            {
                return;
            }
            taskView.SetError(ex.Message);
        }
        finally
        {
            if (object.ReferenceEquals(tasksCts, cts))
            {
                tasksCts = null;
            }
            cts.Dispose();

            if (!IsDisposed && !Disposing && gen == Interlocked.Read(ref tasksRefreshGeneration))
            {
                isTasksRefreshing = false;
                Invalidate();
                EventHandler handler = TasksUpdated;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }
    }

    string ResolveTaskAccountDisplayName(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }
        MiniAccount acct;
        if (t3AccountsById.TryGetValue(instanceId.Trim(), out acct) && !string.IsNullOrWhiteSpace(acct.Name))
        {
            return acct.Name.Trim();
        }
        return null;
    }

    void InvalidateVisibleT3Cache()
    {
        Interlocked.Increment(ref t3FetchGeneration);
        t3AccountsLoadedWhileVisible = false;
        t3AccountsLoading = false;
        t3AccountsById.Clear();
        t3AccountsOrdered.Clear();

        CancellationTokenSource cts = t3FetchCts;
        t3FetchCts = null;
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

    async void StartUsageRefresh(bool forceT3Reload)
    {
        CancelActiveRefresh();

        MonitorEntry entry = GetSelectedEntry();
        if (entry == null)
        {
            if (Visible && listAccountsAsyncFn != null && !t3AccountsLoadedWhileVisible && !t3AccountsLoading)
            {
                Task unused = EnsureT3AccountsLoadedAsync(false);
            }
            Invalidate();
            EventHandler emptyHandler = UsageUpdated;
            if (emptyHandler != null)
            {
                emptyHandler(this, EventArgs.Empty);
            }
            return;
        }

        CancellationTokenSource cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        activeCts = cts;

        long gen = Interlocked.Increment(ref refreshGeneration);
        string entryId = entry.Id;
        isRefreshing = true;
        inFlightEntryId = entryId;
        inFlightStartedUtc = DateTime.UtcNow;
        Invalidate();

        if (Visible && entry.Kind == EntryKind.LocalProvider && listAccountsAsyncFn != null && !t3AccountsLoadedWhileVisible && !t3AccountsLoading)
        {
            Task unused = EnsureT3AccountsLoadedAsync(false);
        }

        try
        {
            UsageSnapshot next;
            if (entry.Kind == EntryKind.LocalProvider)
            {
                next = await FetchLocalProviderSnapshotAsync(entry.Provider, token);
            }
            else
            {
                next = await FetchT3AccountSnapshotAsync(entryId, forceT3Reload, token);
            }

            if (IsDisposed || Disposing || gen != Interlocked.Read(ref refreshGeneration) || token.IsCancellationRequested)
            {
                return;
            }

            snapshotCache[entryId] = next;
            if (string.Equals(loginWatchEntryId, entryId, StringComparison.OrdinalIgnoreCase) && IsLoginTerminalState(next.State))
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

            string label = !string.IsNullOrEmpty(entry.Provider) ? entry.Provider : entry.DisplayName;
            snapshotCache[entryId] = CreateTransientErrorSnapshot(label, ex.Message, DateTime.Now);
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
                inFlightEntryId = null;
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

    async Task<UsageSnapshot> FetchLocalProviderSnapshotAsync(string provider, CancellationToken token)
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

    async Task<UsageSnapshot> FetchT3AccountSnapshotAsync(string entryId, bool forceReload, CancellationToken token)
    {
        if (listAccountsAsyncFn == null)
        {
            return CreateDisconnectedT3Snapshot(DateTime.Now);
        }

        bool loaded = await EnsureT3AccountsLoadedAsync(forceReload);
        if (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }

        if (!loaded)
        {
            return CreateTransientErrorSnapshot("T3", "Could not load connected T3 accounts. Try again.", DateTime.Now);
        }

        MiniAccount acct;
        if (t3AccountsById.TryGetValue(entryId, out acct))
        {
            return ParseT3AccountSnapshot(acct, DateTime.Now);
        }

        return CreateDisconnectedT3Snapshot(DateTime.Now);
    }

    async Task<bool> EnsureT3AccountsLoadedAsync(bool forceReload)
    {
        if (listAccountsAsyncFn == null)
        {
            return false;
        }

        if (!forceReload && t3AccountsLoadedWhileVisible)
        {
            return true;
        }

        if (forceReload && t3FetchCts != null)
        {
            Interlocked.Increment(ref t3FetchGeneration);
            try
            {
                t3FetchCts.Cancel();
            }
            catch
            {
            }
            t3FetchCts = null;
            t3AccountsLoading = false;
        }

        if (t3AccountsLoading)
        {
            long waitGen = Interlocked.Read(ref t3FetchGeneration);
            while (t3AccountsLoading && !IsDisposed && !Disposing && waitGen == Interlocked.Read(ref t3FetchGeneration))
            {
                await Task.Delay(25);
            }
            return t3AccountsLoadedWhileVisible;
        }

        CancellationTokenSource cts = new CancellationTokenSource();
        t3FetchCts = cts;
        long gen = Interlocked.Increment(ref t3FetchGeneration);
        t3AccountsLoading = true;

        try
        {
            Task<MiniAccount[]> task = listAccountsAsyncFn(cts.Token);
            MiniAccount[] accounts = task == null ? null : await task;
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref t3FetchGeneration) || cts.Token.IsCancellationRequested)
            {
                return false;
            }

            t3AccountsById.Clear();
            t3AccountsOrdered.Clear();
            if (accounts != null)
            {
                DateTime nowLocal = DateTime.Now;
                for (int i = 0; i < accounts.Length; i++)
                {
                    MiniAccount acct = accounts[i];
                    if (acct == null || string.IsNullOrWhiteSpace(acct.Id))
                    {
                        continue;
                    }
                    string id = acct.Id.Trim();
                    if (IsLocalProviderId(id) || t3AccountsById.ContainsKey(id))
                    {
                        continue;
                    }
                    t3AccountsById[id] = acct;
                    t3AccountsOrdered.Add(acct);
                    if (ContainsId(visibleIds, id))
                    {
                        snapshotCache[id] = ParseT3AccountSnapshot(acct, nowLocal);
                    }
                }
            }

            t3AccountsLoadedWhileVisible = true;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (object.ReferenceEquals(t3FetchCts, cts))
            {
                t3FetchCts = null;
            }
            cts.Dispose();

            if (!IsDisposed && !Disposing && gen == Interlocked.Read(ref t3FetchGeneration))
            {
                t3AccountsLoading = false;
                if (AddMenuOpen)
                {
                    PopulateAddMenu(activeAddMenu);
                }
                Invalidate();
            }
        }
    }

    static UsageSnapshot ParseT3AccountSnapshot(MiniAccount acct, DateTime nowLocal)
    {
        string providerLabel = !string.IsNullOrWhiteSpace(acct.Provider)
            ? acct.Provider.Trim()
            : (!string.IsNullOrWhiteSpace(acct.Name) ? acct.Name.Trim() : "Account");
        return ParseUsageSnapshot(providerLabel, acct.Usage, nowLocal);
    }

    bool ShouldUseVisibleCacheOnSelect(MonitorEntry entry)
    {
        if (entry == null)
        {
            return false;
        }
        if (entry.Kind == EntryKind.T3Account)
        {
            return t3AccountsLoadedWhileVisible && snapshotCache.ContainsKey(entry.Id);
        }
        return Visible && snapshotCache.ContainsKey(entry.Id);
    }

    void DrawHeader(Graphics g)
    {
        Rectangle switcherRect = GetSwitcherRect();
        bool swHover = hoverZone == HitZone.AccountSwitcher || SwitcherMenuOpen;
        bool swPressed = pressedZone == HitZone.AccountSwitcher;
        bool swFocused = keyboardFocusActive && focusZone == HitZone.AccountSwitcher;

        if (swPressed || swHover || swFocused)
        {
            Color bg = swPressed ? ColorSurfacePressed : ColorSurfaceHover;
            using (GraphicsPath path = MakeRoundedRect(switcherRect, 7f))
            {
                if (swPressed || swHover)
                {
                    using (SolidBrush fill = new SolidBrush(bg))
                    {
                        g.FillPath(fill, path);
                    }
                }
                if (swFocused)
                {
                    using (Pen focusPen = new Pen(ColorFocusRing, 1f))
                    {
                        g.DrawPath(focusPen, path);
                    }
                }
            }
        }

        string accountLabel = GetCurrentHeaderLabel();
        bool hasEntry = GetSelectedEntry() != null;
        Color labelColor = hasEntry ? ColorTextPrimary : ColorTextMuted;
        int textX = switcherRect.X + 6;
        int chevronReserve = 18;
        int textWidth = Math.Max(20, switcherRect.Width - 6 - chevronReserve);
        Rectangle textRect = new Rectangle(textX, switcherRect.Y, textWidth, switcherRect.Height);

        TextRenderer.DrawText(
            g,
            accountLabel,
            accountFont,
            textRect,
            labelColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        float chevX = switcherRect.Right - 14f;
        float chevY = switcherRect.Y + switcherRect.Height * 0.5f - 1.5f;
        Color chevColor = (swHover || swPressed || swFocused) ? ColorTextPrimary : ColorTextMuted;
        using (Pen chevPen = new Pen(chevColor, 1.45f))
        {
            chevPen.StartCap = LineCap.Round;
            chevPen.EndCap = LineCap.Round;
            chevPen.LineJoin = LineJoin.Round;
            g.DrawLines(chevPen, new PointF[]
            {
                new PointF(chevX, chevY),
                new PointF(chevX + 3.5f, chevY + 3.5f),
                new PointF(chevX + 7f, chevY)
            });
        }

        DrawTasksTogglePill(g, false);
        DrawIconButton(g, addButtonRect, HitZone.AddButton);
        DrawIconButton(g, refreshButtonRect, HitZone.RefreshButton);
        DrawIconButton(g, closeButtonRect, HitZone.CloseButton);
    }

    void DrawTasksHeader(Graphics g)
    {
        if (taskView.SubView == TaskSubView.Detail)
        {
            Rectangle backRect = GetTasksBackRect();
            bool bkHover = hoverZone == HitZone.TasksBack;
            bool bkPressed = pressedZone == HitZone.TasksBack;
            bool bkFocused = keyboardFocusActive && focusZone == HitZone.TasksBack;

            if (bkPressed || bkHover || bkFocused)
            {
                Color bg = bkPressed ? ColorSurfacePressed : ColorSurfaceHover;
                using (GraphicsPath path = MakeRoundedRect(backRect, 7f))
                {
                    if (bkPressed || bkHover)
                    {
                        using (SolidBrush fill = new SolidBrush(bg))
                        {
                            g.FillPath(fill, path);
                        }
                    }
                    if (bkFocused)
                    {
                        using (Pen focusPen = new Pen(ColorFocusRing, 1f))
                        {
                            g.DrawPath(focusPen, path);
                        }
                    }
                }
            }

            float chevX = backRect.X + 9f;
            float chevY = backRect.Y + backRect.Height * 0.5f;
            Color chevColor = (bkHover || bkPressed || bkFocused) ? ColorTextPrimary : ColorTextSecondary;
            using (Pen chevPen = new Pen(chevColor, 1.5f))
            {
                chevPen.StartCap = LineCap.Round;
                chevPen.EndCap = LineCap.Round;
                chevPen.LineJoin = LineJoin.Round;
                g.DrawLines(chevPen, new PointF[]
                {
                    new PointF(chevX + 3.5f, chevY - 3.5f),
                    new PointF(chevX, chevY),
                    new PointF(chevX + 3.5f, chevY + 3.5f)
                });
            }

            Rectangle labelRect = new Rectangle(backRect.X + 18, backRect.Y, Math.Max(24, backRect.Width - 22), backRect.Height);
            TextRenderer.DrawText(
                g,
                "Tasks",
                accountFont,
                labelRect,
                ColorTextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
        else
        {
            int titleMaxW = tasksButtonRect.Left - OuterPadding - 6;
            Rectangle titleRect = new Rectangle(OuterPadding, 16, 46, 26);
            TextRenderer.DrawText(
                g,
                "Tasks",
                accountFont,
                titleRect,
                ColorTextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            string summaryText = GetTasksHeaderSummary();
            if (!string.IsNullOrEmpty(summaryText) && titleMaxW > 58)
            {
                Rectangle summaryRect = new Rectangle(OuterPadding + 50, 17, titleMaxW - 50, 25);
                TextRenderer.DrawText(
                    g,
                    summaryText,
                    captionFont,
                    summaryRect,
                    ColorTextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }

        DrawTasksTogglePill(g, true);
        DrawIconButton(g, addButtonRect, HitZone.AddButton);
        DrawIconButton(g, refreshButtonRect, HitZone.RefreshButton);
        DrawIconButton(g, closeButtonRect, HitZone.CloseButton);
    }

    string GetTasksHeaderSummary()
    {
        if (taskView.LoadState == TaskLoadState.Loading && taskView.TotalRowCount == 0)
        {
            return "Loading";
        }
        if (taskView.LoadState == TaskLoadState.Error && taskView.TotalRowCount == 0)
        {
            return "Error";
        }
        if (taskView.LoadState == TaskLoadState.Ready)
        {
            int count = taskView.VisibleRowTotal;
            string scopeWord = taskView.RunScope == TaskRunScope.Delegated ? "delegated" : "direct";
            return count.ToString(CultureInfo.InvariantCulture) + " " + scopeWord;
        }
        return string.Empty;
    }

    void DrawTasksTogglePill(Graphics g, bool inTasksMode)
    {
        bool hovered = hoverZone == HitZone.TasksToggle;
        bool pressed = pressedZone == HitZone.TasksToggle;
        bool focused = keyboardFocusActive && focusZone == HitZone.TasksToggle;

        Color bg = pressed ? ColorCtaSecondaryPressed : (hovered ? ColorCtaSecondaryHover : ColorCtaSecondaryBg);
        using (GraphicsPath path = MakeRoundedRect(tasksButtonRect, 7f))
        {
            using (SolidBrush fill = new SolidBrush(bg))
            {
                g.FillPath(fill, path);
            }
            using (Pen border = new Pen(focused ? ColorFocusRing : ColorMenuBorder, focused ? 1.3f : 1f))
            {
                g.DrawPath(border, path);
            }
        }

        Color fg = (hovered || pressed || focused) ? ColorTextPrimary : ColorTextSecondary;
        int iconX = tasksButtonRect.X + 7;
        int cy = tasksButtonRect.Y + tasksButtonRect.Height / 2;

        if (!inTasksMode)
        {
            // Small 3-bar task list glyph
            using (Pen pen = new Pen(fg, 1.3f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, iconX, cy - 3, iconX + 6, cy - 3);
                g.DrawLine(pen, iconX, cy, iconX + 6, cy);
                g.DrawLine(pen, iconX, cy + 3, iconX + 4, cy + 3);
            }
        }
        else
        {
            // Small 2-bar usage meter glyph
            using (Pen pen = new Pen(fg, 1.4f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, iconX, cy - 2, iconX + 6, cy - 2);
                g.DrawLine(pen, iconX, cy + 2, iconX + 4, cy + 2);
            }
        }

        Rectangle labelRect = new Rectangle(tasksButtonRect.X + 16, tasksButtonRect.Y, tasksButtonRect.Width - 20, tasksButtonRect.Height);
        TextRenderer.DrawText(
            g,
            inTasksMode ? "Usage" : "Tasks",
            captionFont,
            labelRect,
            ColorTextPrimary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    Rectangle GetTasksBackRect()
    {
        return new Rectangle(OuterPadding - 6, 16, 68, 26);
    }

    Rectangle GetSwitcherRect()
    {
        string label = GetCurrentHeaderLabel();
        int maxWidth = tasksButtonRect.Left - OuterPadding - 4;
        Size measured = TextRenderer.MeasureText(
            label,
            accountFont,
            new Size(maxWidth, 26),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        int width = Math.Min(maxWidth, Math.Max(56, measured.Width + 24));
        return new Rectangle(OuterPadding - 6, 16, width, 26);
    }

    string GetCurrentHeaderLabel()
    {
        MonitorEntry entry = GetSelectedEntry();
        if (entry == null)
        {
            return "No account";
        }
        return entry.DisplayName;
    }

    void DrawIconButton(Graphics g, Rectangle rect, HitZone zone)
    {
        bool activeMenu = (zone == HitZone.AddButton && AddMenuOpen);
        bool hovered = hoverZone == zone || activeMenu;
        bool pressed = pressedZone == zone;
        bool focused = keyboardFocusActive && focusZone == zone;

        if (pressed || hovered || focused)
        {
            Color bg = pressed ? ColorSurfacePressed : ColorSurfaceHover;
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

        bool activeRefresh = zone == HitZone.RefreshButton && (panelMode == PanelMode.Tasks ? isTasksRefreshing : isRefreshing);
        Color iconColor = (hovered || pressed || focused || activeRefresh) ? ColorTextPrimary : ColorTextMuted;
        float cx = rect.X + rect.Width * 0.5f;
        float cy = rect.Y + rect.Height * 0.5f;

        if (zone == HitZone.AddButton)
        {
            using (Pen pen = new Pen(iconColor, 1.45f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                float r = 4.2f;
                g.DrawLine(pen, cx - r, cy, cx + r, cy);
                g.DrawLine(pen, cx, cy - r, cx, cy + r);
            }
        }
        else if (zone == HitZone.RefreshButton)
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
            using (Pen pen = new Pen(iconColor, 1.45f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                float r = 3.7f;
                g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
                g.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
            }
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
            DrawStandardBarRow(g, bodyRect.X, bodyRect.Y + 42, bodyRect.Width, items[0]);
            return;
        }

        DrawStandardBarRow(g, bodyRect.X, bodyRect.Y + 8, bodyRect.Width, items[0]);
        DrawStandardBarRow(g, bodyRect.X, bodyRect.Y + 84, bodyRect.Width, items[1]);
    }

    void DrawStandardBarRow(Graphics g, int x, int y, int width, UsageBarItem item)
    {
        string title = FormatItemTitle(item);
        string pctText = item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "%";

        Rectangle labelRect = new Rectangle(x, y, width - 56, 18);
        Rectangle pctRect = new Rectangle(x + width - 54, y, 54, 18);

        TextRenderer.DrawText(
            g,
            title,
            labelFont,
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

        RectangleF trackRect = new RectangleF(x, y + 25f, width, 4f);
        DrawProgressBar(g, trackRect, item.RemainingPercent);

        string resetCaption = FormatResetCaption(item.ResetText);
        Rectangle resetRect = new Rectangle(x, y + 35, width, 16);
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
            int rowY = bodyRect.Y + 4 + i * rowH;

            string title = FormatItemTitle(item);
            string right = string.IsNullOrEmpty(item.ResetText)
                ? (item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "%")
                : (item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "% · " + FormatResetShort(item.ResetText));

            Rectangle leftRect = new Rectangle(x, rowY, innerW - 96, 15);
            Rectangle rightRect = new Rectangle(x + innerW - 94, rowY, 94, 15);

            TextRenderer.DrawText(
                g,
                title,
                compactLabelFont,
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

            RectangleF trackRect = new RectangleF(x, rowY + 19f, innerW, 3.5f);
            DrawProgressBar(g, trackRect, item.RemainingPercent);
        }
    }

    void DrawUnlimitedState(Graphics g, UsageSnapshot snapshot)
    {
        Rectangle titleRect = new Rectangle(bodyRect.X, bodyRect.Y + 26, bodyRect.Width, 22);
        TextRenderer.DrawText(
            g,
            "Unlimited",
            titleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        RectangleF barRect = new RectangleF(bodyRect.X, bodyRect.Y + 56, bodyRect.Width, 4f);
        DrawProgressBar(g, barRect, 100);

        Rectangle detailRect = new Rectangle(bodyRect.X, bodyRect.Y + 70, bodyRect.Width, 42);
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
        using (SolidBrush skeleton = new SolidBrush(Color.FromArgb(20, 20, 24)))
        {
            using (GraphicsPath p1 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 16, w * 0.36f, 8f), 4f))
                g.FillPath(skeleton, p1);
            using (GraphicsPath p2 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 36, w, 4f), 2f))
                g.FillPath(skeleton, p2);
            using (GraphicsPath p3 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 88, w * 0.28f, 8f), 4f))
                g.FillPath(skeleton, p3);
            using (GraphicsPath p4 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 108, w, 4f), 2f))
                g.FillPath(skeleton, p4);
        }

        string label = string.IsNullOrEmpty(snapshot.Provider)
            ? "Checking usage..."
            : ("Checking " + snapshot.Provider + " usage...");
        Rectangle labelRect = new Rectangle(x, bodyRect.Y + 128, w, 18);
        TextRenderer.DrawText(
            g,
            label,
            captionFont,
            labelRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    void DrawStatusState(Graphics g, UsageSnapshot snapshot)
    {
        bool hasAction = !string.IsNullOrEmpty(snapshot.ActionLabel);
        int titleY = hasAction ? bodyRect.Y + 16 : bodyRect.Y + 32;
        int detailY = titleY + 24;

        string title = string.IsNullOrEmpty(snapshot.StatusTitle)
            ? (snapshot.Provider + " usage unavailable")
            : snapshot.StatusTitle;

        Rectangle titleRect = new Rectangle(bodyRect.X, titleY, bodyRect.Width, 22);
        TextRenderer.DrawText(
            g,
            title,
            titleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        string detail = string.IsNullOrEmpty(snapshot.StatusDetail)
            ? GetDefaultUnavailableDetail(snapshot.Provider)
            : snapshot.StatusDetail;

        Rectangle detailRect = new Rectangle(bodyRect.X, detailY, bodyRect.Width, hasAction ? 42 : 56);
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
            bool primary = snapshot.State == UsageViewState.SignedOut ||
                snapshot.State == UsageViewState.MissingCli ||
                snapshot.State == UsageViewState.NoAccounts;
            DrawActionButton(g, buttonRect, snapshot.ActionLabel, primary);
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
            width = 114;
        }
        else if (string.Equals(snapshot.ActionLabel, "Add account", StringComparison.Ordinal))
        {
            width = 112;
        }
        else if (string.Equals(snapshot.ActionLabel, "Get CLI", StringComparison.Ordinal))
        {
            width = 92;
        }
        else
        {
            width = 84;
        }

        return new Rectangle(bodyRect.X, bodyRect.Y + 94, width, 30);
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

    HitZone HitTest(Point pt)
    {
        if (closeButtonRect.Contains(pt))
        {
            return HitZone.CloseButton;
        }
        if (refreshButtonRect.Contains(pt))
        {
            return HitZone.RefreshButton;
        }
        if (addButtonRect.Contains(pt))
        {
            return HitZone.AddButton;
        }
        if (tasksButtonRect.Contains(pt))
        {
            return HitZone.TasksToggle;
        }
        if (panelMode == PanelMode.Tasks)
        {
            if (taskView.SubView == TaskSubView.Detail && GetTasksBackRect().Contains(pt))
            {
                return HitZone.TasksBack;
            }
            return HitZone.None;
        }
        if (GetSwitcherRect().Contains(pt))
        {
            return HitZone.AccountSwitcher;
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
            CloseMenus();
            Hide();
            return;
        }
        if (zone == HitZone.RefreshButton)
        {
            CloseMenus();
            RefreshUsage();
            return;
        }
        if (zone == HitZone.AddButton)
        {
            ShowAddMenu();
            return;
        }
        if (zone == HitZone.TasksToggle)
        {
            if (panelMode == PanelMode.Tasks)
            {
                SwitchToUsage();
            }
            else
            {
                SwitchToTasks();
            }
            return;
        }
        if (zone == HitZone.TasksBack)
        {
            taskView.BackToList();
            return;
        }
        if (zone == HitZone.AccountSwitcher)
        {
            ShowSwitcherMenu();
            return;
        }
        if (zone == HitZone.ActionButton)
        {
            ActivateCurrentAction();
        }
    }

    void ActivateCurrentAction()
    {
        UsageSnapshot snapshot = CurrentSnapshot;
        if (snapshot == null || string.IsNullOrEmpty(snapshot.ActionLabel))
        {
            return;
        }

        if (snapshot.State == UsageViewState.NoAccounts)
        {
            ShowAddMenu();
            return;
        }

        MonitorEntry entry = GetSelectedEntry();
        if (entry == null)
        {
            return;
        }

        if (entry.Kind == EntryKind.LocalProvider)
        {
            string provider = entry.Provider;
            if (snapshot.State == UsageViewState.SignedOut)
            {
                try
                {
                    if (linkAccountFn != null)
                    {
                        linkAccountFn(provider);
                    }
                    StartLoginWatch(entry.Id, provider);
                }
                catch (Exception ex)
                {
                    StopLoginWatch();
                    snapshotCache[entry.Id] = CreateTransientErrorSnapshot(provider, ex.Message, DateTime.Now);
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
                    snapshotCache[entry.Id] = CreateTransientErrorSnapshot(provider, ex.Message, DateTime.Now);
                    Invalidate();
                }
                return;
            }
        }

        if (snapshot.State == UsageViewState.Unavailable)
        {
            RefreshUsage();
        }
    }

    void ShowSwitcherMenu()
    {
        if (SwitcherMenuOpen)
        {
            CloseMenus();
            return;
        }

        CloseMenus();
        ContextMenuStrip menu = CreateDarkMenu();
        List<MonitorEntry> entries = ResolveVisibleEntries();
        if (entries.Count == 0)
        {
            ToolStripMenuItem emptyItem = new ToolStripMenuItem("No accounts in monitor");
            emptyItem.Enabled = false;
            menu.Items.Add(emptyItem);

            ToolStripMenuItem addItem = new ToolStripMenuItem("Add account...");
            addItem.Click += delegate { ShowAddMenu(); };
            menu.Items.Add(addItem);
        }
        else
        {
            Dictionary<string, int> providerCounts = CountEntriesByProvider(entries);
            for (int i = 0; i < entries.Count; i++)
            {
                MonitorEntry entry = entries[i];
                bool disambiguate = !string.IsNullOrEmpty(entry.Provider) &&
                    providerCounts.ContainsKey(entry.Provider) &&
                    providerCounts[entry.Provider] > 1;
                string itemLabel = FormatSwitcherMenuLabel(entry, disambiguate);
                ToolStripMenuItem item = new ToolStripMenuItem(EscapeMenuText(itemLabel));
                item.Checked = string.Equals(entry.Id, selectedId, StringComparison.OrdinalIgnoreCase);
                string targetId = entry.Id;
                item.Click += delegate { SelectEntry(targetId); };
                menu.Items.Add(item);
            }

            menu.Items.Add(new ToolStripSeparator());

            MonitorEntry current = GetSelectedEntry();
            if (current != null)
            {
                string currentId = current.Id;
                ToolStripMenuItem removeCurrent = new ToolStripMenuItem(
                    EscapeMenuText("Remove \"" + current.DisplayName + "\""));
                removeCurrent.Click += delegate { RemoveVisibleEntry(currentId); };
                menu.Items.Add(removeCurrent);
            }

            if (entries.Count > 1)
            {
                ToolStripMenuItem removeSubmenu = new ToolStripMenuItem("Remove account");
                for (int i = 0; i < entries.Count; i++)
                {
                    MonitorEntry entry = entries[i];
                    string targetId = entry.Id;
                    bool disambiguate = !string.IsNullOrEmpty(entry.Provider) &&
                        providerCounts.ContainsKey(entry.Provider) &&
                        providerCounts[entry.Provider] > 1;
                    string itemLabel = FormatSwitcherMenuLabel(entry, disambiguate);
                    ToolStripMenuItem subItem = new ToolStripMenuItem(EscapeMenuText(itemLabel));
                    subItem.Click += delegate { RemoveVisibleEntry(targetId); };
                    removeSubmenu.DropDownItems.Add(subItem);
                }
                menu.Items.Add(removeSubmenu);
            }
        }

        menu.Closed += delegate
        {
            if (object.ReferenceEquals(activeSwitcherMenu, menu))
            {
                activeSwitcherMenu = null;
                Invalidate();
            }
        };

        activeSwitcherMenu = menu;
        Rectangle swRect = GetSwitcherRect();
        menu.Show(this, new Point(swRect.Left, swRect.Bottom + 4));
        Invalidate();
    }

    void ShowAddMenu()
    {
        if (AddMenuOpen)
        {
            CloseMenus();
            return;
        }

        CloseMenus();
        ContextMenuStrip menu = CreateDarkMenu();
        menu.ShowImageMargin = false;
        PopulateAddMenu(menu);

        if (listAccountsAsyncFn != null && !t3AccountsLoadedWhileVisible && !t3AccountsLoading)
        {
            Task unused = EnsureT3AccountsLoadedAsync(false);
        }

        menu.Closed += delegate
        {
            if (object.ReferenceEquals(activeAddMenu, menu))
            {
                activeAddMenu = null;
                Invalidate();
            }
        };

        activeAddMenu = menu;
        Size preferred = menu.GetPreferredSize(Size.Empty);
        int x = Math.Max(4, addButtonRect.Right - preferred.Width);
        menu.Show(this, new Point(x, addButtonRect.Bottom + 4));
        Invalidate();
    }

    void PopulateAddMenu(ContextMenuStrip menu)
    {
        if (menu == null || menu.IsDisposed)
        {
            return;
        }

        menu.SuspendLayout();
        try
        {
            menu.Items.Clear();

            List<MiniAccount> addableT3 = GetAddableT3Accounts();
            List<string> restorableLocal = GetRestorableLocalProviders();

            if (listAccountsAsyncFn != null && !t3AccountsLoadedWhileVisible)
            {
                ToolStripMenuItem loadingItem = new ToolStripMenuItem("Checking connected T3 accounts...");
                loadingItem.Enabled = false;
                menu.Items.Add(loadingItem);
            }
            else if (addableT3.Count > 0)
            {
                for (int i = 0; i < addableT3.Count; i++)
                {
                    MiniAccount acct = addableT3[i];
                    string acctId = acct.Id.Trim();
                    string label = FormatAddT3Label(acct);
                    ToolStripMenuItem item = new ToolStripMenuItem(EscapeMenuText(label));
                    item.Click += delegate { AddVisibleEntry(acctId, true); };
                    menu.Items.Add(item);
                }
            }
            else if (restorableLocal.Count > 0 && listAccountsAsyncFn != null)
            {
                ToolStripMenuItem noneT3 = new ToolStripMenuItem("No more connected T3 accounts");
                noneT3.Enabled = false;
                menu.Items.Add(noneT3);
            }

            if (restorableLocal.Count > 0)
            {
                if (menu.Items.Count > 0)
                {
                    menu.Items.Add(new ToolStripSeparator());
                }

                for (int i = 0; i < restorableLocal.Count; i++)
                {
                    string provider = restorableLocal[i];
                    string localId = GetLocalProviderId(provider);
                    ToolStripMenuItem item = new ToolStripMenuItem(EscapeMenuText(provider + " (local)"));
                    item.Click += delegate { AddVisibleEntry(localId, true); };
                    menu.Items.Add(item);
                }
            }

            if (menu.Items.Count == 0)
            {
                ToolStripMenuItem allAdded = new ToolStripMenuItem("All accounts already added");
                allAdded.Enabled = false;
                menu.Items.Add(allAdded);
            }
        }
        finally
        {
            menu.ResumeLayout(true);
        }
    }

    ContextMenuStrip CreateDarkMenu()
    {
        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Renderer = menuRenderer;
        menu.Font = menuFont;
        menu.BackColor = ColorMenuBg;
        menu.ForeColor = ColorTextPrimary;
        menu.ShowImageMargin = true;
        menu.ShowCheckMargin = false;
        menu.AutoClose = true;
        return menu;
    }

    void CloseMenus()
    {
        if (activeSwitcherMenu != null)
        {
            ContextMenuStrip m = activeSwitcherMenu;
            activeSwitcherMenu = null;
            if (!m.IsDisposed)
            {
                m.Close();
                m.Dispose();
            }
        }
        if (activeAddMenu != null)
        {
            ContextMenuStrip m = activeAddMenu;
            activeAddMenu = null;
            if (!m.IsDisposed)
            {
                m.Close();
                m.Dispose();
            }
        }
        if (activeFilterMenu != null)
        {
            ContextMenuStrip m = activeFilterMenu;
            activeFilterMenu = null;
            if (!m.IsDisposed)
            {
                m.Close();
                m.Dispose();
            }
        }
    }

    void ShowTaskFilterMenu(Rectangle anchorRect)
    {
        if (FilterMenuOpen)
        {
            CloseMenus();
            return;
        }

        CloseMenus();
        ContextMenuStrip menu = CreateDarkMenu();

        int[] counts;
        List<TaskFilterSpec> options = taskView.BuildFilterOptions(out counts);
        TaskFilterKind prevKind = TaskFilterKind.All;

        for (int i = 0; i < options.Count; i++)
        {
            TaskFilterSpec opt = options[i];
            if (i > 0 && opt.Kind != prevKind)
            {
                menu.Items.Add(new ToolStripSeparator());
            }
            prevKind = opt.Kind;

            string text = opt.Kind == TaskFilterKind.All
                ? ("All providers (" + counts[i].ToString(CultureInfo.InvariantCulture) + ")")
                : (opt.DisplayLabel + " (" + counts[i].ToString(CultureInfo.InvariantCulture) + ")");

            ToolStripMenuItem item = new ToolStripMenuItem(EscapeMenuText(text));
            item.Checked = opt.EqualsSpec(taskView.ActiveFilter);
            TaskFilterSpec captured = opt;
            item.Click += delegate { taskView.SetFilter(captured); };
            menu.Items.Add(item);
        }

        menu.Closed += delegate
        {
            if (object.ReferenceEquals(activeFilterMenu, menu))
            {
                activeFilterMenu = null;
                Invalidate();
            }
        };

        activeFilterMenu = menu;
        menu.Show(this, new Point(anchorRect.Left, anchorRect.Bottom + 4));
        Invalidate();
    }

    void MoveEntrySelection(int delta)
    {
        if (visibleIds.Count <= 1)
        {
            return;
        }

        int currentIndex = IndexOfId(visibleIds, selectedId);
        if (currentIndex < 0)
        {
            currentIndex = 0;
        }

        int nextIndex = (currentIndex + delta + visibleIds.Count) % visibleIds.Count;
        SelectEntry(visibleIds[nextIndex]);
    }

    void CycleKeyboardFocus(int delta)
    {
        List<HitZone> order = new List<HitZone>(6);
        order.Add(HitZone.AccountSwitcher);
        order.Add(HitZone.TasksToggle);
        order.Add(HitZone.AddButton);
        order.Add(HitZone.RefreshButton);
        order.Add(HitZone.CloseButton);
        if (!GetActionButtonRect(CurrentSnapshot).IsEmpty)
        {
            order.Add(HitZone.ActionButton);
        }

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

    void CycleTasksKeyboardFocus(int delta)
    {
        List<HitZone> headerOrder = new List<HitZone>(5);
        if (taskView.SubView == TaskSubView.Detail)
        {
            headerOrder.Add(HitZone.TasksBack);
        }
        headerOrder.Add(HitZone.TasksToggle);
        headerOrder.Add(HitZone.AddButton);
        headerOrder.Add(HitZone.RefreshButton);
        headerOrder.Add(HitZone.CloseButton);

        keyboardFocusActive = true;

        if (taskView.HasFocusInBody)
        {
            if (taskView.CycleBodyFocus(delta, tasksBodyRect, false))
            {
                focusZone = HitZone.None;
                Invalidate();
                return;
            }
            focusZone = delta >= 0 ? headerOrder[0] : headerOrder[headerOrder.Count - 1];
            Invalidate();
            return;
        }

        int idx = headerOrder.IndexOf(focusZone);
        if (idx < 0)
        {
            if (delta >= 0)
            {
                focusZone = headerOrder[0];
            }
            else if (taskView.CycleBodyFocus(delta, tasksBodyRect, true))
            {
                focusZone = HitZone.None;
            }
            else
            {
                focusZone = headerOrder[headerOrder.Count - 1];
            }
            Invalidate();
            return;
        }

        int nextIdx = idx + (delta >= 0 ? 1 : -1);
        if (nextIdx < 0 || nextIdx >= headerOrder.Count)
        {
            if (taskView.CycleBodyFocus(delta, tasksBodyRect, true))
            {
                focusZone = HitZone.None;
                Invalidate();
                return;
            }
            focusZone = delta >= 0 ? headerOrder[0] : headerOrder[headerOrder.Count - 1];
            Invalidate();
            return;
        }

        focusZone = headerOrder[nextIdx];
        Invalidate();
    }

    void UpdateToolTipForZone(HitZone zone)
    {
        if (zone == HitZone.AccountSwitcher)
        {
            UpdateToolTip("Switch or remove account");
            return;
        }
        if (zone == HitZone.TasksToggle)
        {
            UpdateToolTip(panelMode == PanelMode.Tasks ? "Back to quota usage (Backspace)" : "Recent task token usage");
            return;
        }
        if (zone == HitZone.TasksBack)
        {
            UpdateToolTip("Back to task list (Esc / Backspace)");
            return;
        }
        if (zone == HitZone.AddButton)
        {
            UpdateToolTip("Add account");
            return;
        }
        if (zone == HitZone.RefreshButton)
        {
            UpdateToolTip(panelMode == PanelMode.Tasks ? "Refresh tasks (F5)" : "Refresh usage (F5)");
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
            else if (snapshot.State == UsageViewState.NoAccounts)
            {
                UpdateToolTip("Add an account to monitor");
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

        try
        {
            int pref = DwmRoundCorners;
            if (DwmSetWindowAttribute(Handle, DwmWindowCornerPreference, ref pref, sizeof(int)) == 0)
            {
                int noBorder = DwmColorNone;
                DwmSetWindowAttribute(Handle, DwmBorderColor, ref noBorder, sizeof(int));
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

    List<MonitorEntry> ResolveVisibleEntries()
    {
        List<MonitorEntry> result = new List<MonitorEntry>(visibleIds.Count);
        for (int i = 0; i < visibleIds.Count; i++)
        {
            MonitorEntry entry = ResolveEntryById(visibleIds[i]);
            if (entry != null)
            {
                result.Add(entry);
            }
        }
        return result;
    }

    MonitorEntry GetSelectedEntry()
    {
        if (visibleIds.Count == 0)
        {
            return null;
        }

        string effectiveId = FindMatchingId(visibleIds, selectedId);
        if (effectiveId == null)
        {
            effectiveId = visibleIds[0];
            selectedId = effectiveId;
        }
        return ResolveEntryById(effectiveId);
    }

    MonitorEntry ResolveEntryById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        string localProvider;
        if (TryGetLocalProviderFromId(id, out localProvider))
        {
            return new MonitorEntry
            {
                Id = GetLocalProviderId(localProvider),
                Kind = EntryKind.LocalProvider,
                Provider = localProvider,
                DisplayName = localProvider
            };
        }

        MiniAccount acct;
        if (t3AccountsById.TryGetValue(id, out acct))
        {
            string provider = string.IsNullOrWhiteSpace(acct.Provider) ? string.Empty : acct.Provider.Trim();
            string name = !string.IsNullOrWhiteSpace(acct.Name)
                ? acct.Name.Trim()
                : (!string.IsNullOrEmpty(provider) ? provider : "Account");

            return new MonitorEntry
            {
                Id = acct.Id.Trim(),
                Kind = EntryKind.T3Account,
                Provider = provider,
                DisplayName = name
            };
        }

        return new MonitorEntry
        {
            Id = id,
            Kind = EntryKind.T3Account,
            Provider = string.Empty,
            DisplayName = (t3AccountsLoading || !t3AccountsLoadedWhileVisible) ? "Loading..." : "Disconnected"
        };
    }

    List<MiniAccount> GetAddableT3Accounts()
    {
        List<MiniAccount> result = new List<MiniAccount>();
        for (int i = 0; i < t3AccountsOrdered.Count; i++)
        {
            MiniAccount acct = t3AccountsOrdered[i];
            if (!ContainsId(visibleIds, acct.Id))
            {
                result.Add(acct);
            }
        }
        return result;
    }

    List<string> GetRestorableLocalProviders()
    {
        List<string> result = new List<string>();
        for (int i = 0; i < Providers.Length; i++)
        {
            string localId = GetLocalProviderId(Providers[i]);
            if (!ContainsId(visibleIds, localId))
            {
                result.Add(Providers[i]);
            }
        }
        return result;
    }

    static Dictionary<string, int> CountEntriesByProvider(List<MonitorEntry> entries)
    {
        Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            string p = entries[i].Provider;
            if (string.IsNullOrEmpty(p))
            {
                continue;
            }
            int c;
            counts.TryGetValue(p, out c);
            counts[p] = c + 1;
        }
        return counts;
    }

    static string FormatSwitcherMenuLabel(MonitorEntry entry, bool disambiguate)
    {
        if (entry.Kind == EntryKind.LocalProvider)
        {
            return disambiguate ? (entry.DisplayName + " (local)") : entry.DisplayName;
        }

        if (!string.IsNullOrEmpty(entry.Provider) &&
            entry.DisplayName.IndexOf(entry.Provider, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return entry.DisplayName + " · " + entry.Provider;
        }
        return entry.DisplayName;
    }

    static string FormatAddT3Label(MiniAccount acct)
    {
        string provider = string.IsNullOrWhiteSpace(acct.Provider) ? string.Empty : acct.Provider.Trim();
        string name = string.IsNullOrWhiteSpace(acct.Name) ? provider : acct.Name.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return "T3 account";
        }
        if (!string.IsNullOrEmpty(provider) && name.IndexOf(provider, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return name + " · " + provider;
        }
        return name;
    }

    static string EscapeMenuText(string text)
    {
        return string.IsNullOrEmpty(text) ? string.Empty : text.Replace("&", "&&");
    }

    void LoadPersistedChoices()
    {
        visibleIds.Clear();
        selectedId = null;

        bool loadedFromDisk = false;
        if (!string.IsNullOrEmpty(settingsFilePath) && File.Exists(settingsFilePath))
        {
            try
            {
                string json = File.ReadAllText(settingsFilePath);
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                IDictionary<string, object> root = serializer.DeserializeObject(json) as IDictionary<string, object>;
                if (root != null && root.ContainsKey("visibleIds"))
                {
                    IList rawIds = root["visibleIds"] as IList;
                    if (rawIds != null)
                    {
                        for (int i = 0; i < rawIds.Count; i++)
                        {
                            string rawId = rawIds[i] as string;
                            if (string.IsNullOrWhiteSpace(rawId))
                            {
                                continue;
                            }
                            string canonical = CanonicalizeKnownId(rawId);
                            if (!ContainsId(visibleIds, canonical))
                            {
                                visibleIds.Add(canonical);
                            }
                        }
                        loadedFromDisk = true;
                    }

                    object rawSelected;
                    if (root.TryGetValue("selectedId", out rawSelected))
                    {
                        string selStr = rawSelected as string;
                        if (!string.IsNullOrWhiteSpace(selStr))
                        {
                            selectedId = FindMatchingId(visibleIds, CanonicalizeKnownId(selStr));
                        }
                    }
                }
            }
            catch
            {
                visibleIds.Clear();
                selectedId = null;
                loadedFromDisk = false;
            }
        }

        if (!loadedFromDisk)
        {
            for (int i = 0; i < Providers.Length; i++)
            {
                visibleIds.Add(GetLocalProviderId(Providers[i]));
            }
        }

        if (visibleIds.Count > 0 && selectedId == null)
        {
            selectedId = visibleIds[0];
        }
    }

    void SavePersistedChoices()
    {
        if (string.IsNullOrEmpty(settingsFilePath))
        {
            return;
        }

        try
        {
            string dir = Path.GetDirectoryName(settingsFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Dictionary<string, object> payload = new Dictionary<string, object>(2);
            payload["visibleIds"] = visibleIds.ToArray();
            payload["selectedId"] = selectedId ?? string.Empty;

            JavaScriptSerializer serializer = new JavaScriptSerializer();
            string json = serializer.Serialize(payload);
            string tempPath = settingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            if (File.Exists(settingsFilePath))
            {
                File.Replace(tempPath, settingsFilePath, null);
            }
            else
            {
                File.Move(tempPath, settingsFilePath);
            }
        }
        catch
        {
        }
    }

    static string GetDefaultSettingsFilePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return null;
        }
        return Path.Combine(localAppData, "FileBank", "usage-monitor.json");
    }

    static string GetLocalProviderId(string provider)
    {
        return "local:" + NormalizeProvider(provider).ToLowerInvariant();
    }

    static bool IsLocalProviderId(string id)
    {
        string unused;
        return TryGetLocalProviderFromId(id, out unused);
    }

    static bool TryGetLocalProviderFromId(string id, out string provider)
    {
        provider = null;
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }
        string trimmed = id.Trim();
        if (!trimmed.StartsWith("local:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string suffix = trimmed.Substring("local:".Length).Trim();
        for (int i = 0; i < Providers.Length; i++)
        {
            if (string.Equals(Providers[i], suffix, StringComparison.OrdinalIgnoreCase))
            {
                provider = Providers[i];
                return true;
            }
        }
        return false;
    }

    static string CanonicalizeKnownId(string id)
    {
        string localProvider;
        if (TryGetLocalProviderFromId(id, out localProvider))
        {
            return GetLocalProviderId(localProvider);
        }
        return id.Trim();
    }

    static bool ContainsId(List<string> ids, string id)
    {
        return IndexOfId(ids, id) >= 0;
    }

    static int IndexOfId(List<string> ids, string id)
    {
        if (ids == null || string.IsNullOrWhiteSpace(id))
        {
            return -1;
        }
        string trimmed = id.Trim();
        for (int i = 0; i < ids.Count; i++)
        {
            if (string.Equals(ids[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    static string FindMatchingId(List<string> ids, string id)
    {
        int idx = IndexOfId(ids, id);
        return idx >= 0 ? ids[idx] : null;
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

    static UsageSnapshot CreateNoAccountsSnapshot()
    {
        return new UsageSnapshot
        {
            Provider = string.Empty,
            State = UsageViewState.NoAccounts,
            Items = new UsageBarItem[0],
            StatusTitle = "No accounts in monitor",
            StatusDetail = "Add a connected T3 account or restore a local provider.",
            ActionLabel = "Add account",
            UpdatedAtLocal = DateTime.MinValue,
            RawText = string.Empty
        };
    }

    static UsageSnapshot CreateDisconnectedT3Snapshot(DateTime nowLocal)
    {
        return new UsageSnapshot
        {
            Provider = "T3",
            State = UsageViewState.Unavailable,
            Items = new UsageBarItem[0],
            StatusTitle = "Account not connected",
            StatusDetail = "Reconnect this T3 account or remove it from the monitor.",
            ActionLabel = "Retry",
            UpdatedAtLocal = nowLocal,
            RawText = string.Empty
        };
    }

    static UsageSnapshot CreateLoadingSnapshot(string provider)
    {
        return new UsageSnapshot
        {
            Provider = provider ?? string.Empty,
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
        string normalizedProvider = string.IsNullOrWhiteSpace(provider) ? Providers[0] : provider.Trim();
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
        if (string.Equals(provider, "Codex", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not reach Codex CLI. Check your connection and retry.";
        }
        return "Could not load " + provider + " usage. Check your session and retry.";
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
