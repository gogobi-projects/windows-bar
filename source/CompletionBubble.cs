using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class CompletionBubble : Form
{
    internal enum AnchorEdge { Left, Right, Top, Bottom }
    enum BubblePhase { Hidden, FadingIn, Visible, FadingOut }

    const string BubbleText = "Codex finished";
    const int BubbleGap = 8;
    const int WorkAreaMargin = 8;
    const int BubbleHeight = 34;
    const int LeftPadding = 12;
    const int CheckBadgeSize = 16;
    const int IconTextGap = 8;
    const int RightPadding = 14;
    const double DefaultFadeInMs = 150.0;
    const double DefaultFadeOutMs = 260.0;
    const int DefaultHoldMs = 4000;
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
    readonly Font textFont;
    readonly Size bubbleSize;

    internal int holdMs = DefaultHoldMs;
    internal double fadeInDurationMs = DefaultFadeInMs;
    internal double fadeOutDurationMs = DefaultFadeOutMs;

    BubblePhase phase = BubblePhase.Hidden;
    double currentAlpha;
    double animStartAlpha;
    double animTargetAlpha;
    double animDurationMs;
    Rectangle currentBounds;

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

        textFont = new Font("Segoe UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        bubbleSize = MeasureBubbleSize(textFont);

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
    internal string DisplayText { get { return BubbleText; } }
    internal Size CompactSize { get { return bubbleSize; } }
    internal Rectangle CurrentBounds { get { return currentBounds; } }

    static Size MeasureBubbleSize(Font font)
    {
        int textWidth;
        using (Bitmap probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
        using (Graphics g = Graphics.FromImage(probe))
        using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            fmt.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            SizeF measured = g.MeasureString(BubbleText, font, 400, fmt);
            textWidth = Math.Max(60, (int)Math.Ceiling(measured.Width));
        }
        int width = LeftPadding + CheckBadgeSize + IconTextGap + textWidth + RightPadding;
        return new Size(width, BubbleHeight);
    }

    internal void Notify(AnchorEdge edge, Rectangle shelfRect, Rectangle workingArea, Rectangle avoidRect)
    {
        if (resourcesDisposed || IsDisposed || Disposing)
            return;

        if (!IsHandleCreated)
            CreateHandle();

        currentBounds = ComputeBounds(bubbleSize, edge, shelfRect, workingArea, avoidRect);
        holdTimer.Stop();

        if (phase == BubblePhase.Hidden)
        {
            currentAlpha = 0.0;
            EnsureWindowVisible(currentBounds);
            BeginFade(255.0, fadeInDurationMs, BubblePhase.FadingIn);
        }
        else if (phase == BubblePhase.FadingIn)
        {
            EnsureWindowVisible(currentBounds);
            PresentCurrentFrame();
        }
        else if (phase == BubblePhase.Visible)
        {
            currentAlpha = 255.0;
            EnsureWindowVisible(currentBounds);
            StartHoldTimer();
        }
        else if (phase == BubblePhase.FadingOut)
        {
            EnsureWindowVisible(currentBounds);
            double remainingFrac = Math.Max(0.0, Math.Min(1.0, (255.0 - currentAlpha) / 255.0));
            double duration = Math.Max(16.0, fadeInDurationMs * remainingFrac);
            BeginFade(255.0, duration, BubblePhase.FadingIn);
        }
    }

    internal void UpdateAnchor(AnchorEdge edge, Rectangle shelfRect, Rectangle workingArea, Rectangle avoidRect)
    {
        if (phase == BubblePhase.Hidden || resourcesDisposed || IsDisposed || Disposing)
            return;

        Rectangle next = ComputeBounds(bubbleSize, edge, shelfRect, workingArea, avoidRect);
        if (next != currentBounds)
        {
            currentBounds = next;
            PresentCurrentFrame();
        }
    }

    internal void DismissImmediate()
    {
        holdTimer.Stop();
        animTimer.Stop();
        animWatch.Stop();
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

    void EnsureWindowVisible(Rectangle bounds)
    {
        if (resourcesDisposed || IsDisposed || Disposing) return;
        if (!Visible)
        {
            Bounds = bounds;
            PresentCurrentFrame();
            Show();
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        else
        {
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        PresentCurrentFrame();
    }

    void StartHoldTimer()
    {
        holdTimer.Stop();
        holdTimer.Interval = Math.Max(50, holdMs);
        holdTimer.Start();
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

        RectangleF outer = new RectangleF(0.5f, 0.5f, width - 1f, height - 1f);
        float radius = (height - 1f) * 0.5f;

        using (GraphicsPath path = MakeRoundedRect(outer, radius))
        using (Pen borderPen = new Pen(Color.FromArgb(48, 255, 255, 255), 1f))
        {
            g.FillPath(Brushes.Black, path);
            g.DrawPath(borderPen, path);
        }

        float badgeX = LeftPadding;
        float badgeY = (height - CheckBadgeSize) * 0.5f;
        RectangleF badgeRect = new RectangleF(badgeX, badgeY, CheckBadgeSize, CheckBadgeSize);
        using (SolidBrush badgeFill = new SolidBrush(Color.FromArgb(34, 74, 222, 128)))
        using (Pen checkPen = new Pen(Color.FromArgb(92, 230, 146), 1.8f))
        {
            checkPen.StartCap = LineCap.Round;
            checkPen.EndCap = LineCap.Round;
            checkPen.LineJoin = LineJoin.Round;

            g.FillEllipse(badgeFill, badgeRect);
            PointF p1 = new PointF(badgeX + 4.3f, badgeY + 8.4f);
            PointF p2 = new PointF(badgeX + 7.1f, badgeY + 11.2f);
            PointF p3 = new PointF(badgeX + 12.0f, badgeY + 5.2f);
            g.DrawLines(checkPen, new PointF[] { p1, p2, p3 });
        }

        float textX = LeftPadding + CheckBadgeSize + IconTextGap;
        RectangleF textRect = new RectangleF(textX, 0f, Math.Max(1f, width - textX - RightPadding + 2f), height);
        using (SolidBrush textBrush = new SolidBrush(Color.FromArgb(244, 244, 246)))
        using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
        {
            fmt.Alignment = StringAlignment.Near;
            fmt.LineAlignment = StringAlignment.Center;
            fmt.FormatFlags = StringFormatFlags.NoWrap;
            g.DrawString(BubbleText, textFont, textBrush, textRect, fmt);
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
                textFont.Dispose();
            }
            DisposeSurfaceResources();
        }
        base.Dispose(disposing);
    }
}
