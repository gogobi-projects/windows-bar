using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal sealed class CompletionBubble : Form
{
    internal enum AnchorEdge { Left, Right, Top, Bottom }
    internal enum AgentProvider { Generic = 0, Codex = 1, Antigravity = 2, Claude = 3, Gemini = 4 }
    enum BubblePhase { Hidden, FadingIn, Visible, FadingOut }

    internal struct NotificationPayload
    {
        public readonly AgentProvider ProviderKind;
        public readonly string ProviderName;
        public readonly string Preview;

        public NotificationPayload(AgentProvider providerKind, string providerName, string preview)
        {
            ProviderKind = providerKind;
            ProviderName = providerName ?? "Agent";
            Preview = preview ?? string.Empty;
        }

        public bool HasPreview
        {
            get { return !string.IsNullOrEmpty(Preview); }
        }

        public NotificationPayload WithoutPreview()
        {
            return new NotificationPayload(ProviderKind, ProviderName, string.Empty);
        }

        public bool ContentEquals(NotificationPayload other)
        {
            return ProviderKind == other.ProviderKind &&
                   string.Equals(ProviderName, other.ProviderName, StringComparison.Ordinal) &&
                   string.Equals(Preview, other.Preview, StringComparison.Ordinal);
        }
    }

    internal const int MaxQueuedNotifications = 8;
    const int MaxProviderNameChars = 24;
    const int MaxPreviewChars = 240;

    const int BubbleGap = 8;
    const int WorkAreaMargin = 8;

    const int PillHeight = 34;
    const int PillLeftPadding = 12;
    const int PillRightPadding = 14;
    const int PillMinWidth = 116;
    const int PillMaxWidth = 224;

    const int CardWidth = 264;
    const float CardCornerRadius = 13f;
    const int CardPadX = 12;
    const int CardPadTop = 10;
    const int CardPadBottom = 10;
    const int CardHeaderHeight = 18;
    const int CardHeaderGap = 4;
    const int CardStatusWidth = 48;

    const int IconSize = 16;
    const int IconTextGap = 8;

    const double DefaultFadeInMs = 150.0;
    const double DefaultFadeOutMs = 260.0;
    const int DefaultHoldMs = 4000;
    const int DefaultBurstHoldMs = 1800;
    const int AnimIntervalMs = 16;

    const byte AcSrcOver = 0;
    const byte AcSrcAlpha = 1;
    const int UlwAlpha = 2;
    const uint DibRgbColors = 0;
    const int BiRgb = 0;

    const int WS_EX_TOPMOST = 0x00000008;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WM_NCHITTEST = 0x0084;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int HTTRANSPARENT = -1;
    const int MA_NOACTIVATE = 3;
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref NativePoint pptDst,
        ref NativeSize psize,
        IntPtr hdcSrc,
        ref NativePoint pptSrc,
        int crKey,
        ref BlendFunction pblend,
        int dwFlags);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BitmapInfoHeader pbmi,
        uint iUsage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint dwOffset);

    readonly Timer animTimer = new Timer { Interval = AnimIntervalMs };
    readonly Timer holdTimer = new Timer { Interval = DefaultHoldMs };
    readonly Stopwatch animWatch = new Stopwatch();
    readonly Font titleFont;
    readonly Font statusFont;
    readonly Font previewFont;
    readonly Queue<NotificationPayload> pendingQueue = new Queue<NotificationPayload>();

    internal int holdMs = DefaultHoldMs;
    internal int burstHoldMs = DefaultBurstHoldMs;
    internal double fadeInDurationMs = DefaultFadeInMs;
    internal double fadeOutDurationMs = DefaultFadeOutMs;

    BubblePhase phase = BubblePhase.Hidden;
    bool showPreviews = true;
    NotificationPayload currentPayload = new NotificationPayload(AgentProvider.Generic, "Agent", string.Empty);
    Size currentBubbleSize;
    double currentAlpha;
    double animStartAlpha;
    double animTargetAlpha;
    double animDurationMs;
    Rectangle currentBounds;

    AnchorEdge lastAnchorEdge = AnchorEdge.Right;
    Rectangle lastShelfRect;
    Rectangle lastWorkingArea;
    Rectangle lastAvoidRect;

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

    internal CompletionBubble()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        SetStyle(ControlStyles.OptimizedDoubleBuffer, false);

        titleFont = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        statusFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        previewFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        currentBubbleSize = MeasureBubbleSize(currentPayload);

        animTimer.Tick += delegate { OnAnimTick(); };
        holdTimer.Tick += delegate { OnHoldTick(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    internal bool IsActive { get { return phase != BubblePhase.Hidden; } }
    internal bool IsFadingIn { get { return phase == BubblePhase.FadingIn; } }
    internal bool IsFadingOut { get { return phase == BubblePhase.FadingOut; } }
    internal double CurrentAlpha { get { return currentAlpha; } }
    internal bool ShowPreviews { get { return showPreviews; } }
    internal AgentProvider CurrentProviderKind { get { return currentPayload.ProviderKind; } }
    internal string CurrentProvider { get { return currentPayload.ProviderName; } }
    internal string CurrentPreview { get { return currentPayload.Preview; } }
    internal int QueuedCount { get { return pendingQueue.Count; } }
    internal Size CompactSize { get { return currentBubbleSize; } }
    internal Rectangle CurrentBounds { get { return currentBounds; } }

    internal string DisplayText
    {
        get
        {
            if (currentPayload.HasPreview)
                return currentPayload.ProviderName + ": " + currentPayload.Preview;
            return currentPayload.ProviderName + " finished";
        }
    }

    internal static string NormalizeProviderName(string raw, out AgentProvider kind)
    {
        string cleaned = CleanPlainText(raw, MaxProviderNameChars);
        if (string.IsNullOrEmpty(cleaned))
        {
            kind = AgentProvider.Generic;
            return "Agent";
        }
        if (string.Equals(cleaned, "codex", StringComparison.OrdinalIgnoreCase))
        {
            kind = AgentProvider.Codex;
            return "Codex";
        }
        if (string.Equals(cleaned, "antigravity", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleaned, "agy", StringComparison.OrdinalIgnoreCase))
        {
            kind = AgentProvider.Antigravity;
            return "Antigravity";
        }
        if (string.Equals(cleaned, "claude", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleaned, "claude-code", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleaned, "claude code", StringComparison.OrdinalIgnoreCase))
        {
            kind = AgentProvider.Claude;
            return "Claude";
        }
        if (string.Equals(cleaned, "gemini", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleaned, "gemini-cli", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleaned, "gemini cli", StringComparison.OrdinalIgnoreCase))
        {
            kind = AgentProvider.Gemini;
            return "Gemini";
        }
        kind = AgentProvider.Generic;
        if (string.Equals(cleaned, "agent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleaned, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return "Agent";
        }
        return cleaned;
    }

    internal static string SanitizePreview(string raw)
    {
        return CleanPlainText(raw, MaxPreviewChars);
    }

    static string CleanPlainText(string raw, int maxChars)
    {
        if (string.IsNullOrEmpty(raw) || maxChars <= 0)
            return string.Empty;

        StringBuilder sb = new StringBuilder(Math.Min(raw.Length, maxChars));
        bool pendingSpace = false;

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (IsIgnoredControlChar(c))
                continue;

            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0)
                    pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                if (sb.Length >= maxChars)
                    break;
                sb.Append(' ');
                pendingSpace = false;
            }

            if (sb.Length >= maxChars)
                break;
            sb.Append(c);
        }

        return sb.ToString();
    }

    static bool IsIgnoredControlChar(char c)
    {
        if (c < 0x20)
            return c != '\r' && c != '\n' && c != '\t';
        if (c == 0x7F || c == 0xFEFF)
            return true;
        if (c >= 0x200B && c <= 0x200D)
            return true;
        if (c >= 0x202A && c <= 0x202E)
            return true;
        if (c >= 0x2066 && c <= 0x2069)
            return true;
        return false;
    }

    Size MeasureBubbleSize(NotificationPayload payload)
    {
        using (Bitmap probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
        using (Graphics g = Graphics.FromImage(probe))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            if (!payload.HasPreview)
            {
                string pillText = payload.ProviderName + " finished";
                int textWidth;
                using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
                {
                    fmt.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                    SizeF measured = g.MeasureString(pillText, titleFont, 400, fmt);
                    textWidth = (int)Math.Ceiling(measured.Width);
                }
                int width = PillLeftPadding + IconSize + IconTextGap + textWidth + PillRightPadding;
                width = ClampInt(width, PillMinWidth, PillMaxWidth);
                return new Size(width, PillHeight);
            }

            int lineH = Math.Max(14, (int)Math.Ceiling(previewFont.GetHeight(g)));
            float availW = CardWidth - CardPadX * 2;
            int charsFitted;
            int linesFilled;
            using (StringFormat fmt = CreatePreviewFormat())
            {
                g.MeasureString(payload.Preview, previewFont, new SizeF(availW + 2f, lineH * 2f + 2f), fmt, out charsFitted, out linesFilled);
            }
            int clampedLines = ClampInt(linesFilled, 1, 2);
            int height = CardPadTop + CardHeaderHeight + CardHeaderGap + clampedLines * lineH + CardPadBottom;
            return new Size(CardWidth, height);
        }
    }

    static StringFormat CreatePreviewFormat()
    {
        StringFormat fmt = new StringFormat(StringFormat.GenericDefault);
        fmt.Alignment = StringAlignment.Near;
        fmt.LineAlignment = StringAlignment.Near;
        fmt.FormatFlags = StringFormatFlags.LineLimit;
        fmt.Trimming = StringTrimming.EllipsisWord;
        return fmt;
    }

    internal void SetShowPreviews(bool enabled)
    {
        if (showPreviews == enabled)
            return;

        showPreviews = enabled;
        if (!enabled)
        {
            currentPayload = currentPayload.WithoutPreview();
            ScrubQueuedPreviews();
            if (phase != BubblePhase.Hidden && !resourcesDisposed && !IsDisposed && !Disposing)
            {
                RefreshCurrentVisual();
            }
        }
    }

    void ScrubQueuedPreviews()
    {
        if (pendingQueue.Count == 0)
            return;

        List<NotificationPayload> kept = new List<NotificationPayload>(pendingQueue.Count);
        NotificationPayload prev = currentPayload;
        while (pendingQueue.Count > 0)
        {
            NotificationPayload stripped = pendingQueue.Dequeue().WithoutPreview();
            if (stripped.ContentEquals(prev))
                continue;
            kept.Add(stripped);
            prev = stripped;
        }
        for (int i = 0; i < kept.Count; i++)
        {
            pendingQueue.Enqueue(kept[i]);
        }
    }

    internal void Notify(AnchorEdge edge, Rectangle shelfRect, Rectangle workingArea, Rectangle avoidRect)
    {
        Notify("Codex", string.Empty, edge, shelfRect, workingArea, avoidRect);
    }

    internal void Notify(string provider, string preview, AnchorEdge edge, Rectangle shelfRect, Rectangle workingArea, Rectangle avoidRect)
    {
        if (resourcesDisposed || IsDisposed || Disposing)
            return;

        if (!IsHandleCreated)
            CreateHandle();

        lastAnchorEdge = edge;
        lastShelfRect = shelfRect;
        lastWorkingArea = workingArea;
        lastAvoidRect = avoidRect;

        AgentProvider kind;
        string normalizedName = NormalizeProviderName(provider, out kind);
        string safePreview = showPreviews ? SanitizePreview(preview) : string.Empty;
        NotificationPayload next = new NotificationPayload(kind, normalizedName, safePreview);

        if (phase == BubblePhase.Hidden)
        {
            pendingQueue.Clear();
            ShowPayloadNow(next, true);
            return;
        }

        if (phase == BubblePhase.FadingOut)
        {
            pendingQueue.Clear();
            if (!next.ContentEquals(currentPayload))
            {
                ApplyPayloadAndResize(next);
            }
            EnsureWindowVisible(currentBounds);
            double remainingFrac = Math.Max(0.0, Math.Min(1.0, (255.0 - currentAlpha) / 255.0));
            double duration = Math.Max(16.0, fadeInDurationMs * remainingFrac);
            BeginFade(255.0, duration, BubblePhase.FadingIn);
            return;
        }

        if (IsDuplicateTail(next))
        {
            if (phase == BubblePhase.Visible && pendingQueue.Count == 0)
            {
                StartHoldTimer();
            }
            EnsureWindowVisible(currentBounds);
            return;
        }

        EnqueueBounded(next);
        if (phase == BubblePhase.Visible)
        {
            EnsureBurstHoldTimer();
        }
        EnsureWindowVisible(currentBounds);
    }

    bool IsDuplicateTail(NotificationPayload next)
    {
        if (pendingQueue.Count == 0)
            return next.ContentEquals(currentPayload);

        NotificationPayload tail = currentPayload;
        foreach (NotificationPayload item in pendingQueue)
        {
            tail = item;
        }
        return next.ContentEquals(tail);
    }

    void EnqueueBounded(NotificationPayload next)
    {
        while (pendingQueue.Count >= MaxQueuedNotifications)
        {
            pendingQueue.Dequeue();
        }
        pendingQueue.Enqueue(next);
    }

    void ShowPayloadNow(NotificationPayload payload, bool fadeIn)
    {
        ApplyPayloadAndResize(payload);
        holdTimer.Stop();

        if (fadeIn)
        {
            currentAlpha = 0.0;
            EnsureWindowVisible(currentBounds);
            BeginFade(255.0, fadeInDurationMs, BubblePhase.FadingIn);
        }
        else
        {
            currentAlpha = 255.0;
            phase = BubblePhase.Visible;
            EnsureWindowVisible(currentBounds);
            StartHoldTimer();
        }
    }

    void ApplyPayloadAndResize(NotificationPayload payload)
    {
        currentPayload = payload;
        currentBubbleSize = MeasureBubbleSize(currentPayload);
        currentBounds = ComputeBounds(currentBubbleSize, lastAnchorEdge, lastShelfRect, lastWorkingArea, lastAvoidRect);
    }

    void RefreshCurrentVisual()
    {
        currentBubbleSize = MeasureBubbleSize(currentPayload);
        currentBounds = ComputeBounds(currentBubbleSize, lastAnchorEdge, lastShelfRect, lastWorkingArea, lastAvoidRect);
        if (Visible)
            EnsureTopMostNoActivate();
        PresentCurrentFrame();
    }

    internal void UpdateAnchor(AnchorEdge edge, Rectangle shelfRect, Rectangle workingArea, Rectangle avoidRect)
    {
        lastAnchorEdge = edge;
        lastShelfRect = shelfRect;
        lastWorkingArea = workingArea;
        lastAvoidRect = avoidRect;

        if (phase == BubblePhase.Hidden || resourcesDisposed || IsDisposed || Disposing)
            return;

        Rectangle next = ComputeBounds(currentBubbleSize, edge, shelfRect, workingArea, avoidRect);
        if (next != currentBounds)
        {
            currentBounds = next;
            PresentCurrentFrame();
        }
        if (Visible)
            EnsureTopMostNoActivate();
    }

    internal void DismissImmediate()
    {
        holdTimer.Stop();
        animTimer.Stop();
        animWatch.Stop();
        pendingQueue.Clear();
        currentPayload = currentPayload.WithoutPreview();
        phase = BubblePhase.Hidden;
        currentAlpha = 0.0;

        if (!IsDisposed && IsHandleCreated && Visible)
            Hide();

        DisposeSurfaceResources();
    }

    internal static Rectangle ComputeBounds(
        Size bubbleSize,
        AnchorEdge edge,
        Rectangle shelfRect,
        Rectangle workingArea,
        Rectangle avoidRect)
    {
        int w = Math.Min(Math.Max(1, bubbleSize.Width), Math.Max(1, workingArea.Width));
        int h = Math.Min(Math.Max(1, bubbleSize.Height), Math.Max(1, workingArea.Height));

        int marginX = Math.Min(WorkAreaMargin, Math.Max(0, (workingArea.Width - w) / 2));
        int marginY = Math.Min(WorkAreaMargin, Math.Max(0, (workingArea.Height - h) / 2));
        int minX = workingArea.Left + marginX;
        int maxX = Math.Max(minX, workingArea.Right - marginX - w);
        int minY = workingArea.Top + marginY;
        int maxY = Math.Max(minY, workingArea.Bottom - marginY - h);

        int centerX = shelfRect.Left + shelfRect.Width / 2;
        int centerY = shelfRect.Top + shelfRect.Height / 2;

        int x;
        int y;
        if (edge == AnchorEdge.Right)
        {
            x = ClampInt(shelfRect.Left - BubbleGap - w, minX, maxX);
            y = ClampInt(centerY - h / 2, minY, maxY);
        }
        else if (edge == AnchorEdge.Left)
        {
            x = ClampInt(shelfRect.Right + BubbleGap, minX, maxX);
            y = ClampInt(centerY - h / 2, minY, maxY);
        }
        else if (edge == AnchorEdge.Top)
        {
            x = ClampInt(centerX - w / 2, minX, maxX);
            y = ClampInt(shelfRect.Bottom + BubbleGap, minY, maxY);
        }
        else
        {
            x = ClampInt(centerX - w / 2, minX, maxX);
            y = ClampInt(shelfRect.Top - BubbleGap - h, minY, maxY);
        }

        Rectangle primary = new Rectangle(x, y, w, h);
        if (avoidRect.IsEmpty || !primary.IntersectsWith(avoidRect))
            return primary;

        Rectangle[] alternatives;
        if (edge == AnchorEdge.Right || edge == AnchorEdge.Left)
        {
            alternatives = new Rectangle[]
            {
                new Rectangle(x, ClampInt(avoidRect.Top - BubbleGap - h, minY, maxY), w, h),
                new Rectangle(x, ClampInt(avoidRect.Bottom + BubbleGap, minY, maxY), w, h)
            };
        }
        else
        {
            alternatives = new Rectangle[]
            {
                new Rectangle(ClampInt(avoidRect.Left - BubbleGap - w, minX, maxX), y, w, h),
                new Rectangle(ClampInt(avoidRect.Right + BubbleGap, minX, maxX), y, w, h)
            };
        }

        for (int i = 0; i < alternatives.Length; i++)
        {
            Rectangle alt = alternatives[i];
            if (!alt.IntersectsWith(avoidRect) && !alt.IntersectsWith(shelfRect))
                return alt;
        }

        return primary;
    }

    internal void EnsureTopMostNoActivate()
    {
        if (resourcesDisposed || IsDisposed || Disposing || !IsHandleCreated)
            return;
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    void EnsureWindowVisible(Rectangle bounds)
    {
        if (resourcesDisposed || IsDisposed || Disposing) return;
        if (!Visible)
        {
            Bounds = bounds;
            PresentCurrentFrame();
            Show();
        }
        EnsureTopMostNoActivate();
        PresentCurrentFrame();
    }

    int EffectiveHoldMs()
    {
        if (pendingQueue.Count > 0)
            return Math.Max(50, Math.Min(holdMs, burstHoldMs));
        return Math.Max(50, holdMs);
    }

    void StartHoldTimer()
    {
        holdTimer.Stop();
        holdTimer.Interval = EffectiveHoldMs();
        holdTimer.Start();
    }

    void EnsureBurstHoldTimer()
    {
        int desired = EffectiveHoldMs();
        if (!holdTimer.Enabled || holdTimer.Interval > desired)
        {
            holdTimer.Stop();
            holdTimer.Interval = desired;
            holdTimer.Start();
        }
    }

    void BeginFade(double targetAlpha, double durationMs, BubblePhase nextPhase)
    {
        phase = nextPhase;
        animStartAlpha = currentAlpha;
        animTargetAlpha = targetAlpha;
        animDurationMs = Math.Max(16.0, durationMs);
        animWatch.Restart();
        animTimer.Start();
        PresentCurrentFrame();
    }

    void OnHoldTick()
    {
        holdTimer.Stop();
        if (resourcesDisposed || IsDisposed || Disposing || phase != BubblePhase.Visible)
            return;

        if (pendingQueue.Count > 0)
        {
            NotificationPayload next = pendingQueue.Dequeue();
            if (!showPreviews)
                next = next.WithoutPreview();
            ShowPayloadNow(next, false);
            return;
        }

        BeginFade(0.0, fadeOutDurationMs, BubblePhase.FadingOut);
    }

    void OnAnimTick()
    {
        if (resourcesDisposed || IsDisposed || Disposing ||
            (phase != BubblePhase.FadingIn && phase != BubblePhase.FadingOut))
        {
            animTimer.Stop();
            animWatch.Stop();
            return;
        }

        double t = Math.Min(1.0, animWatch.Elapsed.TotalMilliseconds / animDurationMs);
        double ease;
        if (phase == BubblePhase.FadingIn)
        {
            double inv = 1.0 - t;
            ease = 1.0 - inv * inv * inv;
        }
        else
        {
            ease = t * t * (3.0 - 2.0 * t);
        }

        currentAlpha = animStartAlpha + (animTargetAlpha - animStartAlpha) * ease;

        if (t >= 1.0)
        {
            animTimer.Stop();
            animWatch.Stop();
            currentAlpha = animTargetAlpha;

            if (phase == BubblePhase.FadingIn)
            {
                phase = BubblePhase.Visible;
                PresentCurrentFrame();
                StartHoldTimer();
                return;
            }

            DismissImmediate();
            return;
        }

        PresentCurrentFrame();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
    }

    protected override void OnPaint(PaintEventArgs e)
    {
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST)
        {
            m.Result = (IntPtr)HTTRANSPARENT;
            return;
        }
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }
        base.WndProc(ref m);
    }

    void PresentCurrentFrame()
    {
        if (surfacePresenting || resourcesDisposed || IsDisposed || Disposing || !IsHandleCreated)
            return;

        Rectangle frame = currentBounds;
        if (frame.Width <= 2 || frame.Height <= 2)
            return;

        byte alpha = (byte)ClampInt((int)Math.Round(currentAlpha), 0, 255);

        surfacePresenting = true;
        try
        {
            if (!EnsureSurface(frame.Width, frame.Height))
                return;

            using (Graphics g = Graphics.FromImage(surfaceBitmap))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                DrawBubbleContent(g, frame.Width, frame.Height);
            }

            NativePoint ptDst = new NativePoint { x = frame.X, y = frame.Y };
            NativeSize size = new NativeSize { cx = frame.Width, cy = frame.Height };
            NativePoint ptSrc = new NativePoint { x = 0, y = 0 };
            BlendFunction blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = AcSrcAlpha
            };
            UpdateLayeredWindow(Handle, IntPtr.Zero, ref ptDst, ref size, surfaceDc, ref ptSrc, 0, ref blend, UlwAlpha);
        }
        finally
        {
            surfacePresenting = false;
        }
    }

    internal void DrawBubbleContent(Graphics g, int width, int height)
    {
        if (g == null || width <= 2 || height <= 2)
            return;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        bool hasPreview = currentPayload.HasPreview;
        RectangleF outer = new RectangleF(0.5f, 0.5f, width - 1f, height - 1f);
        float radius = hasPreview ? CardCornerRadius : (height - 1f) * 0.5f;

        using (GraphicsPath path = MakeRoundedRect(outer, radius))
        using (Pen borderPen = new Pen(Color.FromArgb(48, 255, 255, 255), 1f))
        {
            g.FillPath(Brushes.Black, path);
            g.DrawPath(borderPen, path);
        }

        if (!hasPreview)
        {
            float badgeX = PillLeftPadding;
            float badgeY = (height - IconSize) * 0.5f;
            DrawProviderIcon(g, currentPayload.ProviderKind, new RectangleF(badgeX, badgeY, IconSize, IconSize));

            float textX = PillLeftPadding + IconSize + IconTextGap;
            RectangleF textRect = new RectangleF(textX, 0f, Math.Max(1f, width - textX - PillRightPadding + 2f), height);
            using (SolidBrush textBrush = new SolidBrush(Color.FromArgb(244, 244, 246)))
            using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
            {
                fmt.Alignment = StringAlignment.Near;
                fmt.LineAlignment = StringAlignment.Center;
                fmt.FormatFlags = StringFormatFlags.NoWrap;
                fmt.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(currentPayload.ProviderName + " finished", titleFont, textBrush, textRect, fmt);
            }
            return;
        }

        float iconX = CardPadX;
        float iconY = CardPadTop + (CardHeaderHeight - IconSize) * 0.5f;
        DrawProviderIcon(g, currentPayload.ProviderKind, new RectangleF(iconX, iconY, IconSize, IconSize));

        float nameX = CardPadX + IconSize + IconTextGap;
        float nameW = Math.Max(1f, width - nameX - CardPadX - CardStatusWidth);
        RectangleF nameRect = new RectangleF(nameX, CardPadTop, nameW, CardHeaderHeight);
        using (SolidBrush nameBrush = new SolidBrush(Color.FromArgb(246, 246, 248)))
        using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
        {
            fmt.Alignment = StringAlignment.Near;
            fmt.LineAlignment = StringAlignment.Center;
            fmt.FormatFlags = StringFormatFlags.NoWrap;
            fmt.Trimming = StringTrimming.EllipsisCharacter;
            g.DrawString(currentPayload.ProviderName, titleFont, nameBrush, nameRect, fmt);
        }

        RectangleF statusRect = new RectangleF(width - CardPadX - CardStatusWidth, CardPadTop, CardStatusWidth, CardHeaderHeight);
        using (SolidBrush statusBrush = new SolidBrush(Color.FromArgb(132, 132, 142)))
        using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
        {
            fmt.Alignment = StringAlignment.Far;
            fmt.LineAlignment = StringAlignment.Center;
            fmt.FormatFlags = StringFormatFlags.NoWrap;
            g.DrawString("finished", statusFont, statusBrush, statusRect, fmt);
        }

        float previewTop = CardPadTop + CardHeaderHeight + CardHeaderGap;
        float previewH = Math.Max(1f, height - previewTop - CardPadBottom + 1f);
        RectangleF previewRect = new RectangleF(CardPadX - 2f, previewTop, Math.Max(1f, width - CardPadX * 2 + 2f), previewH);
        using (SolidBrush previewBrush = new SolidBrush(Color.FromArgb(196, 196, 206)))
        using (StringFormat fmt = CreatePreviewFormat())
        {
            g.DrawString(currentPayload.Preview, previewFont, previewBrush, previewRect, fmt);
        }
    }

    internal static void DrawProviderIcon(Graphics g, AgentProvider provider, RectangleF box)
    {
        float cx = box.X + box.Width * 0.5f;
        float cy = box.Y + box.Height * 0.5f;
        float r = Math.Min(box.Width, box.Height) * 0.5f;

        if (provider == AgentProvider.Codex)
        {
            // 6-petal interlocking geometric rosette
            using (Pen pen = new Pen(Color.FromArgb(238, 238, 244), 1.4f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                double innerR = r * 0.36;
                double outerR = r * 0.86;
                for (int i = 0; i < 6; i++)
                {
                    double a0 = (i * 60.0 - 90.0) * Math.PI / 180.0;
                    double a1 = ((i + 1) * 60.0 - 90.0) * Math.PI / 180.0;
                    PointF p0 = new PointF(cx + (float)(Math.Cos(a0) * innerR), cy + (float)(Math.Sin(a0) * innerR));
                    PointF p1 = new PointF(cx + (float)(Math.Cos(a0 + 0.16) * outerR), cy + (float)(Math.Sin(a0 + 0.16) * outerR));
                    PointF p2 = new PointF(cx + (float)(Math.Cos(a1 - 0.16) * outerR), cy + (float)(Math.Sin(a1 - 0.16) * outerR));
                    PointF p3 = new PointF(cx + (float)(Math.Cos(a1) * innerR), cy + (float)(Math.Sin(a1) * innerR));
                    g.DrawBezier(pen, p0, p1, p2, p3);
                }
            }
            return;
        }

        if (provider == AgentProvider.Antigravity)
        {
            // Levitating delta chevron + orbital arc
            using (Pen pen = new Pen(Color.FromArgb(142, 197, 255), 1.55f))
            using (SolidBrush dot = new SolidBrush(Color.FromArgb(224, 240, 255)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                PointF apex = new PointF(cx, cy - r * 0.68f);
                PointF left = new PointF(cx - r * 0.62f, cy + r * 0.64f);
                PointF right = new PointF(cx + r * 0.62f, cy + r * 0.64f);
                g.DrawLine(pen, left, apex);
                g.DrawLine(pen, apex, right);
                g.DrawArc(pen, cx - r * 0.78f, cy - r * 0.08f, r * 1.56f, r * 0.74f, 198f, 144f);
                g.FillEllipse(dot, cx - 1.3f, cy - r * 0.92f, 2.6f, 2.6f);
            }
            return;
        }

        if (provider == AgentProvider.Claude)
        {
            // Warm terracotta 10-ray sunburst spark
            using (Pen pen = new Pen(Color.FromArgb(238, 152, 114), 1.45f))
            using (SolidBrush hub = new SolidBrush(Color.FromArgb(238, 152, 114)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                const int rays = 10;
                for (int i = 0; i < rays; i++)
                {
                    double ang = (i * (360.0 / rays) - 90.0) * Math.PI / 180.0;
                    float len = (i % 2 == 0) ? r * 0.86f : r * 0.64f;
                    float inner = r * 0.22f;
                    g.DrawLine(
                        pen,
                        cx + (float)(Math.Cos(ang) * inner),
                        cy + (float)(Math.Sin(ang) * inner),
                        cx + (float)(Math.Cos(ang) * len),
                        cy + (float)(Math.Sin(ang) * len));
                }
                g.FillEllipse(hub, cx - 1.6f, cy - 1.6f, 3.2f, 3.2f);
            }
            return;
        }

        if (provider == AgentProvider.Gemini)
        {
            // 4-point concave sparkle star
            using (GraphicsPath star = new GraphicsPath())
            using (LinearGradientBrush fill = new LinearGradientBrush(
                new PointF(box.Left, box.Top),
                new PointF(box.Right, box.Bottom),
                Color.FromArgb(130, 184, 255),
                Color.FromArgb(174, 148, 255)))
            {
                float s = r * 0.88f;
                float c = r * 0.24f;
                PointF top = new PointF(cx, cy - s);
                PointF right = new PointF(cx + s, cy);
                PointF bottom = new PointF(cx, cy + s);
                PointF left = new PointF(cx - s, cy);
                star.AddBezier(top, new PointF(cx + c * 0.3f, cy - c), new PointF(cx + c, cy - c * 0.3f), right);
                star.AddBezier(right, new PointF(cx + c, cy + c * 0.3f), new PointF(cx + c * 0.3f, cy + c), bottom);
                star.AddBezier(bottom, new PointF(cx - c * 0.3f, cy + c), new PointF(cx - c, cy + c * 0.3f), left);
                star.AddBezier(left, new PointF(cx - c, cy - c * 0.3f), new PointF(cx - c * 0.3f, cy - c), top);
                star.CloseFigure();
                g.FillPath(fill, star);
            }
            return;
        }

        // Generic fallback: minimalist rounded terminal badge (>_)
        RectangleF rect = new RectangleF(cx - r * 0.78f, cy - r * 0.78f, r * 1.56f, r * 1.56f);
        using (GraphicsPath gp = MakeRoundedRect(rect, 3.5f))
        using (Pen border = new Pen(Color.FromArgb(178, 178, 190), 1.3f))
        using (Pen glyph = new Pen(Color.FromArgb(228, 228, 236), 1.4f))
        {
            glyph.StartCap = LineCap.Round;
            glyph.EndCap = LineCap.Round;
            glyph.LineJoin = LineJoin.Round;
            g.DrawPath(border, gp);
            g.DrawLines(glyph, new PointF[]
            {
                new PointF(cx - r * 0.38f, cy - r * 0.28f),
                new PointF(cx - r * 0.04f, cy),
                new PointF(cx - r * 0.38f, cy + r * 0.28f)
            });
            g.DrawLine(glyph, cx + r * 0.08f, cy + r * 0.28f, cx + r * 0.42f, cy + r * 0.28f);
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

    static int ClampInt(int value, int min, int max)
    {
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    bool EnsureSurface(int width, int height)
    {
        if (surfaceDc == IntPtr.Zero)
        {
            surfaceDc = CreateCompatibleDC(IntPtr.Zero);
            if (surfaceDc == IntPtr.Zero)
                return false;
        }

        bool needAlloc = surfaceDib == IntPtr.Zero ||
            width > surfaceCapW ||
            height > surfaceCapH ||
            (surfaceCapW * surfaceCapH > Math.Max(65536, width * height * 4));

        if (needAlloc)
        {
            if (surfaceBitmap != null)
            {
                surfaceBitmap.Dispose();
                surfaceBitmap = null;
                surfaceBmpW = 0;
                surfaceBmpH = 0;
            }
            if (surfaceDib != IntPtr.Zero)
            {
                if (surfaceOldBmp != IntPtr.Zero)
                {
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
            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
            {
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

        if (surfaceBitmap == null || surfaceBmpW != width || surfaceBmpH != height)
        {
            if (surfaceBitmap != null)
            {
                surfaceBitmap.Dispose();
                surfaceBitmap = null;
            }
            surfaceBitmap = new Bitmap(width, height, surfaceCapW * 4, PixelFormat.Format32bppPArgb, surfaceBits);
            surfaceBmpW = width;
            surfaceBmpH = height;
        }

        return true;
    }

    void DisposeSurfaceResources()
    {
        if (surfaceBitmap != null)
        {
            surfaceBitmap.Dispose();
            surfaceBitmap = null;
        }
        surfaceBmpW = 0;
        surfaceBmpH = 0;

        if (surfaceDc != IntPtr.Zero)
        {
            if (surfaceOldBmp != IntPtr.Zero)
            {
                SelectObject(surfaceDc, surfaceOldBmp);
                surfaceOldBmp = IntPtr.Zero;
            }
            if (surfaceDib != IntPtr.Zero)
            {
                DeleteObject(surfaceDib);
                surfaceDib = IntPtr.Zero;
            }
            DeleteDC(surfaceDc);
            surfaceDc = IntPtr.Zero;
        }
        else if (surfaceDib != IntPtr.Zero)
        {
            DeleteObject(surfaceDib);
            surfaceDib = IntPtr.Zero;
        }

        surfaceBits = IntPtr.Zero;
        surfaceCapW = 0;
        surfaceCapH = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!resourcesDisposed)
        {
            resourcesDisposed = true;
            if (disposing)
            {
                holdTimer.Dispose();
                animTimer.Dispose();
                titleFont.Dispose();
                statusFont.Dispose();
                previewFont.Dispose();
            }
            DisposeSurfaceResources();
        }
        base.Dispose(disposing);
    }
}
