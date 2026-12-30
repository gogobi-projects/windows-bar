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
    const int OuterPadding = 14;
    const int PeriodicRefreshIntervalMs = 60000;
    const int StaleTickGuardSeconds = 12;

    const int DwmWindowCornerPreference = 33;
    const int DwmBorderColor = 34;
    const int DwmRoundCorners = 2;

    static readonly Color ColorOuterBlack = Color.FromArgb(10, 10, 12);
    static readonly Color ColorSurface = Color.FromArgb(14, 14, 17);
    static readonly Color ColorCardBg = Color.FromArgb(20, 20, 25);
    static readonly Color ColorSegmentTrack = Color.FromArgb(18, 18, 22);
    static readonly Color ColorSegmentActive = Color.FromArgb(37, 37, 45);
    static readonly Color ColorSegmentHover = Color.FromArgb(27, 27, 33);
    static readonly Color ColorButtonBg = Color.FromArgb(22, 22, 27);
    static readonly Color ColorButtonHover = Color.FromArgb(36, 36, 44);
    static readonly Color ColorButtonPressed = Color.FromArgb(46, 46, 56);
    static readonly Color ColorBorder = Color.FromArgb(44, 44, 52);
    static readonly Color ColorBorderStrong = Color.FromArgb(64, 64, 76);
    static readonly Color ColorBarTrack = Color.FromArgb(36, 36, 44);
    static readonly Color ColorTextPrimary = Color.FromArgb(245, 245, 247);
    static readonly Color ColorTextSecondary = Color.FromArgb(176, 176, 186);
    static readonly Color ColorTextMuted = Color.FromArgb(124, 124, 136);
    static readonly Color ColorHealthy = Color.FromArgb(52, 211, 153);
    static readonly Color ColorWarning = Color.FromArgb(251, 191, 36);
    static readonly Color ColorCritical = Color.FromArgb(248, 113, 113);
    static readonly Color ColorAccent = Color.FromArgb(96, 165, 250);

    internal enum UsageViewState
    {
        Loading,
        Ready,
        Unlimited,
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
        Provider3
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    readonly Func<string, CancellationToken, Task<string>> readQuotaAsyncFn;
    readonly Dictionary<string, UsageSnapshot> snapshotCache = new Dictionary<string, UsageSnapshot>(StringComparer.OrdinalIgnoreCase);

    readonly Font titleFont;
    readonly Font subtitleFont;
    readonly Font segmentFont;
    readonly Font segmentBoldFont;
    readonly Font labelBoldFont;
    readonly Font percentFont;
    readonly Font captionFont;
    readonly Font detailFont;
    readonly ToolTip tip;
    readonly System.Windows.Forms.Timer refreshTimer;

    readonly Rectangle refreshButtonRect = new Rectangle(PanelWidth - OuterPadding - 58, 11, 26, 24);
    readonly Rectangle closeButtonRect = new Rectangle(PanelWidth - OuterPadding - 26, 11, 26, 24);
    readonly Rectangle segmentTrackRect = new Rectangle(OuterPadding, 44, PanelWidth - OuterPadding * 2, 30);
    readonly Rectangle[] providerRects;
    readonly Rectangle bodyRect = new Rectangle(OuterPadding, 84, PanelWidth - OuterPadding * 2, PanelHeight - 84 - OuterPadding);

    string currentProvider = Providers[0];
    bool isRefreshing;
    string inFlightProvider;
    DateTime inFlightStartedUtc;
    long refreshGeneration;
    CancellationTokenSource activeCts;

    HitZone hoverZone = HitZone.None;
    HitZone pressedZone = HitZone.None;
    HitZone focusZone = HitZone.None;
    bool keyboardFocusActive;
    bool dwmRounded;
    string lastToolTipText = string.Empty;

    internal event EventHandler UsageUpdated;

    public ChatPanel()
        : this(MiniQuota.ReadAsync)
    {
    }

    internal ChatPanel(Func<string, CancellationToken, Task<string>> readQuotaAsync)
    {
        if (readQuotaAsync == null)
        {
            throw new ArgumentNullException("readQuotaAsync");
        }

        readQuotaAsyncFn = readQuotaAsync;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        titleFont = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        subtitleFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        segmentFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        segmentBoldFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        labelBoldFont = new Font("Segoe UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        percentFont = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        captionFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        detailFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);

        tip = new ToolTip();
        refreshTimer = new System.Windows.Forms.Timer();
        refreshTimer.Interval = PeriodicRefreshIntervalMs;
        refreshTimer.Tick += OnPeriodicTick;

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

    internal void SelectProvider(string provider)
    {
        string normalized = NormalizeProvider(provider);
        if (string.Equals(normalized, currentProvider, StringComparison.Ordinal))
        {
            return;
        }

        currentProvider = normalized;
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
            CancelActiveRefresh();
            pressedZone = HitZone.None;
            hoverZone = HitZone.None;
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
        HitZone next = HitTest(e.Location);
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

        HitZone released = HitTest(e.Location);
        HitZone target = pressedZone;
        pressedZone = HitZone.None;
        Invalidate();

        if (target != HitZone.None && target == released)
        {
            ActivateZone(target);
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
                using (Pen borderPen = new Pen(ColorBorder, 1f))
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

        if (isRefreshing &&
            string.Equals(inFlightProvider, currentProvider, StringComparison.Ordinal) &&
            (DateTime.UtcNow - inFlightStartedUtc).TotalSeconds < StaleTickGuardSeconds)
        {
            return;
        }

        RefreshUsage();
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
            Task<string> task = readQuotaAsyncFn(provider, token);
            string raw = task == null ? null : await task;
            if (IsDisposed || Disposing || gen != Interlocked.Read(ref refreshGeneration) || token.IsCancellationRequested)
            {
                return;
            }

            UsageSnapshot parsed = ParseUsageSnapshot(provider, raw, DateTime.Now);
            snapshotCache[provider] = parsed;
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

            string detail = string.IsNullOrWhiteSpace(ex.Message)
                ? GetDefaultUnavailableDetail(provider)
                : NormalizeWhitespace(ex.Message);
            snapshotCache[provider] = new UsageSnapshot
            {
                Provider = provider,
                State = UsageViewState.Unavailable,
                Items = new UsageBarItem[0],
                StatusTitle = provider + " usage unavailable",
                StatusDetail = detail,
                UpdatedAtLocal = DateTime.Now,
                RawText = ex.Message ?? string.Empty
            };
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
                Invalidate();
                EventHandler handler = UsageUpdated;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }
    }

    void DrawHeader(Graphics g, UsageSnapshot snapshot)
    {
        Rectangle titleRect = new Rectangle(OuterPadding, 11, 56, 24);
        TextRenderer.DrawText(
            g,
            "Usage",
            titleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        string statusText;
        Color statusColor;
        if (isRefreshing && string.Equals(inFlightProvider, currentProvider, StringComparison.Ordinal))
        {
            statusText = "Syncing...";
            statusColor = ColorAccent;
        }
        else if (snapshot.State != UsageViewState.Loading && snapshot.UpdatedAtLocal != DateTime.MinValue)
        {
            statusText = "Updated " + snapshot.UpdatedAtLocal.ToString("HH:mm", CultureInfo.InvariantCulture);
            statusColor = ColorTextMuted;
        }
        else
        {
            statusText = currentProvider;
            statusColor = ColorTextMuted;
        }

        Rectangle subRect = new Rectangle(64, 12, refreshButtonRect.Left - 72, 22);
        TextRenderer.DrawText(
            g,
            statusText,
            subtitleFont,
            subRect,
            statusColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        DrawIconButton(g, refreshButtonRect, HitZone.RefreshButton, true);
        DrawIconButton(g, closeButtonRect, HitZone.CloseButton, false);
    }

    void DrawIconButton(Graphics g, Rectangle rect, HitZone zone, bool isRefresh)
    {
        Color bg = ColorButtonBg;
        if (pressedZone == zone)
        {
            bg = ColorButtonPressed;
        }
        else if (hoverZone == zone)
        {
            bg = ColorButtonHover;
        }

        bool focused = keyboardFocusActive && focusZone == zone;
        Color border = focused ? ColorBorderStrong : ColorBorder;

        using (GraphicsPath path = MakeRoundedRect(rect, 7f))
        using (SolidBrush fill = new SolidBrush(bg))
        using (Pen pen = new Pen(border, 1f))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        Color iconColor = hoverZone == zone || pressedZone == zone ? ColorTextPrimary : ColorTextSecondary;
        float cx = rect.X + rect.Width * 0.5f;
        float cy = rect.Y + rect.Height * 0.5f;

        if (isRefresh)
        {
            using (Pen pen = new Pen(iconColor, 1.5f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                RectangleF arcRect = new RectangleF(cx - 5f, cy - 5f, 10f, 10f);
                g.DrawArc(pen, arcRect, -40f, 275f);

                PointF tipPt = new PointF(cx + 3.8f, cy - 3.2f);
                g.DrawLine(pen, tipPt.X - 3.2f, tipPt.Y - 0.3f, tipPt.X, tipPt.Y);
                g.DrawLine(pen, tipPt.X + 0.4f, tipPt.Y - 3.2f, tipPt.X, tipPt.Y);
            }
        }
        else
        {
            using (Pen pen = new Pen(iconColor, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                float r = 4f;
                g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
                g.DrawLine(pen, cx + r, cy - r, cx - r, cy + r);
            }
        }
    }

    void DrawProviderSelector(Graphics g)
    {
        using (GraphicsPath trackPath = MakeRoundedRect(segmentTrackRect, 9f))
        using (SolidBrush trackBrush = new SolidBrush(ColorSegmentTrack))
        using (Pen trackPen = new Pen(ColorBorder, 1f))
        {
            g.FillPath(trackBrush, trackPath);
            g.DrawPath(trackPen, trackPath);
        }

        for (int i = 0; i < Providers.Length; i++)
        {
            Rectangle pillRect = providerRects[i];
            HitZone zone = (HitZone)((int)HitZone.Provider0 + i);
            bool active = string.Equals(Providers[i], currentProvider, StringComparison.Ordinal);
            bool hovered = hoverZone == zone;
            bool focused = keyboardFocusActive && focusZone == zone;

            if (active || hovered || focused)
            {
                Color pillBg = active ? ColorSegmentActive : ColorSegmentHover;
                using (GraphicsPath pillPath = MakeRoundedRect(pillRect, 6f))
                using (SolidBrush fill = new SolidBrush(pillBg))
                {
                    g.FillPath(fill, pillPath);
                    if (active || focused)
                    {
                        using (Pen borderPen = new Pen(focused ? ColorAccent : ColorBorderStrong, 1f))
                        {
                            g.DrawPath(borderPen, pillPath);
                        }
                    }
                }
            }

            Color textColor = active ? ColorTextPrimary : (hovered ? ColorTextSecondary : ColorTextMuted);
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
            DrawUnlimitedCard(g, snapshot);
            return;
        }

        if (snapshot.State == UsageViewState.Loading)
        {
            DrawLoadingCard(g, snapshot);
            return;
        }

        DrawUnavailableCard(g, snapshot);
    }

    void DrawStandardBars(Graphics g, UsageBarItem[] items)
    {
        int count = items.Length;
        if (count == 1)
        {
            Rectangle card = new Rectangle(bodyRect.X, bodyRect.Y + 30, bodyRect.Width, 68);
            DrawSingleBarCard(g, card, items[0], true);
            return;
        }

        const int gap = 8;
        int cardHeight = (bodyRect.Height - gap) / 2;
        for (int i = 0; i < 2; i++)
        {
            Rectangle card = new Rectangle(bodyRect.X, bodyRect.Y + i * (cardHeight + gap), bodyRect.Width, cardHeight);
            DrawSingleBarCard(g, card, items[i], false);
        }
    }

    void DrawSingleBarCard(Graphics g, Rectangle card, UsageBarItem item, bool extraRoom)
    {
        DrawCardFrame(g, card);

        int padX = 12;
        int innerW = card.Width - padX * 2;
        int x = card.X + padX;
        int topPad = extraRoom ? 11 : 8;

        string title = FormatItemTitle(item);
        string pctText = item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "% remaining";
        Color barColor = GetHealthColor(item.RemainingPercent);

        Rectangle labelRect = new Rectangle(x, card.Y + topPad, innerW - 108, 17);
        Rectangle pctRect = new Rectangle(x + innerW - 106, card.Y + topPad, 106, 17);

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

        int barY = card.Y + topPad + (extraRoom ? 24 : 22);
        RectangleF trackRect = new RectangleF(x, barY, innerW, 7f);
        DrawProgressBar(g, trackRect, item.RemainingPercent, barColor);

        string resetCaption = FormatResetCaption(item.ResetText);
        Rectangle resetRect = new Rectangle(x, barY + 11, innerW, 15);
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
        DrawCardFrame(g, bodyRect);

        int count = Math.Min(items.Length, 4);
        int padX = 12;
        int padY = 8;
        int innerW = bodyRect.Width - padX * 2;
        int innerH = bodyRect.Height - padY * 2;
        int rowH = innerH / count;

        for (int i = 0; i < count; i++)
        {
            UsageBarItem item = items[i];
            int rowY = bodyRect.Y + padY + i * rowH;
            int x = bodyRect.X + padX;

            string title = FormatItemTitle(item);
            string right = string.IsNullOrEmpty(item.ResetText)
                ? (item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "% left")
                : (item.RemainingPercent.ToString(CultureInfo.InvariantCulture) + "% · " + FormatResetShort(item.ResetText));

            Rectangle leftRect = new Rectangle(x, rowY, innerW - 110, 15);
            Rectangle rightRect = new Rectangle(x + innerW - 108, rowY, 108, 15);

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
                ColorTextSecondary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            RectangleF trackRect = new RectangleF(x, rowY + 18f, innerW, 5f);
            DrawProgressBar(g, trackRect, item.RemainingPercent, GetHealthColor(item.RemainingPercent));
        }
    }

    void DrawUnlimitedCard(Graphics g, UsageSnapshot snapshot)
    {
        DrawCardFrame(g, bodyRect);

        Rectangle titleRect = new Rectangle(bodyRect.X + 14, bodyRect.Y + 26, bodyRect.Width - 28, 22);
        TextRenderer.DrawText(
            g,
            "Unlimited",
            titleFont,
            titleRect,
            ColorHealthy,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        RectangleF barRect = new RectangleF(bodyRect.X + 46, bodyRect.Y + 58, bodyRect.Width - 92, 7f);
        DrawProgressBar(g, barRect, 100, ColorHealthy);

        Rectangle detailRect = new Rectangle(bodyRect.X + 18, bodyRect.Y + 76, bodyRect.Width - 36, 36);
        TextRenderer.DrawText(
            g,
            snapshot.StatusDetail,
            detailFont,
            detailRect,
            ColorTextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak);
    }

    void DrawLoadingCard(Graphics g, UsageSnapshot snapshot)
    {
        DrawCardFrame(g, bodyRect);

        int x = bodyRect.X + 16;
        int w = bodyRect.Width - 32;
        using (SolidBrush skeleton = new SolidBrush(Color.FromArgb(30, 30, 37)))
        {
            using (GraphicsPath p1 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 26, w * 0.45f, 10f), 5f))
                g.FillPath(skeleton, p1);
            using (GraphicsPath p2 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 44, w, 7f), 3.5f))
                g.FillPath(skeleton, p2);
            using (GraphicsPath p3 = MakeRoundedRect(new RectangleF(x, bodyRect.Y + 68, w * 0.35f, 10f), 5f))
                g.FillPath(skeleton, p3);
        }

        Rectangle labelRect = new Rectangle(bodyRect.X + 16, bodyRect.Y + 92, bodyRect.Width - 32, 22);
        TextRenderer.DrawText(
            g,
            "Checking " + snapshot.Provider + " usage...",
            detailFont,
            labelRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    void DrawUnavailableCard(Graphics g, UsageSnapshot snapshot)
    {
        DrawCardFrame(g, bodyRect);

        float cx = bodyRect.X + bodyRect.Width * 0.5f;
        float badgeY = bodyRect.Y + 22f;
        RectangleF badgeRect = new RectangleF(cx - 12f, badgeY, 24f, 24f);
        using (SolidBrush badgeBg = new SolidBrush(ColorSegmentActive))
        using (Pen badgeBorder = new Pen(ColorBorderStrong, 1f))
        {
            g.FillEllipse(badgeBg, badgeRect);
            g.DrawEllipse(badgeBorder, badgeRect);
        }
        TextRenderer.DrawText(
            g,
            "!",
            labelBoldFont,
            Rectangle.Round(badgeRect),
            ColorTextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        string title = string.IsNullOrEmpty(snapshot.StatusTitle) ? (snapshot.Provider + " usage unavailable") : snapshot.StatusTitle;
        Rectangle titleRect = new Rectangle(bodyRect.X + 16, bodyRect.Y + 52, bodyRect.Width - 32, 20);
        TextRenderer.DrawText(
            g,
            title,
            labelBoldFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        string detail = string.IsNullOrEmpty(snapshot.StatusDetail) ? GetDefaultUnavailableDetail(snapshot.Provider) : snapshot.StatusDetail;
        Rectangle detailRect = new Rectangle(bodyRect.X + 18, bodyRect.Y + 76, bodyRect.Width - 36, 44);
        TextRenderer.DrawText(
            g,
            detail,
            detailFont,
            detailRect,
            ColorTextSecondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak);
    }

    static void DrawCardFrame(Graphics g, Rectangle card)
    {
        using (GraphicsPath path = MakeRoundedRect(card, 10f))
        using (SolidBrush fill = new SolidBrush(ColorCardBg))
        using (Pen border = new Pen(ColorBorder, 1f))
        {
            g.FillPath(fill, path);
            g.DrawPath(border, path);
        }
    }

    static void DrawProgressBar(Graphics g, RectangleF trackRect, int percent, Color fillColor)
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
        using (SolidBrush fillBrush = new SolidBrush(fillColor))
        {
            g.FillPath(fillBrush, fillPath);
        }
    }

    static Color GetHealthColor(int remainingPercent)
    {
        if (remainingPercent <= 20)
        {
            return ColorCritical;
        }
        if (remainingPercent <= 49)
        {
            return ColorWarning;
        }
        return ColorHealthy;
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
        int[] widths = new int[] { 68, 94, 70, 70 };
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
        int idx = (int)zone - (int)HitZone.Provider0;
        if (idx >= 0 && idx < Providers.Length)
        {
            SelectProvider(Providers[idx]);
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
        SelectProvider(Providers[nextIndex]);
    }

    void CycleKeyboardFocus(int delta)
    {
        HitZone[] order = new HitZone[]
        {
            HitZone.Provider0,
            HitZone.Provider1,
            HitZone.Provider2,
            HitZone.Provider3,
            HitZone.RefreshButton,
            HitZone.CloseButton
        };

        keyboardFocusActive = true;
        int idx = Array.IndexOf(order, focusZone);
        if (idx < 0)
        {
            focusZone = delta >= 0 ? order[0] : order[order.Length - 1];
        }
        else
        {
            focusZone = order[(idx + delta + order.Length) % order.Length];
        }
        Invalidate();
    }

    void UpdateToolTipForZone(HitZone zone)
    {
        if (zone == HitZone.RefreshButton)
        {
            UpdateToolTip("Refresh usage (F5)");
        }
        else if (zone == HitZone.CloseButton)
        {
            UpdateToolTip("Hide (Esc)");
        }
        else
        {
            UpdateToolTip(string.Empty);
        }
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
                int borderColorRef = ColorBorder.R | (ColorBorder.G << 8) | (ColorBorder.B << 16);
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

    static UsageSnapshot CreateLoadingSnapshot(string provider)
    {
        return new UsageSnapshot
        {
            Provider = provider,
            State = UsageViewState.Loading,
            Items = new UsageBarItem[0],
            StatusTitle = string.Empty,
            StatusDetail = string.Empty,
            UpdatedAtLocal = DateTime.MinValue,
            RawText = string.Empty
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
        if (string.Equals(provider, "Claude", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(provider, "Gemini", StringComparison.OrdinalIgnoreCase))
        {
            return "Usage polling is not supported for " + provider + " yet.";
        }
        if (string.Equals(provider, "Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return "Antigravity CLI (agy) may be missing or require sign-in.";
        }
        return "Codex CLI may be missing or require sign-in (codex login).";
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
